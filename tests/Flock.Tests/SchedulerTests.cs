using System.Collections.Concurrent;

namespace Flock.Tests;

public sealed class SchedulerTests
{
    private static Shard S(string id, double? estimate = 1) => new(id, "src/A/A.csproj", $"FullyQualifiedName=A.{id}", estimate);

    private static readonly ShardExecution Pass = new(0, null, null);
    private static readonly ShardExecution Fail = new(1, null, "boom");

    private sealed class FakeHost(string name, int slots = 1) : IHostExecutor
    {
        public string Name => name;
        public int Slots => slots;

        public Func<CancellationToken, Task<bool>> Prepare { get; init; } = _ => Task.FromResult(true);
        public Func<Shard, int, CancellationToken, Task<ShardExecution>> Run { get; init; } = (_, _, _) => Task.FromResult(Pass);

        public ConcurrentQueue<(string Shard, int Attempt)> Started { get; } = new();
        public ConcurrentQueue<string> CancelObserved { get; } = new();

        public Task<bool> PrepareAsync(CancellationToken ct) => Prepare(ct);

        /// <summary>All its checkouts are in use by others, for as long as the run lasts.</summary>
        public bool Waiting { get; init; }
        private readonly TaskCompletionSource _over = new();
        public void RunOver() => _over.TrySetResult();
        public async Task<bool> WaitAsync(CancellationToken ct)
        {
            await _over.Task.WaitAsync(ct);
            throw new OperationCanceledException("the run is over");
        }

        public async Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct)
        {
            Started.Enqueue((shard.Id, attempt));
            try
            {
                return await Run(shard, attempt, ct);
            }
            catch (OperationCanceledException)
            {
                CancelObserved.Enqueue(shard.Id);
                throw;
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_last_shards_go_to_the_host_that_has_none()
    {
        var both = new TaskCompletionSource();
        var running = 0;
        async Task<ShardExecution> RunAsync()
        {
            if (Interlocked.Increment(ref running) == 2)
                both.SetResult();
            await both.Task;
            return Pass;
        }
        var first = new FakeHost("a", slots: 2) { Run = (_, _, _) => RunAsync() };
        var later = new FakeHost("b", slots: 2) { Run = (_, _, _) => RunAsync(), Prepare = async ct => { await Task.Delay(500, ct); return true; } };
        var result = await new Scheduler([first, later]).RunAsync([new("s1", "T.csproj", null, 9), new("s2", "T.csproj", null, 8)], TestContext.Current.CancellationToken);
        Assert.False(result.Cancelled);
        Assert.Equal(["s1"], first.Started.Select(s => s.Shard));
        Assert.Equal(["s2"], later.Started.Select(s => s.Shard));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Runs_longest_estimate_first_with_unknown_estimates_last()
    {
        var host = new FakeHost("a");
        var shards = new[] { S("ten", 10), S("unknown", null), S("fifty", 50), S("thirty", 30), S("unknown2", null) };

        var result = await new Scheduler([host]).RunAsync(shards, Ct);

        Assert.Equal(["fifty", "thirty", "ten", "unknown", "unknown2"], host.Started.Select(s => s.Shard));
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Faster_host_steals_more_work_and_every_shard_runs_once()
    {
        var fast = new FakeHost("fast") { Run = async (_, _, ct) => { await Task.Delay(5, ct); return Pass; } };
        var slow = new FakeHost("slow") { Run = async (_, _, ct) => { await Task.Delay(150, ct); return Pass; } };
        var shards = Enumerable.Range(0, 20).Select(i => S($"s{i}")).ToList();

        var result = await new Scheduler([fast, slow]).RunAsync(shards, Ct);

        Assert.True(result.AllPassed(shards));
        Assert.Equal(20, result.Attempts.Count);
        Assert.Equal(shards.Select(s => s.Id).Order(), result.Attempts.Select(a => a.Shard.Id).Order());
        Assert.True(fast.Started.Count > slow.Started.Count, $"fast={fast.Started.Count} slow={slow.Started.Count}");
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Respects_slot_count_per_host()
    {
        var running = 0;
        var maxRunning = 0;
        var host = new FakeHost("a", slots: 3)
        {
            Run = async (_, _, ct) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref maxRunning, now);
                await Task.Delay(30, ct);
                Interlocked.Decrement(ref running);
                return Pass;
            },
        };

        await new Scheduler([host]).RunAsync(Enumerable.Range(0, 12).Select(i => S($"s{i}")).ToList(), Ct);

        Assert.Equal(3, maxRunning);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Failed_shard_is_retried_once_on_a_different_host()
    {
        var a = new FakeHost("a") { Run = (s, _, _) => Task.FromResult(s.Id == "x" ? Fail : Pass) };
        // b prepares later, so a takes "x" (the longest shard) first and fails it.
        var b = new FakeHost("b") { Prepare = async ct => { await Task.Delay(100, ct); return true; } };
        var shards = new[] { S("x", 100), S("y", 1) };

        var result = await new Scheduler([a, b]).RunAsync(shards, Ct);

        var xAttempts = result.Attempts.Where(t => t.Shard.Id == "x").ToList();
        Assert.Equal(2, xAttempts.Count);
        Assert.Equal(("a", AttemptOutcome.Failed), (xAttempts[0].Host, xAttempts[0].Outcome));
        Assert.Equal(("b", AttemptOutcome.Passed, 2), (xAttempts[1].Host, xAttempts[1].Outcome, xAttempts[1].Attempt));
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Retry_runs_on_the_same_host_when_it_is_the_only_one()
    {
        var host = new FakeHost("a") { Run = (_, attempt, _) => Task.FromResult(attempt == 1 ? Fail : Pass) };
        var shards = new[] { S("x") };

        var result = await new Scheduler([host]).RunAsync(shards, Ct);

        Assert.Equal([("x", 1), ("x", 2)], host.Started);
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_shard_its_host_cannot_run_is_retried_only_on_another_host()
    {
        var shards = new[] { S("x") };
        var cannot = Fail with { CannotRunHere = true };
        var alone = new FakeHost("a") { Run = (_, _, _) => Task.FromResult(cannot) };
        Assert.Single((await new Scheduler([alone]).RunAsync(shards, Ct)).Attempts);

        var first = new TaskCompletionSource();
        var a = new FakeHost("a") { Run = (_, _, _) => { first.TrySetResult(); return Task.FromResult(cannot); } };
        var b = new FakeHost("b") { Prepare = async ct => { await first.Task.WaitAsync(ct); return true; } };
        var result = await new Scheduler([a, b]).RunAsync(shards, Ct);
        Assert.Equal(["a", "b"], result.Attempts.Select(x => x.Host));
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Hosts_that_cannot_run_a_shard_use_up_no_attempt_until_the_one_that_can_has_it()
    {
        var cannot = Fail with { CannotRunHere = true };
        var turn = new[] { new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource() };
        FakeHost Host(string name, int i, ShardExecution result) => new(name)
        {
            Prepare = async ct => { if (i > 0) await turn[i - 1].Task.WaitAsync(ct); return true; },
            Run = (_, _, _) => { turn[i].TrySetResult(); return Task.FromResult(result); },
        };
        var shards = new[] { S("x") };
        var result = await new Scheduler([Host("a", 0, cannot), Host("b", 1, cannot), Host("c", 2, Pass)]).RunAsync(shards, Ct);
        Assert.Equal(["a", "b", "c"], result.Attempts.Select(x => x.Host).Order());
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Shard_that_fails_twice_is_not_retried_again()
    {
        var a = new FakeHost("a") { Run = (_, _, _) => Task.FromResult(Fail) };
        var b = new FakeHost("b") { Run = (_, _, _) => Task.FromResult(Fail) };
        var shards = new[] { S("x") };

        var result = await new Scheduler([a, b]).RunAsync(shards, Ct);

        Assert.Equal(2, result.Attempts.Count);
        Assert.NotEqual(result.Attempts[0].Host, result.Attempts[1].Host);
        Assert.Equal(AttemptOutcome.Failed, result.FinalAttempts(shards).Single().Outcome);
        Assert.False(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Host_whose_build_fails_is_dropped_and_others_run_everything()
    {
        var broken = new FakeHost("broken") { Prepare = _ => throw new InvalidOperationException("build failed") };
        var sitsOut = new FakeHost("busy") { Prepare = _ => Task.FromResult(false) };
        var ok = new FakeHost("ok");
        var shards = Enumerable.Range(0, 5).Select(i => S($"s{i}")).ToList();
        var log = new ConcurrentQueue<string>();

        var result = await new Scheduler([broken, sitsOut, ok], log: log.Enqueue).RunAsync(shards, Ct);

        Assert.True(result.AllPassed(shards));
        Assert.Empty(broken.Started);
        Assert.Empty(sitsOut.Started);
        Assert.Equal(5, ok.Started.Count);
        Assert.Equal(new HostRunStatus("broken", false, "build failed"), result.Hosts[0]);
        Assert.False(result.Hosts[1].Prepared);
        Assert.True(result.Hosts[2].Prepared);
        Assert.Contains(log, l => l.Contains("[broken] dropped: build failed"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Retry_waiting_for_another_host_is_requeued_to_the_failing_host_when_that_host_fails_to_build()
    {
        var a = new FakeHost("a") { Run = (_, attempt, _) => Task.FromResult(attempt == 1 ? Fail : Pass) };
        var b = new FakeHost("b") { Prepare = async ct => { await Task.Delay(150, ct); throw new InvalidOperationException("no sdk"); } };
        var shards = new[] { S("x") };

        var result = await new Scheduler([a, b]).RunAsync(shards, Ct);

        Assert.Equal([("x", 1), ("x", 2)], a.Started);
        Assert.Empty(b.Started);
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task When_every_host_fails_to_prepare_nothing_runs_and_the_run_fails()
    {
        var a = new FakeHost("a") { Prepare = _ => throw new InvalidOperationException("x") };
        var b = new FakeHost("b") { Prepare = _ => Task.FromResult(false) };
        var shards = new[] { S("x"), S("y") };

        var result = await new Scheduler([a, b]).RunAsync(shards, Ct);

        Assert.Empty(result.Attempts);
        Assert.Equal(["x", "y"], result.NotRun.Select(s => s.Id).Order());
        Assert.False(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Timed_out_shard_is_killed_and_retried()
    {
        var host = new FakeHost("a")
        {
            Run = async (_, attempt, ct) =>
            {
                if (attempt == 1)
                    await Task.Delay(Timeout.Infinite, ct);
                return Pass;
            },
        };
        var shards = new[] { S("x") };

        var result = await new Scheduler([host], new SchedulerOptions { ShardTimeout = TimeSpan.FromMilliseconds(100) })
            .RunAsync(shards, Ct);

        Assert.Equal(["x"], host.CancelObserved);
        Assert.Equal([AttemptOutcome.TimedOut, AttemptOutcome.Passed], result.Attempts.Select(a => a.Outcome));
        Assert.True(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Cancellation_stops_running_shards_starts_no_new_ones_and_does_not_retry()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var started = new TaskCompletionSource();
        var startedCount = 0;
        var a = new FakeHost("a", slots: 2)
        {
            Run = async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref startedCount) == 3)
                    started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return Pass;
            },
        };
        var b = new FakeHost("b") { Run = a.Run };
        var shards = Enumerable.Range(0, 10).Select(i => S($"s{i}")).ToList();

        var run = new Scheduler([a, b]).RunAsync(shards, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cts.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(result.Cancelled);
        Assert.Equal(3, a.Started.Count + b.Started.Count);
        Assert.Equal(3, a.CancelObserved.Count + b.CancelObserved.Count);
        Assert.All(result.Attempts, t => Assert.Equal(AttemptOutcome.Cancelled, t.Outcome));
        Assert.Equal(3, result.Attempts.Count);
        Assert.Equal(7, result.NotRun.Count);
        Assert.False(result.AllPassed(shards));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Cancellation_during_prepare_runs_nothing()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var a = new FakeHost("a") { Prepare = async ct => { await Task.Delay(Timeout.Infinite, ct); return true; } };
        var shards = new[] { S("x") };

        var run = new Scheduler([a]).RunAsync(shards, cts.Token);
        await cts.CancelAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(result.Cancelled);
        Assert.Empty(a.Started);
        Assert.Equal(new HostRunStatus("a", false, "cancelled"), result.Hosts.Single());
    }

    private sealed class RecordingObserver : ISchedulerObserver
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        public void ShardQueued(Shard shard, int attempt) => Calls.Enqueue($"queued {shard.Id}#{attempt}");
        public void ShardStarted(Shard shard, int attempt, string host, int slot) => Calls.Enqueue($"started {shard.Id}#{attempt} {host}/{slot}");
        public void ShardFinished(ShardAttempt a, int slot, RetryPlan? retry) =>
            Calls.Enqueue($"finished {a.Shard.Id}#{a.Attempt} {a.Outcome}{(retry is null ? "" : " retry")}");
        public void HostPrepared(string host) => Calls.Enqueue($"prepared {host}");
        public void HostDropped(string host, string reason) => Calls.Enqueue($"dropped {host}: {reason}");
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Observer_sees_queue_start_finish_and_retry_in_order()
    {
        var a = new FakeHost("a") { Run = (s, attempt, _) => Task.FromResult(attempt == 1 && s.Id == "flaky" ? Fail : Pass) };
        var broken = new FakeHost("b") { Prepare = _ => throw new InvalidOperationException("build failed") };
        var observer = new RecordingObserver();

        await new Scheduler([a, broken], observer: observer).RunAsync([S("flaky", 10), S("ok", 1)], Ct);

        var calls = observer.Calls.ToList();
        Assert.Equal(["queued flaky#1", "queued ok#1"], calls.Take(2));
        Assert.Contains("dropped b: build failed", calls);
        var flaky = calls.Where(c => c.Contains("flaky")).ToList();
        Assert.Equal(["queued flaky#1", "started flaky#1 a/0", "finished flaky#1 Failed retry", "queued flaky#2",
            "started flaky#2 a/0", "finished flaky#2 Passed"], flaky);
        Assert.True(calls.IndexOf("prepared a") < calls.IndexOf("started flaky#1 a/0"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Observer_gets_the_slot_each_shard_ran_in()
    {
        var host = new FakeHost("a", slots: 2) { Run = async (_, _, ct) => { await Task.Delay(40, ct); return Pass; } };
        var observer = new RecordingObserver();

        await new Scheduler([host], observer: observer).RunAsync([S("x"), S("y")], Ct);

        var slots = observer.Calls.Where(c => c.StartsWith("started")).Select(c => c[^1..]).Order();
        Assert.Equal(["0", "1"], slots);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Shard_lost_with_its_host_moves_to_another_host_without_using_up_its_retry()
    {
        var lost = new FakeHost("b") { Run = (_, _, _) => throw new HostLostException("lost the connection to b") };
        var healthyRun = new Func<Shard, int, CancellationToken, Task<ShardExecution>>((_, attempt, _) => Task.FromResult(attempt == 2 ? Fail : Pass));
        var observer = new RecordingObserver();
        // b grabs the shard first: a is still preparing.
        var slowA = new FakeHost("a")
        {
            Prepare = async ct => { await Task.Delay(100, ct); return true; },
            Run = healthyRun,
        };

        var result = await new Scheduler([lost, slowA], observer: observer).RunAsync([S("x")], Ct);

        Assert.Equal([("b", 1, AttemptOutcome.HostLost), ("a", 2, AttemptOutcome.Failed), ("a", 3, AttemptOutcome.Passed)],
            result.Attempts.Select(a => (a.Host, a.Attempt, a.Outcome)));
        Assert.True(result.AllPassed([S("x")]));
        Assert.Contains("dropped b: lost the connection to b", observer.Calls);
        Assert.Contains("finished x#1 HostLost retry", observer.Calls);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Lost_host_gets_no_new_work_and_reports_the_loss_once()
    {
        var lost = new FakeHost("b", slots: 2)
        {
            Run = async (_, _, ct) => { await Task.Delay(30, ct); throw new HostLostException("connection reset"); },
        };
        var healthy = new FakeHost("a") { Run = async (_, _, ct) => { await Task.Delay(10, ct); return Pass; } };
        var observer = new RecordingObserver();
        var shards = Enumerable.Range(0, 8).Select(i => S($"s{i}")).ToList();

        var result = await new Scheduler([lost, healthy], observer: observer).RunAsync(shards, Ct);

        Assert.True(result.AllPassed(shards));
        Assert.InRange(lost.Started.Count, 1, 2); // only what its two slots held when the first loss showed
        Assert.Equal(8, result.FinalAttempts(shards).Count(a => a.Host == "a"));
        Assert.Single(observer.Calls, c => c.StartsWith("dropped b"));
        Assert.Equal("connection reset", Assert.Single(result.Hosts, h => h.Name == "b").Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task When_every_host_is_lost_the_shards_are_not_run_and_the_run_ends()
    {
        var only = new FakeHost("a") { Run = (_, _, _) => throw new HostLostException("gone") };

        var result = await new Scheduler([only]).RunAsync([S("x"), S("y")], Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(result.AllPassed([S("x"), S("y")]));
        Assert.Equal(["x", "y"], result.NotRun.Select(s => s.Id).Order());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Executor_exception_counts_as_a_failed_attempt()
    {
        var a = new FakeHost("a") { Run = (_, attempt, _) => attempt == 1 ? throw new IOException("ssh died") : Task.FromResult(Pass) };
        var shards = new[] { S("x") };

        var result = await new Scheduler([a]).RunAsync(shards, Ct);

        Assert.Equal(AttemptOutcome.Failed, result.Attempts[0].Outcome);
        Assert.Equal("ssh died", result.Attempts[0].Output);
        Assert.True(result.AllPassed(shards));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_host_that_waits_for_another_run_holds_up_neither_a_retry_nor_the_end()
    {
        FakeHost busy = null!;
        busy = new FakeHost("busy") { Waiting = true, Prepare = ct => busy.WaitAsync(ct) };
        var free = new FakeHost("free") { Run = (_, attempt, _) => Task.FromResult(attempt == 1 ? new ShardExecution(1, null, "no") : Pass) };
        var result = await new Scheduler([busy, free]).RunAsync([S("a", 1)], Ct);
        Assert.Equal([("a", 1), ("a", 2)], free.Started);
        Assert.False(result.Cancelled);
        Assert.False(result.Hosts[0].Prepared);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_the_only_free_host_cannot_run_goes_to_the_one_that_was_waiting()
    {
        var gate = new TaskCompletionSource();
        var busy = new FakeHost("busy") { Waiting = true, Prepare = async ct => { await gate.Task.WaitAsync(ct); return true; } };
        var free = new FakeHost("free") { Run = (_, _, _) => { gate.TrySetResult(); return Task.FromResult(new ShardExecution(1, null, "no runtime") { CannotRunHere = true }); } };
        var result = await new Scheduler([busy, free]).RunAsync([S("a", 1)], Ct);
        Assert.Equal([("a", 1)], free.Started);
        Assert.Equal([("a", 2)], busy.Started);
        Assert.True(result.AllPassed([S("a", 1)]));
    }

    [Theory]
    [InlineData(10, null, 15 * 60)]
    [InlineData(1000, null, 4000)]
    [InlineData(null, null, 60 * 60)] // nobody knows how long it takes
    [InlineData(10, 5.0, 5 * 60)]
    public void An_attempt_hangs_after_the_limit_or_well_past_its_estimate(int? estimate, double? setting, int seconds)
    {
        var options = new TestRunOptions(null, false, null, false).Scheduling(new RepoSettings(ShardTimeoutMinutes: setting));
        Assert.Equal(TimeSpan.FromSeconds(seconds), SchedulerOptions.LimitFor(new Shard("a", "A.csproj", null, estimate), options.ShardTimeout));
    }
}
