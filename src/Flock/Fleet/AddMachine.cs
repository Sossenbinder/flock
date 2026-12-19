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
/// <param name="Redis">The store as this machine reaches it (default: the CA machine's fleet.json).</param>
public sealed record AddMachineOptions(
    string Name,
    string Ssh,
    IReadOnlyList<string> Sans,
    string? Advertise = null,
    int Slots = 1,
    int SiloPort = 11111,
    int GatewayPort = 30000,
    bool Transient = false,
    string? Redis = null,
    string? CaDir = null,
    string? FleetFile = null,
    int JoinWaitSeconds = 90);

/// <summary>What the target machine said about itself before any change.</summary>
public sealed record MachineProbe(string User, bool UserSystemd, bool? Linger, string? Firewall, string? DotnetPath, string? FlockHash,
    string? NodeCert)
{
    public static MachineProbe Parse(string stdout)
    {
        var kv = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last()[1], StringComparer.Ordinal);
        string? Get(string k) => kv.TryGetValue(k, out var v) && v.Length > 0 ? v : null;
        return new MachineProbe(Get("user") ?? "?", Get("usersystemd") == "yes",
            Get("linger") switch { "yes" => true, "no" => false, _ => null },
            Get("firewall"), Get("dotnet"), Get("flockhash"), Get("nodecert") is { } b64 ? System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(b64)) : null);
    }
}

/// <summary>
/// <c>flock fleet add-machine</c>: run on the machine that holds the fleet CA, it turns a machine reachable over SSH into a
/// fleet agent without root: certificate, fleet.json, flock itself, the .NET SDK, and the agent as a systemd user unit.
/// What needs root (linger, firewall, docker group) is printed, not attempted. Running it again changes nothing that is
/// already right (a valid certificate is kept, an identical flock is not copied again) and restarts the agent.
/// </summary>
public static class AddMachine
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
            log.WriteLine($"flock: no fleet CA in {caDir}; run add-machine on the machine that holds it (--ca-dir)");
            return ExitCodes.Usage;
        }
        HostConfig host;
        try { host = Hosts.Parse(JsonSerializer.Serialize(new[] { new { name = o.Name, ssh = o.Ssh, slots = o.Slots } }), "--ssh")[0]; }
        catch (HostsConfigException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        var remote = new Remote(host);
        var advertise = o.Advertise ?? o.Sans.FirstOrDefault(s => System.Net.IPAddress.TryParse(s, out _)) ?? SshHost(o.Ssh);
        void Step(string what) => stdout.WriteLine($"[{o.Name}] {what}");
        var rootSteps = new List<RootStep>();

        // 1. Look at the machine.
        var probeResult = await remote.RunScriptAsync(ProbeScript(remote), ct);
        if (!probeResult.Ok)
        {
            var (problem, commands) = HostSetup.UnreachableHelp(host, probeResult.ErrorText);
            log.WriteLine($"flock: cannot reach {o.Ssh}: {problem}");
            foreach (var c in commands)
                log.WriteLine($"    {c.Command}");
            return ExitCodes.Failed;
        }
        var probe = MachineProbe.Parse(probeResult.StdOut);
        Step($"reachable as {probe.User}; systemd user manager: {(probe.UserSystemd ? "yes" : "no")}; firewall: {probe.Firewall ?? "none found"}");

        // 2. Certificate: keep a valid one, else issue.
        var sans = o.Sans.Append(advertise).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(caDir, FleetCerts.CaCert));
        if (probe.NodeCert is { } pem && CertificateFits(pem, ca, o.Name, sans))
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

        // 4. flock itself.
        var localHash = await AppHashAsync(ct);
        if (probe.FlockHash == localHash)
            Step("flock: same build already installed");
        else
        {
            var copied = await CopyAppAsync(o.Ssh, ct);
            if (copied is not null)
                return Fail(log, $"could not copy flock to {RemoteAppDir}: {copied}");
            Step($"flock: copied {FleetProtocol.FlockVersion} (fleet protocol {FleetProtocol.Version}) to {RemoteAppDir}");
        }

        // 5. .NET: the runtime flock needs, and an SDK to build with.
        var req = new SetupRequirements(null, SetupRequirements.DefaultRollForward, 10, [10], ["flock agent (net10.0)"]);
        var setup = await HostSetup.SetUpAsync(remote, req, ct);
        foreach (var d in setup.Done)
            Step($"dotnet: {d}");
        foreach (var n in setup.Notes)
            Step($"dotnet: {n}");
        rootSteps.AddRange(setup.RootCommands);
        // "needs root" (docker missing, say) is a printed step, not a reason to stop; a failed .NET setup is.
        if (setup.Result is not ("ready" or "needs root"))
            return Fail(log, $"setting up .NET failed ({setup.Result}); see above", rootSteps, stdout, o.Name);

        // 5b. fleet.json, naming the dotnet that is there now.
        var dotnetPath = (await remote.RunScriptAsync(remote.NewScript().Line("""
            D="$HOME/.dotnet/dotnet"; [ -x "$D" ] || D="$(command -v dotnet)"; echo "$D"
            """), ct)).StdOut.Trim();
        var fleetJson = RemoteFleetJson(local, o, advertise, dotnetPath.Length > 0 ? dotnetPath : null);
        var write = await remote.RunScriptAsync(remote.NewScript().Var("CONTENT", fleetJson).Line("""
            mkdir -p "$HOME/.config/flock" && printf '%s\n' "$CONTENT" > "$HOME/.config/flock/fleet.json.tmp" \
              && mv "$HOME/.config/flock/fleet.json.tmp" "$HOME/.config/flock/fleet.json"
            """), ct);
        if (!write.Ok)
            return Fail(log, $"could not write {RemoteFleetFile}: {write.ErrorText}");
        Step($"fleet.json: cluster {local.ClusterId}, store {o.Redis ?? local.Redis}, advertise {advertise}, ports {o.SiloPort}/{o.GatewayPort}, " +
             $"{o.Slots} slot(s){(o.Transient ? ", transient" : "")}");

        // 6. The agent as a service.
        var start = await remote.RunScriptAsync(StartAgentScript(remote, probe.UserSystemd), ct);
        if (!start.Ok)
            return Fail(log, $"could not start the agent: {start.ErrorText}", rootSteps, stdout, o.Name);
        Step(probe.UserSystemd
            ? "agent: systemd user unit flock-agent.service installed, enabled and (re)started"
            : "agent: no systemd user manager here, so it was started detached (~/.local/state/flock/agent.log); it does not come back after a reboot");

        // 7. Root steps, printed: the machine's, and this one's (it runs flock test, agents fetch from it).
        rootSteps.AddRange(RootStepsFor(probe, o));
        rootSteps.AddRange(ClientRootSteps(await LocalFirewallAsync(ct), local.ClientPort));

        // 8. Did it join?
        var joined = await WaitForJoinAsync(local, o.Name, TimeSpan.FromSeconds(o.JoinWaitSeconds), ct);
        PrintRootSteps(stdout, o.Name, rootSteps);
        if (joined is null)
        {
            log.WriteLine($"flock: {o.Name} did not join within {o.JoinWaitSeconds} s. Check its log " +
                          (probe.UserSystemd ? "(journalctl --user -u flock-agent)" : "(~/.local/state/flock/agent.log)") +
                          $", that it reaches {o.Redis ?? local.Redis}, and that ports {o.SiloPort}/{o.GatewayPort} are open (see above).");
            return ExitCodes.Failed;
        }
        Step($"joined the fleet: {FleetRun.Describe(joined)}");
        return ExitCodes.Passed;
    }

    private static int Fail(TextWriter log, string message, List<RootStep>? root = null, TextWriter? stdout = null, string? name = null)
    {
        if (root is { Count: > 0 } && stdout is not null && name is not null)
            PrintRootSteps(stdout, name, root);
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

    private static BashScript ProbeScript(Remote remote) => remote.NewScript().Line("""
        echo "user=$(id -un)"
        if command -v systemctl >/dev/null 2>&1 && systemctl --user show-environment >/dev/null 2>&1; then echo usersystemd=yes; else echo usersystemd=no; fi
        l="$(loginctl show-user "$(id -un)" -p Linger --value 2>/dev/null)"; [ -n "$l" ] && echo "linger=$l"
        if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then echo firewall=firewalld
        elif command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then echo firewall=ufw
        elif command -v ufw >/dev/null 2>&1 || command -v firewall-cmd >/dev/null 2>&1; then echo firewall=unknown
        fi
        f="$HOME/.local/share/flock/app/Flock.dll"; [ -f "$f" ] && echo "flockhash=$(sha256sum "$f" | cut -d' ' -f1)"
        c="$HOME/.config/flock/fleet/node.crt"; [ -f "$c" ] && echo "nodecert=$(base64 -w0 < "$c")"
        exit 0
        """);

    private static BashScript UploadTlsScript(Remote remote, string ca, string cert, string key) =>
        remote.NewScript().Var("CA", ca).Var("CERT", cert).Var("KEY", key).Line("""
            umask 077
            d="$HOME/.config/flock/fleet"
            mkdir -p "$d" && chmod 700 "$d" || exit 1
            printf '%s\n' "$CA" > "$d/ca.crt" && printf '%s\n' "$CERT" > "$d/node.crt" && printf '%s\n' "$KEY" > "$d/node.key" || exit 1
            chmod 644 "$d/ca.crt" "$d/node.crt" && chmod 600 "$d/node.key"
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

    public static string RemoteFleetJson(FleetConfig local, AddMachineOptions o, string advertise, string? dotnet = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["clusterId"] = local.ClusterId,
            ["redis"] = o.Redis ?? local.Redis,
            ["tlsDir"] = RemoteTlsDir,
            ["advertise"] = advertise,
            ["name"] = o.Name,
            ["slots"] = o.Slots,
            ["siloPort"] = o.SiloPort,
            ["gatewayPort"] = o.GatewayPort,
            ["clientPort"] = local.ClientPort,
            ["dotnet"] = dotnet ?? "~/.dotnet/dotnet",
            ["transient"] = o.Transient,
        }, new JsonSerializerOptions { WriteIndented = true });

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
            // Unpack beside the old copy and swap, so a running agent keeps its files until it restarts.
            const string unpack = "set -e; a=\"$HOME/.local/share/flock\"; mkdir -p \"$a\"; rm -rf \"$a/app.new\"; mkdir \"$a/app.new\"; " +
                                  "tar -xzf - -C \"$a/app.new\"; rm -rf \"$a/app.old\"; [ -d \"$a/app\" ] && mv \"$a/app\" \"$a/app.old\"; " +
                                  "mv \"$a/app.new\" \"$a/app\"; rm -rf \"$a/app.old\"";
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
            if [ "$SYSTEMD" = yes ]; then
              mkdir -p "$HOME/.config/systemd/user"
              u="${UNIT//@DOTNET_ROOT@/$R}"; u="${u//@DOTNET@/$D}"; u="${u//@HOME@/$HOME}"; u="${u//@PATH@/$P}"
              printf '%s' "$u" > "$HOME/.config/systemd/user/flock-agent.service"
              systemctl --user daemon-reload && systemctl --user enable flock-agent.service >/dev/null 2>&1 \
                && systemctl --user restart flock-agent.service || exit 1
              sleep 2; systemctl --user is-active --quiet flock-agent.service || { journalctl --user -u flock-agent -n 20 --no-pager >&2; exit 1; }
            else
              s="$HOME/.local/state/flock"; mkdir -p "$s"
              if [ -s "$s/agent.pid" ] && kill -0 "$(cat "$s/agent.pid")" 2>/dev/null; then kill "$(cat "$s/agent.pid")"; sleep 3; fi
              FLOCK_FLEET_FILE="$HOME/.config/flock/fleet.json" DOTNET_ROOT="$R" PATH="$P" \
                setsid nohup "$D" "$HOME/.local/share/flock/app/Flock.dll" agent > "$s/agent.log" 2>&1 < /dev/null &
              echo $! > "$s/agent.pid"
              sleep 3; kill -0 "$(cat "$s/agent.pid")" 2>/dev/null || { tail -n 20 "$s/agent.log" >&2; exit 1; }
            fi
            """);
    }

    /// <summary>On the machine that runs <c>flock test</c>: agents fetch the snapshot from it and send results to its client port.</summary>
    public static IReadOnlyList<RootStep> ClientRootSteps(string? firewall, int clientPort)
    {
        const string where = "on this machine (it runs flock test; agents fetch from it)";
        const string reason = "let agents fetch the snapshot and send results while a run is in flight";
        return firewall switch
        {
            "firewalld" => [new RootStep(reason, $"sudo firewall-cmd --permanent --add-port={clientPort}/tcp && sudo firewall-cmd --reload", where)],
            "ufw" => [new RootStep(reason, $"sudo ufw allow {clientPort}/tcp", where)],
            _ => [],
        };
    }

    public static async Task<string?> LocalFirewallAsync(CancellationToken ct)
    {
        try
        {
            var r = await new Remote(new HostConfig("local", null, 1)).RunScriptAsync(new BashScript().Line("""
                if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then echo firewalld
                elif command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then echo ufw
                fi
                exit 0
                """), ct);
            return r.StdOut.Trim() is { Length: > 0 } f ? f : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public static IReadOnlyList<RootStep> RootStepsFor(MachineProbe p, AddMachineOptions o)
    {
        var steps = new List<RootStep>();
        if (p.UserSystemd && p.Linger != true)
            steps.Add(new RootStep("keep the agent running while nobody is logged in", $"sudo loginctl enable-linger {p.User}"));
        if (!p.UserSystemd)
            steps.Add(new RootStep("no systemd user manager: the agent was started detached; for one that survives reboots, enable user services (systemd) or run it from your init system",
                $"# e.g. sudo loginctl enable-linger {p.User}   (needs systemd)"));
        switch (p.Firewall)
        {
            case "firewalld":
                steps.Add(new RootStep("let the other machines reach the agent's silo and gateway",
                    $"sudo firewall-cmd --permanent --add-port={o.SiloPort}/tcp --add-port={o.GatewayPort}/tcp && sudo firewall-cmd --reload"));
                break;
            case "ufw":
                steps.Add(new RootStep("let the other machines reach the agent's silo and gateway", $"sudo ufw allow {o.SiloPort},{o.GatewayPort}/tcp"));
                break;
            case "unknown":
                steps.Add(new RootStep("a firewall is installed but its state is unreadable without root; if it is on, open the agent's ports",
                    $"sudo ufw allow {o.SiloPort},{o.GatewayPort}/tcp   # or: sudo firewall-cmd --permanent --add-port={o.SiloPort}/tcp --add-port={o.GatewayPort}/tcp && sudo firewall-cmd --reload"));
                break;
        }
        return steps;
    }

    private static void PrintRootSteps(TextWriter stdout, string name, IReadOnlyList<RootStep> steps)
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
    }

    private static async Task<MachineView?> WaitForJoinAsync(FleetConfig cfg, string name, TimeSpan wait, CancellationToken ct)
    {
        FleetTls tls;
        try { tls = FleetTls.Load(cfg.TlsDir); }
        catch (FleetCertException) { return null; }
        using (tls)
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
                    await host.StartAsync(ct);
                    var fleet = host.Services.GetRequiredService<IClusterClient>().GetGrain<IFleetGrain>(IFleetGrain.Key);
                    while (sw.Elapsed < wait)
                    {
                        if ((await fleet.GetMachines()).FirstOrDefault(m => m.Status.Name == name && m.Online) is { } m)
                            return m;
                        await Task.Delay(TimeSpan.FromSeconds(3), ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* not yet: try again with a fresh client */ }
                finally
                {
                    try { await host.StopAsync(TimeSpan.FromSeconds(5)); } catch { /* never started */ }
                }
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            return null;
        }
    }
}
