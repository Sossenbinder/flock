using System.Text.Json;
using System.Text.Json.Nodes;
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
        if (File.Exists(Path.Combine(dir, FleetCerts.CaCert)) && File.Exists(Path.Combine(dir, FleetCerts.CaKey)))
        {
            stdout.WriteLine($"fleet CA: {dir} (existing, kept)");
            stdout.WriteLine("next: flock fleet add-machine <name> --ssh <user@address> --store for the always-on machine");
            return ExitCodes.Passed;
        }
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
        stdout.WriteLine("next: flock fleet add-machine <name> --ssh <user@address> --store for the always-on machine (or, by hand, flock fleet cert <machine> --san <its LAN address> for each)");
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

    /// <summary>
    /// <c>flock fleet traffic</c>: what each online machine's agent sends and receives over the cluster during
    /// <paramref name="seconds"/>, from its own Orleans messaging counters (read through its content grain).
    /// </summary>
    public static async Task<int> TrafficAsync(string? fleetFile, int seconds, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        await using var c = await ClientAsync(fleetFile, log, ct);
        if (c is null)
            return NoClientExit(fleetFile);
        var names = (await c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines()).Where(m => m.Online).Select(m => m.Status.Name).ToList();
        async Task<Dictionary<string, Traffic>> ReadAll()
        {
            var result = new Dictionary<string, Traffic>(StringComparer.Ordinal);
            foreach (var n in names)
            {
                try { result[n] = await c.Grains.GetGrain<IContentGrain>(n).Traffic().WaitAsync(TimeSpan.FromSeconds(5), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* left out */ }
            }
            return result;
        }
        var before = await ReadAll();
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        var after = await ReadAll();
        stdout.WriteLine($"cluster traffic over {seconds} s (each agent's own Orleans counters):");
        stdout.WriteLine($"{"MACHINE",-12} {"SENT",-10} {"RECEIVED",-10} {"MESSAGES",-9} BYTES/S");
        foreach (var (name, end) in after.OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            if (!before.TryGetValue(name, out var start))
                continue;
            var d = end - start;
            stdout.WriteLine($"{name,-12} {FleetRun.FormatBytes(d.SentBytes),-10} {FleetRun.FormatBytes(d.ReceivedBytes),-10} {d.SentMessages + d.ReceivedMessages,-9} {(d.SentBytes + d.ReceivedBytes) / Math.Max(1, seconds)}");
        }
        return ExitCodes.Passed;
    }

    public static async Task<int> StatusAsync(string? fleetFile, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        await using var c = await ClientAsync(fleetFile, log, ct);
        if (c is null)
        {
            // No agent of this protocol to connect to (or no store): say what Redis knows.
            try
            {
                var cfg = FleetConfig.Load(fleetFile);
                using var tls = FleetTls.Load(cfg.TlsDir);
                var report = await FleetDiagnostics.ReadAsync(cfg, tls, ct);
                if (report.StoreProblem is { } problem)
                    log.WriteLine($"flock: {problem}: {cfg.Redis}");
                else
                    PrintOtherProtocols(stdout, report.Members, live: m => m.Live(DateTimeOffset.UtcNow), all: true);
            }
            catch (Exception ex) when (ex is FleetConfigException or FleetCertException) { /* ClientAsync said it */ }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.WriteLine($"flock: could not read the store: {ex.Message}"); }
            return NoClientExit(fleetFile);
        }
        var fleet = c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key);
        var machines = await fleet.GetMachines();
        var runs = await fleet.GetActiveRuns();
        stdout.WriteLine($"fleet {c.Config.ClusterId} via {c.Config.Redis}: {machines.Count(m => m.Online)} of {Scheduler.Plural(machines.Length, "machine")} online");
        var (nameWidth, versionWidth) = (machines.Select(m => m.Status.Name.Length).Append(12).Max(), machines.Select(m => m.Status.Version.Length).Append(8).Max());
        stdout.WriteLine($"{"MACHINE".PadRight(nameWidth)} {"STATE",-9} {"SLOTS",-6} {"CPUS",-5} {"CPU",-5} {"FREE MB",-8} {"DOCKER",-7} {"DOTNET",-10} {"VERSION".PadRight(versionWidth)} ENVIRONMENTS");
        foreach (var m in machines)
        {
            var s = m.Status;
            var state = StateOf(m, DateTimeOffset.UtcNow);
            if (state == "online" && s.Draining)
                state = "draining";
            if (state is "online" or "draining" && s.Transient)
                state += "*";
            var envs = s.Environments.Length == 0 ? "-" : string.Join(" ", s.Environments.Select(e => $"{e.Repo}/{e.EnvKey}:{(e.Ready ? "warm" : e.Alive ? "starting" : "down")}"));
            stdout.WriteLine($"{s.Name.PadRight(nameWidth)} {state,-9} {$"{s.BusySlots}/{s.Slots}",-6} {s.Cpus,-5:0.#} {s.CpuLoad,-5:P0} {s.MemoryAvailableMb,-8} {(s.Docker ? "yes" : "no"),-7} {s.Dotnet ?? "-",-10} {s.Version.PadRight(versionWidth)} {envs}");
            if (s.Tools is { Length: > 0 } || s.MissingTools is { Length: > 0 })
                stdout.WriteLine($"{"".PadRight(nameWidth)} tools: {string.Join(" ", (s.Tools ?? []).Concat((s.MissingTools ?? []).Select(t => "!" + t)))}");
        }
        try
        {
            using var tls = FleetTls.Load(c.Config.TlsDir);
            var report = await FleetDiagnostics.ReadAsync(c.Config, tls, ct);
            PrintOtherProtocols(stdout, report.Members, live: m => m.Live(DateTimeOffset.UtcNow), all: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* best effort */ }
        if (machines.Any(m => m.Status.Transient))
            stdout.WriteLine("* transient: comes and goes; run coordinators are placed elsewhere while another machine is there");
        foreach (var r in runs)
            stdout.WriteLine($"run {r.RunId} ({r.RepoName}) since {r.StartedAt.ToLocalTime():HH:mm:ss}");
        return ExitCodes.Passed;
    }

    /// <summary>Without a usable fleet.json or certificate it is a configuration error; else the fleet did not answer.</summary>
    private static int NoClientExit(string? fleetFile)
    {
        try
        {
            using var _ = FleetTls.Load(FleetConfig.Load(fleetFile).TlsDir);
            return ExitCodes.Failed;
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException) { return ExitCodes.Usage; }
    }

    /// <summary>offline (its silo left), stale (no status for 15 s) or online.</summary>
    public static string StateOf(MachineView m, DateTimeOffset now) =>
        !m.Online ? "offline" : now - m.Status.At > TimeSpan.FromSeconds(15) ? "stale" : "online";

    private static void PrintOtherProtocols(TextWriter stdout, IReadOnlyList<MemberInfo> members, Func<MemberInfo, bool> live, bool all)
    {
        var shown = members.Where(m => (all || m.Protocol != FleetProtocol.Version) && live(m)).OrderBy(m => m.Protocol).ThenBy(m => m.SiloName).ToList();
        if (shown.Count == 0)
        {
            if (all)
                stdout.WriteLine($"no agent online in any protocol (this flock speaks fleet protocol {FleetProtocol.Version})");
            return;
        }
        stdout.WriteLine($"in the store, live, by fleet protocol (this flock speaks {FleetProtocol.Version}):");
        foreach (var m in shown)
            stdout.WriteLine($"{m.SiloName,-12} {(m.Protocol == FleetProtocol.Version ? "compatible" : "incompatible"),-12} protocol {m.Protocol}  {m.Address}");
    }

    public static async Task<int> DrainAsync(string? fleetFile, string machine, bool off, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        await using var c = await ClientAsync(fleetFile, log, ct);
        if (c is null)
            return NoClientExit(fleetFile);
        var known = (await c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines()).Where(m => m.Online).Select(m => m.Status.Name).ToList();
        if (!known.Contains(machine))
        {
            log.WriteLine($"flock: no machine '{machine}' online (online: {(known.Count == 0 ? "none" : string.Join(", ", known))})");
            return ExitCodes.Usage;
        }
        await c.Grains.GetGrain<IMachineGrain>(machine).SetDrain(!off);
        stdout.WriteLine(off ? $"{machine} takes shards again" : $"{machine} finishes what it runs and takes no new shards (undo: --off)");
        return ExitCodes.Passed;
    }

    /// <summary>
    /// The systemd user unit that runs <c>flock agent</c> on this machine: no root, restarted when it exits.
    /// <paramref name="command"/> is the flock command line (default: the running flock, as the .NET tool or as
    /// <c>dotnet Flock.dll</c>). Every value is quoted and escaped, so paths with spaces, <c>%</c> or <c>$</c> survive.
    /// </summary>
    /// <param name="path">PATH for the agent (default: the current one): the user manager's own PATH usually lacks
    /// <c>~/.dotnet</c> and other per-user tool directories.</param>
    public static string AgentUnit(string fleetFile, IReadOnlyList<string>? command = null, string? dotnetRoot = null, string? path = null)
    {
        command ??= CurrentFlockCommand();
        var root = dotnetRoot ?? Environment.GetEnvironmentVariable("DOTNET_ROOT");
        path ??= Environment.GetEnvironmentVariable("PATH");
        var env = new List<string> { Env("FLOCK_FLEET_FILE", fleetFile), Env("DOTNET_CLI_TELEMETRY_OPTOUT", "1") };
        if (!string.IsNullOrEmpty(root))
            env.Add(Env("DOTNET_ROOT", root));
        if (!string.IsNullOrEmpty(path))
            env.Add(Env("PATH", path));
        return $"""
            # flock fleet agent (docs/fleet.md). Installed by flock fleet install-agent or add-machine.
            [Unit]
            Description=flock fleet agent
            After=network-online.target

            [Service]
            ExecStart={string.Join(' ', command.Append("agent").Select(v => Quote(v, exec: true)))}
            {string.Join("\n", env)}
            # The agent restarts its own silo after being declared dead; this restarts the process if it exits.
            Restart=always
            RestartSec=5
            # SIGTERM: the agent hands its running attempts back and kills their jobs itself, then stops. Only the agent
            # is signalled (KillMode=process): warm AppHosts it started must outlive it, that is the point of them.
            KillSignal=SIGTERM
            KillMode=process
            TimeoutStopSec=90
            # A test that eats all memory gets killed; by default systemd would then stop the agent as well.
            OOMPolicy=continue

            [Install]
            WantedBy=default.target

            """;

        static string Env(string name, string value) => "Environment=" + Quote($"{name}={value}", exec: false);
    }

    /// <summary>
    /// A systemd unit value: double-quoted, <c>\</c> and <c>"</c> escaped, <c>%</c> (specifiers) doubled, and in
    /// <c>ExecStart=</c>, where systemd substitutes variables, <c>$</c> doubled too.
    /// </summary>
    public static string Quote(string value, bool exec)
    {
        var v = value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%");
        return "\"" + (exec ? v.Replace("$", "$$") : v) + "\"";
    }

    internal static IReadOnlyList<string> CurrentFlockCommand()
    {
        var process = Environment.ProcessPath ?? "flock";
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        // `dotnet Flock.dll ...`: the process is dotnet itself.
        return Path.GetFileNameWithoutExtension(process) == "dotnet" && !string.IsNullOrEmpty(entry) ? [process, entry] : [process];
    }

    public static async Task<int> InstallAgentAsync(string? fleetFile, bool start, bool print, TextWriter stdout, TextWriter log, CancellationToken ct,
        int? slots = null, bool? transient = null)
    {
        fleetFile = Path.GetFullPath(fleetFile ?? FleetConfig.DefaultPath);
        if (slots < 1)
        {
            log.WriteLine("flock: --slots must be at least 1");
            return ExitCodes.Usage;
        }
        FleetConfig cfg;
        try
        {
            cfg = FleetConfig.Load(fleetFile);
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
        // Nobody chose them for this machine yet.
        if (slots is null && !HasSlots(await File.ReadAllTextAsync(fleetFile, ct)))
            slots = Hosts.ImplicitLocal().Slots;
        if ((slots is not null && slots != cfg.Slots) || (transient is not null && transient != cfg.Transient))
        {
            AtomicFile.Write(fleetFile, WithSettings(await File.ReadAllTextAsync(fleetFile, ct), slots, transient));
            stdout.WriteLine($"{fleetFile}: {Scheduler.Plural(slots ?? cfg.Slots, "slot")}{(transient ?? cfg.Transient ? ", transient" : "")}");
        }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "flock-agent.service");
        await File.WriteAllTextAsync(path, unit, ct);
        stdout.WriteLine($"wrote {path}");
        try
        {
            var reload = await Systemctl(["--user", "daemon-reload"], ct);
            if (reload.ExitCode != 0)
            {
                log.WriteLine($"flock: systemctl --user daemon-reload failed: {reload.StandardError.Trim()} (is there a systemd user manager?)");
                return ExitCodes.Failed;
            }
            if (start)
            {
                // restart, not just enable --now: a unit that is already running must pick up the new file and build.
                var enable = await Systemctl(["--user", "enable", "flock-agent.service"], ct);
                var restart = enable.ExitCode == 0 ? await Systemctl(["--user", "restart", "flock-agent.service"], ct) : enable;
                if (restart.ExitCode != 0)
                {
                    log.WriteLine($"flock: systemctl failed: {restart.StandardError.Trim()}");
                    return ExitCodes.Failed;
                }
                stdout.WriteLine("flock-agent.service enabled and (re)started (logs: journalctl --user -u flock-agent -f)");
            }
            else
            {
                stdout.WriteLine("start it with: systemctl --user enable flock-agent && systemctl --user restart flock-agent");
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            log.WriteLine("flock: systemctl not found; this machine has no systemd. Run `flock agent` from your init system instead.");
            return ExitCodes.Failed;
        }
        AddMachine.PrintRootSteps(stdout, cfg.Name ?? "this machine", await OwnRootStepsAsync(cfg, ct));
        return ExitCodes.Passed;
    }

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static bool HasSlots(string json) => JsonNode.Parse(json, documentOptions: Lenient)?["slots"] is not null;

    /// <summary>A fleet.json with other slots or another transient; everything else stays (comments go).</summary>
    public static string WithSettings(string json, int? slots, bool? transient)
    {
        var cfg = JsonNode.Parse(json, documentOptions: Lenient)!.AsObject();
        if (slots is not null)
            cfg["slots"] = slots;
        if (transient is not null)
            cfg["transient"] = transient;
        return cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>What this machine needs as root to run an agent: what add-machine prints for the others.</summary>
    private static async Task<IReadOnlyList<RootStep>> OwnRootStepsAsync(FleetConfig cfg, CancellationToken ct)
    {
        var here = new Remote(new HostConfig(cfg.Name ?? "local", null, 1));
        var steps = new List<RootStep>();
        if (await HostSetup.InventoryAsync(here, HostSetup.InstallDir, ct) is { Ok: true } inventory)
            steps.AddRange(HostSetup.DockerSteps(HostSetup.ParseInventory(inventory.StdOut)));
        if (await here.RunScriptAsync(AddMachine.ProbeScript(here), ct) is { Ok: true } probe)
        {
            var p = MachineProbe.Parse(probe.StdOut);
            steps.AddRange(AddMachine.RootStepsFor(p, cfg.SiloPort, cfg.GatewayPort, firewall: true));
            AddMachine.AddGroupRestart(steps, p);
        }
        return steps;
    }

    /// <summary>True when this machine's agent unit is running.</summary>
    internal static async Task<bool> AgentRunsAsync(CancellationToken ct)
    {
        try { return (await Systemctl(["--user", "is-active", "--quiet", "flock-agent.service"], ct)).ExitCode == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Restarts this machine's agent unit; null when it worked, else why not.</summary>
    internal static async Task<string?> RestartAgentAsync(CancellationToken ct)
    {
        try
        {
            var r = await Systemctl(["--user", "restart", "flock-agent.service"], ct);
            return r.ExitCode == 0 ? null : r.StandardError.Trim();
        }
        catch (System.ComponentModel.Win32Exception) { return "no systemctl here"; }
    }

    private static Task<CliWrap.Buffered.BufferedCommandResult> Systemctl(string[] args, CancellationToken ct) =>
        CliWrap.Buffered.BufferedCommandExtensions.ExecuteBufferedAsync(
            CliWrap.Cli.Wrap("systemctl").WithArguments(args).WithValidation(CliWrap.CommandResultValidation.None), ct);

    internal sealed class Client(IHost host, FleetConfig config, FleetTls tls) : IAsyncDisposable
    {
        public IGrainFactory Grains => host.Services.GetRequiredService<IClusterClient>();
        public FleetConfig Config => config;

        public async ValueTask DisposeAsync()
        {
            try { await host.StopAsync(TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
            host.Dispose();
            tls.Dispose();
        }
    }

    internal static async Task<Client?> ClientAsync(string? fleetFile, TextWriter log, CancellationToken ct)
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
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
        builder.UseOrleansClient(c => cfg.ConfigureClient(c, tls));
        var host = builder.Build();
        try
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(20));
            await host.StartAsync(attempt.Token);
        }
        catch (Exception ex)
        {
            // Disposed on every failure, a cancelled caller included: a long-lived flock ui connects again and again.
            host.Dispose();
            tls.Dispose();
            if (ct.IsCancellationRequested)
                throw;
            var why = ex is OperationCanceledException ? "no gateway of this fleet protocol answered within 20 s" : AgentCommand.FirstLine(ex).Split(" - Last Connection Exception")[0];
            log.WriteLine($"flock: cannot connect to fleet {cfg.ClusterId} via {cfg.Redis}: {why}");
            return null;
        }
        return new Client(host, cfg, tls);
    }
}
