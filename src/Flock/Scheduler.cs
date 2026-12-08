using System.Diagnostics;

namespace Flock;

/// <summary>What the scheduler needs from a host. The real implementation is <see cref="RemoteHostExecutor"/>.</summary>
public interface IHostExecutor
{
    string Name { get; }

    /// <summary>Concurrent shards on this host.</summary>
    int Slots { get; }

    /// <summary>
    /// Gets the host ready to run shards (worktree, push, build). Returns false or throws when the host has to sit
    /// out the run; the reason should be logged by the implementation or carried by the exception.
    /// </summary>
    Task<bool> PrepareAsync(CancellationToken ct);

    /// <summary>
    /// Runs one attempt of a shard. When <paramref name="ct"/> fires (Ctrl-C or the shard timeout) the implementation
    /// must kill the remote work before throwing <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct);
}

/// <summary>
/// Hears about scheduler state changes as they happen (the run's event log). Calls come from worker loops on several
/// threads; each one finishes before the state it reports becomes visible to other workers, so the calls for one
/// shard arrive in order.
/// </summary>
public interface ISchedulerObserver
{
    void ShardQueued(Shard shard, int attempt) { }
    void ShardStarted(Shard shard, int attempt, string host, int slot) { }

    /// <summary>
    /// An attempt ended. <paramref name="retry"/> says whether it is queued again (after a failure or a lost host).
    /// </summary>
    void ShardFinished(ShardAttempt attempt, int slot, bool retry) { }

    void HostPrepared(string host) { }
    void HostDropped(string host, string reason) { }
}

/// <summary>Raw result of one shard attempt as reported by a host.</summary>
public sealed record ShardExecution(int ExitCode, string? TrxPath, string? Output)
{
    public bool Succeeded => ExitCode == 0;
}

public enum AttemptOutcome
{
    Passed,
    Failed,
    TimedOut,
    Cancelled,

    /// <summary>The host became unreachable mid-attempt. Says nothing about the tests, so it costs no retry.</summary>
    HostLost,
}

/// <summary>Thrown by <see cref="IHostExecutor.RunShardAsync"/> when the host itself became unreachable.</summary>
public sealed class HostLostException(string message) : Exception(message);

public sealed record ShardAttempt(
    Shard Shard,
    string Host,
    int Attempt,
    AttemptOutcome Outcome,
    TimeSpan Duration,
    int? ExitCode,
    string? TrxPath,
    string? Output);

public sealed record HostRunStatus(string Name, bool Prepared, string? Error);

public sealed record ScheduleResult(
    IReadOnlyList<ShardAttempt> Attempts,
    IReadOnlyList<HostRunStatus> Hosts,
    IReadOnlyList<Shard> NotRun,
    bool Cancelled)
{
    /// <summary>The last attempt of each shard that ran at least once, in plan order.</summary>
    public IReadOnlyList<ShardAttempt> FinalAttempts(IReadOnlyList<Shard> plan) =>
        plan.Select(s => Attempts.LastOrDefault(a => a.Shard.Id == s.Id)).OfType<ShardAttempt>().ToList();

    public bool AllPassed(IReadOnlyList<Shard> plan) =>
        !Cancelled && NotRun.Count == 0 && FinalAttempts(plan).Count == plan.Count
        && FinalAttempts(plan).All(a => a.Outcome == AttemptOutcome.Passed);
}

public sealed record SchedulerOptions
{
    public TimeSpan ShardTimeout { get; init; } = TimeSpan.FromSeconds(900);

    /// <summary>Total attempts per shard: the first run plus one retry.</summary>
    public int MaxAttempts { get; init; } = 2;
}

/// <summary>
/// Client-side work-stealing scheduler. Every host prepares in parallel and, once ready, runs <c>Slots</c> worker
/// loops that take the next shard from one shared queue (longest estimate first). A failed or timed-out attempt is
/// queued again at the front, avoiding the host it failed on while any other host is still in the run.
/// </summary>
public sealed class Scheduler(
    IReadOnlyList<IHostExecutor> hosts,
    SchedulerOptions? options = null,
    Action<string>? log = null,
    ISchedulerObserver? observer = null)
{
    private readonly SchedulerOptions _options = options ?? new SchedulerOptions();
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly ISchedulerObserver _observer = observer ?? new NullObserver();

    private sealed class NullObserver : ISchedulerObserver;

    /// <param name="Attempt">Attempt number, 1-based; unique per shard (TRX names and events use it).</param>
    /// <param name="Failures">Failed or timed-out attempts so far. Attempts lost with their host do not count.</param>
    private sealed record WorkItem(Shard Shard, int Attempt, string? AvoidHost, int Failures = 0);

    /// <summary>Plan order for the queue: estimatedSeconds descending, unknown estimates last, stable otherwise.</summary>
    public static IReadOnlyList<Shard> Order(IReadOnlyList<Shard> shards) =>
        shards.Select((s, i) => (s, i))
            .OrderBy(t => t.s.EstimatedSeconds is null ? 1 : 0)
            .ThenByDescending(t => t.s.EstimatedSeconds ?? 0)
            .ThenBy(t => t.i)
            .Select(t => t.s)
            .ToList();

    public async Task<ScheduleResult> RunAsync(IReadOnlyList<Shard> shards, CancellationToken ct)
    {
        var ordered = Order(shards);
        foreach (var s in ordered)
            _observer.ShardQueued(s, 1);
        var run = new RunState(ordered.Select(s => new WorkItem(s, 1, null)), hosts.Select(h => h.Name));
        var statuses = new HostRunStatus[hosts.Count];

        await Task.WhenAll(hosts.Select((h, i) => RunHostAsync(h, run, ct, status => statuses[i] = status)));

        lock (run.Gate)
        {
            return new ScheduleResult(
                run.Attempts.ToList(),
                statuses,
                run.Pending.Select(w => w.Shard).ToList(),
                ct.IsCancellationRequested);
        }
    }

    private async Task RunHostAsync(IHostExecutor host, RunState run, CancellationToken ct, Action<HostRunStatus> report)
    {
        try
        {
            bool prepared;
            string? error = null;
            try
            {
                prepared = await host.PrepareAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                prepared = false;
                error = "cancelled";
            }
            catch (Exception ex)
            {
                prepared = false;
                error = ex.Message;
            }

            if (!prepared)
            {
                report(new HostRunStatus(host.Name, false, error ?? "sat out"));
                if (error is not null && error != "cancelled")
                    _log($"[{host.Name}] dropped: {error}");
                _observer.HostDropped(host.Name, error ?? "sat out");
                return;
            }

            report(new HostRunStatus(host.Name, true, null));
            _observer.HostPrepared(host.Name);
            await Task.WhenAll(Enumerable.Range(0, host.Slots).Select(slot => WorkerLoopAsync(host, slot, run, ct)));
            lock (run.Gate)
                if (run.Lost.TryGetValue(host.Name, out var lost))
                    report(new HostRunStatus(host.Name, true, lost));
        }
        finally
        {
            run.HostGone(host.Name);
        }
    }

    private async Task WorkerLoopAsync(IHostExecutor host, int slot, RunState run, CancellationToken ct)
    {
        while (true)
        {
            WorkItem? item;
            Task changed;
            lock (run.Gate)
            {
                if (ct.IsCancellationRequested || run.Lost.ContainsKey(host.Name))
                    return;
                item = run.TakeFor(host.Name);
                if (item is null && run.Pending.Count == 0 && run.InFlight == 0)
                    return;
                if (item is not null)
                    run.InFlight++;
                changed = run.Changed;
            }

            if (item is null)
            {
                try { await changed.WaitAsync(ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            ShardAttempt attempt;
            try
            {
                _observer.ShardStarted(item.Shard, item.Attempt, host.Name, slot);
                attempt = await RunAttemptAsync(host, item, ct);
            }
            catch (Exception ex)
            {
                // RunAttemptAsync handles executor failures; this is a scheduler bug guard so InFlight never leaks.
                attempt = new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.Failed, TimeSpan.Zero, null, null, ex.ToString());
            }

            var hostLost = attempt.Outcome == AttemptOutcome.HostLost;
            var failed = attempt.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut;
            var retry = !ct.IsCancellationRequested && (hostLost || (failed && item.Failures + 1 < _options.MaxAttempts));
            var next = new WorkItem(item.Shard, item.Attempt + 1, host.Name, item.Failures + (failed ? 1 : 0));

            var firstLoss = false;
            if (hostLost)
            {
                // Stop giving this host work at once; its other slots finish (or lose) what they hold and stop.
                lock (run.Gate)
                {
                    firstLoss = run.Lost.TryAdd(host.Name, FirstLine(attempt.Output));
                    run.Alive.Remove(host.Name);
                }
            }

            // Observer first, before the retry becomes visible, so its "started" can never precede this "finished".
            _observer.ShardFinished(attempt, slot, retry);
            if (firstLoss)
                _observer.HostDropped(host.Name, FirstLine(attempt.Output));
            if (retry)
                _observer.ShardQueued(item.Shard, next.Attempt);

            lock (run.Gate)
            {
                run.Attempts.Add(attempt);
                run.InFlight--;
                if (retry)
                    run.Pending.Insert(0, next);
                run.Pulse();
            }

            _log($"[{host.Name}] {item.Shard.Id} {Describe(attempt)}");
            if (hostLost)
            {
                if (firstLoss)
                    _log($"[{host.Name}] dropped: unreachable; its shards go to the other hosts");
                return;
            }
        }
    }

    private static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "unreachable" : text.Trim().Split('\n')[0].Trim();

    private async Task<ShardAttempt> RunAttemptAsync(IHostExecutor host, WorkItem item, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ShardTimeout);
        var sw = Stopwatch.StartNew();
        _log($"[{host.Name}] {item.Shard.Id} started{(item.Attempt > 1 ? $" (attempt {item.Attempt})" : "")}");
        try
        {
            var r = await host.RunShardAsync(item.Shard, item.Attempt, timeout.Token);
            // Ctrl-C can kill the local ssh process before the token is observed; that is a cancellation, not a failure.
            if (ct.IsCancellationRequested)
                return new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.Cancelled, sw.Elapsed, r.ExitCode, r.TrxPath, r.Output);
            return new ShardAttempt(item.Shard, host.Name, item.Attempt,
                r.Succeeded ? AttemptOutcome.Passed : AttemptOutcome.Failed, sw.Elapsed, r.ExitCode, r.TrxPath, r.Output);
        }
        catch (HostLostException ex) when (!ct.IsCancellationRequested)
        {
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.HostLost, sw.Elapsed, null, null, ex.Message);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var outcome = ct.IsCancellationRequested ? AttemptOutcome.Cancelled : AttemptOutcome.TimedOut;
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, outcome, sw.Elapsed, null, null,
                outcome == AttemptOutcome.TimedOut ? $"timed out after {_options.ShardTimeout.TotalSeconds:0} s" : null);
        }
        catch (Exception ex)
        {
            var outcome = ct.IsCancellationRequested ? AttemptOutcome.Cancelled : AttemptOutcome.Failed;
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, outcome, sw.Elapsed, null, null, ex.Message);
        }
    }

    private static string Describe(ShardAttempt a) => a.Outcome switch
    {
        AttemptOutcome.Passed => $"passed ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.Failed => $"failed ({a.Duration.TotalSeconds:0} s{(a.ExitCode is { } c ? $", exit {c}" : "")})",
        AttemptOutcome.TimedOut => $"timed out ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.HostLost => $"lost its host after {a.Duration.TotalSeconds:0} s; queued again",
        _ => "cancelled",
    };

    private sealed class RunState
    {
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RunState(IEnumerable<WorkItem> items, IEnumerable<string> hostNames)
        {
            Pending = items.ToList();
            Alive = hostNames.ToHashSet(StringComparer.Ordinal);
        }

        public object Gate { get; } = new();
        public List<WorkItem> Pending { get; }
        public List<ShardAttempt> Attempts { get; } = [];
        public HashSet<string> Alive { get; }

        /// <summary>Hosts that became unreachable mid-run, with the reason.</summary>
        public Dictionary<string, string> Lost { get; } = new(StringComparer.Ordinal);
        public int InFlight { get; set; }

        /// <summary>Completes on the next state change. Read under <see cref="Gate"/>.</summary>
        public Task Changed => _changed.Task;

        public void Pulse()
        {
            var old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            old.TrySetResult();
        }

        public WorkItem? TakeFor(string host)
        {
            var othersAlive = Alive.Any(h => h != host);
            for (var i = 0; i < Pending.Count; i++)
            {
                var w = Pending[i];
                if (w.AvoidHost == host && othersAlive)
                    continue;
                Pending.RemoveAt(i);
                return w;
            }
            return null;
        }

        public void HostGone(string host)
        {
            lock (Gate)
            {
                Alive.Remove(host);
                Pulse();
            }
        }
    }
}
