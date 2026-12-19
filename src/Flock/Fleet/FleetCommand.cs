using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

/// <summary><c>flock fleet init|cert|status|drain</c>.</summary>
public static class FleetCommand
{
    public static string DefaultCaDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "flock", "fleet-ca");

    public static int Init(string? dir, string clusterId, TextWriter stdout, TextWriter log)
    {
        dir ??= DefaultCaDir;
        try
        {
            FleetCerts.CreateCa(dir, clusterId);
        }
        catch (FleetCertException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        stdout.WriteLine($"fleet CA created in {dir} ({FleetCerts.CaCert}, {FleetCerts.CaKey}; keep {FleetCerts.CaKey} on this machine only)");
        stdout.WriteLine("next: flock fleet cert <machine> --san <its LAN address> for every machine, the Redis server and each client");
        return ExitCodes.Passed;
    }

    public static int Cert(string name, string? caDir, string? outDir, IReadOnlyList<string> sans, TextWriter stdout, TextWriter log)
    {
        if (!PlanParser.SafeName().IsMatch(name))
        {
            log.WriteLine($"flock: '{name}' may only contain letters, digits, '.', '_' and '-'");
            return ExitCodes.Usage;
        }
        caDir ??= DefaultCaDir;
        outDir ??= Path.Combine(Environment.CurrentDirectory, name);
        try
        {
            FleetCerts.Issue(caDir, outDir, name, sans);
        }
        catch (FleetCertException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        stdout.WriteLine($"{name}: {outDir}/{{{FleetCerts.CaCert},{FleetCerts.NodeCert},{FleetCerts.NodeKey}}}" +
                         (sans.Count > 0 ? $" (names: {string.Join(", ", sans)})" : ""));
        stdout.WriteLine($"copy the directory to that machine as ~/.config/flock/fleet/ (mode 0700); {FleetCerts.NodeKey} is its private key");
        return ExitCodes.Passed;
    }

    public static async Task<int> StatusAsync(string? fleetFile, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        await using var c = await ClientAsync(fleetFile, log, ct);
        if (c is null)
            return ExitCodes.Failed;
        var fleet = c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key);
        var machines = await fleet.GetMachines();
        var runs = await fleet.GetActiveRuns();
        stdout.WriteLine($"fleet {c.Config.OrleansClusterId} via {c.Config.Redis}: {machines.Count(m => m.Online)} of {machines.Length} machine(s) online");
        stdout.WriteLine($"{"MACHINE",-12} {"STATE",-8} {"SLOTS",-6} {"CPUS",-5} {"CPU",-5} {"FREE MB",-8} {"DOCKER",-7} {"DOTNET",-10} {"VERSION",-8} ENVIRONMENTS");
        foreach (var m in machines)
        {
            var s = m.Status;
            var age = DateTimeOffset.UtcNow - s.At;
            var state = !m.Online ? "offline" : age > TimeSpan.FromSeconds(15) ? "stale" : "online";
            var envs = s.Environments.Length == 0 ? "-" : string.Join(" ", s.Environments.Select(e => $"{e.Repo}/{e.EnvKey}:{(e.Ready ? "warm" : e.Alive ? "starting" : "down")}"));
            stdout.WriteLine($"{s.Name,-12} {state,-8} {$"{s.BusySlots}/{s.Slots}",-6} {s.Cpus,-5:0.#} {s.CpuLoad,-5:P0} {s.MemoryAvailableMb,-8} {(s.Docker ? "yes" : "no"),-7} {s.Dotnet ?? "-",-10} {s.Version,-8} {envs}");
        }
        foreach (var r in runs)
            stdout.WriteLine($"run {r.RunId} ({r.RepoName}) since {r.StartedAt.ToLocalTime():HH:mm:ss}");
        return ExitCodes.Passed;
    }

    public static async Task<int> DrainAsync(string? fleetFile, string machine, bool off, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        await using var c = await ClientAsync(fleetFile, log, ct);
        if (c is null)
            return ExitCodes.Failed;
        await c.Grains.GetGrain<IMachineGrain>(machine).SetDrain(!off);
        stdout.WriteLine(off ? $"{machine} takes shards again" : $"{machine} finishes what it runs and takes no new shards (undo: --off)");
        return ExitCodes.Passed;
    }

    private sealed class Client(IHost host, FleetConfig config) : IAsyncDisposable
    {
        public IGrainFactory Grains => host.Services.GetRequiredService<IClusterClient>();
        public FleetConfig Config => config;

        public async ValueTask DisposeAsync()
        {
            try { await host.StopAsync(TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
            host.Dispose();
        }
    }

    private static async Task<Client?> ClientAsync(string? fleetFile, TextWriter log, CancellationToken ct)
    {
        FleetConfig cfg;
        FleetTls tls;
        try
        {
            cfg = FleetConfig.Load(fleetFile);
            tls = FleetTls.Load(cfg.TlsDir);
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return null;
        }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        FleetLogging.Configure(builder.Logging);
        builder.Logging.AddFilter("Orleans", LogLevel.Error);
        builder.UseOrleansClient(c => cfg.ConfigureClient(c, tls));
        var host = builder.Build();
        try
        {
            await host.StartAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.WriteLine($"flock: cannot connect to fleet {cfg.OrleansClusterId} via {cfg.Redis}: {AgentCommand.FirstLine(ex)}");
            host.Dispose();
            return null;
        }
        return new Client(host, cfg);
    }
}
