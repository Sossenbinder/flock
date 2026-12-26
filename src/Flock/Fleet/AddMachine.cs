using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

/// <param name="Name">The machine's name in the fleet (its certificate's common name).</param>
/// <param name="Ssh">How to reach it: <c>user@host</c> or <c>ssh://user@host:port</c>; keys must work without prompts.</param>
/// <param name="Sans">Extra names or addresses for its certificate (the advertise address is always added).</param>
/// <param name="Advertise">The address other machines reach it at (default: the first IP in <paramref name="Sans"/>, else the SSH host).</param>
/// <param name="Redis">The store as this machine reaches it (default: what its fleet.json says, else the CA machine's).</param>
/// <param name="Slots">Null (also for the ports and <paramref name="Transient"/>): what the machine's fleet.json says, else the default.</param>
public sealed record AddMachineOptions(
    string Name,
    string Ssh,
    IReadOnlyList<string> Sans,
    string? Advertise = null,
    int? Slots = null,
    int? SiloPort = null,
    int? GatewayPort = null,
    bool? Transient = null,
    string? Redis = null,
    string? CaDir = null,
    string? FleetFile = null,
    int JoinWaitSeconds = 90,
    string? PlanPath = null,
    string? Repo = null,
    bool Store = false,
    int StorePort = 6390);

/// <summary>What the target machine said about itself before any change.</summary>
/// <param name="NodeKey">Its node.key is there (not empty).</param>
/// <param name="KeyMatch">node.key belongs to node.crt (null: openssl is not there to tell).</param>
/// <param name="FleetJson">Its fleet.json as it is now.</param>
/// <param name="Mac">The MAC address of the interface its default route uses (for Wake-on-LAN).</param>
/// <param name="Net4">That interface's IPv4 address with prefix length (<c>192.0.2.71/24</c>), for its broadcast address.</param>
public sealed record MachineProbe(string User, bool UserSystemd, bool? Linger, string? Firewall, string? DotnetPath, string? FlockHash,
    string? NodeCert, bool NodeKey = false, bool? KeyMatch = null, string? FleetJson = null, string? Mac = null, string? Net4 = null)
{
    /// <summary>pacman, apt-get, dnf, zypper or apk.</summary>
    public string? PackageManager { get; init; }

    /// <summary>False when the ICU libraries .NET needs are not there.</summary>
    public bool? Icu { get; init; }

    public string? Uid { get; init; }

    public int DefaultSlots { get; init; } = 1;

    /// <summary>The user has a desktop session: their systemd user manager runs it, so it must not be restarted.</summary>
    public bool Graphical { get; init; }

    /// <summary>The user is in the docker group, but their systemd user manager started before that and runs its services without it.</summary>
    public bool StaleGroups { get; init; }

    public static MachineProbe Parse(string stdout)
    {
        var kv = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last()[1], StringComparer.Ordinal);
        string? Get(string k) => kv.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        return new MachineProbe(Get("user") ?? "?", Get("usersystemd") == "yes",
            Get("linger") switch { "yes" => true, "no" => false, _ => null },
            Get("firewall"), Get("dotnet"), Get("flockhash"), Decode(Get("nodecert")), Get("nodekey") == "yes",
            Get("keymatch") switch { "yes" => true, "no" => false, _ => null }, Decode(Get("fleetjson")),
            WakeOnLan.ParseMac(Get("mac")) is not null ? Get("mac")!.ToLowerInvariant() : null, Get("net4"))
        {
            PackageManager = Get("pm"), Icu = Get("icu") switch { "yes" => true, "no" => false, _ => null }, Uid = Get("uid"),
            DefaultSlots = int.TryParse(Get("cpus"), out var cpus) && double.TryParse(Get("memkb"), System.Globalization.CultureInfo.InvariantCulture, out var kb)
                ? Hosts.DefaultSlots(cpus, kb / (1 << 20)) : 1,
            Graphical = Get("graphical") == "yes", StaleGroups = Get("stalegroups") == "yes",
        };
        static string? Decode(string? b64) => b64 is null ? null : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
    }
}

/// <summary>What the machine's fleet.json gets: the options given, else what it already says, else the defaults.</summary>
public sealed record MachineSettings(string Advertise, string Redis, int Slots, int SiloPort, int GatewayPort, bool Transient)
{
    /// <param name="defaultSlots">For a machine nobody chose them for (<see cref="Hosts.DefaultSlots"/>).</param>
    /// <param name="address">The SSH host's address as this machine resolves it (null: the name as given).</param>
    public static MachineSettings Resolve(AddMachineOptions o, FleetConfig local, IReadOnlyDictionary<string, JsonElement>? remote, string? address = null,
        int defaultSlots = 1)
    {
        int? Int(string k) => remote is not null && remote.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
        bool? Bool(string k) => remote is not null && remote.TryGetValue(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
        string? Text(string k) => remote is null ? null : Bootstrap.Text(remote, k);
        return new(
            o.Advertise ?? Text("advertise") ?? o.Sans.FirstOrDefault(s => System.Net.IPAddress.TryParse(s, out _)) ?? address ?? AddMachine.SshHost(o.Ssh),
            o.Redis ?? Text("redis") ?? local.Redis,
            o.Slots ?? Int("slots") ?? defaultSlots,
            o.SiloPort ?? Int("siloPort") ?? FleetConfig.DefaultSiloPort,
            o.GatewayPort ?? Int("gatewayPort") ?? FleetConfig.DefaultGatewayPort,
            o.Transient ?? Bool("transient") ?? false);
    }
}

/// <summary>
/// <c>flock fleet add-machine</c>: run on the machine that holds the fleet CA, it turns a machine reachable over SSH into a
/// fleet agent without root: certificate, fleet.json, flock itself, the .NET SDK, and the agent as a systemd user unit.
/// What needs root (linger, firewall, docker group) is printed, not attempted. Running it again changes nothing that is
/// already right (a valid certificate is kept, an identical flock is not copied again, what its fleet.json says is kept
/// unless an option overrides it) and restarts the agent. A new flock is unpacked beside the old one while the agent
/// runs and swapped in only while it is stopped.
/// </summary>
public static partial class AddMachine
{
    public const string RemoteTlsDir = "~/.config/flock/fleet";
    public const string RemoteFleetFile = "~/.config/flock/fleet.json";
    public const string RemoteAppDir = "~/.local/share/flock/app";

    public static async Task<int> RunAsync(AddMachineOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        if (!PlanParser.SafeName().IsMatch(o.Name))
        {
            log.WriteLine($"flock: '{o.Name}' may only contain letters, digits, '.', '_' and '-'");
            return ExitCodes.Usage;
        }
        // --plan: the SDK and runtimes a repository's tests need (global.json, test projects), as flock hosts setup
        // installs them for SSH hosts; read here, before anything on the machine changes.
        SetupRequirements? planReq = null;
        string? repoFor = null;
        IReadOnlyList<string> required = [];
        if (o.Repo is not null && o.PlanPath is null)
        {
            // --repo: the plan flock test would make there (its test projects and .flock.json), for the same discovery.
            try
            {
                var repoRoot = await Git.TopLevelAsync(Path.GetFullPath(o.Repo), ct);
                var head = (await Snapshot.CreateAsync(repoRoot, ct)).Commit;
                var plan = (await AutoPlan.CreateAsync(repoRoot, head, _ => { }, ct)).Plan;
                planReq = await HostSetup.DiscoverAsync(repoRoot, plan, null, ct);
                repoFor = repoRoot;
                required = plan.Shards.SelectMany(x => x.Requires ?? []).Distinct(StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is PlanException or GitException)
            {
                log.WriteLine($"flock: --repo {o.Repo}: {ex.Message}");
                return ExitCodes.Usage;
            }
        }
        if (o.PlanPath is not null)
        {
            try
            {
                var plan = PlanParser.Load(o.PlanPath);
                var repoRoot = await Git.TopLevelAsync(Path.GetDirectoryName(Path.GetFullPath(o.PlanPath))!, ct);
                planReq = await HostSetup.DiscoverAsync(repoRoot, plan, null, ct);
                required = plan.Shards.SelectMany(x => x.Requires ?? []).Distinct(StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is PlanException or GitException)
            {
                log.WriteLine($"flock: --plan {o.PlanPath}: {ex.Message}");
                return ExitCodes.Usage;
            }
        }
        // --store: this machine also keeps the fleet's store (Redis). Without a fleet here yet, that is flock fleet init
        // --store-ssh first (CA, this machine's certificate and fleet.json, Redis there): one command less.
        // Only without a fleet.json: a machine that has one but no CA belongs to someone else's fleet, and a new CA here
        // would lock it out of that one.
        var rootSteps = new List<RootStep>();
        var (address, addressProblem) = await AddressAsync(o.Ssh, ct);
        if (o.Store && !File.Exists(o.FleetFile ?? FleetConfig.DefaultPath))
        {
            if ((o.Redis?.Split(':')[0] ?? o.Advertise ?? address) is not { } storeHost)
            {
                log.WriteLine($"flock: {addressProblem}. Is --ssh {o.Ssh} right? If ssh reaches it, pass --advertise <{o.Name}'s LAN address>");
                return ExitCodes.Usage;
            }
            stdout.WriteLine($"[{o.Name}] no fleet on this machine yet: setting it up with the store on {o.Name} (as flock fleet init --store-ssh {o.Ssh})");
            var init = await Bootstrap.RunAsync(new InitOptions(o.CaDir, null, StoreSsh: o.Ssh, StorePort: o.StorePort, FleetFile: o.FleetFile, StoreHost: storeHost)
                { RootSteps = rootSteps, StoreCommand = $"flock fleet add-machine {o.Name} --ssh {o.Ssh} --store{(o.Repo is { } r ? $" --repo {UiActions.ShellQuote(r)}" : "")}" }, stdout, log, ct);
            if (init != ExitCodes.Passed)
            {
                if (rootSteps.Count > 0)
                    await PrintEverythingForRootAsync(o, rootSteps, required, stdout, log, ct);
                return init;
            }
        }
        else if (o.Store)
            stdout.WriteLine($"[{o.Name}] a fleet exists here already; --store only matters for the first machine (flock fleet init --store-ssh moves the store)");
        FleetConfig local;
        try
        {
            local = FleetConfig.Load(o.FleetFile);
        }
        catch (FleetConfigException ex)
        {
            log.WriteLine($"flock: {ex.Message} (add-machine copies clusterId and redis from this machine's fleet.json)");
            return ExitCodes.Usage;
        }
        var caDir = o.CaDir ?? FleetCommand.DefaultCaDir;
        if (!File.Exists(Path.Combine(caDir, FleetCerts.CaKey)))
        {
            log.WriteLine($"flock: no fleet CA in {caDir}; run add-machine on the machine that holds it, or point --dir at it");
            return ExitCodes.Usage;
        }
        // Everything this machine needs for the last step is checked before the first change there.
        FleetTls tls;
        try { tls = FleetTls.Load(local.TlsDir); }
        catch (FleetCertException ex)
        {
            log.WriteLine($"flock: this machine has no fleet certificate to check the join with ({ex.Message}); " +
                          "run flock fleet init --advertise <this machine's address> first");
            return ExitCodes.Usage;
        }
        using var _ = tls;
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Flock.dll")))
        {
            log.WriteLine($"flock: add-machine copies this flock's own directory, but {AppContext.BaseDirectory} has no Flock.dll " +
                          "(a single-file build?); run it from a framework-dependent build (dotnet publish src/Flock, or dotnet tool)");
            return ExitCodes.Usage;
        }
        HostConfig host;
        try { host = Hosts.Parse(JsonSerializer.Serialize(new[] { new { name = o.Name, ssh = o.Ssh, slots = o.Slots ?? 1 } }), "--ssh")[0]; }
        catch (HostsConfigException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        var remote = new Remote(host);
        void Step(string what) => stdout.WriteLine($"[{o.Name}] {what}");

        // 1. Look at the machine.
        var probeResult = await remote.RunScriptAsync(ProbeScript(remote), ct);
        if (!probeResult.Ok)
        {
            var (problem, commands) = HostSetup.UnreachableHelp(host, probeResult.ErrorText, $"flock fleet add-machine {o.Name} --ssh {o.Ssh}");
            log.WriteLine($"flock: cannot reach {o.Ssh}: {problem}");
            PrintCommands(log, commands);
            return ExitCodes.Failed;
        }
        var probe = MachineProbe.Parse(probeResult.StdOut);
        Step($"reachable as {probe.User}; systemd user manager: {(probe.UserSystemd ? "yes" : "no")}; firewall: {probe.Firewall ?? "none found"}");
        Dictionary<string, JsonElement>? existing = null;
        if (probe.FleetJson is { } fj)
        {
            try { existing = Bootstrap.ReadJsonObject(fj); }
            catch (JsonException) { Step($"{RemoteFleetFile} there is not valid JSON; it is written anew"); }
        }
        var set = MachineSettings.Resolve(o, local, existing, address, probe.DefaultSlots);
        if (address is null && set.Advertise == SshHost(o.Ssh))
        {
            log.WriteLine($"flock: {addressProblem}. Is --ssh {o.Ssh} right? If ssh reaches it, pass --advertise <{o.Name}'s LAN address>");
            return ExitCodes.Usage;
        }
        if (set.Advertise == address && address != SshHost(o.Ssh))
            Step($"advertise: {address} (what {SshHost(o.Ssh)} is from here; --advertise sets another)");
        if (o.Redis is null && (existing is null || Bootstrap.Text(existing, "redis") is null) && IsLoopback(set.Redis))
        {
            log.WriteLine($"flock: the store is {set.Redis}, a loopback address, which {o.Name} cannot reach; " +
                          "pass --redis <address:port it reaches the store at>");
            return ExitCodes.Usage;
        }
        if (o.Redis is null && set.Redis != local.Redis)
            Step($"store: keeping {set.Redis} from its fleet.json (this machine uses {local.Redis}; --redis changes it)");

        // 2. Certificate: keep a valid one, else issue.
        var sans = o.Sans.Append(set.Advertise).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(caDir, FleetCerts.CaCert));
        if (probe.NodeCert is { } pem && probe.NodeKey && probe.KeyMatch != false && CertificateFits(pem, ca, o.Name, sans))
            Step("certificate: present and valid, kept");
        else
        {
            var tmp = Directory.CreateTempSubdirectory("flock-add-machine-");
            try
            {
                FleetCerts.Issue(caDir, tmp.FullName, o.Name, sans);
                var upload = await remote.RunScriptAsync(UploadTlsScript(remote,
                    File.ReadAllText(Path.Combine(tmp.FullName, FleetCerts.CaCert)),
                    File.ReadAllText(Path.Combine(tmp.FullName, FleetCerts.NodeCert)),
                    File.ReadAllText(Path.Combine(tmp.FullName, FleetCerts.NodeKey))), ct);
                if (!upload.Ok)
                    return Fail(log, $"could not write {RemoteTlsDir}: {upload.ErrorText}");
                Step($"certificate: issued for {string.Join(", ", sans.Prepend(o.Name).Distinct())} and written to {RemoteTlsDir} (0700, key 0600)");
            }
            finally
            {
                tmp.Delete(recursive: true);
            }
        }

        // 3. .NET: the runtime flock needs, and an SDK to build with (before flock, so a slow or failed setup leaves the
        //    running agent as it was).
        var req = FlockRequirements with { Docker = planReq?.Docker ?? true };
        var setup = await HostSetup.SetUpAsync(remote, req, ct);
        foreach (var d in setup.Done)
            Step($"setup: {d}");
        foreach (var n in FleetSetupNotes(setup.Notes))
            Step($"setup: {n}");
        rootSteps.AddRange(setup.RootCommands);
        if (planReq is not null && setup.Result is "ready" or "needs root")
        {
            Step($"setup for {(repoFor is not null ? Path.GetFileName(repoFor) : Path.GetFileName(o.PlanPath))}: needs {planReq.DescribeSdk()}" +
                 (planReq.RuntimeMajors.Count > 0 ? $"; runtimes {string.Join(", ", planReq.RuntimeMajors.Select(m => $"{m}.0"))}" : ""));
            setup = await HostSetup.SetUpAsync(remote, WithFlockRuntime(planReq), ct);
            foreach (var d in setup.Done.Where(d => d.StartsWith("installed", StringComparison.Ordinal) || d.StartsWith("dotnet ok", StringComparison.Ordinal)))
                Step($"setup for the plan: {d}");
            foreach (var n in FleetSetupNotes(setup.Notes))
                Step($"setup for the plan: {n}");
            rootSteps.AddRange(setup.RootCommands.Where(c => !rootSteps.Contains(c)));
        }
        // The tools the repository's shards require (.flock.json or the plan): said now, not found out run after run.
        IReadOnlyList<RootStep> toolSteps = [];
        if (required.Count > 0)
        {
            var (missing, problem) = await MissingTools.FindAsync(remote, required, ct);
            Step(missing is null ? $"tools the tests require: could not check ({problem})"
                : missing.OwnersPart.Length > 0 ? $"tools the tests require: missing {string.Join(", ", missing.OwnersPart)}; it gets no shard that needs them until they are there (no restart needed)"
                : $"tools the tests require: all there ({string.Join(", ", required.Except(missing.Browsers))})");
            if (missing?.Browsers.Length > 0)
                Step($"tools the tests require: {string.Join(", ", missing.Browsers)}: the agent installs it at its first run");
            toolSteps = missing?.InstallSteps(probe.PackageManager) ?? [];
        }

        // Stopping early, it still names every root step the machine will need: one line to run, not one per attempt.
        List<RootStep> AllRootSteps()
        {
            rootSteps.AddRange(RootStepsFor(probe, set.SiloPort, set.GatewayPort, firewall: true).Where(s => rootSteps.All(r => r.Command != s.Command)));
            AddGroupRestart(rootSteps, probe);
            rootSteps.AddRange(toolSteps);
            return rootSteps;
        }

        // "needs root" (docker missing, say) is a printed step, not a reason to stop; a failed .NET setup is.
        if (setup.Result is not ("ready" or "needs root"))
            return Fail(log, $"setting up .NET failed ({setup.Result}); see above" + (AllRootSteps().Count > 0 ? "; run the root steps, then the same command again" : ""), rootSteps, stdout, o.Name, o.Ssh);

        // 4. flock itself, unpacked beside the running one; the swap happens in step 6 with the agent stopped.
        var localHash = await AppHashAsync(ct);
        if (probe.FlockHash == localHash)
            Step("flock: same build already installed");
        else
        {
            var copied = await CopyAppAsync(o.Ssh, ct);
            if (copied is not null)
                return Fail(log, $"could not copy flock to {RemoteAppDir}.new: {copied}");
            Step($"flock: copied {FleetProtocol.FlockVersion} (fleet protocol {FleetProtocol.Version}); it replaces {RemoteAppDir} when the agent restarts");
        }

        // 5. fleet.json, naming the dotnet that is there now, keeping what it says otherwise.
        var dotnetPath = (await remote.RunScriptAsync(remote.NewScript().Line("""
            D="$HOME/.dotnet/dotnet"; [ -x "$D" ] || D="$(command -v dotnet)"; echo "$D"
            """), ct)).StdOut.Trim();
        var fleetJson = RemoteFleetJson(local, o.Name, set, dotnetPath.Length > 0 ? dotnetPath : null, existing);
        var write = await remote.RunScriptAsync(remote.NewScript().Var("CONTENT", fleetJson).Line("""
            mkdir -p "$HOME/.config/flock" && printf '%s\n' "$CONTENT" > "$HOME/.config/flock/fleet.json.tmp" \
              && mv "$HOME/.config/flock/fleet.json.tmp" "$HOME/.config/flock/fleet.json"
            """), ct);
        if (!write.Ok)
            return Fail(log, $"could not write {RemoteFleetFile}: {write.ErrorText}");
        Step($"fleet.json: cluster {local.ClusterId}, store {set.Redis}, advertise {set.Advertise}, ports {set.SiloPort}/{set.GatewayPort}, " +
             $"{Scheduler.Plural(set.Slots, "slot")}{(set.Transient ? ", transient" : "")}");
        // So that flock fleet update, and flock test for an agent on another build, can do this again by name.
        try
        {
            MachineRegistry.Upsert(o.FleetFile, new RegisteredMachine(o.Name, o.Ssh, o.Sans.Count > 0 ? o.Sans : null, repoFor,
                probe.Mac, WakeOnLan.Broadcast(probe.Net4), set.Slots));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FleetConfigException)
        {
            Step($"warning: could not record it in {MachineRegistry.PathFor(o.FleetFile)}: {ex.Message}");
        }

        // 6. The agent as a service: stop the old one (and wait for it), swap in a new flock, start.
        var start = await remote.RunScriptAsync(StartAgentScript(remote, probe.UserSystemd), ct);
        if (!start.Ok)
            return Fail(log, $"could not start the agent: {start.ErrorText}", AllRootSteps(), stdout, o.Name, o.Ssh);
        Step(probe.UserSystemd
            ? "agent: systemd user unit flock-agent.service installed, enabled and (re)started"
            : "agent: no systemd user manager here, so it was started detached (~/.local/state/flock/agent.log); it does not come back after a reboot");
        var startedAt = StartedAt(start.StdOut);
        if (probe.UserSystemd && (await remote.RunScriptAsync(ProbeScript(remote), ct)) is { Ok: true } after)
            probe = probe with { StaleGroups = MachineProbe.Parse(after.StdOut).StaleGroups };

        // 7. Root steps, printed before the wait: a closed firewall is the usual reason for the wait to fail.
        // This machine needs no inbound port: code and results travel over the cluster's connections, which it opens.
        var closed = !await PortsAnswerAsync(set, ct) && Bootstrap.FirewallSteps(probe.Firewall, "", [set.SiloPort]).Count > 0;
        rootSteps.AddRange(RootStepsFor(probe, set.SiloPort, set.GatewayPort, closed));
        AddGroupRestart(rootSteps, probe);
        rootSteps.AddRange(toolSteps);
        PrintRootSteps(stdout, o.Name, rootSteps, o.Ssh);
        var noLinger = probe.UserSystemd && probe.Linger != true;

        // 8. Did it join (this agent, not the one that ran before the restart)? Not worth a long wait while a root step is
        //    in the way: without linger its user services stop with the last SSH session.
        var blocked = closed || (noLinger && !probe.Graphical);
        var wait = blocked ? Math.Min(20, o.JoinWaitSeconds) : o.JoinWaitSeconds;
        Step($"waiting up to {wait} s for it to join");
        var joined = await WaitForJoinAsync(local, tls, o.Name, startedAt, TimeSpan.FromSeconds(wait), ct);
        if (joined is null && blocked)
        {
            log.WriteLine($"flock: {o.Name} is set up, but {(closed ? $"its firewall keeps ports {set.SiloPort}/{set.GatewayPort} closed" : $"without linger for {probe.User} the agent stops when nobody is logged in there")}. " +
                          "Run the root steps above; it then joins by itself (flock fleet status).");
            return ExitCodes.Failed;
        }
        if (joined is null)
        {
            log.WriteLine($"flock: {o.Name} did not join within {o.JoinWaitSeconds} s. Check its log " +
                          (probe.UserSystemd ? "(journalctl --user -u flock-agent)" : "(~/.local/state/flock/agent.log)") +
                          $", that it reaches {set.Redis}, and that ports {set.SiloPort}/{set.GatewayPort} are open (see above)" +
                          (noLinger ? $"; without linger for {probe.User} its user services stop when nobody is logged in there." : "."));
            return ExitCodes.Failed;
        }
        Step($"joined the fleet: {FleetRun.Describe(joined)}");
        if (o.Slots is null && existing is null)
            Step($"it runs {Scheduler.Plural(set.Slots, "shard")} at once, by its CPUs and memory; to change that: the same command with --slots <n>");
        if (noLinger)
            Step($"warning: linger is off for {probe.User}, so the agent stops once nobody is logged in there; run the enable-linger step above now");
        return ExitCodes.Passed;
    }

    private static bool IsLoopback(string hostPort)
    {
        var h = hostPort.StartsWith('[') ? hostPort[1..Math.Max(1, hostPort.IndexOf(']'))] : hostPort.Split(':')[0];
        return h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(h, out var ip) && System.Net.IPAddress.IsLoopback(ip));
    }

    /// <summary>When the new agent was started, by the machine's own clock (the clock its status reports use).</summary>
    public static DateTimeOffset? StartedAt(string stdout) =>
        stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("started=", StringComparison.Ordinal)) is { } line
        && double.TryParse(line[8..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000))
            : null;

    /// <summary>What flock agent itself needs: runtime 10 (with ASP.NET Core) and an SDK to build with.</summary>
    public static readonly SetupRequirements FlockRequirements =
        new(null, SetupRequirements.DefaultRollForward, 10, [10], ["flock agent (net10.0)"]);

    /// <summary>
    /// The plan's requirements plus flock's runtime: the agent runs from <c>~/.dotnet/dotnet</c> once that exists, so
    /// an install made for a plan alone (an SDK 8, say) must still carry runtime 10, or the agent cannot start there.
    /// </summary>
    public static SetupRequirements WithFlockRuntime(SetupRequirements plan) =>
        plan with { RuntimeMajors = plan.RuntimeMajors.Union(FlockRequirements.RuntimeMajors).Order().ToList() };

    /// <summary>
    /// Host setup's notes for a fleet machine: its advice to point hosts.json at the installed dotnet is SSH mode's;
    /// add-machine writes that dotnet into the machine's fleet.json itself.
    /// </summary>
    public static IEnumerable<string> FleetSetupNotes(IEnumerable<string> notes) =>
        notes.Where(n => !n.Contains("hosts.json", StringComparison.Ordinal));

    private static int Fail(TextWriter log, string message, List<RootStep>? root = null, TextWriter? stdout = null, string? name = null, string? ssh = null)
    {
        if (root is { Count: > 0 } && stdout is not null && name is not null)
            PrintRootSteps(stdout, name, root, ssh);
        log.WriteLine($"flock: {message}");
        return ExitCodes.Failed;
    }

    public static string SshHost(string ssh)
    {
        var d = ssh.StartsWith("ssh://", StringComparison.Ordinal) ? ssh[6..] : ssh;
        d = d[(d.IndexOf('@') + 1)..];
        if (d.StartsWith('['))
            return d[1..d.IndexOf(']')];
        var colon = d.LastIndexOf(':');
        return colon > 0 && ssh.StartsWith("ssh://", StringComparison.Ordinal) ? d[..colon] : d;
    }

    /// <summary>
    /// The address the SSH destination stands for from here: an ssh_config alias and a name are looked up now, because the
    /// machine itself usually resolves its own name to a loopback address, and other machines may not know the name.
    /// </summary>
    public static async Task<(string? Address, string? Problem)> AddressAsync(string ssh, CancellationToken ct)
    {
        var host = SshHost(ssh);
        if (System.Net.IPAddress.TryParse(host, out _) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return (host, null);
        var name = host;
        try
        {
            var g = await Cli.Wrap("ssh").WithArguments(["-G", ssh]).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            name = g.StandardOutput.Split('\n').FirstOrDefault(l => l.StartsWith("hostname ", StringComparison.Ordinal))?[9..].Trim() ?? host;
        }
        catch (System.ComponentModel.Win32Exception) { /* no ssh here: the first connection says so */ }
        if (System.Net.IPAddress.TryParse(name, out _))
            return (name, null);
        try
        {
            var usable = (await System.Net.Dns.GetHostAddressesAsync(name, ct)).Where(a => !System.Net.IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal)
                .OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
            return usable is null ? (null, $"{name} is a loopback address on this machine") : (usable.ToString(), null);
        }
        catch (System.Net.Sockets.SocketException) { return (null, $"cannot resolve {name} to an address"); }
    }

    /// <summary>
    /// Setting up the store stopped because something needs root there: adds what the machine will need as an agent too,
    /// so there is one line to run and not one per attempt.
    /// </summary>
    private static async Task PrintEverythingForRootAsync(AddMachineOptions o, List<RootStep> steps, IReadOnlyList<string> required, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        var remote = new Remote(new HostConfig(o.Name, o.Ssh, 1));
        var r = await remote.RunScriptAsync(ProbeScript(remote), ct);
        if (r.Ok)
        {
            var probe = MachineProbe.Parse(r.StdOut);
            steps.AddRange(Bootstrap.FirewallSteps(probe.Firewall, "let the fleet reach Redis", [o.StorePort]));
            steps.AddRange(RootStepsFor(probe, o.SiloPort ?? FleetConfig.DefaultSiloPort, o.GatewayPort ?? FleetConfig.DefaultGatewayPort, firewall: true));
            AddGroupRestart(steps, probe);
            if (required.Count > 0 && (await MissingTools.FindAsync(remote, required, ct)).Missing is { } missing)
                steps.AddRange(missing.InstallSteps(probe.PackageManager));
        }
        PrintRootSteps(stdout, o.Name, steps, o.Ssh);
        log.WriteLine($"flock: {o.Name} needs these root steps first; run them, then the same flock fleet add-machine command again");
    }

    /// <summary>True when the agent's ports answer from here (waits a little: it has just started), so no firewall is in the way.</summary>
    private static async Task<bool> PortsAnswerAsync(MachineSettings set, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(12))
        {
            var open = await Task.WhenAll(FleetDoctor.CanConnectAsync(set.Advertise, set.SiloPort, ct), FleetDoctor.CanConnectAsync(set.Advertise, set.GatewayPort, ct));
            if (open.All(x => x))
                return true;
            await Task.Delay(500, ct);
        }
        return false;
    }

    internal static BashScript ProbeScript(Remote remote) => remote.NewScript().Line(Bootstrap.FirewallProbe).Line("""
        echo "user=$(id -un)"; echo "uid=$(id -u)"
        echo "cpus=$(nproc)"; echo "memkb=$(awk '/^MemTotal:/ { print $2 }' /proc/meminfo)"
        for p in pacman apt-get dnf zypper apk; do if command -v "$p" >/dev/null 2>&1; then echo "pm=$p"; break; fi; done
        if { /sbin/ldconfig -p 2>/dev/null | grep -q libicuuc; } || compgen -G "/usr/lib/libicuuc.so*" >/dev/null || compgen -G "/usr/lib64/libicuuc.so*" >/dev/null; then echo icu=yes; else echo icu=no; fi
        for s in $(loginctl show-user "$(id -un)" -p Sessions --value 2>/dev/null); do
          case "$(loginctl show-session "$s" -p Type --value 2>/dev/null)" in x11|wayland) echo graphical=yes ;; esac
        done
        g="$(getent group docker 2>/dev/null | cut -d: -f3)"
        m="$(pgrep -u "$(id -u)" -xo systemd 2>/dev/null)"
        if [ -n "$g" ] && [ -n "$m" ] && id -G "$(id -un)" | tr ' ' '\n' | grep -qx "$g"; then
          awk '/^Groups:/' "/proc/$m/status" | tr -s ' \t' '\n' | grep -qx "$g" || echo stalegroups=yes
        fi
        if command -v systemctl >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then echo usersystemd=yes; else echo usersystemd=no; fi
        l="$(loginctl show-user "$(id -un)" -p Linger --value 2>/dev/null)"; [ -n "$l" ] && echo "linger=$l"
        f="$HOME/.local/share/flock/app/Flock.dll"; [ -f "$f" ] && echo "flockhash=$(sha256sum "$f" | cut -d' ' -f1)"
        t="$HOME/.config/flock/fleet"
        [ -f "$t/node.crt" ] && echo "nodecert=$(base64 -w0 < "$t/node.crt")"
        [ -s "$t/node.key" ] && echo nodekey=yes
        if [ -f "$t/node.crt" ] && [ -s "$t/node.key" ] && command -v openssl >/dev/null 2>&1; then
          [ "$(openssl x509 -in "$t/node.crt" -noout -pubkey 2>/dev/null)" = "$(openssl pkey -in "$t/node.key" -pubout 2>/dev/null)" ] \
            && echo keymatch=yes || echo keymatch=no
        fi
        f="$HOME/.config/flock/fleet.json"; [ -f "$f" ] && echo "fleetjson=$(base64 -w0 < "$f")"
        i="$(ip route show default 2>/dev/null | awk '{ for (k = 1; k < NF; k++) if ($k == "dev") { print $(k + 1); exit } }')"
        if [ -n "$i" ] && [ -r "/sys/class/net/$i/address" ]; then
          echo "mac=$(cat "/sys/class/net/$i/address")"
          echo "net4=$(ip -4 -o addr show dev "$i" 2>/dev/null | awk '{ print $4; exit }')"
        fi
        exit 0
        """);

    private static BashScript UploadTlsScript(Remote remote, string ca, string cert, string key) =>
        remote.NewScript().Var("CA", ca).Var("CERT", cert).Var("KEY", key).Line("""
            umask 077
            d="$HOME/.config/flock/fleet"
            mkdir -p "$d" && chmod 700 "$d" || exit 1
            printf '%s\n' "$CA" > "$d/ca.crt.new" && printf '%s\n' "$CERT" > "$d/node.crt.new" && printf '%s\n' "$KEY" > "$d/node.key.new" || exit 1
            chmod 644 "$d/ca.crt.new" "$d/node.crt.new" && chmod 600 "$d/node.key.new" || exit 1
            mv "$d/node.key.new" "$d/node.key" && mv "$d/node.crt.new" "$d/node.crt" && mv "$d/ca.crt.new" "$d/ca.crt"
            """);

    /// <summary>True when <paramref name="pem"/> is a fleet certificate for <paramref name="name"/> from this CA, valid for 30 more days, with every name in <paramref name="sans"/>.</summary>
    public static bool CertificateFits(string pem, X509Certificate2 ca, string name, IReadOnlyList<string> sans)
    {
        try
        {
            using var cert = X509Certificate2.CreateFromPem(pem);
            if (!FleetCerts.Validate(cert, ca) || cert.GetNameInfo(X509NameType.SimpleName, false) != name
                || cert.NotAfter < DateTime.Now.AddDays(30))
                return false;
            var ext = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
            if (ext is null)
                return false;
            var have = ext.EnumerateDnsNames().Concat(ext.EnumerateIPAddresses().Select(i => i.ToString())).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return sans.All(have.Contains);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string RemoteFleetJson(FleetConfig local, string name, MachineSettings set, string? dotnet = null,
        IReadOnlyDictionary<string, JsonElement>? existing = null)
    {
        var cfg = new Dictionary<string, object?>
        {
            ["clusterId"] = local.ClusterId,
            ["redis"] = set.Redis,
            ["tlsDir"] = RemoteTlsDir,
            ["advertise"] = set.Advertise,
            ["name"] = name,
            ["slots"] = set.Slots,
            ["siloPort"] = set.SiloPort,
            ["gatewayPort"] = set.GatewayPort,
            ["dotnet"] = dotnet ?? "~/.dotnet/dotnet",
            ["transient"] = set.Transient,
        };
        // What else it says (flockHome, probeTimeoutSeconds, ...) stays.
        foreach (var (k, v) in existing ?? new Dictionary<string, JsonElement>())
            cfg.TryAdd(k, v);
        return JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>SHA-256 of the running Flock.dll, to skip copying an identical build.</summary>
    private static async Task<string> AppHashAsync(CancellationToken ct)
    {
        await using var f = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Flock.dll"));
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
    }

    /// <summary>Copies the running flock's directory to <see cref="RemoteAppDir"/> as a tar stream over SSH; null when it worked.</summary>
    private static async Task<string?> CopyAppAsync(string ssh, CancellationToken ct)
    {
        var tarPath = Path.Combine(Path.GetTempPath(), $"flock-app-{Guid.NewGuid():N}.tar.gz");
        try
        {
            await using (var file = File.Create(tarPath))
            await using (var gz = new GZipStream(file, CompressionLevel.Fastest))
                await TarFile.CreateFromDirectoryAsync(AppContext.BaseDirectory, gz, includeBaseDirectory: false, ct);
            // Unpack beside the running copy; the start step swaps it in with the agent stopped. bash -c, because ssh hands
            // the command to the login shell, which need not be a POSIX one (fish).
            const string unpack = "bash -c 'set -e; a=\"$HOME/.local/share/flock\"; mkdir -p \"$a\"; rm -rf \"$a/app.new\"; mkdir \"$a/app.new\"; " +
                                  "tar -xzf - -C \"$a/app.new\"; touch \"$a/app.new/.complete\"'";
            var r = await Cli.Wrap("ssh").WithArguments([.. Remote.SshOptions(Remote.DefaultConnectTimeoutSeconds), ssh, unpack])
                .WithStandardInputPipe(PipeSource.FromFile(tarPath))
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            return r.ExitCode == 0 ? null : r.StandardError.Trim();
        }
        finally
        {
            File.Delete(tarPath);
        }
    }

    private static BashScript StartAgentScript(Remote remote, bool userSystemd)
    {
        var unit = FleetCommand.AgentUnit("@HOME@/.config/flock/fleet.json", ["@DOTNET@", "@HOME@/.local/share/flock/app/Flock.dll"],
            "@DOTNET_ROOT@", "@PATH@");
        return remote.NewScript().Var("UNIT", unit).Var("SYSTEMD", userSystemd ? "yes" : "no").Line("""
            D="$HOME/.dotnet/dotnet"; [ -x "$D" ] || D="$(command -v dotnet)"
            [ -n "$D" ] || { echo "no dotnet found" >&2; exit 1; }
            R="$(dirname "$(readlink -f "$D")")"
            P="$R:$PATH"
            # The unit gets these verbatim: refuse what systemd would read differently.
            case "$HOME$D$R$P" in *[%\$\"\\]*) echo "a path contains % \$ \" or \\; write the unit by hand (flock fleet install-agent --print)" >&2; exit 1 ;; esac
            s="$HOME/.local/state/flock"; mkdir -p "$s"
            # Stop the agent that runs now, and wait until it is gone (its status must not pass for the new one's).
            if [ "$SYSTEMD" = yes ]; then systemctl --user stop flock-agent.service 2>/dev/null; fi
            if [ -s "$s/agent.pid" ]; then
              p="$(cat "$s/agent.pid")"
              if kill -0 "$p" 2>/dev/null && grep -qa Flock.dll "/proc/$p/cmdline" 2>/dev/null; then
                kill "$p"; i=0; while kill -0 "$p" 2>/dev/null && [ "$i" -lt 30 ]; do sleep 1; i=$((i+1)); done
                kill -0 "$p" 2>/dev/null && kill -9 "$p"
              fi
              rm -f "$s/agent.pid"
            fi
            a="$HOME/.local/share/flock"
            if [ -f "$a/app.new/.complete" ]; then
              rm -f "$a/app.new/.complete"; rm -rf "$a/app.old"
              if [ -d "$a/app" ]; then mv "$a/app" "$a/app.old" || exit 1; fi
              mv "$a/app.new" "$a/app" && rm -rf "$a/app.old" || exit 1
            fi
            echo "started=$(date +%s.%N)"
            if [ "$SYSTEMD" = yes ]; then
              mkdir -p "$HOME/.config/systemd/user"
              # Unquoted assignments with quoted replacements: bash 5.2 would read an unquoted & in a replacement as the match.
              u=${UNIT//@DOTNET_ROOT@/"$R"}; u=${u//@DOTNET@/"$D"}; u=${u//@HOME@/"$HOME"}; u=${u//@PATH@/"$P"}
              printf '%s' "$u" > "$HOME/.config/systemd/user/flock-agent.service"
              systemctl --user daemon-reload && systemctl --user enable flock-agent.service >/dev/null 2>&1 \
                && systemctl --user start flock-agent.service || exit 1
              sleep 2; systemctl --user is-active --quiet flock-agent.service || { journalctl --user -u flock-agent -n 20 --no-pager >&2; exit 1; }
            else
              FLOCK_FLEET_FILE="$HOME/.config/flock/fleet.json" DOTNET_ROOT="$R" PATH="$P" \
                setsid nohup "$D" "$HOME/.local/share/flock/app/Flock.dll" agent > "$s/agent.log" 2>&1 < /dev/null &
              echo $! > "$s/agent.pid"
              sleep 3; kill -0 "$(cat "$s/agent.pid")" 2>/dev/null || { tail -n 20 "$s/agent.log" >&2; exit 1; }
            fi
            """);
    }

    /// <param name="firewall">False when the agent's ports were seen to answer: nothing to open.</param>
    public static IReadOnlyList<RootStep> RootStepsFor(MachineProbe p, int siloPort, int gatewayPort, bool firewall)
    {
        var steps = new List<RootStep>();
        if (p.Icu == false)
            steps.Add(HostSetup.IcuStep(p.PackageManager));
        if (p.UserSystemd && p.Linger != true)
            steps.Add(new RootStep("keep the agent running while nobody is logged in", $"sudo loginctl enable-linger {p.User}"));
        if (!p.UserSystemd)
            steps.Add(new RootStep("no systemd user manager: the agent was started detached; for one that survives reboots, enable user services (systemd) or run it from your init system",
                $"# e.g. sudo loginctl enable-linger {p.User}   (needs systemd)"));
        if (p.StaleGroups)
            steps.Add(StaleGroupsStep(p));
        if (firewall)
            steps.AddRange(Bootstrap.FirewallSteps(p.Firewall, "let the other machines reach the agent's silo and gateway", [siloPort, gatewayPort]));
        return steps;
    }

    /// <summary>A systemd user manager keeps the groups it started with: after joining the docker group, it has to start again.</summary>
    public static RootStep StaleGroupsStep(MachineProbe p) => p.Graphical
        ? new RootStep($"the agent does not have the docker group yet: log {p.User} out of the desktop there and in again, or reboot", "# (log out and in, or reboot)")
        : new RootStep($"the agent does not have the docker group yet: restart {p.User}'s user services", $"sudo systemctl restart user@{p.Uid}.service");

    /// <summary>When a step puts the user into the docker group, the user manager that runs already needs a restart too.</summary>
    internal static void AddGroupRestart(List<RootStep> steps, MachineProbe p)
    {
        if (p.UserSystemd && !p.StaleGroups && steps.Any(s => s.Command.StartsWith("sudo usermod -aG docker", StringComparison.Ordinal)))
            steps.Add(StaleGroupsStep(p));
    }

    /// <summary>Commands with what each is for, under where to run them.</summary>
    public static void PrintCommands(TextWriter w, IReadOnlyList<RootStep> commands)
    {
        foreach (var where in commands.GroupBy(c => c.Where ?? "there"))
        {
            w.WriteLine($"  {where.Key}:");
            foreach (var c in where)
            {
                w.WriteLine($"    # {c.Reason}");
                w.WriteLine($"    {c.Command}");
            }
        }
    }

    /// <summary>
    /// The machine's root steps as one command to paste here: <c>ssh -t</c> runs them there, so sudo asks for the password
    /// once, and stops at the first that fails. Null when none of the steps is for that machine.
    /// </summary>
    public static string? RootOneLiner(string ssh, IReadOnlyList<RootStep> steps)
    {
        // A step that is only advice ("# e.g. ...") is no command, and would comment out the ones after it.
        var there = steps.Where(s => s.Where is null && !s.Command.TrimStart().StartsWith('#')).Select(s => TrailingComment().Replace(s.Command, "")).Distinct(StringComparer.Ordinal).ToList();
        return there.Count == 0 ? null : $"ssh -t {ssh} '{string.Join(" && ", there).Replace("'", "'\\''")}'";
    }

    /// <summary>A comment after a command would swallow every step joined after it.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\s+#[^'""]*$")]
    private static partial System.Text.RegularExpressions.Regex TrailingComment();

    internal static void PrintRootSteps(TextWriter stdout, string name, IReadOnlyList<RootStep> steps, string? ssh = null)
    {
        if (steps.Count == 0)
        {
            stdout.WriteLine($"[{name}] nothing needs root");
            return;
        }
        stdout.WriteLine($"[{name}] run these with root (not done by flock):");
        foreach (var where in steps.DistinctBy(s => s.Command).GroupBy(s => s.Where ?? $"on {name}"))
        {
            stdout.WriteLine($"  {where.Key}:");
            foreach (var reason in where.GroupBy(s => s.Reason))
            {
                stdout.WriteLine($"    # {reason.Key}");
                foreach (var s in reason)
                    stdout.WriteLine($"    {s.Command}");
            }
        }
        if (ssh is not null && RootOneLiner(ssh, steps) is { } oneLiner)
        {
            stdout.WriteLine($"  or everything on {name} in one go from here (sudo asks once):");
            stdout.WriteLine($"    {oneLiner}");
        }
    }

    /// <summary>
    /// Waits until <paramref name="name"/> is online with a status reported at or after <paramref name="startedAt"/> (the
    /// machine's clock), so the agent that ran before the restart, still listed until membership drops it, does not count.
    /// </summary>
    private static async Task<MachineView?> WaitForJoinAsync(FleetConfig cfg, FleetTls tls, string name, DateTimeOffset? startedAt,
        TimeSpan wait, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < wait && !ct.IsCancellationRequested)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            FleetLogging.Configure(builder.Logging);
            builder.Logging.AddFilter("Orleans", LogLevel.Critical);
            builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
            builder.UseOrleansClient(c => cfg.ConfigureClient(c, tls));
            using var host = builder.Build();
            try
            {
                // Orleans looks for a gateway for minutes; never past the wait.
                using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var left = wait - sw.Elapsed;
                    attempt.CancelAfter(left < TimeSpan.FromSeconds(20) ? (left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1)) : TimeSpan.FromSeconds(20));
                    try { await host.StartAsync(attempt.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("no gateway yet"); }
                }
                var fleet = host.Services.GetRequiredService<IClusterClient>().GetGrain<IFleetGrain>(IFleetGrain.Key);
                while (sw.Elapsed < wait)
                {
                    if ((await fleet.GetMachines()).FirstOrDefault(m => Joined(m, name, startedAt)) is { } m)
                        return m;
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* not yet: try again with a fresh client */ }
            finally
            {
                try { await host.StopAsync(TimeSpan.FromSeconds(5)); } catch { /* never started */ }
            }
            if (sw.Elapsed < wait)
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        return null;
    }

    public static bool Joined(MachineView m, string name, DateTimeOffset? startedAt) =>
        m.Status.Name == name && m.Online && (startedAt is null || m.Status.At >= startedAt);
}
