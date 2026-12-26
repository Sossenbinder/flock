namespace Flock;

/// <summary>Where a run stands, from its events: for the progress line in the terminal.</summary>
public sealed class RunProgress(int total)
{
    /// <summary>60 s; FLOCK_PROGRESS_SECONDS changes it (sandbox scenarios, whose shards are short).</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("FLOCK_PROGRESS_SECONDS"), out var s) && s > 0 ? s : 60);

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _done = new(StringComparer.Ordinal);
    private bool _started;

    public void Observe(RunEvent e)
    {
        if (e.Shard is not { } shard)
            return;
        lock (_gate)
        {
            switch (e.Type)
            {
                case EventTypes.ShardStarted:
                    _running[shard] = e.Host ?? "?";
                    _done.Remove(shard);
                    _started = true;
                    break;
                case EventTypes.ShardFinished:
                case EventTypes.ShardTimedOut:
                    _running.Remove(shard);
                    _done[shard] = e.Type == EventTypes.ShardFinished && e.Outcome == "passed";
                    _started = true;
                    break;
                case EventTypes.ShardRetried:
                case EventTypes.ShardQueued:
                    _done.Remove(shard);
                    break;
            }
        }
    }

    public string Line(TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_started)
                return $"progress: preparing (agents, builds, environments), no shard started yet, {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00} so far";
            var failed = _done.Count(d => !d.Value);
            var running = _running.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key} on {r.Value}").ToList();
            return $"progress: {_done.Count} of {total} shards done" + (failed > 0 ? $" ({failed} failed)" : "") +
                   $", {running.Count} running" + (running.Count > 0 ? $" ({string.Join(", ", running.Take(4))}{(running.Count > 4 ? ", …" : "")})" : "") +
                   $", {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00} so far";
        }
    }
}

/// <summary>Turns scheduler callbacks into events.jsonl lines. Never throws into the scheduler.</summary>
public sealed class RunRecorder(IRunEventSink events) : ISchedulerObserver
{
    private const int MaxErrorChars = 4000;
    private readonly Dictionary<string, List<ShardAttempt>> _history = new(StringComparer.Ordinal);

    public void ShardQueued(Shard shard, int attempt) =>
        events.Append(new RunEvent { Type = EventTypes.ShardQueued, Shard = shard.Id, Attempt = attempt });

    public void ShardStarted(Shard shard, int attempt, string host, int slot) =>
        events.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = shard.Id, Attempt = attempt, Host = host, Slot = slot });

    public void ShardFinished(ShardAttempt a, int slot, RetryPlan? retry)
    {
        // Counts are the shard's per-test results over its attempts so far: after a partial retry they still cover
        // the tests that passed in the first attempt.
        ShardResults? results;
        lock (_history)
        {
            if (!_history.TryGetValue(a.Shard.Id, out var attempts))
                _history[a.Shard.Id] = attempts = [];
            attempts.Add(a);
            results = HasReadableTrx(a) ? Results.MergedResults(attempts) : null;
        }

        var error = a.Outcome == AttemptOutcome.Passed || string.IsNullOrWhiteSpace(a.Output) ? null : a.Output.Trim();
        if (error is { Length: > MaxErrorChars })
            error = "…" + error[^MaxErrorChars..];

        var flaky = results?.Flaky.Select(t => t.Name).ToList();
        events.Append(new RunEvent
        {
            Type = a.Outcome == AttemptOutcome.TimedOut ? EventTypes.ShardTimedOut : EventTypes.ShardFinished,
            Shard = a.Shard.Id,
            Attempt = a.Attempt,
            Host = a.Host,
            Slot = slot,
            Outcome = a.Outcome switch
            {
                AttemptOutcome.Passed => "passed",
                AttemptOutcome.Failed => "failed",
                AttemptOutcome.TimedOut => "timedOut",
                AttemptOutcome.HostLost => "hostLost",
                _ => "cancelled",
            },
            Passed = results?.Passed,
            Failed = results?.Failed,
            Skipped = results?.Skipped,
            Flaky = flaky is { Count: > 0 } ? flaky : null,
            RetriedTests = a.RetriedTests,
            DurationSeconds = Math.Round(a.Duration.TotalSeconds, 1),
            ExitCode = a.ExitCode,
            Trx = a.TrxPath,
            Error = error,
        });

        if (retry is not null)
            events.Append(new RunEvent
            {
                Type = EventTypes.ShardRetried, Shard = a.Shard.Id, Attempt = retry.Attempt, Host = a.Host, RetriedTests = retry.Tests,
            });
    }

    private static bool HasReadableTrx(ShardAttempt a)
    {
        if (a.TrxPath is null || !File.Exists(a.TrxPath))
            return false;
        try { Trx.Load(a.TrxPath); return true; }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return false; }
    }

    public void HostDropped(string host, string reason) =>
        events.Append(new RunEvent { Type = EventTypes.HostDropped, Host = host, Reason = reason });
}
