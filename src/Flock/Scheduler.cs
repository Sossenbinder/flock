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

    /// <summary>Still in <see cref="PrepareAsync"/> because other runs use the host: nobody should count on it.</summary>
    bool Waiting => false;

    /// <summary>Every shard is done. A host that is <see cref="Waiting"/> then ends <see cref="PrepareAsync"/> with an <see cref="OperationCanceledException"/>.</summary>
    void RunOver() { }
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
    /// An attempt ended. <paramref name="retry"/> is the next attempt when the shard is queued again (after a failure
    /// or a lost host), or null.
    /// </summary>
    void ShardFinished(ShardAttempt attempt, int slot, RetryPlan? retry) { }

    void HostPrepared(string host) { }
    void HostDropped(string host, string reason) { }
}

/// <summary>Raw result of one shard attempt as reported by a host.</summary>
public sealed record ShardExecution(int ExitCode, string? TrxPath, string? Output)
{
    /// <summary>
    /// The exit code of a part of a project that found none of its tests, where <c>dotnet test</c> fails for a project without any. It is
    /// a pass, for its classes may be gone; that no part found one is not (<see cref="Results.Summarize"/>).
    /// </summary>
    public const int NoTests = 8; // Microsoft.Testing.Platform's

    public const string NoTestsFails = "dotnet test fails for a project without tests";

    public bool Succeeded => ExitCode is 0 or NoTests && !ResultsMissing;

    /// <summary>It ended with exit code 0 but left no results, or some that say otherwise, so it is no pass (<see cref="RemoteHostExecutor.NoResultsFile"/>).</summary>
    public bool ResultsMissing { get; init; }

    /// <summary>This host cannot run the shard (its project does not build here, a runtime is missing): only another host is worth a retry.</summary>
    public bool CannotRunHere { get; init; }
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

/// <param name="Shard">The shard as planned (its full filter), also for a partial retry.</param>
/// <param name="RetriedTests">
/// For a partial retry: the fully qualified names of the tests this attempt was limited to. Null when the attempt ran
/// the whole shard.
/// </param>
public sealed record ShardAttempt(
    Shard Shard,
    string Host,
    int Attempt,
    AttemptOutcome Outcome,
    TimeSpan Duration,
    int? ExitCode,
    string? TrxPath,
    string? Output,
    IReadOnlyList<string>? RetriedTests = null)
{
    /// <summary>See <see cref="ShardExecution.CannotRunHere"/>.</summary>
    public bool CannotRunHere { get; init; }
}

/// <summary>A queued retry: its attempt number and, for a partial retry, the tests it runs (null: the whole shard).</summary>
public sealed record RetryPlan(int Attempt, IReadOnlyList<string>? Tests);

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
    /// <summary>What a shard may take; see <see cref="LimitFor"/>.</summary>
    public TimeSpan ShardTimeout { get; init; } = TimeSpan.FromSeconds(900);

    /// <summary>
    /// When an attempt counts as hanging: after <paramref name="timeout"/>, or four times what the shard should take. One nobody has
    /// timed yet may simply be long (<c>dotnet test</c> has no limit at all): four times <paramref name="timeout"/>.
    /// </summary>
    public static TimeSpan LimitFor(Shard shard, TimeSpan timeout) =>
        shard.EstimatedSeconds is { } s ? TimeSpan.FromSeconds(Math.Max(timeout.TotalSeconds, 4 * s)) : 4 * timeout;

    public static string TimedOut(TimeSpan limit) =>
        $"timed out after {limit.TotalSeconds:0} s (when a shard really takes longer, set \"shardTimeoutMinutes\" in {RepoSettings.FileName})";

    /// <summary>Total attempts per shard: the first run plus one retry.</summary>
    public int MaxAttempts { get; init; } = 2;

    /// <summary>
    /// Retry only the failed tests when the failed attempt's TRX names them (<see cref="Retry.FailedTests"/>);
    /// otherwise, or when this is off, the whole shard runs again.
    /// </summary>
    public bool RetryFailedTestsOnly { get; init; } = true;
}

/// <summary>
/// Client-side work-stealing scheduler. Every host prepares in parallel and, once ready, runs <c>Slots</c> worker
/// loops that take the next shard from one shared queue (longest estimate first). A failed or timed-out attempt is
/// queued again at the front, avoiding the host it failed on while any other host is still in the run. A retry runs
/// only the failed tests when the failed attempt's TRX lists them, and the whole shard otherwise.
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
    /// <param name="Tests">A partial retry's tests (fully qualified names); null runs the whole shard.</param>
    private sealed record WorkItem(Shard Shard, int Attempt, string? AvoidHost, int Failures = 0, IReadOnlyList<string>? Tests = null)
    {
        /// <summary>Hosts that said they cannot run this shard (<see cref="ShardExecution.CannotRunHere"/>).</summary>
        public IReadOnlyList<string> CannotRun { get; init; } = [];

        public bool HasOther(IEnumerable<string> alive, string than) => alive.Any(h => h != than && !CannotRun.Contains(h));
    }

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
        var run = new RunState(ordered.Select(s => new WorkItem(s, 1, null)), hosts.ToDictionary(h => h.Name, h => h.Slots, StringComparer.Ordinal), hosts);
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
            catch (OperationCanceledException) when (run.Over)
            {
                prepared = false;
                error = "the others were done before one of its checkouts was free";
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
                {
                    run.InFlight++;
                    run.Held[host.Name]++;
                }
                // Also when a shard is left that this host should not take while another may: that one may begin to wait.
                changed = run.Pending.Count > 0 ? Task.WhenAny(run.Changed, Task.Delay(TimeSpan.FromSeconds(1), ct)) : run.Changed;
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
                attempt = new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.Failed, TimeSpan.Zero, null, null,
                    ex.ToString(), item.Tests);
            }

            var hostLost = attempt.Outcome == AttemptOutcome.HostLost;
            var failed = attempt.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut;
            var retry = !ct.IsCancellationRequested && (hostLost || (failed && item.Failures + 1 < _options.MaxAttempts));
            // Nothing ran, so it uses up no attempt: every other host gets its chance, and this one no second.
            if (attempt.CannotRunHere)
                lock (run.Gate)
                    retry = !ct.IsCancellationRequested && item.HasOther(run.Alive, than: host.Name);
            // A lost attempt says nothing about the tests, so it is repeated as it was; a failed one narrows to its
            // failed tests when the TRX allows it.
            var nextTests = hostLost || attempt.CannotRunHere ? item.Tests
                : retry && _options.RetryFailedTestsOnly ? Retry.FailedTests(attempt)
                : null;
            var next = new WorkItem(item.Shard, item.Attempt + 1, host.Name, item.Failures + (failed && !attempt.CannotRunHere ? 1 : 0), nextTests)
            {
                CannotRun = attempt.CannotRunHere ? [.. item.CannotRun, host.Name] : item.CannotRun,
            };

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
            _observer.ShardFinished(attempt, slot, retry ? new RetryPlan(next.Attempt, next.Tests) : null);
            if (firstLoss)
                _observer.HostDropped(host.Name, FirstLine(attempt.Output));
            if (retry)
                _observer.ShardQueued(item.Shard, next.Attempt);

            lock (run.Gate)
            {
                run.Attempts.Add(attempt);
                run.InFlight--;
                run.Held[host.Name]--;
                if (retry)
                    run.Pending.Insert(0, next);
                run.Pulse();
            }
            if (run.Over)
                foreach (var h in hosts)
                    h.RunOver();

            _log($"[{host.Name}] {item.Shard.Id} {Describe(attempt)}" +
                 (retry && failed ? next.Tests is null ? "; retrying the whole shard" : $"; retrying {Plural(next.Tests.Count, "failed test")}" : ""));
            if (hostLost)
            {
                if (firstLoss)
                    _log($"[{host.Name}] dropped: unreachable; its shards go to the other machines");
                return;
            }
        }
    }

    private static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "unreachable" : text.Trim().Split('\n')[0].Trim();

    private async Task<ShardAttempt> RunAttemptAsync(IHostExecutor host, WorkItem item, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = SchedulerOptions.LimitFor(item.Shard, _options.ShardTimeout);
        timeout.CancelAfter(limit);
        var sw = Stopwatch.StartNew();
        var tests = item.Tests;
        _log($"[{host.Name}] {item.Shard.Id} started{(item.Attempt > 1 ? $" (attempt {item.Attempt}{(tests is null ? "" : $", {Plural(tests.Count, "failed test")} only")})" : "")}");
        // The executor sees the narrowed filter; everything recorded keeps the planned shard.
        var toRun = tests is null ? item.Shard : item.Shard with { Filter = Retry.Filter(tests) };
        try
        {
            var r = await host.RunShardAsync(toRun, item.Attempt, timeout.Token);
            // Ctrl-C can kill the local ssh process before the token is observed; that is a cancellation, not a failure.
            if (ct.IsCancellationRequested)
                return new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.Cancelled, sw.Elapsed, r.ExitCode, r.TrxPath, r.Output, tests);
            var outcome = r.Succeeded ? AttemptOutcome.Passed : AttemptOutcome.Failed;
            var output = r.Output;
            // A filter that matched nothing exits 0 too; a partial retry passes only if every retried test ran.
            if (outcome == AttemptOutcome.Passed && tests is not null && Retry.CheckCoverage(r.TrxPath, tests) is { } gap)
                (outcome, output) = (AttemptOutcome.Failed, gap);
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, outcome, sw.Elapsed, r.ExitCode, r.TrxPath, output, tests)
            {
                CannotRunHere = r.CannotRunHere,
            };
        }
        catch (HostLostException ex) when (!ct.IsCancellationRequested)
        {
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, AttemptOutcome.HostLost, sw.Elapsed, null, null, ex.Message, tests);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var outcome = ct.IsCancellationRequested ? AttemptOutcome.Cancelled : AttemptOutcome.TimedOut;
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, outcome, sw.Elapsed, null, null,
                outcome == AttemptOutcome.TimedOut ? SchedulerOptions.TimedOut(limit) : null, tests);
        }
        catch (Exception ex)
        {
            var outcome = ct.IsCancellationRequested ? AttemptOutcome.Cancelled : AttemptOutcome.Failed;
            return new ShardAttempt(item.Shard, host.Name, item.Attempt, outcome, sw.Elapsed, null, null, ex.Message, tests);
        }
    }

    internal static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Describe(ShardAttempt a) => a.Outcome switch
    {
        AttemptOutcome.Failed when a.CannotRunHere => "cannot run here",
        AttemptOutcome.Passed => $"passed ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.Failed => $"failed ({a.Duration.TotalSeconds:0} s{(a.ExitCode is { } c ? $", exit {c}" : "")})",
        AttemptOutcome.TimedOut => $"timed out ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.HostLost => $"lost its machine after {a.Duration.TotalSeconds:0} s; queued again",
        _ => "cancelled",
    };

    private sealed class RunState
    {
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly IReadOnlyDictionary<string, int> _slots;

        private readonly IReadOnlyList<IHostExecutor> _hosts;

        public RunState(IEnumerable<WorkItem> items, IReadOnlyDictionary<string, int> slots, IReadOnlyList<IHostExecutor> hosts)
        {
            _slots = slots;
            _hosts = hosts;
            Pending = items.ToList();
            Alive = slots.Keys.ToHashSet(StringComparer.Ordinal);
            Held = slots.Keys.ToDictionary(h => h, _ => 0, StringComparer.Ordinal);
        }

        public object Gate { get; } = new();
        public List<WorkItem> Pending { get; }
        public List<ShardAttempt> Attempts { get; } = [];
        public HashSet<string> Alive { get; }

        /// <summary>Those that can be counted on: not the ones that wait for another run to end.</summary>
        private IEnumerable<string> Ready => _hosts.Where(h => !h.Waiting && Alive.Contains(h.Name)).Select(h => h.Name);

        /// <summary>Nothing is queued or running.</summary>
        public bool Over
        {
            get { lock (Gate) return Pending.Count == 0 && InFlight == 0; }
        }

        /// <summary>Hosts that became unreachable mid-run, with the reason.</summary>
        public Dictionary<string, string> Lost { get; } = new(StringComparer.Ordinal);
        public int InFlight { get; set; }

        /// <summary>Attempts each host runs now.</summary>
        public Dictionary<string, int> Held { get; }

        /// <summary>Hosts whose free slot leaves the queue's rest to hosts with less to do, and since when.</summary>
        public Dictionary<string, long> LeavingSince { get; } = new(StringComparer.Ordinal);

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
            for (var i = 0; i < Pending.Count; i++)
            {
                var w = Pending[i];
                if (w.CannotRun.Contains(host) ? w.HasOther(Alive, than: host) : w.AvoidHost == host && w.HasOther(Ready, than: host))
                    continue;
                if (LessBusyTakeIt(w, host))
                    return null;
                Pending.RemoveAt(i);
                LeavingSince.Remove(host);
                return w;
            }
            return null;
        }

        /// <summary>
        /// The last shards go to the hosts with the fewest: the first one to finish building would otherwise fill all its
        /// slots while another has nothing to do. Not for long, for that one may still have to build.
        /// </summary>
        private bool LessBusyTakeIt(WorkItem w, string host)
        {
            var mine = Held[host];
            if (mine == 0 || Pending.Count > Ready.Where(h => h != host && h != w.AvoidHost && !w.CannotRun.Contains(h))
                    .Sum(h => Math.Max(0, Math.Min(_slots[h], mine) - Held[h])))
            {
                LeavingSince.Remove(host);
                return false;
            }
            LeavingSince.TryAdd(host, Stopwatch.GetTimestamp());
            return Stopwatch.GetElapsedTime(LeavingSince[host]) < TimeSpan.FromSeconds(8);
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
