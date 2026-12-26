using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Flock.Fleet;

/// <param name="Advertise">This machine's LAN address: when set, it gets its own certificate and fleet.json.</param>
/// <param name="StoreSsh">The always-on machine for Redis (<c>user@host</c>); Redis runs there in Docker.</param>
/// <param name="StoreHost">The store's address as the fleet reaches it (default: the SSH host).</param>
/// <param name="ClusterId">Null: keep the one in this machine's fleet.json (else "home"). Given and different from it: refused.</param>
public sealed record InitOptions(
    string? CaDir,
    string? ClusterId,
    string? Advertise = null,
    string? Name = null,
    string? StoreSsh = null,
    string? StoreHost = null,
    int StorePort = 6390,
    string? FleetFile = null)
{
    /// <summary>The command that finishes the job once the root steps are done (add-machine --store runs this too).</summary>
    public string Rerun { get; init; } = "the same command";

    /// <summary>The command to print when the machine cannot be reached (default: <c>flock fleet init --store-ssh</c>).</summary>
    public string? StoreCommand { get; init; }

    /// <summary>Add-machine's list: root steps go there, to be printed as one line with its own, instead of being printed here.</summary>
    public List<RootStep>? RootSteps { get; init; }
}

/// <summary>
/// <c>flock fleet init</c> with <c>--advertise</c> and <c>--store-ssh</c>: everything the machine holding the CA needs in
/// one go. The CA (created once, reused after), this machine's certificate and fleet.json, and Redis with mutual TLS on
/// the always-on machine, started over SSH in Docker (<c>--restart unless-stopped</c>, AOF on a data directory).
/// Without root; what needs it is printed. Safe to run again.
/// </summary>
public static class Bootstrap
{
    public const string RedisImage = "redis:8.0.2-alpine";

    public const string DefaultClusterId = "home";

    /// <summary>
    /// The address this machine reaches <paramref name="host"/> from (the source address of the route to it), or null when
    /// the name does not resolve or there is no route.
    /// </summary>
    public static string? LocalAddressToward(string host)
    {
        try
        {
            var target = System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? ip
                : System.Net.Dns.GetHostAddresses(host).OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).First();
            using var s = new System.Net.Sockets.Socket(target.AddressFamily, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            s.Connect(target, 9); // UDP: no packet is sent; the kernel only picks the route and source address.
            return (s.LocalEndPoint as System.Net.IPEndPoint)?.Address.ToString();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or ArgumentException) { return null; }
    }

    public static async Task<int> RunAsync(InitOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        if (o.Advertise is null && o.StoreSsh is not null)
        {
            var storeHost = o.StoreHost ?? AddMachine.SshHost(o.StoreSsh);
            if (LocalAddressToward(storeHost) is not { } detected)
            {
                log.WriteLine($"flock: cannot tell this machine's address toward {storeHost}; run flock fleet init --store-ssh {o.StoreSsh} --advertise <this machine's LAN address>");
                return ExitCodes.Usage;
            }
            stdout.WriteLine($"advertise: {detected} (this machine's address toward {storeHost}; --advertise sets another)");
            o = o with { Advertise = detected };
        }
        // Read what is there before changing anything: a re-run keeps what the owner set up.
        var fleetFile = o.FleetFile ?? FleetConfig.DefaultPath;
        Dictionary<string, JsonElement>? existing = null;
        if (o.Advertise is not null && File.Exists(fleetFile))
        {
            try { existing = ReadJsonObject(File.ReadAllText(fleetFile)); }
            catch (JsonException ex)
            {
                log.WriteLine($"flock: {fleetFile} is not valid JSON ({ex.Message}); fix or remove it, then run init again");
                return ExitCodes.Usage;
            }
        }
        var had = existing is null ? null : Text(existing, "clusterId");
        if (o.ClusterId is { } given && had is not null && given != had)
        {
            log.WriteLine($"flock: {fleetFile} is for fleet '{had}', not '{given}'; drop --cluster-id to keep it, or remove the file to start over");
            return ExitCodes.Usage;
        }
        var clusterId = o.ClusterId ?? had ?? DefaultClusterId;
        if (!PlanParser.SafeName().IsMatch(clusterId))
        {
            log.WriteLine($"flock: cluster id '{clusterId}' may only contain letters, digits, '.', '_' and '-'");
            return ExitCodes.Usage;
        }
        var caDir = o.CaDir ?? FleetCommand.DefaultCaDir;
        if (File.Exists(Path.Combine(caDir, FleetCerts.CaCert)))
            stdout.WriteLine($"fleet CA: {caDir} (existing, kept)");
        else
        {
            FleetCerts.CreateCa(caDir, clusterId);
            stdout.WriteLine($"fleet CA: created in {caDir} (keep {FleetCerts.CaKey} on this machine only)");
        }
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(caDir, FleetCerts.CaCert));
        var root = o.RootSteps ?? [];
        void PrintRoot()
        {
            if (o.RootSteps is null && root.Count > 0)
                AddMachine.PrintRootSteps(stdout, AddMachine.SshHost(o.StoreSsh!), root, o.StoreSsh);
        }

        string? store = null;
        if (o.StoreSsh is { } ssh)
        {
            // The address every machine uses for it: what fleet.json says when that is this machine, else the machine's
            // address rather than its SSH name, which the others may not know.
            var name = AddMachine.SshHost(ssh);
            var known = existing is not null && Text(existing, "redis") is { } r && r.LastIndexOf(':') is > 0 and var colon ? r[..colon] : null;
            var (address, _) = await AddMachine.AddressAsync(ssh, ct);
            var host = o.StoreHost ?? (known is not null && (known == name || known == address) ? known : address ?? name);
            store = HostPort(host, o.StorePort);
            var ok = await StartStoreAsync(ssh, host, o.StorePort, caDir, ca, stdout, root, o.StoreCommand ?? $"flock fleet init --store-ssh {ssh}", ct);
            if (!ok)
            {
                PrintRoot();
                if (o.RootSteps is null || root.Count == 0)
                    log.WriteLine($"flock: the store (Redis) could not be set up on {ssh}: see above, then run {o.Rerun} again");
                return ExitCodes.Failed;
            }
        }

        if (o.Advertise is { } advertise)
        {
            var name = o.Name ?? (existing is null ? null : Text(existing, "name")) ?? SafeHostName();
            if (!PlanParser.SafeName().IsMatch(name))
            {
                log.WriteLine($"flock: '{name}' may only contain letters, digits, '.', '_' and '-' (--name)");
                return ExitCodes.Usage;
            }
            // Next to the fleet.json it belongs to: for the default file that is ~/.config/flock/fleet, and a fleet.json
            // elsewhere (another fleet, a test) never touches this user's own.
            var changed = false; // what an agent that runs here has loaded
            var tlsDir = existing is not null && Text(existing, "tlsDir") is { } t ? FleetConfig.ExpandHome(t)
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fleetFile))!, "fleet");
            var nodeCert = Path.Combine(tlsDir, FleetCerts.NodeCert);
            var nodeKey = Path.Combine(tlsDir, FleetCerts.NodeKey);
            if (File.Exists(nodeCert) && File.Exists(nodeKey) && AddMachine.CertificateFits(File.ReadAllText(nodeCert), ca, name, [advertise])
                && KeyMatches(File.ReadAllText(nodeCert), File.ReadAllText(nodeKey)))
                stdout.WriteLine($"{name}: certificate in {tlsDir} (existing, kept)");
            else
            {
                changed = File.Exists(nodeCert);
                FleetCerts.Issue(caDir, tlsDir, name, [advertise]);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tlsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                stdout.WriteLine($"{name}: certificate issued for {name}, {advertise} into {tlsDir}");
            }
            var redis = store ?? (existing is null ? null : Text(existing, "redis")) ?? "REDIS-HOST:6390";
            var cfg = new Dictionary<string, object?>
            {
                ["clusterId"] = clusterId,
                ["redis"] = redis,
                ["tlsDir"] = existing is not null && Text(existing, "tlsDir") is { } keepTls ? keepTls : tlsDir,
                ["advertise"] = advertise,
                ["name"] = name,
            };
            // A new file names its ports, so that a later change of flock's defaults never moves a running agent
            // (and its firewall rules) to other ports.
            if (existing is null)
            {
                cfg["siloPort"] = FleetConfig.DefaultSiloPort;
                cfg["gatewayPort"] = FleetConfig.DefaultGatewayPort;
            }
            // Keep what the owner tuned (slots, ports, dotnet, transient, ...).
            foreach (var (k, v) in existing ?? [])
                cfg.TryAdd(k, v);
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            if (File.Exists(fleetFile) && File.ReadAllText(fleetFile) == json)
                stdout.WriteLine($"{name}: {fleetFile} unchanged");
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fleetFile)!);
                changed |= existing is not null;
                await File.WriteAllTextAsync(fleetFile, json, ct);
                stdout.WriteLine($"{name}: wrote {fleetFile} (cluster {clusterId}, store {redis}, advertise {advertise}" +
                                 (existing is null ? ")" : "; other settings kept, comments dropped)"));
            }
            var config = FleetConfig.Load(fleetFile);
            if (store is not null)
            {
                using var tls = FleetTls.Load(config.TlsDir);
                var check = await FleetDiagnostics.ReadAsync(config, tls, ct);
                if (check.StoreProblem is { } p)
                {
                    PrintRoot();
                    log.WriteLine($"flock: {p}: {store}" + (root.Count > 0 ? "; a firewall there keeps it closed" + (o.RootSteps is null ? $": open it as above, then run {o.Rerun} again" : "") : ""));
                    return ExitCodes.Failed;
                }
                root.Clear(); // it answers from here: no firewall is in the way
                stdout.WriteLine($"store: answers at {store} with this machine's certificate");
            }
            // An agent on the old certificate would hold up every other machine's join until the fleet gives up on it.
            if (changed && Path.GetFullPath(fleetFile) == Path.GetFullPath(FleetConfig.DefaultPath) && await FleetCommand.AgentRunsAsync(ct))
                stdout.WriteLine(await FleetCommand.RestartAgentAsync(ct) is { } problem
                    ? $"{name}: restart this machine's agent, it still has the old settings ({problem}): systemctl --user restart flock-agent"
                    : $"{name}: restarted this machine's agent with them");
        }

        PrintRoot();
        if (o.RootSteps is null)
            stdout.WriteLine("next: flock fleet add-machine <name> --ssh <user@host> for each machine (and flock fleet install-agent --start here, to run one on this machine too)");
        return ExitCodes.Passed;
    }

    /// <summary>A JSON object with comments and trailing commas allowed, as <see cref="FleetConfig.Load"/> reads it.</summary>
    public static Dictionary<string, JsonElement> ReadJsonObject(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("not a JSON object");
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    public static string? Text(IReadOnlyDictionary<string, JsonElement> obj, string key) =>
        obj.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    /// <summary><c>host:port</c>, with an IPv6 address in brackets.</summary>
    public static string HostPort(string host, int port) =>
        System.Net.IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{host}]:{port}"
            : $"{host}:{port}";

    /// <summary>True when the private key belongs to the certificate.</summary>
    public static bool KeyMatches(string certPem, string keyPem)
    {
        try
        {
            using var _ = X509Certificate2.CreateFromPem(certPem, keyPem);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private static string SafeHostName()
    {
        var n = new string(Environment.MachineName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray()).Trim('-');
        return n.Length > 0 ? n : "client";
    }

    private static async Task<bool> StartStoreAsync(string ssh, string host, int port, string caDir, X509Certificate2 ca, TextWriter stdout,
        List<RootStep> root, string rerun, CancellationToken ct)
    {
        var remote = new Remote(new HostConfig("store", ssh, 1));
        var probe = await remote.RunScriptAsync(remote.NewScript().Line(FirewallProbe).Line("""
            d="$HOME/.config/flock/redis/tls"
            [ -f "$d/node.crt" ] && echo "cert=$(base64 -w0 < "$d/node.crt")"
            [ -s "$d/node.key" ] && echo key=yes
            if [ -f "$d/node.crt" ] && [ -s "$d/node.key" ] && command -v openssl >/dev/null 2>&1; then
              [ "$(openssl x509 -in "$d/node.crt" -noout -pubkey 2>/dev/null)" = "$(openssl pkey -in "$d/node.key" -pubout 2>/dev/null)" ] \
                && echo keymatch=yes || echo keymatch=no
            fi
            exit 0
            """), ct);
        if (!probe.Ok)
        {
            var (problem, commands) = HostSetup.UnreachableHelp(new HostConfig("store", ssh, 1), probe.ErrorText, rerun);
            stdout.WriteLine($"store: cannot reach {ssh}: {problem}");
            AddMachine.PrintCommands(stdout, commands);
            return false;
        }
        var inventory = await HostSetup.InventoryAsync(remote, HostSetup.InstallDir, ct);
        if (!inventory.Ok)
        {
            stdout.WriteLine($"store: could not look at Docker on {ssh}: {inventory.ErrorText}");
            return false;
        }
        var docker = HostSetup.ParseInventory(inventory.StdOut);
        if (HostSetup.DockerSteps(docker) is { Count: > 0 } dockerSteps)
        {
            stdout.WriteLine($"store: Redis runs in Docker, and {dockerSteps[0].Reason}");
            root.AddRange(dockerSteps);
            return false;
        }
        var kv = probe.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
        root.AddRange(FirewallSteps(kv.GetValueOrDefault("firewall"), "let the fleet reach Redis", [port]));

        string caPem = File.ReadAllText(Path.Combine(caDir, FleetCerts.CaCert)), certPem, keyPem;
        var keep = kv.TryGetValue("cert", out var b64) && kv.GetValueOrDefault("key") == "yes" && kv.GetValueOrDefault("keymatch") != "no"
                   && AddMachine.CertificateFits(System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(b64)), ca, "redis", [host]);
        if (keep)
            (certPem, keyPem) = ("", "");
        else
        {
            var tmp = Directory.CreateTempSubdirectory("flock-store-");
            try
            {
                FleetCerts.Issue(caDir, tmp.FullName, "redis", [host]);
                (certPem, keyPem) = (File.ReadAllText(Path.Combine(tmp.FullName, FleetCerts.NodeCert)), File.ReadAllText(Path.Combine(tmp.FullName, FleetCerts.NodeKey)));
            }
            finally { tmp.Delete(true); }
        }
        // Bind to the store's address when it is an IP; a name could resolve to anything, so then every interface
        // (mutual TLS keeps everyone without a fleet certificate out either way).
        var bind = System.Net.IPAddress.TryParse(host, out _) ? host : "0.0.0.0";
        var start = await remote.RunScriptAsync(remote.NewScript()
            .Var("CA", caPem).Var("CERT", certPem).Var("KEY", keyPem).Var("PORT", port.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Var("BIND", bind).Var("IMAGE", RedisImage).Line(StoreScript), ct);
        if (!start.Ok)
        {
            stdout.WriteLine($"store: could not start Redis on {ssh}: {start.ErrorText}");
            root.Clear(); // Docker's own trouble: opening the firewall would not help
            return false;
        }
        var kept = start.StdOut.Contains("redis=kept", StringComparison.Ordinal);
        stdout.WriteLine($"store: Redis {RedisImage} {(kept ? "already running, left alone," : "running")} on {HostPort(host, port)} " +
                         $"(mutual TLS, AOF in ~/.config/flock/redis/data, restarts with Docker); certificate {(keep ? "kept" : "issued")}");
        return true;
    }

    /// <summary>
    /// Leaves a running store alone when nothing about it changes (same image, port, bind, CA and certificate); otherwise
    /// pulls the image first, so a failed pull never takes a working store down, and only then replaces the container.
    /// The data directory survives either way.
    /// </summary>
    public const string StoreScript = """
        umask 077
        d="$HOME/.config/flock/redis"
        mkdir -p "$d/tls" "$d/data" && chmod 700 "$d" || exit 1
        want="$IMAGE $PORT $BIND $(printf '%s' "$CA" | sha256sum | cut -c1-16)"
        cur="$(docker inspect -f '{{.State.Running}} {{index .Config.Labels "flock.config"}}' flock-redis 2>/dev/null)"
        if [ -z "$CERT" ] && [ "$cur" = "true $want" ]; then echo redis=kept; exit 0; fi
        docker image inspect "$IMAGE" >/dev/null 2>&1 || docker pull -q "$IMAGE" >/dev/null || { echo "could not pull $IMAGE; the old store (if any) is untouched" >&2; exit 1; }
        printf '%s\n' "$CA" > "$d/tls/ca.crt.new" && mv "$d/tls/ca.crt.new" "$d/tls/ca.crt" || exit 1
        if [ -n "$CERT" ]; then
          printf '%s\n' "$KEY" > "$d/tls/node.key.new" && printf '%s\n' "$CERT" > "$d/tls/node.crt.new" \
            && mv "$d/tls/node.key.new" "$d/tls/node.key" && mv "$d/tls/node.crt.new" "$d/tls/node.crt" || exit 1
        fi
        chmod 644 "$d/tls/ca.crt" "$d/tls/node.crt"; chmod 600 "$d/tls/node.key"
        docker rm -f flock-redis >/dev/null 2>&1
        docker run -d --name flock-redis --restart unless-stopped --network host --user "$(id -u):$(id -g)" --label "flock.config=$want" \
          -v "$d/tls:/tls:ro,z" -v "$d/data:/data:z" "$IMAGE" redis-server --port 0 --tls-port "$PORT" --bind "$BIND" \
          --tls-cert-file /tls/node.crt --tls-key-file /tls/node.key --tls-ca-cert-file /tls/ca.crt --tls-auth-clients yes \
          --appendonly yes --appendfsync everysec --dir /data >/dev/null || exit 1
        sleep 3
        [ "$(docker inspect -f '{{.State.Running}} {{.RestartCount}}' flock-redis)" = "true 0" ] \
          || { echo "Redis did not stay up:" >&2; docker logs flock-redis 2>&1 | tail -n 5 >&2; docker rm -f flock-redis >/dev/null 2>&1; exit 1; }
        echo redis=started
        """;

    /// <summary>
    /// Prints <c>firewall=firewalld|ufw|unknown</c>, or nothing without one that is on. <c>ufw status</c> needs root, its
    /// configuration does not; <c>firewall-cmd --state</c> does too on Fedora (over SSH), systemd's answer does not.
    /// </summary>
    public const string FirewallProbe = """
        if command -v firewall-cmd >/dev/null 2>&1 && { firewall-cmd --state >/dev/null 2>&1 || systemctl is-active --quiet firewalld 2>/dev/null; }; then echo firewall=firewalld
        elif command -v ufw >/dev/null 2>&1; then
          if ufw status 2>/dev/null | grep -q "Status: active"; then echo firewall=ufw
          elif [ -r /etc/ufw/ufw.conf ]; then grep -qiE '^ENABLED="?yes' /etc/ufw/ufw.conf && echo firewall=ufw
          else echo firewall=unknown; fi
        fi
        """;

    /// <summary>The command that opens <paramref name="ports"/>, for the firewall the probe saw (or could not read without root).</summary>
    public static IReadOnlyList<RootStep> FirewallSteps(string? firewall, string reason, IReadOnlyList<int> ports)
    {
        var ufw = $"sudo ufw allow {string.Join(',', ports)}/tcp";
        return firewall switch
        {
            "firewalld" => [new RootStep(reason, $"sudo firewall-cmd --permanent {string.Join(' ', ports.Select(p => $"--add-port={p}/tcp"))} && sudo firewall-cmd --reload")],
            "ufw" => [new RootStep(reason, ufw)],
            "unknown" => [new RootStep($"{reason} (ufw is installed; whether it is on cannot be read without root, and the rule does no harm if it is off)", ufw)],
            _ => [],
        };
    }
}
