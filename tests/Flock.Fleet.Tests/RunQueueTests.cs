using System.Text.Json;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class RunQueueTests
{
    private DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static RunSpec Spec(int maxAttempts = 2, bool partial = true, string[]? machines = null) => new(
        "r1", "Repo", "abc", "{}", null, null, null, "https://c/git/r1", "https://c/runs/r1/results", "0.1.0", FleetProtocol.Version,
        900, maxAttempts, partial, machines);

    private static readonly Shard[] Shards =
    [
        new("short", "T.csproj", "F~Short", 5),
        new("long", "T.csproj", "F~Long", 50),
        new("unknown", "T.csproj", "F~Unknown", null),
        new("mid", "T.csproj", "F~Mid", 20),
    ];

    private RunQueue NewQueue(RunSpec? spec = null, IReadOnlyList<Shard>? shards = null) =>
        new(RunQueue.Create(spec ?? Spec(), shards ?? Shards, _now), () => _now);

    private static void Ready(RunQueue q, string machine, string silo, int slots = 1)
    {
        Assert.True(q.Join(machine, silo, slots, "0.1.0", FleetProtocol.Version).Accepted);
        q.Prepared(machine, silo);
    }

    private static ShardLease Take(RunQueue q, string machine, string silo, int slot = 0) =>
        q.Take(machine, silo, slot).Lease ?? throw new Xunit.Sdk.XunitException($"{machine} got no lease");

    private static AttemptReport Passed => new(Outcomes.Passed, 3, 0, "x.trx", null, null);

    private static AttemptReport Failed(params string[] tests) => new(Outcomes.Failed, 3, 1, "x.trx", "boom", tests.Length == 0 ? null : tests);

    private static List<RunEvent> RawEvents(RunQueue q) => q.State.Events.Where(e => e.Kind == FleetEventKind.Raw)
        .Select(e => JsonSerializer.Deserialize<RunEvent>(e.Json!, EventJson.Options)!).ToList();

    [Fact]
    public void Queue_is_longest_estimate_first_with_unknown_estimates_last()
    {
        var q = NewQueue();
        Assert.Equal(["long", "mid", "short", "unknown"], q.State.Pending.Select(w => w.Shard.Id));
        Assert.All(q.State.Events, e => Assert.Equal(FleetEventKind.Queued, e.Kind));
        Assert.Equal([1L, 2, 3, 4], q.State.Events.Select(e => e.Seq));
    }

    [Fact]
    public void The_last_shards_go_to_the_machine_that_has_none_but_not_for_ever()
    {
        var q = NewQueue(shards: Shards[..2]);
        Ready(q, "m1", "s1", slots: 2);
        Assert.True(q.Join("m2", "s2", 2, "0.1.0", FleetProtocol.Version).Accepted); // still builds
        Take(q, "m1", "s1", 0);
        Assert.Equal((null, false), (q.Take("m1", "s1", 1).Lease, q.Take("m1", "s1", 1).Done));
        q.Prepared("m2", "s2");
        Assert.Equal("short", Take(q, "m2", "s2").Shard.Id);

        // m2 has a long build ahead of it.
        q = NewQueue(shards: Shards[..2]);
        Ready(q, "m1", "s1", slots: 2);
        Assert.True(q.Join("m2", "s2", 2, "0.1.0", FleetProtocol.Version).Accepted);
        Take(q, "m1", "s1", 0);
        Assert.Null(q.Take("m1", "s1", 1).Lease);
        _now += RunQueue.LeaveToOthers;
        Assert.Equal("short", Take(q, "m1", "s1", 1).Shard.Id);

        // Enough for all: nobody waits. A retry that has to leave m2 does not wait for m2.
        q = NewQueue(shards: Shards[..3]);
        Ready(q, "m1", "s1", slots: 2);
        Ready(q, "m2", "s2", slots: 2);
        Take(q, "m1", "s1", 0);
        Take(q, "m1", "s1", 1);
        q.Complete(Take(q, "m2", "s2").LeaseId, Failed());
        q.Complete(q.State.Leases.Values.First().Lease.LeaseId, Passed);
        Assert.Equal(2, Take(q, "m1", "s1", 0).Attempt);
    }

    [Fact]
    public void A_machine_gets_work_only_after_it_prepared()
    {
        var q = NewQueue();
        Assert.True(q.Join("m1", "s1", 1, "0.1.0", FleetProtocol.Version).Accepted);
        var before = q.Take("m1", "s1", 0);
        Assert.Null(before.Lease);
        Assert.False(before.Done);

        q.Prepared("m1", "s1");
        var lease = Take(q, "m1", "s1");
        Assert.Equal("long", lease.Shard.Id);
        Assert.Equal(1, lease.Attempt);
        Assert.Null(lease.Tests);
    }

    [Fact]
    public void An_unknown_machine_or_silo_is_told_to_stop()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        Assert.True(q.Take("m2", "s9", 0).Done);
        Assert.True(q.Take("m1", "s-old", 0).Done);
    }

    [Fact]
    public void A_failed_attempt_is_retried_once_on_another_machine_with_only_its_failed_tests()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        Ready(q, "m2", "s2");
        var a = Take(q, "m1", "s1");
        Assert.True(q.Complete(a.LeaseId, Failed("T.Long.Fails")));

        // m1 does not get the retry while m2 is in the run.
        var next = Take(q, "m1", "s1");
        Assert.Equal("mid", next.Shard.Id);
        var retry = Take(q, "m2", "s2");
        Assert.Equal("long", retry.Shard.Id);
        Assert.Equal(2, retry.Attempt);
        Assert.Equal(["T.Long.Fails"], retry.Tests!);

        // The second failure is final.
        Assert.True(q.Complete(retry.LeaseId, Failed("T.Long.Fails")));
        Assert.DoesNotContain(q.State.Pending, w => w.Shard.Id == "long");
        var finished = q.State.Events.Where(e => e.Kind == FleetEventKind.Finished).ToList();
        Assert.Equal(2, finished[0].RetryAttempt);
        Assert.Null(finished[1].RetryAttempt);
    }

    [Fact]
    public void Machines_that_cannot_run_a_shard_use_up_no_attempt_and_do_not_get_it_again()
    {
        var q = NewQueue(shards: [Shards[1]]);
        Ready(q, "m1", "s1");
        Ready(q, "m2", "s2");
        Ready(q, "m3", "s3");
        var cannot = Failed() with { CannotRunHere = true };
        q.Complete(Take(q, "m1", "s1").LeaseId, cannot);
        Assert.Null(q.Take("m1", "s1", 0).Lease);
        q.Complete(Take(q, "m2", "s2").LeaseId, cannot);
        Assert.Null(q.Take("m1", "s1", 0).Lease);
        Assert.Null(q.Take("m2", "s2", 0).Lease);
        q.Complete(Take(q, "m3", "s3").LeaseId, Passed);
        Assert.True(q.Done);

        // Nobody can: the run ends with that failure.
        var none = NewQueue(shards: [Shards[1]]);
        Ready(none, "m1", "s1");
        none.Complete(Take(none, "m1", "s1").LeaseId, cannot);
        Assert.True(none.Done);
    }

    [Fact]
    public void A_retry_runs_the_whole_shard_when_the_failed_tests_are_unknown_or_partial_retries_are_off()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        q.Complete(Take(q, "m1", "s1").LeaseId, Failed());
        Assert.Null(q.State.Pending[0].Tests);

        var off = NewQueue(Spec(partial: false));
        Ready(off, "m1", "s1");
        off.Complete(Take(off, "m1", "s1").LeaseId, Failed("T.A"));
        Assert.Null(off.State.Pending[0].Tests);
    }

    [Fact]
    public void A_lone_machine_takes_its_own_retry()
    {
        var q = NewQueue(shards: [new Shard("only", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        q.Complete(Take(q, "m1", "s1").LeaseId, Failed("T.A"));
        var retry = Take(q, "m1", "s1");
        Assert.Equal(2, retry.Attempt);
    }

    [Fact]
    public void Attempts_of_a_dead_silo_go_back_to_the_queue_without_using_the_retry()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        Ready(q, "m2", "s2");
        Take(q, "m1", "s1");
        _now += TimeSpan.FromSeconds(30);

        Assert.Equal(1, q.SilosDead(["s1"]));
        var lost = Assert.Single(q.State.Attempts);
        Assert.Equal(Outcomes.HostLost, lost.Outcome);
        Assert.Equal(30, lost.DurationSeconds);
        Assert.Equal(MachineStates.Lost, q.State.Machines["m1"].State);
        Assert.Contains(RawEvents(q), e => e.Type == EventTypes.HostDropped && e.Host == "m1");
        Assert.True(q.Take("m1", "s1", 0).Done);

        // The requeued attempt still has its retry: a failure on m2 is retried (alone, on m2).
        var second = Take(q, "m2", "s2");
        Assert.Equal(2, second.Attempt);
        q.Complete(second.LeaseId, Failed("T.A"));
        var third = Take(q, "m2", "s2");
        Assert.Equal(3, third.Attempt);
        q.Complete(third.LeaseId, Passed);
        Assert.True(q.Done);
    }

    [Fact]
    public void A_restarted_agent_new_silo_loses_the_old_silos_attempts_and_may_join_again()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        var old = Take(q, "m1", "s1");
        var join = q.Join("m1", "s1b", 1, "0.1.0", FleetProtocol.Version);
        Assert.True(join.Accepted);
        Assert.Equal(Outcomes.HostLost, Assert.Single(q.State.Attempts).Outcome);
        Assert.False(q.Complete(old.LeaseId, Passed)); // the old silo's late report is ignored
        q.Prepared("m1", "s1b");
        Assert.Equal("long", Take(q, "m1", "s1b").Shard.Id);
    }

    [Fact]
    public void Leases_nobody_renews_expire()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        var a = Take(q, "m1", "s1");
        _now += TimeSpan.FromSeconds(50);
        Assert.True(q.Renew(a.LeaseId));
        _now += TimeSpan.FromSeconds(50);
        Assert.Equal(0, q.ExpireLeases(TimeSpan.FromSeconds(60)));
        _now += TimeSpan.FromSeconds(20);
        Assert.Equal(1, q.ExpireLeases(TimeSpan.FromSeconds(60)));
        Assert.False(q.Renew(a.LeaseId));
        Assert.Equal("long", q.State.Pending[0].Shard.Id);
    }

    [Fact]
    public void An_attempt_without_a_verdict_is_requeued_unless_the_run_is_cancelled()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        var a = Take(q, "m1", "s1");
        q.Complete(a.LeaseId, new AttemptReport(Outcomes.Cancelled, 1, null, null, "the agent is stopping", null));
        Assert.Equal(Outcomes.HostLost, q.State.Attempts[^1].Outcome);
        Assert.Equal("long", q.State.Pending[0].Shard.Id);

        var b = Take(q, "m1", "s1");
        q.Cancel("Ctrl-C");
        Assert.False(q.Done);
        Assert.False(q.Renew(b.LeaseId));
        Assert.True(q.Take("m1", "s1", 0).Done);
        q.Complete(b.LeaseId, new AttemptReport(Outcomes.Cancelled, 1, null, null, null, null));
        Assert.Equal(Outcomes.Cancelled, q.State.Attempts[^1].Outcome);
        Assert.True(q.Done);
        var outcome = q.Outcome();
        Assert.True(outcome.Cancelled);
        Assert.Equal(["mid", "short", "unknown"], outcome.NotRun);
    }

    [Fact]
    public void A_duplicate_completion_is_ignored()
    {
        var q = NewQueue();
        Ready(q, "m1", "s1");
        var a = Take(q, "m1", "s1");
        Assert.True(q.Complete(a.LeaseId, Passed));
        Assert.False(q.Complete(a.LeaseId, Failed()));
        Assert.Single(q.State.Attempts);
    }

    [Fact]
    public void An_agent_of_another_protocol_is_refused_and_the_run_says_why()
    {
        var q = NewQueue();
        var r = q.Join("old", "s1", 1, "0.0.9", FleetProtocol.Version + 1);
        Assert.False(r.Accepted);
        var skipped = Assert.Single(RawEvents(q));
        Assert.Equal(EventTypes.HostSkipped, skipped.Type);
        Assert.Contains("protocol", skipped.Reason);
    }

    [Fact]
    public void Only_selected_machines_may_join()
    {
        var q = NewQueue(Spec(machines: ["m2"]));
        Assert.False(q.Join("m1", "s1", 1, "0.1.0", FleetProtocol.Version).Accepted);
        Assert.True(q.Join("m2", "s2", 1, "0.1.0", FleetProtocol.Version).Accepted);
    }

    [Fact]
    public void A_late_joiner_is_turned_away_when_nothing_is_queued_and_takes_part_otherwise()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1), new Shard("b", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1", slots: 2);
        Take(q, "m1", "s1", 0);
        Assert.True(q.Join("late", "s9", 1, "0.1.0", FleetProtocol.Version).Accepted);
        q.Prepared("late", "s9");
        Take(q, "late", "s9");
        var refused = q.Join("later", "s10", 1, "0.1.0", FleetProtocol.Version);
        Assert.False(refused.Accepted);
        Assert.Equal("no shard left to run", refused.Reason);
    }

    [Fact]
    public void A_failed_preparation_drops_the_machine_and_its_retry_rule_no_longer_waits_for_it()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        Assert.True(q.Join("m2", "s2", 1, "0.1.0", FleetProtocol.Version).Accepted);
        q.Complete(Take(q, "m1", "s1").LeaseId, Failed("T.A"));
        Assert.Null(q.Take("m1", "s1", 0).Lease); // waits: m2 is still preparing
        q.PrepareFailed("m2", "s2", "build failed");
        Assert.Equal(2, Take(q, "m1", "s1").Attempt);
        Assert.Contains(RawEvents(q), e => e.Type == EventTypes.HostDropped && e.Reason == "build failed");
    }

    [Fact]
    public void A_machine_that_waits_for_another_run_holds_up_no_retry()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        Assert.True(q.Join("m2", "s2", 1, "0.1.0", FleetProtocol.Version).Accepted);
        q.Complete(Take(q, "m1", "s1").LeaseId, Failed("T.A"));
        Assert.Null(q.Take("m1", "s1", 0).Lease);
        q.Raw(new RunEvent { Type = EventTypes.HostWaiting, Host = "m2", Reason = "in use" });
        Assert.Equal(2, Take(q, "m1", "s1").Attempt);
        q.Prepared("m2", "s2");
        Assert.False(q.State.Machines["m2"].Waiting);
    }

    [Fact]
    public void A_machine_that_leaves_no_longer_holds_up_the_retry_rule_and_its_leases_go_back()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1), new Shard("b", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        Ready(q, "m2", "s2");
        q.Complete(Take(q, "m1", "s1").LeaseId, Failed("T.A"));
        var held = Take(q, "m2", "s2"); // the retry of "a" (attempt 2): m2 is the other machine
        Assert.Equal(("a", 2), (held.Shard.Id, held.Attempt));
        q.Leave("m2", "s2");
        Assert.Equal(MachineStates.Left, q.State.Machines["m2"].State);
        Assert.Equal(Outcomes.HostLost, q.State.Attempts[^1].Outcome);
        Assert.False(q.Renew(held.LeaseId));
        // m1 is alone now: it takes "a" again (attempt 3, avoiding nobody) and "b".
        var leases = new[] { Take(q, "m1", "s1"), Take(q, "m1", "s1") };
        Assert.Contains(leases, l => l.Shard.Id == "a" && l.Attempt == 3);
        Assert.Contains(leases, l => l.Shard.Id == "b");
        Assert.Contains(RawEvents(q), e => e.Type == EventTypes.HostDropped && e.Host == "m2" && e.Outcome == "left");
    }

    [Fact]
    public void A_shard_that_keeps_losing_its_machine_is_not_requeued_forever()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        for (var i = 1; i <= RunQueue.MaxLostAttempts; i++)
        {
            Ready(q, $"m{i}", $"s{i}");
            Take(q, $"m{i}", $"s{i}");
            q.SilosDead([$"s{i}"]);
        }
        Assert.Empty(q.State.Pending);
        Assert.True(q.Done);
        Assert.Equal(RunQueue.MaxLostAttempts, q.State.Attempts.Count(a => a.Outcome == Outcomes.HostLost));
    }

    [Fact]
    public void A_machine_that_installed_a_missing_tool_gets_the_shards_that_need_it()
    {
        // Every shard needs the browser, but the machine can install it after the build: it is let in.
        var q = NewQueue(shards: [new Shard("video", "T.csproj", null, 10, ["~/.cache/ms-playwright/chromium-1"])]);
        Assert.True(q.Join("bare", "s1", 1, "0.1.0", FleetProtocol.Version, ["~/.cache/ms-playwright/chromium-1"]).Accepted);
        // While it prepares, the shard is not "unplaceable": the client must not give up on it.
        Assert.Equal(0, q.EventsSince(0).Unplaceable);
        q = NewQueue(shards: [new Shard("video", "T.csproj", null, 10, ["~/.cache/ms-playwright/chromium-1"]), new Shard("plain", "T.csproj", null, 1)]);
        Assert.True(q.Join("bare", "s1", 1, "0.1.0", FleetProtocol.Version, ["~/.cache/ms-playwright/chromium-1"]).Accepted);
        q.ToolsChanged("bare", "s1", []);
        q.Prepared("bare", "s1");
        Assert.Equal("video", Take(q, "bare", "s1").Shard.Id);
        // Another silo of the same name changes nothing.
        q.ToolsChanged("bare", "other-silo", ["x"]);
        Assert.Equal("plain", Take(q, "bare", "s1").Shard.Id);
    }

    [Fact]
    public void A_machine_without_a_required_tool_never_gets_the_shard_and_retries_do_not_wait_for_it()
    {
        var q = NewQueue(shards:
        [
            new Shard("video", "T.csproj", null, 10, ["ffmpeg"]),
            new Shard("plain", "T.csproj", null, 1),
        ]);
        Assert.Equal(0, q.EventsSince(0).Unplaceable); // nobody in the run yet: nothing to say about tools
        Assert.Null(q.EventsSince(0).MissingTools);
        Assert.True(q.Join("bare", "s1", 1, "0.1.0", FleetProtocol.Version, ["ffmpeg"]).Accepted);
        q.Prepared("bare", "s1");
        Assert.Equal("plain", Take(q, "bare", "s1").Shard.Id);
        Assert.Null(q.Take("bare", "s1", 1).Lease);
        var stuck = q.EventsSince(0);
        Assert.Equal(1, stuck.Unplaceable);
        Assert.Equal(["ffmpeg"], stuck.MissingTools!);

        Ready(q, "full", "s2");
        Assert.Equal(0, q.EventsSince(0).Unplaceable);
        var video = Take(q, "full", "s2");
        Assert.Equal("video", video.Shard.Id);
        // Its retry may go back to "full": the only other machine cannot run it.
        q.Complete(video.LeaseId, Failed("T.Video"));
        Assert.Equal(2, Take(q, "full", "s2").Attempt);
        Assert.Contains(RawEvents(q), e => e.Type == EventTypes.HostJoined && e.Host == "bare" && e.Reason!.Contains("lacks ffmpeg"));
    }

    [Fact]
    public void Missing_tools_split_across_machines_are_all_reported()
    {
        var q = NewQueue(shards: [new Shard("both", "T.csproj", null, 1, ["a", "b"]), new Shard("plain", "T.csproj", null, 1)]);
        Assert.True(q.Join("m1", "s1", 1, "0.1.0", FleetProtocol.Version, ["a"]).Accepted);
        Assert.True(q.Join("m2", "s2", 1, "0.1.0", FleetProtocol.Version, ["b"]).Accepted);
        q.Prepared("m1", "s1");
        q.Prepared("m2", "s2");
        Take(q, "m1", "s1");
        var page = q.EventsSince(0);
        Assert.Equal(1, page.Unplaceable);
        Assert.Equal(["a", "b"], page.MissingTools!);
    }

    [Fact]
    public void A_machine_that_can_run_no_shard_of_the_plan_is_refused()
    {
        var q = NewQueue(shards: [new Shard("v1", "T.csproj", null, 1, ["ffmpeg"]), new Shard("v2", "T.csproj", null, 1, ["ffmpeg", "x"])]);
        var r = q.Join("bare", "s1", 1, "0.1.0", FleetProtocol.Version, ["ffmpeg"]);
        Assert.False(r.Accepted);
        Assert.Contains("ffmpeg", r.Reason);
        Assert.Contains(RawEvents(q), e => e.Type == EventTypes.HostSkipped && e.Host == "bare");
        Assert.True(q.Join("partial", "s2", 1, "0.1.0", FleetProtocol.Version, ["x"]).Accepted);
    }

    [Fact]
    public void Events_page_from_a_sequence_number_and_report_done_at_the_end()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        var page = q.EventsSince(0);
        Assert.False(page.Done);
        Assert.Equal(1, page.Pending);
        var last = page.Events[^1].Seq;
        q.Complete(Take(q, "m1", "s1").LeaseId, Passed);
        var rest = q.EventsSince(last);
        Assert.Equal([FleetEventKind.Started, FleetEventKind.Finished], rest.Events.Select(e => e.Kind));
        Assert.True(rest.Done);
        Assert.Empty(q.EventsSince(rest.Events[^1].Seq).Events);
    }

    [Fact]
    public void Events_beyond_the_persisted_watermark_are_not_shown_and_the_run_is_not_done_before_they_are()
    {
        var q = NewQueue(shards: [new Shard("a", "T.csproj", null, 1)]);
        Ready(q, "m1", "s1");
        var persisted = q.State.NextSeq;
        q.Complete(Take(q, "m1", "s1").LeaseId, Passed);
        var page = q.EventsSince(0, upTo: persisted);
        Assert.Equal(persisted, page.Events[^1].Seq);
        Assert.False(page.Done);
        Assert.True(q.EventsSince(0, upTo: q.State.NextSeq).Done);
    }
}

public sealed class StablePlacementTests
{
    private static readonly Orleans.Runtime.SiloAddress A = Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 1), 1);
    private static readonly Orleans.Runtime.SiloAddress B = Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 2), 1);
    private static readonly Orleans.Runtime.SiloAddress C = Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 3), 1);

    [Fact]
    public void Transient_silos_are_offered_only_when_nothing_else_is_there()
    {
        Assert.Equal([A, C], StablePlacement.Prefer([A, B, C], s => s == B));
        Assert.Equal([B], StablePlacement.Prefer([B], s => s == B));
        Assert.Equal([A, B], StablePlacement.Prefer([A, B], _ => true));
    }
}
