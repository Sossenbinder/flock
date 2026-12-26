using Flock.Fleet;
using Orleans;

namespace Flock;

/// <summary>One machine in <c>flock ui</c>'s fleet view: what its agent last reported.</summary>
public sealed record FleetMachineRow(
    string Name,
    string State,
    bool Transient,
    int Slots,
    int BusySlots,
    double Cpus,
    double CpuLoad,
    long MemoryTotalMb,
    long MemoryAvailableMb,
    bool Docker,
    string? Dotnet,
    string Version,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> MissingTools,
    IReadOnlyList<string> Environments,
    IReadOnlyList<string> Runs,
    DateTimeOffset At,
    bool OtherBuild = false,
    bool Draining = false,
    int Protocol = 0,
    string? Build = null,
    bool Gone = false,
    Traffic? Traffic = null,
    bool Registered = false);

/// <summary>A machine's Wake-on-LAN setup from machines.json (<c>flock fleet wake</c>).</summary>
public sealed record WakeInfo(string Mac, string? Broadcast);

public sealed record FleetRunRow(string RunId, string RepoName, DateTimeOffset StartedAt);

/// <summary>The fleet as <c>flock fleet status</c> reads it; <see cref="Problem"/> says why there is nothing to show.</summary>
/// <param name="Wake">Machines with a MAC address in machines.json, by name.</param>
/// <param name="WakeOnRun">fleet.json <c>wakeOnRun</c>: flock test wakes offline registered machines.</param>
public sealed record FleetSnapshot(string? Cluster, string? Store, string? Problem, IReadOnlyList<FleetMachineRow> Machines, IReadOnlyList<FleetRunRow> Runs,
    IReadOnlyDictionary<string, WakeInfo>? Wake = null, bool WakeOnRun = false, bool None = false)
{
    public static FleetSnapshot Unavailable(string problem, string? cluster = null, string? store = null) => new(cluster, store, problem, [], []);
}

/// <summary>Where the fleet view's machines come from (the fleet itself, or a test's fake).</summary>
public interface IFleetSource : IAsyncDisposable
{
    Task<FleetSnapshot> ReadAsync(CancellationToken ct);

    /// <summary><c>flock fleet drain</c> (<paramref name="drain"/> false: <c>--off</c>). Null when done, else why not.</summary>
    Task<string?> SetDrainAsync(string machine, bool drain, CancellationToken ct) => Task.FromResult<string?>("no fleet");

    /// <summary><c>flock fleet doctor</c>, with .NET and tools checked for <paramref name="repoDir"/>.</summary>
    Task<Flock.Fleet.FleetDoctor.Report> DoctorAsync(string? repoDir, CancellationToken ct) =>
        throw new Flock.Fleet.FleetDoctor.DoctorException("no fleet configured for this view");

    /// <summary><c>flock fleet wake &lt;machine&gt;</c>. Null when the packet went out, else why not.</summary>
    Task<string?> WakeAsync(string machine, CancellationToken ct) => Task.FromResult<string?>("no fleet");
}

/// <summary>
/// Reads the fleet through one Orleans client, connected on first use and again after a failure, so <c>flock ui</c>
/// starts without a fleet and picks one up once its agents are there. Without a fleet.json it reports that and stays idle.
/// </summary>
public sealed class OrleansFleetSource(string? fleetFile) : IFleetSource
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Connecting outlives the request that started it: a page closed mid-connect must not leave half a client.
    private readonly CancellationTokenSource _lifetime = new();
    private FleetCommand.Client? _client;
    private DateTimeOffset _retryAt;
    private string? _lastProblem;

    public async Task<FleetSnapshot> ReadAsync(CancellationToken ct)
    {
        var path = fleetFile ?? FleetConfig.DefaultPath;
        if (!File.Exists(path))
            return FleetSnapshot.Unavailable($"this machine is not in a fleet ({path} does not exist; see docs/fleet.md)") with { None = true };
        // machines.json also when the fleet cannot be reached: waking the machine that holds the store may be the fix.
        var snapshot = await ReadFleetAsync(ct);
        return WithRegistry(snapshot, Registry(), _wakeOnRun);
    }

    private bool _wakeOnRun;

    private async Task<FleetSnapshot> ReadFleetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is null)
            {
                if (DateTimeOffset.UtcNow < _retryAt)
                    return FleetSnapshot.Unavailable(_lastProblem ?? "connecting");
                var log = new StringWriter();
                _client = await FleetCommand.ClientAsync(fleetFile, log, _lifetime.Token);
                if (_client is null)
                {
                    _retryAt = DateTimeOffset.UtcNow.AddSeconds(15);
                    _lastProblem = log.ToString().Trim().Replace("flock: ", "", StringComparison.Ordinal);
                    return FleetSnapshot.Unavailable(_lastProblem);
                }
            }
            var c = _client;
            try
            {
                var fleet = c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key);
                var machines = await fleet.GetMachines().WaitAsync(TimeSpan.FromSeconds(10), ct);
                var runs = await fleet.GetActiveRuns().WaitAsync(TimeSpan.FromSeconds(10), ct);
                var traffic = await TrafficAsync(c, machines.Where(m => m.Online).Select(m => m.Status.Name), ct);
                _wakeOnRun = c.Config.WakeOnRun;
                return Snapshot(c.Config.OrleansClusterId, c.Config.Redis, machines, runs, DateTimeOffset.UtcNow, traffic);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Reconnect next time: the gateway this client knew may be gone.
                _client = null;
                await c.DisposeAsync();
                _lastProblem = $"lost the fleet: {AgentCommand.FirstLine(ex)}";
                return FleetSnapshot.Unavailable(_lastProblem, c.Config.OrleansClusterId, c.Config.Redis);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Each online machine's cluster counters so far (its content grain, as <c>flock fleet traffic</c> reads them): the
    /// fleet view turns two readings into a rate. A machine that does not answer in 3 s has none this time.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Traffic>> TrafficAsync(FleetCommand.Client c, IEnumerable<string> names, CancellationToken ct)
    {
        // A machine that did not answer is left out for 30 s, so a suspended one does not add 3 s to every read.
        var now = DateTimeOffset.UtcNow;
        var reads = names.Where(n => !_trafficFailed.TryGetValue(n, out var at) || now - at > TimeSpan.FromSeconds(30)).Select(async n =>
        {
            try { return (n, (Traffic?)await c.Grains.GetGrain<IContentGrain>(n).Traffic().WaitAsync(TimeSpan.FromSeconds(3), ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return (n, null); }
        });
        var results = await Task.WhenAll(reads);
        foreach (var (n, t) in results)
            if (t is null)
                _trafficFailed[n] = now;
            else
                _trafficFailed.Remove(n);
        return results.Where(r => r.Item2 is not null).ToDictionary(r => r.n, r => r.Item2!, StringComparer.Ordinal);
    }

    private readonly Dictionary<string, DateTimeOffset> _trafficFailed = new(StringComparer.Ordinal);

    /// <summary>machines.json, or nothing when it is missing or broken (the fleet view must not fail with it).</summary>
    private IReadOnlyList<RegisteredMachine> Registry()
    {
        try { return MachineRegistry.Load(fleetFile).Where(r => !string.IsNullOrWhiteSpace(r?.Name)).ToList(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    /// <summary>
    /// Adds what machines.json says: Wake-on-LAN addresses, and machines registered there that the fleet does not list
    /// (off since before the fleet grain last started), as offline rows, so they can be woken from the page.
    /// </summary>
    public static FleetSnapshot WithRegistry(FleetSnapshot snapshot, IReadOnlyList<RegisteredMachine> registry, bool wakeOnRun)
    {
        // A hand-edited file may name a machine twice: the first entry counts.
        registry = registry.GroupBy(r => r.Name, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var wake = registry.Where(r => r.Mac is not null).ToDictionary(r => r.Name, r => new WakeInfo(r.Mac!, r.Broadcast), StringComparer.Ordinal);
        var unseen = registry.Where(r => snapshot.Machines.All(m => m.Name != r.Name))
            .Select(r => new FleetMachineRow(r.Name, "offline", false, 0, 0, 0, 0, 0, 0, false, null, "?", [], [], [], [], DateTimeOffset.MinValue,
                Registered: true));
        return snapshot with { Machines = [.. snapshot.Machines, .. unseen], Wake = wake, WakeOnRun = wakeOnRun };
    }

    public async Task<string?> WakeAsync(string machine, CancellationToken ct)
    {
        if (Registry().FirstOrDefault(r => r.Name == machine) is not { } m)
            return $"{machine} is not in machines.json (flock fleet add-machine records machines there)";
        if (m.Mac is null)
            return $"no MAC address recorded for {machine}; run flock fleet add-machine {machine} again to record it";
        try
        {
            return await WakeOnLan.SendAsync(m.Mac, [m.Broadcast], WakeOnLan.DefaultPort, ct) > 0
                ? null
                : $"no wake packet could be sent for {machine} (no address this machine can send to)";
        }
        catch (Exception ex) when (ex is ArgumentException or System.Net.Sockets.SocketException)
        {
            return ex.Message;
        }
    }

    public static FleetSnapshot Snapshot(string cluster, string store, IEnumerable<MachineView> machines, IEnumerable<ActiveRun> runs, DateTimeOffset now,
        IReadOnlyDictionary<string, Traffic>? traffic = null) =>
        new(cluster, store, null,
            machines.Select(m => new FleetMachineRow(
                m.Status.Name, FleetCommand.StateOf(m, now), m.Status.Transient, m.Status.Slots, m.Status.BusySlots, m.Status.Cpus,
                m.Status.CpuLoad, m.Status.MemoryTotalMb, m.Status.MemoryAvailableMb, m.Status.Docker, m.Status.Dotnet, m.Status.Version,
                m.Status.Tools ?? [], m.Status.MissingTools ?? [],
                m.Status.Environments.Select(e => $"{e.Repo}/{e.EnvKey}: {(e.Ready ? "warm" : e.Alive ? "starting" : "down")}").ToList(),
                m.Status.Runs, m.Status.At, m.Status.Build is { } b && b != FleetProtocol.FlockBuild, m.Status.Draining,
                m.Status.Protocol, m.Status.Build, Traffic: traffic?.GetValueOrDefault(m.Status.Name))).ToList(),
            runs.Select(r => new FleetRunRow(r.RunId, r.RepoName, r.StartedAt)).ToList());

    public async Task<string?> SetDrainAsync(string machine, bool drain, CancellationToken ct)
    {
        var snapshot = await ReadAsync(ct);
        if (snapshot.Problem is { } problem)
            return problem;
        if (snapshot.Machines.All(m => m.Name != machine))
            return $"no machine '{machine}' in the fleet";
        await _gate.WaitAsync(ct);
        try
        {
            if (_client is not { } c)
                return _lastProblem ?? "not connected";
            await c.Grains.GetGrain<IMachineGrain>(machine).SetDrain(drain).WaitAsync(TimeSpan.FromSeconds(10), ct);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<FleetDoctor.Report> DoctorAsync(string? repoDir, CancellationToken ct) => FleetDoctor.CheckAsync(fleetFile, [], repoDir, ct);

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        await _gate.WaitAsync();
        if (_client is { } c)
            await c.DisposeAsync();
        _client = null;
        _lifetime.Dispose();
    }
}

/// <summary>CPU and memory of each machine over the last minutes, for the fleet view's sparklines.</summary>
public sealed class FleetSamples(int keep = 120)
{
    public sealed record Sample(DateTimeOffset At, double Cpu, double Memory, int Busy);

    /// <summary>Bytes per second a machine sent and received over the cluster between two readings of its counters.</summary>
    public sealed record Rate(DateTimeOffset At, double Sent, double Received);

    private readonly Dictionary<string, List<Sample>> _byMachine = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Rate>> _rates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset At, Traffic Counters)> _lastTraffic = new(StringComparer.Ordinal);

    /// <summary>Readings closer together than this are not turned into a rate (two pollers, one fleet).</summary>
    public TimeSpan MinRateInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Readings further apart than this give no rate.</summary>
    public TimeSpan MaxRateInterval { get; init; } = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, FleetMachineRow> _last = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>
    /// Machines this view saw before that the fleet no longer lists, as offline rows. The fleet keeps its machine list
    /// in memory, so a machine that stops can drop out of it (when the fleet grain moves to another silo).
    /// </summary>
    public IReadOnlyList<FleetMachineRow> Gone(FleetSnapshot snapshot)
    {
        if (snapshot.Problem is not null)
            return [];
        lock (_gate)
            return _last.Values.Where(r => snapshot.Machines.All(m => m.Name != r.Name))
                .Select(r => r with { State = "offline", BusySlots = 0, CpuLoad = 0, Runs = [], Gone = true, Traffic = null })
                .OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>Adds each machine's last report once (a report seen again adds nothing), and its traffic rate.</summary>
    public void Record(FleetSnapshot snapshot, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
            foreach (var m in snapshot.Machines.Where(m => !m.Registered))
            {
                _last[m.Name] = m;
                if (m.Traffic is { } t)
                {
                    if (!_lastTraffic.TryGetValue(m.Name, out var prev))
                        _lastTraffic[m.Name] = (at, t);
                    else if (at - prev.At >= MinRateInterval)
                    {
                        _lastTraffic[m.Name] = (at, t);
                        var d = t - prev.Counters;
                        // Counters going down: the agent restarted; the next reading starts again. Readings far apart
                        // (nobody looked for a while) would average a long gap into one point: no rate from those.
                        if (d.SentBytes >= 0 && d.ReceivedBytes >= 0 && at - prev.At <= MaxRateInterval)
                        {
                            var seconds = (at - prev.At).TotalSeconds;
                            if (!_rates.TryGetValue(m.Name, out var rates))
                                _rates[m.Name] = rates = [];
                            rates.Add(new Rate(at, Math.Round(d.SentBytes / seconds), Math.Round(d.ReceivedBytes / seconds)));
                            if (rates.Count > keep)
                                rates.RemoveRange(0, rates.Count - keep);
                        }
                    }
                }
                if (!_byMachine.TryGetValue(m.Name, out var list))
                    _byMachine[m.Name] = list = [];
                if (list.Count > 0 && list[^1].At >= m.At)
                    continue;
                var memory = m.MemoryTotalMb > 0 ? 1 - (double)m.MemoryAvailableMb / m.MemoryTotalMb : 0;
                list.Add(new Sample(m.At, Math.Round(m.CpuLoad, 3), Math.Round(memory, 3), m.BusySlots));
                if (list.Count > keep)
                    list.RemoveRange(0, list.Count - keep);
            }
    }

    public IReadOnlyList<Rate> RatesOf(string machine)
    {
        lock (_gate)
            return _rates.TryGetValue(machine, out var list) ? [.. list] : [];
    }

    public IReadOnlyList<Sample> Of(string machine)
    {
        lock (_gate)
            return _byMachine.TryGetValue(machine, out var list) ? [.. list] : [];
    }
}

/// <summary>The fleet view when <c>flock ui</c> was given no fleet (tests, or an embedding without one).</summary>
public sealed class NoFleetSource(string problem = "no fleet configured for this view") : IFleetSource
{
    public Task<FleetSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(FleetSnapshot.Unavailable(problem));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A shard running right now in one of this machine's own runs, from its events.jsonl.</summary>
public sealed record RunningShard(string RunId, string Machine, string Shard, int Attempt, DateTimeOffset Since);

public static class FleetRunActivity
{
    /// <summary>Shards started and not yet finished, and the machine that holds the run's coordinator.</summary>
    public static (IReadOnlyList<RunningShard> Running, string? Coordinator) Read(string runId, IEnumerable<RunEvent> events)
    {
        var running = new OrderedDictionary<(string Shard, int Attempt), RunningShard>(); // two may start at the same moment
        string? coordinator = null;
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case EventTypes.ShardStarted when e.Shard is not null && e.Host is not null:
                    running[(e.Shard, e.Attempt ?? 1)] = new RunningShard(runId, e.Host, e.Shard, e.Attempt ?? 1, e.Ts);
                    break;
                case EventTypes.ShardFinished or EventTypes.ShardTimedOut when e.Shard is not null:
                    running.Remove((e.Shard, e.Attempt ?? 1));
                    break;
                case EventTypes.HostDropped when e.Host is not null:
                    foreach (var k in running.Where(r => r.Value.Machine == e.Host).Select(r => r.Key).ToList())
                        running.Remove(k);
                    break;
                case EventTypes.CoordinatorActivated:
                    coordinator = e.Host;
                    break;
                case EventTypes.RunFinished or EventTypes.RunCancelled:
                    running.Clear();
                    break;
            }
        }
        return (running.Values.OrderBy(r => r.Since).ToList(), coordinator);
    }
}
