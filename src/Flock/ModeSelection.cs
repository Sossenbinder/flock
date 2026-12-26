using Flock.Fleet;

namespace Flock;

/// <summary>
/// <c>flock test</c> without <c>--fleet</c>, <c>--ssh</c> or <c>--local</c>: the fleet when fleet.json exists and an agent
/// of this flock's protocol is online, else the SSH hosts of hosts.json, else this machine alone. Each choice is said in
/// one line, with the reason the fleet was passed over. A suite too short to gain from other machines runs here, too.
/// </summary>
/// <param name="Machines">Fleet: the agents online, as far as this looked; else null.</param>
public sealed record SelectedMode(RunMode Mode, IReadOnlyList<string>? Machines = null);

/// <inheritdoc cref="SelectedMode"/>
public static class ModeSelection
{
    /// <param name="timings">Of the repository, when the run is its whole suite: a short one runs here once that has proved as quick.</param>
    public static async Task<SelectedMode> ResolveAsync(TestRunOptions o, Action<string> log, CancellationToken ct, TimingStore? timings = null)
    {
        if (o.Mode != RunMode.Auto)
            return new(o.Mode);
        var hostsFile = o.HostsConfigPath ?? Hosts.DefaultPath;
        var configured = File.Exists(o.FleetFile ?? FleetConfig.DefaultPath) ? "fleet" : File.Exists(hostsFile) ? "ssh" : TimingStore.Local;
        if (configured != TimingStore.Local && timings?.QuickerHere(configured, Configured(configured, hostsFile, o.FleetFile)) is var (here, there))
        {
            log($"mode: this machine only: this suite takes {here:0} s here and {there:0} s on the {(configured == "ssh" ? "SSH hosts" : "fleet")} (--{configured} runs it there)");
            return new(RunMode.Local);
        }
        var fallback = File.Exists(hostsFile) ? RunMode.Ssh : RunMode.Local;
        var instead = fallback == RunMode.Ssh ? $"running on the SSH hosts of {hostsFile}" : "running on this machine only";
        var fleetFile = o.FleetFile ?? FleetConfig.DefaultPath;
        if (!File.Exists(fleetFile))
        {
            log($"mode: {(fallback == RunMode.Ssh ? $"SSH hosts ({hostsFile})" : "this machine only (no fleet.json or hosts.json)")}");
            return new(fallback);
        }

        FleetDiagnostics.Report report;
        FleetConfig cfg;
        try
        {
            cfg = FleetConfig.Load(fleetFile);
            var tls = FleetTls.Load(cfg.TlsDir);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            report = await FleetDiagnostics.ReadAsync(cfg, tls, timeout.Token);
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log($"fleet: {(ex is OperationCanceledException ? "the store did not answer in 20 s" : ex.Message)}; {instead}");
            return new(fallback);
        }

        if (report.StoreProblem is { } problem)
        {
            log($"fleet: {problem}: {cfg.Redis}; {instead}");
            return new(fallback);
        }
        HashSet<string> updatable = [];
        try
        {
            if (File.Exists(Path.Combine(FleetCommand.DefaultCaDir, FleetCerts.CaKey)))
                updatable = MachineRegistry.Load(fleetFile).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        }
        catch (FleetConfigException) { /* the run says what is wrong with it */ }
        var members = report.Members;
        if (Online(members, updatable, DateTimeOffset.UtcNow) is { } online)
        {
            log($"mode: fleet ({online})");
            return new(RunMode.Fleet, Usable(members, updatable));
        }
        if (cfg.WakeOnRun && await WakeAsync(cfg, fleetFile, updatable, log, ct) is { } woken)
        {
            if (woken.Online)
                return new(RunMode.Fleet, Usable(woken.Members, updatable));
            members = woken.Members;
        }
        log($"fleet: {FleetDiagnostics.Explain(members, FleetProtocol.Version, DateTimeOffset.UtcNow)}; {instead}");
        return new(fallback);
    }

    public static bool OnlyThisMachine(string? hostsFile, string? fleetFile) =>
        !File.Exists(fleetFile ?? FleetConfig.DefaultPath) && !File.Exists(hostsFile ?? Hosts.DefaultPath);

    /// <summary>
    /// For <c>flock plan</c>, which connects to nothing: the machines set up from here for the fleet, else the slots of hosts.json,
    /// else those of this machine. <c>flock test</c> counts the agents that are online.
    /// </summary>
    public static int ConfiguredSlots(string? hostsFile, string? fleetFile)
    {
        try
        {
            if (File.Exists(fleetFile ?? FleetConfig.DefaultPath))
                return FleetSlots(fleetFile, null);
            if (File.Exists(hostsFile ?? Hosts.DefaultPath))
                return Hosts.Load(hostsFile ?? Hosts.DefaultPath).Sum(h => h.Slots);
        }
        catch (HostsConfigException) { /* flock test says what is wrong with it */ }
        return Hosts.ImplicitLocal().Slots;
    }

    /// <summary>The machines set up for a mode, with their slots, as one text to compare: a run on other ones says little about these.</summary>
    public static string Configured(string mode, string? hostsFile, string? fleetFile)
    {
        try
        {
            return mode switch
            {
                "fleet" => Text(MachineRegistry.Load(fleetFile ?? FleetConfig.DefaultPath).Select(m => (m.Name, m.Slots ?? 1))),
                "ssh" => Text(Hosts.Load(hostsFile ?? Hosts.DefaultPath).Select(h => (h.Name, h.Slots))),
                _ => "",
            };
        }
        catch (Exception ex) when (ex is FleetConfigException or HostsConfigException) { return ""; }

        static string Text(IEnumerable<(string Name, int Slots)> machines) =>
            string.Join(' ', machines.OrderBy(m => m.Name, StringComparer.Ordinal).Select(m => $"{m.Name}:{m.Slots}"));
    }

    /// <summary>How many shards the fleet runs at once, as far as this machine knows: for the size of the shards.</summary>
    /// <param name="machines">Those of the run; null when nobody looked who is online.</param>
    public static int FleetSlots(string? fleetFile, IReadOnlyList<string>? machines)
    {
        IReadOnlyList<RegisteredMachine> registry = [];
        try { registry = MachineRegistry.Load(fleetFile ?? FleetConfig.DefaultPath); }
        catch (FleetConfigException) { /* flock fleet says what is wrong with it */ }
        machines ??= [.. registry.Select(m => m.Name)];
        return machines.Count == 0 ? 2 : machines.Sum(name => registry.FirstOrDefault(m => m.Name == name)?.Slots ?? 1);
    }

    private static List<string> Usable(IReadOnlyList<MemberInfo> members, IReadOnlySet<string> updatable) =>
        members.Where(m => m.Live(DateTimeOffset.UtcNow) && (m.Protocol == FleetProtocol.Version || updatable.Contains(m.SiloName)))
            .Select(m => m.SiloName).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The agents a fleet run can use, in words, or null when there are none.</summary>
    /// <param name="updatable">Machines this one set up and can update: on another protocol, the fleet run updates them first.</param>
    public static string? Online(IReadOnlyList<MemberInfo> members, IReadOnlySet<string> updatable, DateTimeOffset now)
    {
        string Names(Func<MemberInfo, bool> which) =>
            string.Join(", ", members.Where(m => m.Live(now) && which(m)).Select(m => m.SiloName).Distinct().Order(StringComparer.Ordinal));
        if (Names(m => m.Protocol == FleetProtocol.Version) is { Length: > 0 } current)
            return $"{current} online";
        return Names(m => updatable.Contains(m.SiloName)) is { Length: > 0 } old ? $"{old} online on another flock protocol; updating them first" : null;
    }

    /// <summary>How long a woken machine gets to boot and start its agent before the run goes elsewhere.</summary>
    private static readonly TimeSpan WakeWait = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Nobody is online and fleet.json says <c>wakeOnRun</c>: wakes the registered machines and waits for the first agent.
    /// Null when there was none to wake.
    /// </summary>
    private static async Task<(bool Online, IReadOnlyList<MemberInfo> Members)?> WakeAsync(FleetConfig cfg, string fleetFile,
        IReadOnlySet<string> updatable, Action<string> log, CancellationToken ct)
    {
        IReadOnlyList<RegisteredMachine> registry;
        try { registry = MachineRegistry.Load(fleetFile).Where(m => WakeOnLan.ParseMac(m.Mac) is not null).ToList(); }
        catch (FleetConfigException) { return null; }
        var sent = new List<string>();
        foreach (var m in registry)
            if (await WakeOnLan.SendAsync(m.Mac!, [m.Broadcast], WakeOnLan.DefaultPort, ct) > 0)
                sent.Add(m.Name);
        if (sent.Count == 0)
            return null;
        log($"fleet: nobody online; woke {string.Join(", ", sent)} (wakeOnRun), waiting up to {WakeWait.TotalSeconds:0} s for an agent");
        using var tls = FleetTls.Load(cfg.TlsDir);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<MemberInfo> members = [];
        while (sw.Elapsed < WakeWait)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            members = (await FleetDiagnostics.ReadAsync(cfg, tls, ct)).Members;
            if (Online(members, updatable, DateTimeOffset.UtcNow) is { } online)
            {
                log($"mode: fleet ({online}, after {sw.Elapsed.TotalSeconds:0} s)");
                return (true, members);
            }
        }
        return (false, members);
    }
}
