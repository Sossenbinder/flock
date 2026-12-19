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
            if (s.Tools is { Length: > 0 } || s.MissingTools is { Length: > 0 })
                stdout.WriteLine($"{"",-12} tools: {string.Join(" ", (s.Tools ?? []).Concat((s.MissingTools ?? []).Select(t => "!" + t)))}");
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

    /// <summary>
    /// The systemd user unit that runs <c>flock agent</c> on this machine: no root, restarted when it exits. With
    /// <paramref name="flockCommand"/> null, the running flock (the .NET tool, or <c>dotnet Flock.dll</c>) is used.
    /// </summary>
    public static string AgentUnit(string fleetFile, string? flockCommand = null, string? dotnetRoot = null)
    {
        flockCommand ??= CurrentFlockCommand();
        var root = dotnetRoot ?? Environment.GetEnvironmentVariable("DOTNET_ROOT");
        return $"""
            # flock fleet agent (docs/fleet.md). Installed by: flock fleet install-agent
            [Unit]
            Description=flock fleet agent
            After=network-online.target

            [Service]
            ExecStart={flockCommand} agent
            Environment=FLOCK_FLEET_FILE={fleetFile}
            {(string.IsNullOrEmpty(root) ? "" : $"Environment=DOTNET_ROOT={root}\n")}Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1
            # The agent restarts its own silo after being declared dead; this restarts the process if it exits.
            Restart=always
            RestartSec=5
            # Ctrl-C semantics: the agent hands its running attempts back, then stops.
            KillSignal=SIGTERM
            TimeoutStopSec=90

            [Install]
            WantedBy=default.target

            """;
    }

    private static string CurrentFlockCommand()
    {
        var process = Environment.ProcessPath ?? "flock";
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        // `dotnet Flock.dll ...`: the process is dotnet itself.
        return Path.GetFileNameWithoutExtension(process) == "dotnet" && !string.IsNullOrEmpty(entry) ? $"{process} {entry}" : process;
    }

    public static async Task<int> InstallAgentAsync(string? fleetFile, bool start, bool print, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        fleetFile = Path.GetFullPath(fleetFile ?? FleetConfig.DefaultPath);
        try
        {
            var cfg = FleetConfig.Load(fleetFile);
            using var _ = FleetTls.Load(cfg.TlsDir);
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        var unit = AgentUnit(fleetFile);
        if (print)
        {
            await stdout.WriteAsync(unit);
            return ExitCodes.Passed;
        }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "flock-agent.service");
        await File.WriteAllTextAsync(path, unit, ct);
        stdout.WriteLine($"wrote {path}");
        var reload = await Systemctl(["--user", "daemon-reload"], ct);
        if (start)
        {
            var enable = await Systemctl(["--user", "enable", "--now", "flock-agent.service"], ct);
            stdout.WriteLine(enable.ExitCode == 0 ? "flock-agent.service enabled and started (logs: journalctl --user -u flock-agent -f)" : $"systemctl failed: {enable.StandardError.Trim()}");
            if (enable.ExitCode != 0)
                return ExitCodes.Failed;
        }
        else
        {
            stdout.WriteLine(reload.ExitCode == 0 ? "start it with: systemctl --user enable --now flock-agent" : $"systemctl --user daemon-reload failed: {reload.StandardError.Trim()}");
        }
        stdout.WriteLine("to keep it running while you are logged out: loginctl enable-linger $USER (once)");
        return ExitCodes.Passed;
    }

    private static Task<CliWrap.Buffered.BufferedCommandResult> Systemctl(string[] args, CancellationToken ct) =>
        CliWrap.Buffered.BufferedCommandExtensions.ExecuteBufferedAsync(
            CliWrap.Cli.Wrap("systemctl").WithArguments(args).WithValidation(CliWrap.CommandResultValidation.None), ct);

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
