using System.Text.Json;

namespace Flock.Fleet;

/// <summary>A queued attempt. <see cref="Failures"/>: failed or timed-out attempts so far (lost ones do not count).</summary>
[GenerateSerializer, Immutable]
/// <param name="Lost">Attempts lost with their machine so far; past <see cref="RunQueue.MaxLostAttempts"/> the shard stops being requeued.</param>
/// <param name="CannotRun">Machines that said they cannot run it (<see cref="AttemptReport.CannotRunHere"/>).</param>
public sealed record WorkItem(FleetShard Shard, int Attempt, string? AvoidMachine, int Failures, string[]? Tests, int Lost = 0,
    string[]? CannotRun = null)
{
    public bool CannotRunOn(string machine) => CannotRun?.Contains(machine) == true;
}

/// <summary>An attempt an agent holds. <see cref="Silo"/> is the agent's silo; when Orleans declares it dead, the lease is lost.</summary>
[GenerateSerializer, Immutable]
public sealed record LeaseState(ShardLease Lease, WorkItem Item, string Machine, string Silo, DateTimeOffset StartedAt, DateTimeOffset RenewedAt);

public static class MachineStates
{
    public const string Preparing = "preparing";
    public const string Ready = "ready";

    /// <summary>Preparation failed or the agent refused the run; it does not come back in this run on that silo.</summary>
    public const string Dropped = "dropped";

    /// <summary>Its silo was declared dead (or replaced by a new one). A restarted agent may join again.</summary>
    public const string Lost = "lost";

    /// <summary>The agent left the run (drained, or done with it while others still run shards).</summary>
    public const string Left = "left";

    public static bool InRun(string state) => state is Preparing or Ready;
}

[GenerateSerializer]
public sealed class RunMachine
{
    [Id(0)] public string Name { get; set; } = "";
    [Id(1)] public string Silo { get; set; } = "";
    [Id(2)] public string State { get; set; } = MachineStates.Preparing;
    [Id(3)] public string? Error { get; set; }
    [Id(4)] public int Slots { get; set; }
    [Id(5)] public bool WasPrepared { get; set; }

    /// <summary>Required tools of this run's plan that the machine lacks; it never gets a shard that needs one.</summary>
    [Id(6)] public List<string> Missing { get; set; } = [];

    /// <summary>Since when its free slot leaves the queue's rest to machines with less to do (<see cref="RunQueue.Take"/>).</summary>
    [Id(7)] public DateTimeOffset? LeavingSince { get; set; }

    /// <summary>Other runs hold all its checkouts; it is ready when one of them ends, so nobody should count on it.</summary>
    [Id(8)] public bool Waiting { get; set; }

    public bool CanRun(FleetShard shard) => shard.Requires is not { Length: > 0 } r || !r.Any(Missing.Contains);
}

/// <summary>The persistent state of a run (grain storage). All changes go through <see cref="RunQueue"/>.</summary>
[GenerateSerializer]
public sealed class RunState
{
    [Id(0)] public RunSpec? Spec { get; set; }
    [Id(1)] public List<FleetShard> Shards { get; set; } = [];
    [Id(2)] public List<WorkItem> Pending { get; set; } = [];
    [Id(3)] public Dictionary<string, LeaseState> Leases { get; set; } = new(StringComparer.Ordinal);
    [Id(4)] public Dictionary<string, RunMachine> Machines { get; set; } = new(StringComparer.Ordinal);
    [Id(5)] public List<AttemptRecord> Attempts { get; set; } = [];
    [Id(6)] public List<FleetEvent> Events { get; set; } = [];
    [Id(7)] public long NextSeq { get; set; }
    [Id(8)] public bool Cancelled { get; set; }
    [Id(9)] public string? CancelReason { get; set; }
    [Id(10)] public DateTimeOffset StartedAt { get; set; }
    [Id(11)] public DateTimeOffset ClientSeenAt { get; set; }
    [Id(12)] public int LeaseCounter { get; set; }

    /// <summary>Set once the client has read the outcome; the grain then leaves the active-run list.</summary>
    [Id(13)] public bool Collected { get; set; }

    /// <summary>The run is off the fleet's active list (retried by the timer until it is).</summary>
    [Id(14)] public bool Unregistered { get; set; }
}

/// <summary>
/// The run's queue and its rules, without Orleans: <see cref="RunGrain"/> persists <see cref="RunState"/> and calls
/// these methods; the tests call them directly. The rules are the SSH <see cref="Scheduler"/>'s: longest estimate
/// first; a failed or timed-out attempt is retried at the front of the queue, avoiding the machine it failed on while
/// another machine is in the run, up to <see cref="RunSpec.MaxAttempts"/> attempts; a retry runs only the failed tests
/// when the agent could name them; an attempt lost with its machine goes back as it was and costs no retry.
/// </summary>
public sealed class RunQueue(RunState state, Func<DateTimeOffset>? clock = null)
{
    /// <summary>
    /// A shard whose attempts keep taking their machine down (out of memory, say) is not requeued forever: after this
    /// many lost attempts its last one is final.
    /// </summary>
    public const int MaxLostAttempts = 3;

    /// <summary>How long a free slot leaves work to machines with less to do: they ask every second, unless they are busy otherwise.</summary>
    public static readonly TimeSpan LeaveToOthers = TimeSpan.FromSeconds(8);

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public RunState State => state;

    private RunSpec Spec => state.Spec ?? throw new InvalidOperationException("the run has not started");

    public static RunState Create(RunSpec spec, IReadOnlyList<Shard> shards, DateTimeOffset now)
    {
        var s = new RunState { Spec = spec, StartedAt = now, ClientSeenAt = now };
        var q = new RunQueue(s, () => now);
        foreach (var shard in Scheduler.Order(shards))
        {
            var fs = FleetShard.From(shard);
            s.Shards.Add(fs);
            s.Pending.Add(new WorkItem(fs, 1, null, 0, null));
            q.Emit(new FleetEvent(0, FleetEventKind.Queued, ShardId: fs.Id, Attempt: 1));
        }
        return s;
    }

    public bool Started => state.Spec is not null;

    /// <summary>Every shard has its final attempt (or the run was cancelled) and no attempt is in flight.</summary>
    public bool Done => state.Leases.Count == 0 && (state.Cancelled || state.Pending.Count == 0);

    public int Running => state.Leases.Count;

    public int MachinesInRun => state.Machines.Values.Count(m => MachineStates.InRun(m.State));

    // ------------------------------------------------------------------ machines

    /// <summary>
    /// A machine asks to take part. A new silo for a machine already in the run means its agent restarted: the old
    /// silo's attempts are lost and go back to the queue.
    /// </summary>
    public JoinResult Join(string machine, string silo, int slots, string version, int protocol, string[]? missing = null)
    {
        if (protocol != Spec.Protocol)
            return Refuse(machine, $"agent speaks fleet protocol {protocol}, the client {Spec.Protocol} (agent {version}, client {Spec.ClientVersion})");
        if (Spec.Machines is { Length: > 0 } only && !only.Contains(machine, StringComparer.Ordinal))
            return new JoinResult(false, "not selected for this run (--host)");
        if (state.Cancelled)
            return new JoinResult(false, "the run was cancelled");
        if (Done)
            return new JoinResult(false, "the run is finished");

        if (state.Machines.TryGetValue(machine, out var m))
        {
            if (m.Silo == silo)
                return MachineStates.InRun(m.State) ? new JoinResult(true, null) : new JoinResult(false, m.Error ?? m.State);
            // Same machine, new silo: the agent restarted. Whatever the old silo held is gone.
            LoseSilo(m.Silo, "the agent restarted");
        }
        if (state.Pending.Count == 0)
            return new JoinResult(false, "no shard left to run");
        // A machine that lacks a tool every shard of the plan needs would only fetch, build and wait, unless it can install
        // that tool itself after the build (Playwright's browsers, ToolInstaller).
        var lacking = missing?.Where(t => ToolInstaller.PlaywrightBrowser(t) is null).ToArray() ?? [];
        if (lacking.Length > 0 && state.Shards.All(s => s.Requires is { Length: > 0 } r && r.Any(lacking.Contains)))
            return Refuse(machine, $"lacks {string.Join(", ", lacking)}, which every shard requires (flock fleet doctor prints how to get it)");

        state.Machines[machine] = new RunMachine
        {
            Name = machine, Silo = silo, Slots = slots, State = MachineStates.Preparing, Missing = [.. missing ?? []],
        };
        Raw(new RunEvent
        {
            Type = EventTypes.HostJoined, Host = machine, Slots = slots,
            Reason = $"flock {version}" + (missing is { Length: > 0 } ? $"; lacks {string.Join(", ", missing)}" : ""),
        });
        return new JoinResult(true, null);
    }

    private JoinResult Refuse(string machine, string reason)
    {
        Raw(new RunEvent { Type = EventTypes.HostSkipped, Host = machine, Reason = reason });
        return new JoinResult(false, reason);
    }

    public void Prepared(string machine, string silo)
    {
        if (state.Machines.TryGetValue(machine, out var m) && m.Silo == silo && m.State == MachineStates.Preparing)
        {
            m.State = MachineStates.Ready;
            m.WasPrepared = true;
            m.Waiting = false;
        }
    }

    public void ToolsChanged(string machine, string silo, string[] missing)
    {
        if (state.Machines.TryGetValue(machine, out var m) && m.Silo == silo && MachineStates.InRun(m.State))
            m.Missing = [.. missing];
    }

    public void PrepareFailed(string machine, string silo, string error)
    {
        if (!state.Machines.TryGetValue(machine, out var m) || m.Silo != silo || !MachineStates.InRun(m.State))
            return;
        m.State = MachineStates.Dropped;
        m.Error = error;
        Raw(new RunEvent { Type = EventTypes.HostDropped, Host = machine, Reason = error, Outcome = "dropped" });
    }

    /// <summary>
    /// The agent is done with this run (drained, or every slot was told the run is over for it). It no longer counts
    /// as in the run, so retries stop waiting for it; anything it still held goes back to the queue.
    /// </summary>
    public void Leave(string machine, string silo)
    {
        if (!state.Machines.TryGetValue(machine, out var m) || m.Silo != silo || !MachineStates.InRun(m.State))
            return;
        var now = _now();
        foreach (var l in state.Leases.Values.Where(l => l.Silo == silo).ToList())
        {
            state.Leases.Remove(l.Lease.LeaseId);
            Finish(l, Outcomes.HostLost, (now - l.StartedAt).TotalSeconds, null, null, $"{machine} left the run", null);
        }
        m.State = MachineStates.Left;
        if (!Done)
            Raw(new RunEvent { Type = EventTypes.HostDropped, Host = machine, Reason = "left the run", Outcome = "left" });
    }

    // ------------------------------------------------------------------ shards

    /// <summary>
    /// The next attempt for a free slot of <paramref name="machine"/>, or none. <see cref="TakeResult.Done"/> tells
    /// the agent to stop asking: the run is over for it.
    /// </summary>
    public TakeResult Take(string machine, string silo, int slot)
    {
        if (state.Cancelled || Done)
            return new TakeResult(null, true);
        if (!state.Machines.TryGetValue(machine, out var m) || m.Silo != silo)
            return new TakeResult(null, true);
        if (m.State != MachineStates.Ready)
            return new TakeResult(null, m.State != MachineStates.Preparing);

        for (var i = 0; i < state.Pending.Count; i++)
        {
            var w = state.Pending[i];
            if (!m.CanRun(w.Shard))
                continue;
            // Retry elsewhere, but only wait for machines that can run this shard at all.
            if (w.CannotRunOn(machine) ? HasOther(w, than: machine) : w.AvoidMachine == machine && HasOther(w, than: machine, ready: true))
                continue;
            if (LessBusyTakeIt(w, m))
                return new TakeResult(null, false);
            state.Pending.RemoveAt(i);
            var now = _now();
            var lease = new ShardLease($"{machine}.{w.Shard.Id}.a{w.Attempt}.{++state.LeaseCounter}", w.Shard, w.Attempt, w.Tests, slot);
            state.Leases[lease.LeaseId] = new LeaseState(lease, w, machine, silo, now, now);
            m.LeavingSince = null;
            Emit(new FleetEvent(0, FleetEventKind.Started, ShardId: w.Shard.Id, Attempt: w.Attempt, Machine: machine, Slot: slot));
            return new TakeResult(lease, false);
        }
        return new TakeResult(null, false);
    }

    /// <summary>
    /// The last shards go to the machines with the fewest: the first one to finish building would otherwise fill all its slots
    /// while another has nothing to do.
    /// </summary>
    private bool LessBusyTakeIt(WorkItem w, RunMachine m)
    {
        int Held(string machine) => state.Leases.Values.Count(l => l.Machine == machine);
        var mine = Held(m.Name);
        if (m.Slots < 2 || mine == 0 || state.Pending.Count > state.Machines.Values
                .Where(x => x.Name != m.Name && !x.Waiting && x.Name != w.AvoidMachine && MachineStates.InRun(x.State) && x.CanRun(w.Shard) && !w.CannotRunOn(x.Name))
                .Sum(x => Math.Max(0, Math.Min(x.Slots, mine) - Held(x.Name))))
        {
            m.LeavingSince = null;
            return false;
        }
        m.LeavingSince ??= _now();
        return _now() - m.LeavingSince < LeaveToOthers;
    }

    /// <summary>Whether another machine of the run can do it, as far as is known.</summary>
    /// <param name="ready">Without those that wait for another run to end.</param>
    private bool HasOther(WorkItem w, string than, bool ready = false) =>
        state.Machines.Values.Any(x => x.Name != than && !(ready && x.Waiting) && MachineStates.InRun(x.State) && x.CanRun(w.Shard) && !w.CannotRunOn(x.Name));

    /// <summary>True while the agent should go on with the attempt; false: stop and kill it (cancelled or lost).</summary>
    public bool Renew(string leaseId)
    {
        if (state.Cancelled || !state.Leases.TryGetValue(leaseId, out var l))
            return false;
        state.Leases[leaseId] = l with { RenewedAt = _now() };
        return true;
    }

    /// <summary>Records an attempt's end. Returns false when the lease is no longer valid (lost or a duplicate report).</summary>
    public bool Complete(string leaseId, AttemptReport report)
    {
        if (!state.Leases.Remove(leaseId, out var l))
            return false;
        // An attempt that ended without a verdict (the agent stopped, or the attempt was withdrawn) says nothing about
        // the tests: it goes back to the queue like a lost one, unless the run itself is cancelled.
        var outcome = report.Outcome is Outcomes.Passed or Outcomes.Failed or Outcomes.TimedOut ? report.Outcome
            : state.Cancelled ? Outcomes.Cancelled
            : Outcomes.HostLost;
        Finish(l, outcome, report.DurationSeconds, report.ExitCode, report.TrxFile, report.Output, report.FailedTests, report.TrxId, report.CannotRunHere);
        return true;
    }

    private void Finish(LeaseState l, string outcome, double seconds, int? exitCode, string? trx, string? output, string[]? failedTests,
        string? trxId = null, bool cannotRunHere = false)
    {
        var item = l.Item;
        var hostLost = outcome == Outcomes.HostLost;
        var failed = outcome is Outcomes.Failed or Outcomes.TimedOut;
        var retry = !state.Cancelled && ((hostLost && item.Lost + 1 < MaxLostAttempts) || (failed && item.Failures + 1 < Spec.MaxAttempts));
        // Nothing ran, so it uses up no attempt: every other machine gets its chance, and this one no second.
        cannotRunHere &= failed;
        if (cannotRunHere)
            retry = !state.Cancelled && HasOther(item, than: l.Machine);
        // A lost attempt says nothing about the tests, so it goes back as it was; a failed one narrows to its failed tests.
        var nextTests = hostLost || cannotRunHere ? item.Tests
            : retry && Spec.RetryFailedTestsOnly ? failedTests is { Length: > 0 } ? failedTests : null
            : null;
        var next = new WorkItem(item.Shard, item.Attempt + 1, l.Machine, item.Failures + (failed && !cannotRunHere ? 1 : 0), nextTests,
            item.Lost + (hostLost ? 1 : 0), cannotRunHere ? [.. item.CannotRun ?? [], l.Machine] : item.CannotRun);

        var record = new AttemptRecord(item.Shard.Id, l.Machine, item.Attempt, outcome, Math.Round(seconds, 1), exitCode, trx, output,
            item.Tests, l.Lease.Slot, trxId);
        state.Attempts.Add(record);
        Emit(new FleetEvent(0, FleetEventKind.Finished, ShardId: item.Shard.Id, Attempt: item.Attempt, Machine: l.Machine,
            Slot: l.Lease.Slot, Finished: record, RetryAttempt: retry ? next.Attempt : null, RetryTests: retry ? next.Tests : null));
        if (retry)
        {
            state.Pending.Insert(0, next);
            Emit(new FleetEvent(0, FleetEventKind.Queued, ShardId: item.Shard.Id, Attempt: next.Attempt));
        }
    }

    /// <summary>
    /// Orleans declared these silos dead: their machines leave the run and their attempts go back to the queue
    /// (outcome <c>hostLost</c>, no retry used). Returns the number of attempts requeued.
    /// </summary>
    public int SilosDead(IEnumerable<string> deadSilos, string reason = "its silo was declared dead")
    {
        var n = 0;
        foreach (var silo in deadSilos.Distinct(StringComparer.Ordinal))
            n += LoseSilo(silo, reason);
        return n;
    }

    private int LoseSilo(string silo, string reason)
    {
        var lost = state.Leases.Values.Where(l => l.Silo == silo).OrderBy(l => l.StartedAt).ToList();
        var now = _now();
        foreach (var l in lost)
        {
            state.Leases.Remove(l.Lease.LeaseId);
            Finish(l, Outcomes.HostLost, (now - l.StartedAt).TotalSeconds, null, null, $"lost {l.Machine}: {reason}", null);
        }
        foreach (var m in state.Machines.Values.Where(m => m.Silo == silo && MachineStates.InRun(m.State)))
        {
            m.State = MachineStates.Lost;
            m.Error = reason;
            Raw(new RunEvent { Type = EventTypes.HostDropped, Host = m.Name, Reason = reason, Outcome = "lost" });
        }
        return lost.Count;
    }

    /// <summary>Attempts whose agent stopped renewing them (a wedged agent) go back to the queue like lost ones.</summary>
    public int ExpireLeases(TimeSpan timeout)
    {
        var now = _now();
        var expired = state.Leases.Values.Where(l => now - l.RenewedAt > timeout).ToList();
        foreach (var l in expired)
        {
            state.Leases.Remove(l.Lease.LeaseId);
            Finish(l, Outcomes.HostLost, (now - l.StartedAt).TotalSeconds, null, null,
                $"{l.Machine} stopped renewing the attempt for {timeout.TotalSeconds:0} s", null);
        }
        return expired.Count;
    }

    /// <summary>Cancels the run: queued shards stay unrun, agents stop their attempts at the next renewal.</summary>
    public void Cancel(string reason)
    {
        if (state.Cancelled)
            return;
        state.Cancelled = true;
        state.CancelReason = reason;
        Raw(new RunEvent { Type = EventTypes.RunCancelled, Reason = reason });
    }

    public RunOutcome Outcome() => new(
        state.Attempts.ToArray(),
        state.Machines.Values.Select(m => new MachineRunStatus(m.Name, m.WasPrepared, m.Error)).ToArray(),
        state.Pending.Select(w => w.Shard.Id).Distinct(StringComparer.Ordinal).ToArray(),
        state.Cancelled,
        state.CancelReason);

    // ------------------------------------------------------------------ events

    /// <summary>An event an agent recorded (build, environment); <paramref name="json"/> is a serialized <see cref="RunEvent"/>.</summary>
    public void AppendRaw(string json)
    {
        Emit(new FleetEvent(0, FleetEventKind.Raw, Json: json));
        if (!json.Contains(EventTypes.HostWaiting, StringComparison.Ordinal))
            return;
        try
        {
            if (JsonSerializer.Deserialize<RunEvent>(json, EventJson.Options) is { Type: EventTypes.HostWaiting, Host: { } host }
                && state.Machines.TryGetValue(host, out var m) && m.State == MachineStates.Preparing)
                m.Waiting = true;
        }
        catch (JsonException) { }
    }

    public void Raw(RunEvent e) => AppendRaw(JsonSerializer.Serialize(e, EventJson.Options));

    private void Emit(FleetEvent e) => state.Events.Add(e with { Seq = ++state.NextSeq });

    /// <param name="upTo">Only events up to this sequence number (the ones already persisted); null: all.</param>
    public EventPage EventsSince(long seq, int max = 500, long? upTo = null)
    {
        // Seq is 1-based and dense, so the page starts at index seq.
        var visible = (int)Math.Min(state.Events.Count, upTo ?? long.MaxValue);
        var start = (int)Math.Clamp(seq, 0, visible);
        var page = state.Events.Skip(start).Take(Math.Min(max, visible - start)).ToArray();
        var inRun = state.Machines.Values.Where(m => MachineStates.InRun(m.State)).ToList();
        // Only with machines in the run: with none, every shard is "unplaceable" and every tool "missing everywhere".
        // A machine still preparing may yet install what it lacks (Playwright's browsers): it counts as able until it says.
        var unplaceable = inRun.Count == 0 ? [] : state.Pending.Where(w => !inRun.Any(m => m.CanRun(w.Shard) ||
            (m.State == MachineStates.Preparing && (w.Shard.Requires ?? []).Where(m.Missing.Contains).All(t => ToolInstaller.PlaywrightBrowser(t) is not null)))).ToList();
        // Per unplaceable shard, the tools that kept each machine from it (they may differ between machines).
        var missing = unplaceable.SelectMany(w => inRun.SelectMany(m => (w.Shard.Requires ?? []).Where(m.Missing.Contains)))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new EventPage(page, Done && visible == state.Events.Count && start + page.Length >= visible,
            state.Pending.Count, state.Leases.Count, MachinesInRun, unplaceable.Count, missing.Length == 0 ? null : missing);
    }
}
