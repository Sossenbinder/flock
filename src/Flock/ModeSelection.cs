using Flock.Fleet;

namespace Flock;

/// <summary>
/// <c>flock test</c> without <c>--fleet</c>, <c>--ssh</c> or <c>--local</c>: the fleet when fleet.json exists and an agent
/// of this flock's protocol is online, else the SSH hosts of hosts.json, else this machine alone. Each choice is said in
/// one line, with the reason the fleet was passed over.
/// </summary>
public static class ModeSelection
{
    public static async Task<RunMode> ResolveAsync(TestRunOptions o, Action<string> log, CancellationToken ct)
    {
        if (o.Mode != RunMode.Auto)
            return o.Mode;
        var hostsFile = o.HostsConfigPath ?? Hosts.DefaultPath;
        var fallback = File.Exists(hostsFile) ? RunMode.Ssh : RunMode.Local;
        var instead = fallback == RunMode.Ssh ? $"running on the SSH hosts of {hostsFile}" : "running on this machine only";
        var fleetFile = o.FleetFile ?? FleetConfig.DefaultPath;
        if (!File.Exists(fleetFile))
        {
            log($"mode: {(fallback == RunMode.Ssh ? $"SSH hosts ({hostsFile})" : "this machine only (no fleet.json or hosts.json)")}");
            return fallback;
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
            return fallback;
        }

        if (report.StoreProblem is { } problem)
        {
            log($"fleet: {problem}: {cfg.Redis}; {instead}");
            return fallback;
        }
        var now = DateTimeOffset.UtcNow;
        var online = report.Members.Where(m => m.Live(now) && m.Protocol == FleetProtocol.Version)
            .Select(m => m.SiloName).Distinct().Order(StringComparer.Ordinal).ToList();
        if (online.Count > 0)
        {
            log($"mode: fleet ({string.Join(", ", online)} online)");
            return RunMode.Fleet;
        }
        // Agents on another protocol that add-machine set up from here: the fleet run updates them first.
        HashSet<string> registered;
        try { registered = MachineRegistry.Load(fleetFile).Select(m => m.Name).ToHashSet(StringComparer.Ordinal); }
        catch (FleetConfigException) { registered = []; }
        var updatable = report.Members.Where(m => m.Live(now) && registered.Contains(m.SiloName)).Select(m => m.SiloName).Distinct().ToList();
        if (updatable.Count > 0 && File.Exists(Path.Combine(FleetCommand.DefaultCaDir, FleetCerts.CaKey)))
        {
            log($"mode: fleet ({string.Join(", ", updatable)} online on another flock protocol; updating them first)");
            return RunMode.Fleet;
        }
        log($"fleet: {FleetDiagnostics.Explain(report.Members, FleetProtocol.Version, now)}; {instead}");
        return fallback;
    }
}
