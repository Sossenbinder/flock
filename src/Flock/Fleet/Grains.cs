using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orleans.Concurrency;
using Orleans.Placement;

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
    /// <summary>
    /// Returns whether the machine should stop taking new shards (<c>flock fleet drain</c>): what <see cref="SetDrain"/> said
    /// last, or, when this activation has not heard it, what the agent remembers (<see cref="MachineStatus.Draining"/>).
    /// </summary>
    Task<bool> Report(MachineStatus status);

    Task<MachineStatus?> GetStatus();

    Task SetDrain(bool drain);
}

/// <summary>One run (key: run id). Owns the queue; see <see cref="RunQueue"/> for the rules.</summary>
public interface IRunGrain : IGrainWithStringKey
{
    Task Start(RunSpec spec);
    Task<RunSpec?> GetSpec();
    Task<JoinResult> Join(string machine, string silo, int slots, string version, int protocol, string[]? missing);
    Task Prepared(string machine, string silo);
    /// <summary>The required tools the machine still lacks, after it installed what it could (protocol 4).</summary>
    Task ToolsChanged(string machine, string silo, string[] missing);
    Task PrepareFailed(string machine, string silo, string error);

    /// <summary>Events an agent recorded while preparing (serialized <see cref="RunEvent"/>s).</summary>
    Task AppendEvents(string[] events);

    Task<TakeResult> Take(string machine, string silo, int slot);
    Task<bool> Renew(string leaseId);
    Task<bool> Complete(string leaseId, AttemptReport report);

    /// <summary>The agent is done with this run; it no longer counts as in it.</summary>
    Task Leave(string machine, string silo);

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
[PreferStableSilos]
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
    // Null until someone says: Orleans also ends this activation when the silo that listed it in the grain directory stops,
    // which may be any other machine's, and a machine must not go back to work because another one restarted.
    private bool? _drain;

    public async Task<bool> Report(MachineStatus status)
    {
        var drain = _drain ??= status.Draining;
        _status = status with { Draining = drain };
        await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).ReportMachine(_status);
        return drain;
    }

    public Task<MachineStatus?> GetStatus() => Task.FromResult(_status);

    public async Task SetDrain(bool drain)
    {
        _drain = drain;
        // Shown at once (flock fleet status, flock ui), not only at the agent's next report.
        if (_status is not null && _status.Draining != drain)
        {
            _status = _status with { Draining = drain };
            await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).ReportMachine(_status);
        }
    }
}

/// <summary>
/// The run coordinator. Its state is written to grain storage before any reply that changed it, so when the silo
/// hosting it dies the next call activates it on another silo with nothing lost. A timer every
/// <see cref="RunGrainOptions.TickPeriod"/> hands the attempts of silos Orleans declared dead back to the queue,
/// expires attempts nobody renews, and cancels the run when its client is gone.
/// </summary>
[ResourceOptimizedPlacement]
[PreferStableSilos]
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

    /// <summary>The last event sequence number known to be in storage: clients only ever see persisted events.</summary>
    private long _persistedSeq;

    private RunQueue Queue => new(store.State);

    public override async Task OnActivateAsync(CancellationToken ct)
    {
        _persistedSeq = store.State.NextSeq;
        GraceLeases();
        store.State.ClientSeenAt = SteadyTime.Passed;
        this.RegisterGrainTimer(TickAsync, _options.TickPeriod, _options.TickPeriod);
        if (store.State.Spec is not null && !store.State.Collected)
        {
            logger.LogInformation("run {RunId}: coordinator active on {Silo} with {Pending} queued and {Running} running",
                this.GetPrimaryKeyString(), silo.Name, store.State.Pending.Count, store.State.Leases.Count);
            await MutateAsync(q =>
            {
                q.Raw(new RunEvent { Type = EventTypes.CoordinatorActivated, Host = silo.Name, Reason = "reactivated with its saved state" });
                return true;
            });
        }
    }

    /// <summary>After loading state (a reactivation or a reload), give every agent a full lease period to renew. Times are this machine's from here on.</summary>
    private void GraceLeases()
    {
        var now = SteadyTime.Passed;
        foreach (var m in store.State.Machines.Values)
            m.LeavingSince = null;
        foreach (var (id, l) in store.State.Leases.ToList())
            store.State.Leases[id] = l with { RenewedAt = now };
    }

    public async Task Start(RunSpec spec)
    {
        if (store.State.Spec is null)
        {
            var plan = PlanParser.Parse(spec.PlanJson);
            store.State = RunQueue.Create(spec, plan.Shards, DateTimeOffset.UtcNow);
            store.State.ClientSeenAt = SteadyTime.Passed;
            Queue.Raw(new RunEvent { Type = EventTypes.CoordinatorActivated, Host = silo.Name, Reason = "started" });
            logger.LogInformation("run {RunId}: coordinator started on {Silo}", spec.RunId, silo.Name);
            await SaveAsync();
        }
        // Also on a retried call: registering is idempotent, and the first try may have failed after the save.
        await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).RegisterRun(new ActiveRun(spec.RunId, spec.RepoName, store.State.StartedAt));
    }

    public Task<RunSpec?> GetSpec() => Task.FromResult(store.State.Spec);

    public Task<JoinResult> Join(string machine, string silo, int slots, string version, int protocol, string[]? missing) =>
        !Queue.Started
            ? Task.FromResult(new JoinResult(false, "unknown run"))
            : MutateAsync(q => q.Join(machine, silo, slots, version, protocol, missing));

    public Task Prepared(string machine, string silo) => MutateAsync(q =>
    {
        q.Prepared(machine, silo);
        return true;
    });

    public Task ToolsChanged(string machine, string silo, string[] missing) => MutateAsync(q =>
    {
        q.ToolsChanged(machine, silo, missing);
        return true;
    });

    public Task PrepareFailed(string machine, string silo, string error) => MutateAsync(q =>
    {
        q.PrepareFailed(machine, silo, error);
        return true;
    });

    public Task AppendEvents(string[] events) => MutateAsync(q =>
    {
        foreach (var e in events)
            q.AppendRaw(e);
        return true;
    });

    public Task<TakeResult> Take(string machine, string silo, int slot) =>
        !Queue.Started ? Task.FromResult(new TakeResult(null, true)) : MutateAsync(q => q.Take(machine, silo, slot), r => r.Lease is not null);

    // Not persisted: after a reactivation or reload every lease gets a fresh renewal time anyway. Before saying "no",
    // check storage: another activation (a woken zombie) may have granted the lease this one has not seen.
    public async Task<bool> Renew(string leaseId)
    {
        if (Queue.Renew(leaseId))
            return true;
        await ReloadAsync();
        return Queue.Renew(leaseId);
    }

    public async Task<bool> Complete(string leaseId, AttemptReport report)
    {
        if (await MutateAsync(q => q.Complete(leaseId, report), ok => ok))
            return true;
        await ReloadAsync();
        return await MutateAsync(q => q.Complete(leaseId, report), ok => ok);
    }

    public Task Leave(string machine, string silo) => !Queue.Started ? Task.CompletedTask : MutateAsync(q =>
    {
        q.Leave(machine, silo);
        return true;
    });

    public Task Cancel(string reason) => !Queue.Started ? Task.CompletedTask : MutateAsync(q =>
    {
        q.Cancel(reason);
        return true;
    });

    public async Task<EventPage> GetEvents(long since, TimeSpan wait)
    {
        store.State.ClientSeenAt = SteadyTime.Passed;
        if (!Queue.Started)
            return new EventPage([], false, 0, 0, 0, Unknown: true);
        if (_persistedSeq <= since && !Queue.Done)
        {
            var changed = _changed.Task;
            await Task.WhenAny(changed, Task.Delay(wait));
        }
        if (!Queue.Started) // lost meanwhile: nothing queued and nothing running would pass for done
            return new EventPage([], false, 0, 0, 0, Unknown: true);
        return Queue.EventsSince(since, upTo: _persistedSeq);
    }

    public async Task<RunOutcome> Collect()
    {
        if (!Queue.Done)
            await ReloadAsync();
        var collectNow = await MutateAsync(q =>
        {
            if (!q.Done || q.State.Collected)
                return false;
            q.State.Collected = true;
            return true;
        }, changed => changed);
        if (collectNow)
            await UnregisterAsync();
        return Queue.Outcome();
    }

    private async Task UnregisterAsync()
    {
        await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).UnregisterRun(this.GetPrimaryKeyString());
        await MutateAsync(q =>
        {
            q.State.Unregistered = true;
            return true;
        });
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (store.State.Collected && !store.State.Unregistered)
        {
            try { await UnregisterAsync(); }
            catch (Exception ex) { logger.LogDebug("run {RunId}: unregister failed, retrying: {Error}", this.GetPrimaryKeyString(), ex.Message); }
            return;
        }
        if (!Queue.Started || store.State.Collected)
            return;
        var members = membership.CurrentSnapshot.Members;
        var deadSilos = members.Values.Where(m => m.Status == SiloStatus.Dead).Select(m => m.SiloAddress.ToParsableString())
            .ToHashSet(StringComparer.Ordinal);
        var now = SteadyTime.Passed;
        var unregister = await MutateAsync(q =>
        {
            var before = q.State.NextSeq;
            var dead = q.State.Leases.Values.Select(l => l.Silo)
                .Concat(q.State.Machines.Values.Where(m => MachineStates.InRun(m.State)).Select(m => m.Silo))
                .Where(deadSilos.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var lost = q.SilosDead(dead);
            if (lost > 0)
                logger.LogWarning("run {RunId}: {Count} attempt(s) of dead silo(s) {Silos} went back to the queue",
                    this.GetPrimaryKeyString(), lost, string.Join(", ", dead));
            q.ExpireLeases(_options.LeaseTimeout);
            if (!q.State.Cancelled && now - q.State.ClientSeenAt > _options.ClientTimeout)
                q.Cancel($"the client has not been seen for {_options.ClientTimeout.TotalSeconds:0} s");
            // Nobody will collect a run whose client is gone.
            var abandon = q.Done && q.State.Cancelled && now - q.State.ClientSeenAt > _options.ClientTimeout && !q.State.Collected;
            if (abandon)
                q.State.Collected = true;
            return (Changed: q.State.NextSeq != before || abandon, Abandon: abandon);
        }, r => r.Changed);
        if (unregister.Abandon)
            await UnregisterAsync();
    }

    /// <summary>
    /// Applies <paramref name="op"/> to the state and saves it (when <paramref name="save"/> says so). If another
    /// activation of this run wrote in between, the write fails on its ETag: a silo that was paused and declared dead
    /// can still process the calls queued for it before it learns that it is dead, while the run already lives on
    /// elsewhere. Then the stored state wins: reload it and apply the operation again, so it lands exactly once.
    /// </summary>
    private async Task<T> MutateAsync<T>(Func<RunQueue, T> op, Func<T, bool>? save = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = op(Queue);
            if (save is not null && !save(result))
                return result;
            try
            {
                await SaveAsync();
                return result;
            }
            catch (Exception ex) when (attempt < 5 && IsConflict(ex))
            {
                logger.LogWarning("run {RunId}: another activation wrote the run state; reloading it (attempt {Attempt})",
                    this.GetPrimaryKeyString(), attempt);
                await ReloadAsync();
            }
            catch (Exception)
            {
                // Any other failed write (Redis down): memory must not run ahead of storage, or the change would look
                // done to the next caller without ever being saved. The caller retries.
                try { await ReloadAsync(); }
                catch (Exception reload) { logger.LogWarning("run {RunId}: reload after a failed write failed too: {Error}", this.GetPrimaryKeyString(), reload.Message); DeactivateOnIdle(); }
                throw;
            }
        }
    }

    /// <summary>
    /// Replaces memory with what is stored. Renewal times are not persisted: leases this activation knew keep theirs,
    /// leases it did not know (granted by another activation) get a full period.
    /// </summary>
    private async Task ReloadAsync()
    {
        var renewed = store.State.Leases.ToDictionary(l => l.Key, l => l.Value.RenewedAt, StringComparer.Ordinal);
        await store.ReadStateAsync();
        _persistedSeq = store.State.NextSeq;
        var now = SteadyTime.Passed;
        foreach (var (id, l) in store.State.Leases.ToList())
            store.State.Leases[id] = l with { RenewedAt = renewed.TryGetValue(id, out var at) ? at : now };
        // Another machine's times mean nothing here, and the client may have been there: it gets its full time again.
        store.State.ClientSeenAt = now;
        foreach (var m in store.State.Machines.Values)
            m.LeavingSince = null;
    }

    private static bool IsConflict(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is Orleans.Storage.InconsistentStateException)
                return true;
        return false;
    }

    private async Task SaveAsync()
    {
        await store.WriteStateAsync();
        _persistedSeq = store.State.NextSeq;
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    internal static string Serialize(RunEvent e) => JsonSerializer.Serialize(e, EventJson.Options);
}
