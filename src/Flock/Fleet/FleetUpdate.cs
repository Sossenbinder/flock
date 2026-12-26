using System.Diagnostics;
using System.Text.Json;
using Orleans;

namespace Flock.Fleet;

/// <summary>A machine <c>flock fleet add-machine</c> set up from this one: what it takes to do it again.</summary>
/// <param name="Mac">Its network interface's MAC address, for <c>flock fleet wake</c> (Wake-on-LAN).</param>
/// <param name="Broadcast">The broadcast address of its network, where the wake packet goes.</param>
/// <param name="Slots">As last set from here, for the size of the shards; its own fleet.json decides how many it runs.</param>
public sealed record RegisteredMachine(string Name, string Ssh, IReadOnlyList<string>? Sans = null, string? Repo = null,
    string? Mac = null, string? Broadcast = null, int? Slots = null);

/// <summary>
/// <c>machines.json</c> next to this machine's fleet.json: every machine add-machine set up from here. The machines'
/// own settings (slots, ports, transient, store) stay in their fleet.json, which add-machine keeps.
/// </summary>
public static class MachineRegistry
{
    public const string FileName = "machines.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathFor(string? fleetFile) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fleetFile ?? FleetConfig.DefaultPath))!, FileName);

    public static IReadOnlyList<RegisteredMachine> Load(string? fleetFile)
    {
        var path = PathFor(fleetFile);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<RegisteredMachine>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException ex)
        {
            throw new FleetConfigException($"{path} is not valid JSON: {ex.Message}");
        }
    }

    /// <summary>Machines are updated in parallel, and each records itself.</summary>
    private static readonly Lock Gate = new();

    /// <summary>Forgets the machine; false when it was not there.</summary>
    public static bool Remove(string? fleetFile, string name)
    {
        lock (Gate)
        {
            var list = Load(fleetFile).ToList();
            if (list.RemoveAll(x => x.Name == name) == 0)
                return false;
            Write(fleetFile, list);
            return true;
        }
    }

    /// <summary>Adds the machine, or replaces the entry of that name (keeping a repo it had when none is given).</summary>
    public static void Upsert(string? fleetFile, RegisteredMachine m)
    {
        lock (Gate)
        {
            var list = Load(fleetFile).ToList();
            var old = list.FirstOrDefault(x => x.Name == m.Name);
            list.RemoveAll(x => x.Name == m.Name);
            list.Add(m with
            {
                Repo = m.Repo ?? old?.Repo, Sans = m.Sans is { Count: > 0 } ? m.Sans : old?.Sans, Mac = m.Mac ?? old?.Mac, Broadcast = m.Broadcast ?? old?.Broadcast,
                Slots = m.Slots ?? old?.Slots,
            });
            Write(fleetFile, list);
        }
    }

    private static void Write(string? fleetFile, List<RegisteredMachine> list)
    {
        var path = PathFor(fleetFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.Write(path, JsonSerializer.Serialize(list.OrderBy(x => x.Name, StringComparer.Ordinal), Json) + "\n");
    }
}

/// <summary>
/// Brings registered machines to this flock build: <c>flock fleet update</c>, and <c>flock test</c> before a fleet run
/// for the agents it finds on another build or protocol. Each update is add-machine again (6 s when nothing but flock
/// changed); a machine that is off is left for next time.
/// </summary>
public static class FleetUpdate
{
    public sealed record Outcome(string Name, bool Ok, bool Unreachable, double Seconds, string? Problem);

    /// <summary>
    /// Which machines run another build or protocol than this flock, among the online ones (an agent from before builds
    /// were reported counts as another build).
    /// </summary>
    public static IReadOnlyList<string> Stale(IEnumerable<MachineView> machines, IEnumerable<MemberInfo> members, DateTimeOffset now) =>
        machines.Where(m => m.Online && m.Status.Build != FleetProtocol.FlockBuild).Select(m => m.Status.Name)
            .Concat(members.Where(m => m.Live(now) && m.Protocol != FleetProtocol.Version).Select(m => m.SiloName))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    public static async Task<IReadOnlyList<Outcome>> UpdateAsync(IReadOnlyList<RegisteredMachine> machines, string? fleetFile, string? caDir,
        int joinWaitSeconds, Action<RegisteredMachine, string> line, CancellationToken ct) =>
        await Task.WhenAll(machines.Select(async m =>
        {
            var sw = Stopwatch.StartNew();
            var output = new LineWriter(l => line(m, l));
            int code;
            try
            {
                // A repository that is gone (a deleted worktree) must not keep the machine on its old build.
                var repo = m.Repo is { } r && Directory.Exists(r) ? r : null;
                if (m.Repo is not null && repo is null)
                    output.WriteLine($"[{m.Name}] {m.Repo} is gone; updating without it");
                code = await AddMachine.RunAsync(new AddMachineOptions(m.Name, m.Ssh, m.Sans ?? [], CaDir: caDir, FleetFile: fleetFile,
                    JoinWaitSeconds: joinWaitSeconds, Repo: repo), output, output, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                output.WriteLine($"flock: {ex.GetType().Name}: {ex.Message}");
                code = ExitCodes.Failed;
            }
            output.Flush();
            var unreachable = output.Lines.Any(l => l.StartsWith($"flock: cannot reach {m.Ssh}", StringComparison.Ordinal));
            return new Outcome(m.Name, code == ExitCodes.Passed, unreachable, sw.Elapsed.TotalSeconds,
                code == ExitCodes.Passed ? null : output.Lines.LastOrDefault(l => l.StartsWith("flock: ", StringComparison.Ordinal)) ?? "failed");
        }));

    /// <summary>
    /// Before a fleet run: the registered machines that are online on another build or protocol, updated in parallel. Never
    /// fails the run; a machine that could not be updated is said and left as it is.
    /// </summary>
    public static async Task BeforeRunAsync(FleetConfig cfg, FleetTls tls, string? fleetFile, Action<string> log, CancellationToken ct)
    {
        IReadOnlyList<RegisteredMachine> registry;
        try { registry = MachineRegistry.Load(fleetFile); }
        catch (FleetConfigException ex) { log($"warning: {ex.Message}"); return; }
        if (await OnlineAsync(cfg, tls, fleetFile, log, ct) is not { } online)
            return;
        var (machines, members) = online;
        var stale = Stale(machines, members, DateTimeOffset.UtcNow).ToHashSet(StringComparer.Ordinal);
        // A machine busy with a run (another client's, on its own build) keeps going: restarting it would cost that run its
        // shards, and two clients on different builds would flip it back and forth. It is updated when it is idle.
        var busy = Busy(machines);
        foreach (var name in stale.Where(busy.Contains).Order(StringComparer.Ordinal))
            log($"[{name}] runs another flock build but is busy with a run; not updated now (flock fleet update once it is idle)");
        stale.ExceptWith(busy);
        var own = cfg.Name ?? tls.Name;
        if (stale.Contains(own) && registry.All(m => m.Name != own))
        {
            await RestartOwnAgentAsync(own, cfg, tls, fleetFile, log, ct);
            stale.Remove(own);
        }
        foreach (var name in stale.Where(n => registry.All(m => m.Name != n)).Order(StringComparer.Ordinal))
            log($"[{name}] runs another flock build and was not set up from this machine; update it where it was");
        var todo = registry.Where(m => stale.Contains(m.Name)).ToList();
        if (todo.Count == 0)
            return;
        if (!File.Exists(Path.Combine(FleetCommand.DefaultCaDir, FleetCerts.CaKey)))
        {
            log($"{string.Join(", ", todo.Select(m => m.Name))}: another flock build; not updated, because the fleet's CA is not in {FleetCommand.DefaultCaDir} (flock fleet update --dir <CA directory>)");
            return;
        }
        log($"updating {string.Join(", ", todo.Select(m => m.Name))} to this flock build ({FleetProtocol.FlockVersion}, {FleetProtocol.FlockBuild}); flock fleet update does the same");
        var outcomes = await UpdateAsync(todo, fleetFile, null, 60, (_, _) => { }, ct);
        foreach (var o in outcomes)
            log(o.Ok ? $"[{o.Name}] updated in {o.Seconds:0} s" : $"[{o.Name}] not updated: {o.Problem}");
    }

    /// <summary>
    /// This machine's own agent (<c>flock fleet install-agent --start</c>) on an older build: its unit starts the installed
    /// flock, which is this one by now, so a restart is the update.
    /// </summary>
    private static async Task RestartOwnAgentAsync(string name, FleetConfig cfg, FleetTls tls, string? fleetFile, Action<string> log, CancellationToken ct)
    {
        var unit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user", "flock-agent.service");
        const string byHand = "flock fleet install-agent --start";
        var text = File.Exists(unit) ? await File.ReadAllTextAsync(unit, ct) : "";
        // The unit may also run an agent of another fleet (--fleet-file).
        if (!text.Contains(FleetCommand.CurrentFlockCommand()[^1], StringComparison.Ordinal)
            || !text.Contains(FleetCommand.Quote($"FLOCK_FLEET_FILE={Path.GetFullPath(fleetFile ?? FleetConfig.DefaultPath)}", exec: false), StringComparison.Ordinal))
        {
            log($"[{name}] this machine's own agent runs another flock build; {byHand} updates it");
            return;
        }
        log($"[{name}] restarting this machine's own agent on the new build");
        if (await FleetCommand.RestartAgentAsync(ct) is { } problem)
        {
            log($"[{name}] could not restart it ({problem}); {byHand} does it");
            return;
        }
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(40))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            if (await OnlineAsync(cfg, tls, fleetFile, _ => { }, ct) is { } online && Current(online.Machines).Contains(name))
            {
                log($"[{name}] updated in {sw.Elapsed.TotalSeconds:0} s");
                return;
            }
        }
        log($"[{name}] restarted, but it is not back in the fleet yet (journalctl --user -u flock-agent)");
    }

    /// <summary>
    /// <c>flock fleet remove-machine</c>: stops its agent for good and forgets it. A machine that cannot be reached is only
    /// forgotten; its certificate stays valid until it expires, there is no revocation list.
    /// </summary>
    public static async Task<int> RemoveAsync(string? fleetFile, string name, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        RegisteredMachine? m;
        try { m = MachineRegistry.Load(fleetFile).FirstOrDefault(x => x.Name == name); }
        catch (FleetConfigException ex) { log.WriteLine($"flock: {ex.Message}"); return ExitCodes.Usage; }
        if (m is null)
        {
            log.WriteLine($"flock: {name} is not in {MachineRegistry.PathFor(fleetFile)}");
            return ExitCodes.Usage;
        }
        var remote = new Remote(new HostConfig(m.Name, m.Ssh, 1));
        var r = await remote.RunScriptAsync(remote.NewScript().Line("""
            systemctl --user disable --now flock-agent.service >/dev/null 2>&1
            rm -f "$HOME/.config/systemd/user/flock-agent.service"; systemctl --user daemon-reload >/dev/null 2>&1
            s="$HOME/.local/state/flock/agent.pid"
            if [ -s "$s" ] && grep -qa Flock.dll "/proc/$(cat "$s")/cmdline" 2>/dev/null; then kill "$(cat "$s")"; fi
            # Added again later, it takes shards.
            h="$(sed -n 's/.*"flockHome": *"\([^"]*\)".*/\1/p' "$HOME/.config/flock/fleet.json" 2>/dev/null)"
            h="${h:-~/.flock}"; rm -f "${h/#\~/$HOME}/drained"
            # The machine with the CA runs flock test with these: only its agent goes.
            [ -e "$HOME/.config/flock/fleet-ca/ca.key" ] || rm -rf "$HOME/.config/flock/fleet" "$HOME/.config/flock/fleet.json"
            rm -f "$s"
            """), ct);
        MachineRegistry.Remove(fleetFile, name);
        if (r.Ok)
            stdout.WriteLine($"{name}: agent stopped, its certificate and fleet.json deleted there, and forgotten here. Left there: ~/.flock (worktrees, caches), ~/.local/share/flock, ~/.dotnet");
        else
            stdout.WriteLine($"{name}: forgotten here, but not reachable ({r.ErrorText.Split('\n')[0]}): its agent, if it still runs, stays in the fleet. There: systemctl --user disable --now flock-agent, and delete ~/.config/flock/fleet");
        return ExitCodes.Passed;
    }

    /// <summary>The machines (with their build) and membership rows the store knows of, or null when it cannot be read.</summary>
    internal static async Task<(MachineView[] Machines, IReadOnlyList<MemberInfo> Members)?> OnlineAsync(FleetConfig cfg, FleetTls tls,
        string? fleetFile, Action<string> log, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        FleetDiagnostics.Report report;
        try { report = await FleetDiagnostics.ReadAsync(cfg, tls, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (report.StoreProblem is not null)
            return null;
        MachineView[] machines = [];
        if (report.Members.Any(m => m.Live(now) && m.Protocol == FleetProtocol.Version))
        {
            await using var c = await FleetCommand.ClientAsync(fleetFile, TextWriter.Null, ct);
            if (c is not null)
            {
                try { machines = await c.Grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log($"warning: cannot list the fleet's machines to check their flock build: {ex.Message}"); }
            }
        }
        return (machines, report.Members);
    }

    public static IReadOnlySet<string> Busy(IEnumerable<MachineView> machines) =>
        machines.Where(m => m.Online && (m.Status.BusySlots > 0 || m.Status.Runs.Length > 0)).Select(m => m.Status.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Online machines that run exactly this build: nothing to do there (and a restart would cost their running shards).</summary>
    public static IReadOnlySet<string> Current(IEnumerable<MachineView> machines) =>
        machines.Where(m => m.Online && m.Status.Build == FleetProtocol.FlockBuild).Select(m => m.Status.Name).ToHashSet(StringComparer.Ordinal);

    public static async Task<int> CommandAsync(string? fleetFile, IReadOnlyList<string> names, string? caDir, int joinWaitSeconds,
        TextWriter stdout, TextWriter log, CancellationToken ct, bool force = false)
    {
        IReadOnlyList<RegisteredMachine> registry;
        try { registry = MachineRegistry.Load(fleetFile); }
        catch (FleetConfigException ex) { log.WriteLine($"flock: {ex.Message}"); return ExitCodes.Usage; }
        if (registry.Count == 0)
        {
            log.WriteLine($"flock: no machines in {MachineRegistry.PathFor(fleetFile)}; flock fleet add-machine records each machine it sets up there");
            return ExitCodes.Usage;
        }
        var unknown = names.Where(n => registry.All(m => m.Name != n)).ToList();
        if (unknown.Count > 0)
        {
            log.WriteLine($"flock: not in {MachineRegistry.PathFor(fleetFile)}: {string.Join(", ", unknown)} (known: {string.Join(", ", registry.Select(m => m.Name))})");
            return ExitCodes.Usage;
        }
        var todo = names.Count == 0 ? registry : registry.Where(m => names.Contains(m.Name)).ToList();
        if (!force)
        {
            IReadOnlySet<string> current = new HashSet<string>();
            try
            {
                var cfg = FleetConfig.Load(fleetFile);
                using var tls = FleetTls.Load(cfg.TlsDir);
                if (await OnlineAsync(cfg, tls, fleetFile, l => log.WriteLine(l), ct) is { } online)
                    current = Current(online.Machines);
            }
            catch (Exception ex) when (ex is FleetConfigException or FleetCertException) { /* add-machine says it */ }
            foreach (var m in todo.Where(m => current.Contains(m.Name)))
                stdout.WriteLine($"{m.Name}: online on this build already ({FleetProtocol.FlockBuild}); --force sets it up again");
            todo = todo.Where(m => !current.Contains(m.Name)).ToList();
            if (todo.Count == 0)
                return ExitCodes.Passed;
        }
        var gate = new object();
        var outcomes = await UpdateAsync(todo, fleetFile, caDir, joinWaitSeconds, (m, l) =>
        {
            lock (gate)
                stdout.WriteLine(l.StartsWith('[') ? l : $"[{m.Name}] {l}");
        }, ct);
        stdout.WriteLine();
        foreach (var o in outcomes)
            stdout.WriteLine(o.Ok ? $"{o.Name}: up to date ({o.Seconds:0} s)"
                : o.Unreachable ? $"{o.Name}: unreachable, left for later (flock test updates it once it is online)"
                : $"{o.Name}: FAILED: {o.Problem}");
        return outcomes.All(o => o.Ok || o.Unreachable) ? ExitCodes.Passed : ExitCodes.Failed;
    }

    /// <summary>A TextWriter that hands out whole lines (add-machine writes its steps line by line, from one task).</summary>
    private sealed class LineWriter(Action<string> onLine) : TextWriter
    {
        private readonly System.Text.StringBuilder _current = new();
        public List<string> Lines { get; } = [];
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_current)
            {
                if (value == '\n')
                    Emit();
                else
                    _current.Append(value);
            }
        }

        public override void Flush()
        {
            lock (_current)
                if (_current.Length > 0)
                    Emit();
        }

        private void Emit()
        {
            var l = _current.ToString().TrimEnd('\r');
            _current.Clear();
            Lines.Add(l);
            onLine(l);
        }
    }
}
