using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;

namespace Flock.Fleet;

/// <summary>The fleet's registry: machines and their last status, and the runs agents may join. Key: <see cref="Key"/>.</summary>
public interface IFleetGrain : IGrainWithStringKey
{
    const string Key = "fleet";

    Task RegisterRun(ActiveRun run);
    Task UnregisterRun(string runId);
    Task<ActiveRun[]> GetActiveRuns();
    Task ReportMachine(MachineStatus status);
    Task<MachineView[]> GetMachines();
}

/// <summary>One machine (key: its name). Its agent reports the machine's live resources here every few seconds.</summary>
public interface IMachineGrain : IGrainWithStringKey
{
    /// <summary>Returns whether the machine should stop taking new shards (<c>flock fleet drain</c>).</summary>
    Task<bool> Report(MachineStatus status);

    Task<MachineStatus?> GetStatus();

    Task SetDrain(bool drain);
}

/// <summary>One run (key: run id). Owns the queue; see <see cref="RunQueue"/> for the rules.</summary>
public interface IRunGrain : IGrainWithStringKey
{
    Task Start(RunSpec spec);
    Task<RunSpec?> GetSpec();
    Task<JoinResult> Join(string machine, string silo, int slots, string version, int protocol);
    Task Prepared(string machine, string silo);
    Task PrepareFailed(string machine, string silo, string error);

    /// <summary>Events an agent recorded while preparing (serialized <see cref="RunEvent"/>s).</summary>
    Task AppendEvents(string[] events);

    Task<TakeResult> Take(string machine, string silo, int slot);
    Task<bool> Renew(string leaseId);
    Task<bool> Complete(string leaseId, AttemptReport report);
    Task Cancel(string reason);

    /// <summary>
    /// Events after <paramref name="since"/>; waits up to <paramref name="wait"/> for new ones (long poll). Each call is
    /// also the client's heartbeat. Interleaves with the other calls and never writes state.
    /// </summary>
    [AlwaysInterleave]
    Task<EventPage> GetEvents(long since, TimeSpan wait);

    /// <summary>The run's outcome, once done. Takes the run off the active list.</summary>
    Task<RunOutcome> Collect();
}

public static class FleetStorage
{
    /// <summary>Grain storage provider name (Redis in a fleet, memory in tests).</summary>
    public const string Name = "flock";
}

/// <summary>Timings of the run grain; shortened by tests.</summary>
public sealed class RunGrainOptions
{
    public TimeSpan TickPeriod { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>An attempt whose agent has not renewed it for this long is treated as lost.</summary>
    public TimeSpan LeaseTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>A run whose client has not asked for events for this long is cancelled.</summary>
    public TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(120);
}

[ResourceOptimizedPlacement]
public sealed class FleetGrain(
    [PersistentState("fleet", FleetStorage.Name)] IPersistentState<List<ActiveRun>> runs,
    IClusterMembershipService membership) : Grain, IFleetGrain
{
    private readonly Dictionary<string, MachineStatus> _machines = new(StringComparer.Ordinal);

    public async Task RegisterRun(ActiveRun run)
    {
        if (runs.State.Any(r => r.RunId == run.RunId))
            return;
        runs.State.Add(run);
        await runs.WriteStateAsync();
    }

    public async Task UnregisterRun(string runId)
    {
        if (runs.State.RemoveAll(r => r.RunId == runId) > 0)
            await runs.WriteStateAsync();
    }

    public Task<ActiveRun[]> GetActiveRuns() => Task.FromResult(runs.State.ToArray());

    public Task ReportMachine(MachineStatus status)
    {
        _machines[status.Name] = status;
        return Task.CompletedTask;
    }

    public Task<MachineView[]> GetMachines()
    {
        var members = membership.CurrentSnapshot.Members;
        var active = members.Values.Where(m => m.Status == SiloStatus.Active).Select(m => m.SiloAddress.ToParsableString())
            .ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(_machines.Values.OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => new MachineView(m, active.Contains(m.Silo))).ToArray());
    }
}

/// <summary>Lives on its machine's own silo (prefer-local: the agent activates it), so it goes when the machine goes.</summary>
[PreferLocalPlacement]
public sealed class MachineGrain(IGrainFactory grains) : Grain, IMachineGrain
{
    private MachineStatus? _status;
    private bool _drain;

    public async Task<bool> Report(MachineStatus status)
    {
        _status = status;
        await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).ReportMachine(status);
        return _drain;
    }

    public Task<MachineStatus?> GetStatus() => Task.FromResult(_status);

    public Task SetDrain(bool drain)
    {
        _drain = drain;
        return Task.CompletedTask;
    }
}

/// <summary>
/// The run coordinator. Its state is written to grain storage before any reply that changed it, so when the silo
/// hosting it dies the next call activates it on another silo with nothing lost. A timer every
/// <see cref="RunGrainOptions.TickPeriod"/> hands the attempts of silos Orleans declared dead back to the queue,
/// expires attempts nobody renews, and cancels the run when its client is gone.
/// </summary>
[ResourceOptimizedPlacement]
public sealed class RunGrain(
    [PersistentState("run", FleetStorage.Name)] IPersistentState<RunState> store,
    IClusterMembershipService membership,
    IGrainFactory grains,
    ILocalSiloDetails silo,
    Microsoft.Extensions.Options.IOptions<RunGrainOptions> options,
    ILogger<RunGrain> logger) : Grain, IRunGrain
{
    private readonly RunGrainOptions _options = options.Value;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RunQueue Queue => new(store.State);

    public override async Task OnActivateAsync(CancellationToken ct)
    {
        // After a reactivation (the previous silo died) give every agent a full lease period to renew.
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, l) in store.State.Leases.ToList())
            store.State.Leases[id] = l with { RenewedAt = now };
        store.State.ClientSeenAt = now;
        this.RegisterGrainTimer(TickAsync, _options.TickPeriod, _options.TickPeriod);
        if (store.State.Spec is not null && !store.State.Collected)
        {
            logger.LogInformation("run {RunId}: coordinator active on {Silo} with {Pending} queued and {Running} running",
                this.GetPrimaryKeyString(), silo.Name, store.State.Pending.Count, store.State.Leases.Count);
            Queue.Raw(new RunEvent { Type = EventTypes.CoordinatorActivated, Host = silo.Name, Reason = "reactivated with its saved state" });
            await SaveAsync();
        }
    }

    public async Task Start(RunSpec spec)
    {
        if (store.State.Spec is not null)
            return; // a retried call
        var plan = PlanParser.Parse(spec.PlanJson);
        store.State = RunQueue.Create(spec, plan.Shards, DateTimeOffset.UtcNow);
        Queue.Raw(new RunEvent { Type = EventTypes.CoordinatorActivated, Host = silo.Name, Reason = "started" });
        logger.LogInformation("run {RunId}: coordinator started on {Silo}", spec.RunId, silo.Name);
        await SaveAsync();
        await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).RegisterRun(new ActiveRun(spec.RunId, spec.RepoName, store.State.StartedAt));
    }

    public Task<RunSpec?> GetSpec() => Task.FromResult(store.State.Spec);

    public async Task<JoinResult> Join(string machine, string silo, int slots, string version, int protocol)
    {
        if (!Queue.Started)
            return new JoinResult(false, "unknown run");
        var r = Queue.Join(machine, silo, slots, version, protocol);
        await SaveAsync();
        return r;
    }

    public async Task Prepared(string machine, string silo)
    {
        Queue.Prepared(machine, silo);
        await SaveAsync();
    }

    public async Task PrepareFailed(string machine, string silo, string error)
    {
        Queue.PrepareFailed(machine, silo, error);
        await SaveAsync();
    }

    public async Task AppendEvents(string[] events)
    {
        foreach (var e in events)
            Queue.AppendRaw(e);
        await SaveAsync();
    }

    public async Task<TakeResult> Take(string machine, string silo, int slot)
    {
        if (!Queue.Started)
            return new TakeResult(null, true);
        var r = Queue.Take(machine, silo, slot);
        if (r.Lease is not null)
            await SaveAsync();
        return r;
    }

    // Not persisted: after a reactivation every lease gets a fresh renewal time anyway.
    public Task<bool> Renew(string leaseId) => Task.FromResult(Queue.Renew(leaseId));

    public async Task<bool> Complete(string leaseId, AttemptReport report)
    {
        var ok = Queue.Complete(leaseId, report);
        if (ok)
            await SaveAsync();
        return ok;
    }

    public async Task Cancel(string reason)
    {
        if (!Queue.Started)
            return;
        Queue.Cancel(reason);
        await SaveAsync();
    }

    public async Task<EventPage> GetEvents(long since, TimeSpan wait)
    {
        store.State.ClientSeenAt = DateTimeOffset.UtcNow;
        if (!Queue.Started)
            return new EventPage([], false, 0, 0, 0);
        if (store.State.NextSeq <= since && !Queue.Done)
        {
            var changed = _changed.Task;
            await Task.WhenAny(changed, Task.Delay(wait));
        }
        return Queue.EventsSince(since);
    }

    public async Task<RunOutcome> Collect()
    {
        var outcome = Queue.Outcome();
        if (Queue.Done && !store.State.Collected)
        {
            store.State.Collected = true;
            await SaveAsync();
            await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).UnregisterRun(this.GetPrimaryKeyString());
        }
        return outcome;
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (!Queue.Started || store.State.Collected)
            return;
        var before = store.State.NextSeq;
        var members = membership.CurrentSnapshot.Members;
        var dead = store.State.Leases.Values.Select(l => l.Silo)
            .Concat(store.State.Machines.Values.Where(m => MachineStates.InRun(m.State)).Select(m => m.Silo))
            .Distinct(StringComparer.Ordinal)
            .Where(s => members.Values.Any(m => m.Status == SiloStatus.Dead && m.SiloAddress.ToParsableString() == s))
            .ToList();
        var lost = Queue.SilosDead(dead);
        if (lost > 0)
            logger.LogWarning("run {RunId}: {Count} attempt(s) of dead silo(s) {Silos} went back to the queue",
                this.GetPrimaryKeyString(), lost, string.Join(", ", dead));
        Queue.ExpireLeases(_options.LeaseTimeout);

        var now = DateTimeOffset.UtcNow;
        if (!store.State.Cancelled && now - store.State.ClientSeenAt > _options.ClientTimeout)
            Queue.Cancel($"the client has not been seen for {_options.ClientTimeout.TotalSeconds:0} s");

        if (store.State.NextSeq != before)
            await SaveAsync();

        // Nobody will collect a run whose client is gone.
        if (Queue.Done && store.State.Cancelled && now - store.State.ClientSeenAt > _options.ClientTimeout && !store.State.Collected)
        {
            store.State.Collected = true;
            await SaveAsync();
            await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).UnregisterRun(this.GetPrimaryKeyString());
        }
    }

    private async Task SaveAsync()
    {
        await store.WriteStateAsync();
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    internal static string Serialize(RunEvent e) => JsonSerializer.Serialize(e, EventJson.Options);
}
