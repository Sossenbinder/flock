using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;

namespace Flock.Fleet;

/// <summary>
/// <c>flock fleet doctor</c>: every machine in machines.json checked from here, read-only, with the exact fix for each
/// problem (root ones as commands, and per machine as one <c>ssh -t</c> line). It reuses what add-machine, hosts setup
/// and the diagnostics already look at: the store, SSH, the agent (online, protocol, build), .NET for the repository
/// here, the tools its .flock.json requires, Docker, linger, the agent's ports from here, free disk and the clock.
/// </summary>
public static class FleetDoctor
{
    /// <summary>One finding. <paramref name="Fix"/> is what to run; <paramref name="Root"/> marks a command that needs root there.</summary>
    public sealed record Check(string Item, bool Ok, string Detail, string? Fix = null, bool Root = false);

    public const long MinFreeDiskMb = 10 * 1024;
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(2);

    /// <summary>Free disk under $HOME (KB) and the machine's clock, printed by the extra probe.</summary>
    internal const string ExtraScript = """
        echo "diskfree_kb=$(df -Pk "$HOME" 2>/dev/null | awk 'NR==2{print $4}')"
        echo "now=$(date +%s.%N)"
        """;

    /// <summary>One machine's findings; <paramref name="RootOneLiner"/> runs all of its root fixes in one <c>ssh -t</c>.</summary>
    public sealed record MachineReport(string Name, string Ssh, IReadOnlyList<Check> Checks, string? RootOneLiner);

    /// <summary>Everything <c>flock fleet doctor</c> found (also what <c>flock ui</c> shows).</summary>
    /// <param name="Repository">What the repository the checks used needs, or why there was none.</param>
    /// <param name="Empty">Set when machines.json lists no machine: what to do instead.</param>
    public sealed record Report(string Header, Check Store, string Repository, IReadOnlyList<MachineReport> Machines, string? Empty)
    {
        public int Problems => (Store.Ok ? 0 : 1) + Machines.Sum(m => m.Checks.Count(c => !c.Ok));
    }

    /// <summary>A fleet.json, certificate or machine name problem: a usage error, before anything is checked.</summary>
    public sealed class DoctorException(string message) : Exception(message);

    public static async Task<int> RunAsync(string? fleetFile, IReadOnlyList<string> names, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        Report report;
        try
        {
            // The store's line comes first, before the (slower) SSH checks of the machines.
            report = await CheckAsync(fleetFile, names, Environment.CurrentDirectory, ct, (header, store) =>
            {
                stdout.WriteLine(header);
                Print(stdout, [store]);
            });
        }
        catch (DoctorException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }

        if (report.Empty is { } empty)
        {
            stdout.WriteLine(empty);
            return report.Store.Ok ? ExitCodes.Passed : ExitCodes.Failed;
        }
        stdout.WriteLine(report.Repository);
        foreach (var m in report.Machines)
        {
            stdout.WriteLine();
            stdout.WriteLine(m.Name);
            Print(stdout, m.Checks);
            if (m.RootOneLiner is { } line && m.Checks.Count(c => !c.Ok && c.Root && c.Fix is not null) > 1)
                stdout.WriteLine($"  all root fixes on {m.Name} at once: {line}");
        }
        var problems = report.Problems;
        stdout.WriteLine();
        stdout.WriteLine(problems == 0 ? "all good" : $"{Scheduler.Plural(problems, "problem")}; the fixes are above");
        return problems == 0 ? ExitCodes.Passed : ExitCodes.Failed;
    }

    /// <summary>
    /// Checks the store and the machines of machines.json (all, or <paramref name="names"/>), read-only. .NET and tools
    /// are checked for the repository at <paramref name="repoDir"/> when it is one, else for flock itself.
    /// </summary>
    /// <param name="storeChecked">Called with the header and the store's check as soon as they are known.</param>
    public static async Task<Report> CheckAsync(string? fleetFile, IReadOnlyList<string> names, string? repoDir, CancellationToken ct,
        Action<string, Check>? storeChecked = null)
    {
        FleetConfig cfg;
        FleetTls tls;
        IReadOnlyList<RegisteredMachine> registry;
        try
        {
            cfg = FleetConfig.Load(fleetFile);
            tls = FleetTls.Load(cfg.TlsDir);
            registry = MachineRegistry.Load(fleetFile);
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException)
        {
            throw new DoctorException(ex.Message);
        }
        using var _ = tls;
        var unknown = names.Where(n => registry.All(m => m.Name != n)).ToList();
        if (unknown.Count > 0)
            throw new DoctorException($"not in {MachineRegistry.PathFor(fleetFile)}: {string.Join(", ", unknown)}");
        var todo = names.Count == 0 ? registry : registry.Where(m => names.Contains(m.Name)).ToList();

        // The store first: without it nothing else works.
        var report = await FleetDiagnostics.ReadAsync(cfg, tls, ct);
        var store = report.StoreProblem is { } sp
            ? new Check("store", false, $"{sp}: {cfg.Redis}", "flock fleet init --store-ssh <user@server> (starts Redis there again)")
            : StoreCheck(cfg.Redis, report.StoreCertificateEnd, tls.Node.NotAfter, DateTimeOffset.UtcNow);
        var header = $"fleet {cfg.ClusterId} (this flock: {FleetProtocol.FlockVersion}, build {FleetProtocol.FlockBuild}, protocol {FleetProtocol.Version})";
        storeChecked?.Invoke(header, store);
        if (todo.Count == 0)
            return new Report(header, store, "", [],
                $"no machines in {MachineRegistry.PathFor(fleetFile)}; flock fleet add-machine records each machine it sets up");

        MachineView[] views = [];
        if (report.StoreProblem is null && await FleetUpdate.OnlineAsync(cfg, tls, fleetFile, _ => { }, ct) is { } online)
            views = online.Machines;

        // What the repository needs, when the checks run inside one.
        SetupRequirements? req = null;
        IReadOnlyList<string> requires = [];
        string? repoRoot = null;
        string repository;
        try
        {
            repoRoot = await Git.TopLevelAsync(repoDir ?? Environment.CurrentDirectory, ct);
            var head = (await Snapshot.CreateAsync(repoRoot, ct)).Commit;
            var plan = (await AutoPlan.CreateAsync(repoRoot, head, _ => { }, ct)).Plan;
            req = await HostSetup.DiscoverAsync(repoRoot, plan, null, ct);
            requires = plan.Shards.SelectMany(s => s.Requires ?? []).Distinct(StringComparer.Ordinal).ToList();
            repository = $"repository {Path.GetFileName(repoRoot)}: needs {req.DescribeSdk()}" +
                         (requires.Count > 0 ? $"; tools {string.Join(", ", requires)}" : "");
        }
        catch (Exception ex) when (ex is GitException or PlanException)
        {
            repository = "not inside a repository with test projects: .NET and tools are checked for flock itself only";
        }

        var results = await Task.WhenAll(todo.Select(m => CheckMachineAsync(m, cfg, views, report.Members, req ?? AddMachine.FlockRequirements,
            requires, repoRoot, ct)));
        var machines = todo.Zip(results).Select(x =>
        {
            var root = x.Second.Where(c => !c.Ok && c.Root && c.Fix is not null).Select(c => new RootStep(c.Item, c.Fix!)).ToList();
            return new MachineReport(x.First.Name, x.First.Ssh, x.Second, AddMachine.RootOneLiner(x.First.Ssh, root));
        }).ToList();
        return new Report(header, store, repository, machines, null);
    }

    /// <summary>The store answered; its certificate and this machine's own are renewed by <c>flock fleet init</c> only.</summary>
    public static Check StoreCheck(string address, DateTimeOffset? storeEnd, DateTimeOffset ownEnd, DateTimeOffset now)
    {
        var ending = new[] { (Whose: "its certificate", End: storeEnd ?? DateTimeOffset.MaxValue), (Whose: "this machine's certificate", End: ownEnd) }
            .Where(c => c.End - now <= TimeSpan.FromDays(30)).Select(c => $"{c.Whose} expires on {c.End:yyyy-MM-dd}").ToList();
        return ending.Count > 0
            ? new Check("store", false, $"answers at {address}, but {string.Join(" and ", ending)}", "flock fleet init --store-ssh <user@server> (renews both)")
            : new Check("store", true, $"answers at {address}; certificates valid until {(storeEnd is { } s && s < ownEnd ? s : ownEnd):yyyy-MM-dd}");
    }

    private static void Print(TextWriter stdout, IEnumerable<Check> checks)
    {
        foreach (var c in checks)
        {
            stdout.WriteLine($"  {(c.Ok ? "ok  " : "FAIL")} {c.Item}: {c.Detail}");
            if (!c.Ok && c.Fix is not null)
                stdout.WriteLine($"       fix{(c.Root ? " (root, there)" : "")}: {c.Fix}");
        }
    }

    private static async Task<IReadOnlyList<Check>> CheckMachineAsync(RegisteredMachine m, FleetConfig cfg, MachineView[] views,
        IReadOnlyList<MemberInfo> members, SetupRequirements req, IReadOnlyList<string> requires, string? repoRoot, CancellationToken ct)
    {
        var checks = new List<Check>();
        var host = new HostConfig(m.Name, m.Ssh, 1);
        var remote = new Remote(host);
        var sent = DateTimeOffset.UtcNow;
        var probeRun = await remote.RunScriptAsync(AddMachine.ProbeScript(remote), ct, Remote.ProbeConnectTimeoutSeconds);
        if (!probeRun.Ok)
        {
            var (problem, commands) = HostSetup.UnreachableHelp(host, probeRun.ErrorText, $"flock fleet add-machine {m.Name} --ssh {m.Ssh}");
            checks.Add(new Check("ssh", false, $"{m.Ssh}: {problem}", commands.Count > 0 ? string.Join("; ", commands.Select(c => c.Command)) : null));
            return checks;
        }
        checks.Add(new Check("ssh", true, m.Ssh));
        var probe = MachineProbe.Parse(probeRun.StdOut);
        Dictionary<string, JsonElement>? remoteCfg = null;
        try { remoteCfg = probe.FleetJson is { } fj ? Bootstrap.ReadJsonObject(fj) : null; }
        catch (JsonException ex)
        {
            checks.Add(new Check("fleet.json", false, $"{AddMachine.RemoteFleetFile} there is not valid JSON ({ex.Message}); its ports below are the defaults",
                $"flock fleet add-machine {m.Name} --ssh {m.Ssh} (writes it again, keeping what it can read)"));
        }
        if (probe.FleetJson is null)
            checks.Add(new Check("fleet.json", false, $"no {AddMachine.RemoteFleetFile} there", $"flock fleet add-machine {m.Name} --ssh {m.Ssh}"));
        var set = MachineSettings.Resolve(new AddMachineOptions(m.Name, m.Ssh, m.Sans ?? []), cfg, remoteCfg);
        var update = $"flock fleet update {m.Name}";
        var addAgain = $"flock fleet add-machine {m.Name} --ssh {m.Ssh}" + (repoRoot is not null ? $" --repo {repoRoot}" : "");

        // The agent: online, and on this flock's protocol and build.
        var now = DateTimeOffset.UtcNow;
        var view = views.FirstOrDefault(v => v.Status.Name == m.Name && v.Online);
        var other = members.FirstOrDefault(x => x.SiloName == m.Name && x.Live(now) && x.Protocol != FleetProtocol.Version);
        if (view is not null)
            checks.Add(view.Status.Build == FleetProtocol.FlockBuild
                ? new Check("agent", true, $"online, this build ({view.Status.Version})")
                : new Check("agent", false, $"online on another build ({view.Status.Version}, {view.Status.Build ?? "unknown"})", update));
        else if (other is not null)
            checks.Add(new Check("agent", false, $"online on fleet protocol {other.Protocol}, not {FleetProtocol.Version}", update));
        else
            checks.Add(new Check("agent", false, "not online" + (probe.UserSystemd ? " (journalctl --user -u flock-agent there says why)" : " (~/.local/state/flock/agent.log there says why)"),
                $"{update} (starts it again)"));

        // Certificates last two years; add-machine issues a new one in the last 30 days.
        if (probe.NodeCert is { } pem && CertificateEnd(pem) is { } end)
            checks.Add(end - now > TimeSpan.FromDays(30)
                ? new Check("certificate", true, $"valid until {end:yyyy-MM-dd}")
                : new Check("certificate", false, end < now ? $"expired on {end:yyyy-MM-dd}" : $"expires on {end:yyyy-MM-dd}", $"{update} --force (issues a new one)"));

        // .NET, Docker and the rest from the read-only inventory hosts setup uses.
        var invRun = await HostSetup.InventoryAsync(remote, HostSetup.InstallDir, ct);
        if (invRun.Ok)
        {
            var inv = HostSetup.ParseInventory(invRun.StdOut);
            var dotnet = HostSetup.Satisfies(inv.Current, req) ? inv.Current : HostSetup.Satisfies(inv.Home, req) ? inv.Home : null;
            checks.Add(dotnet is not null
                ? new Check(".NET", true, $"{dotnet.Path} has {req.DescribeSdk()}")
                : new Check(".NET", false, $"no dotnet there has {req.DescribeSdk()}", addAgain));
            checks.Add(inv.Docker == "ok"
                ? view is { Status.Docker: false }
                    // A new SSH session has the docker group, the systemd user manager that runs the agent does not yet.
                    ? new Check("docker", false, "usable over SSH, but the agent has no access to it", AddMachine.StaleGroupsStep(probe).Command, Root: !probe.Graphical)
                    : new Check("docker", true, "usable")
                : inv.Docker == "missing" && !req.Docker ? new Check("docker", true, "not installed; this repository's tests do not seem to need it")
                : new Check("docker", false, inv.Docker,
                    HostSetup.DockerSteps(inv) is { Count: > 0 } steps ? string.Join(" && ", steps.Select(c => c.Command)) : "sudo systemctl restart docker.service", Root: true));
            if (requires.Count > 0)
            {
                var (missing, problem) = await MissingTools.FindAsync(remote, requires, ct);
                if (missing is null)
                    checks.Add(new Check("tools", false, $"could not check them: {problem}"));
                else checks.Add(missing.OwnersPart.Length == 0
                    ? new Check("tools", true, missing.Browsers.Length == 0 ? string.Join(", ", requires) : $"{string.Join(", ", missing.Browsers)}: the agent installs it at its first run")
                    : new Check("tools", false, $"missing {string.Join(", ", missing.OwnersPart)}; it gets no shard that needs them",
                        missing.InstallSteps(inv.PackageManager) is { Count: > 0 } install ? string.Join(" && ", install.Select(s => s.Command)) : "see the repository's own setup",
                        Root: missing.Commands.Length + missing.Libraries.Length > 0));
            }
        }
        else
            checks.Add(new Check(".NET", false, $"could not read what is installed: {invRun.ErrorText.Split('\n')[0]}"));

        // Linger keeps a systemd user unit running with nobody logged in.
        if (probe.UserSystemd)
            checks.Add(probe.Linger == true
                ? new Check("linger", true, "on")
                : new Check("linger", false, "off: the agent stops when nobody is logged in there", $"sudo loginctl enable-linger {probe.User}", Root: true));
        else
            checks.Add(new Check("linger", true, "no systemd user manager there; the agent runs detached and does not survive a reboot"));

        // The agent's ports, from here (the client needs its gateway; other agents its silo port).
        foreach (var (what, port) in new[] { ("silo port", set.SiloPort), ("gateway port", set.GatewayPort) })
        {
            var open = await CanConnectAsync(set.Advertise, port, ct);
            var fw = Bootstrap.FirewallSteps(probe.Firewall, "", [port]).FirstOrDefault()?.Command;
            checks.Add(open
                ? new Check(what, true, $"{set.Advertise}:{port} answers")
                : view is null
                    ? new Check(what, false, $"{set.Advertise}:{port} does not answer: the agent is not running" + (fw is null ? "" : ", or a firewall keeps it closed"),
                        fw ?? $"{update} (starts it again)", Root: fw is not null)
                    : new Check(what, false, $"{set.Advertise}:{port} does not answer from here although the agent runs: a firewall", fw ?? "open the port in the machine's firewall", Root: fw is not null));
        }

        // Disk and clock: the span for the clock is this one call's, nothing before it.
        sent = DateTimeOffset.UtcNow;
        var extra = await remote.RunScriptAsync(remote.NewScript().Line(ExtraScript), ct);
        var received = DateTimeOffset.UtcNow;
        var kv = extra.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.Ordinal);
        if (kv.TryGetValue("diskfree_kb", out var kb) && long.TryParse(kb, out var freeKb))
            checks.Add(freeKb / 1024 >= MinFreeDiskMb
                ? new Check("disk", true, $"{freeKb / 1024 / 1024} GB free in $HOME")
                : new Check("disk", false, $"{freeKb / 1024} MB free in $HOME (builds, mirrors and containers need more than {MinFreeDiskMb / 1024} GB)",
                    "free space there: docker system prune, or worktrees of repositories you no longer run (~/.flock/<repo>/wt-*)"));
        if (kv.TryGetValue("now", out var nowText) && double.TryParse(nowText, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch))
        {
            // The command ran somewhere between sending and receiving; the middle is the best guess, the half-span the error.
            var middle = sent + (received - sent) / 2;
            var skew = DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000)) - middle;
            var slack = (received - sent) / 2;
            checks.Add(skew.Duration() <= MaxClockSkew + slack
                ? new Check("clock", true, $"{skew.TotalSeconds:+0.0;-0.0} s from here")
                : new Check("clock", false, $"{skew.TotalSeconds:+0.0;-0.0} s from here (leases and the agents' heartbeats compare times)",
                    "sudo timedatectl set-ntp true", Root: true));
        }
        return checks;
    }

    private static DateTimeOffset? CertificateEnd(string pem)
    {
        try
        {
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
            return cert.NotAfter;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    internal static async Task<bool> CanConnectAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
