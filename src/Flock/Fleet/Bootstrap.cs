using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Flock.Fleet;

/// <param name="Advertise">This machine's LAN address: when set, it gets its own certificate and fleet.json.</param>
/// <param name="StoreSsh">The always-on machine for Redis (<c>user@host</c>); Redis runs there in Docker.</param>
/// <param name="StoreHost">The store's address as the fleet reaches it (default: the SSH host).</param>
public sealed record InitOptions(
    string? CaDir,
    string ClusterId,
    string? Advertise = null,
    string? Name = null,
    string? StoreSsh = null,
    string? StoreHost = null,
    int StorePort = 6390,
    string? FleetFile = null);

/// <summary>
/// <c>flock fleet init</c> with <c>--advertise</c> and <c>--store-ssh</c>: everything the machine holding the CA needs in
/// one go. The CA (created once, reused after), this machine's certificate and fleet.json, and Redis with mutual TLS on
/// the always-on machine, started over SSH in Docker (<c>--restart unless-stopped</c>, AOF on a data directory).
/// Without root; what needs it is printed. Safe to run again.
/// </summary>
public static class Bootstrap
{
    public const string RedisImage = "redis:8.0.2-alpine";

    public static async Task<int> RunAsync(InitOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        if (!PlanParser.SafeName().IsMatch(o.ClusterId))
        {
            log.WriteLine($"flock: cluster id '{o.ClusterId}' may only contain letters, digits, '.', '_' and '-'");
            return ExitCodes.Usage;
        }
        var caDir = o.CaDir ?? FleetCommand.DefaultCaDir;
        if (File.Exists(Path.Combine(caDir, FleetCerts.CaCert)))
            stdout.WriteLine($"fleet CA: {caDir} (existing, kept)");
        else
        {
            FleetCerts.CreateCa(caDir, o.ClusterId);
            stdout.WriteLine($"fleet CA: created in {caDir} (keep {FleetCerts.CaKey} on this machine only)");
        }
        using var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(caDir, FleetCerts.CaCert));
        var root = new List<RootStep>();

        string? store = null;
        if (o.StoreSsh is { } ssh)
        {
            var host = o.StoreHost ?? AddMachine.SshHost(ssh);
            store = $"{host}:{o.StorePort}";
            var ok = await StartStoreAsync(ssh, host, o.StorePort, caDir, ca, stdout, root, ct);
            if (!ok)
            {
                Print(stdout, root);
                log.WriteLine($"flock: Redis is not running on {ssh}; see above");
                return ExitCodes.Failed;
            }
        }

        if (o.Advertise is { } advertise)
        {
            var name = o.Name ?? SafeHostName();
            var tlsDir = FleetConfig.DefaultTlsDir;
            var nodeCert = Path.Combine(tlsDir, FleetCerts.NodeCert);
            if (File.Exists(nodeCert) && AddMachine.CertificateFits(File.ReadAllText(nodeCert), ca, name, [advertise]))
                stdout.WriteLine($"{name}: certificate in {tlsDir} (existing, kept)");
            else
            {
                FleetCerts.Issue(caDir, tlsDir, name, [advertise]);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(tlsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                stdout.WriteLine($"{name}: certificate issued for {name}, {advertise} into {tlsDir}");
            }
            var fleetFile = o.FleetFile ?? FleetConfig.DefaultPath;
            var existing = File.Exists(fleetFile) ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(fleetFile)) : null;
            var cfg = new Dictionary<string, object?>
            {
                ["clusterId"] = o.ClusterId,
                ["redis"] = store ?? (existing?.TryGetValue("redis", out var r) == true ? r.GetString() : null) ?? "REDIS-HOST:6390",
                ["tlsDir"] = tlsDir,
                ["advertise"] = advertise,
                ["name"] = name,
            };
            // Keep what the owner tuned (slots, ports, dotnet, transient, ...).
            foreach (var (k, v) in existing ?? [])
                cfg.TryAdd(k, v);
            Directory.CreateDirectory(Path.GetDirectoryName(fleetFile)!);
            await File.WriteAllTextAsync(fleetFile, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }) + "\n", ct);
            stdout.WriteLine($"{name}: wrote {fleetFile} (cluster {o.ClusterId}, store {cfg["redis"]}, advertise {advertise})");
            root.AddRange(AddMachine.ClientRootSteps(await AddMachine.LocalFirewallAsync(ct), 7480));
            if (store is not null)
            {
                using var tls = FleetTls.Load(tlsDir);
                var check = await FleetDiagnostics.ReadAsync(FleetConfig.Load(fleetFile), tls, ct);
                if (check.StoreProblem is { } p)
                {
                    Print(stdout, root);
                    log.WriteLine($"flock: {p}: {store}");
                    return ExitCodes.Failed;
                }
                stdout.WriteLine($"store: answers at {store} with this machine's certificate");
            }
        }

        Print(stdout, root);
        stdout.WriteLine("next: flock fleet add-machine <name> --ssh <user@host> for each machine (and flock fleet install-agent --start here, to run one on this machine too)");
        return ExitCodes.Passed;
    }

    private static string SafeHostName()
    {
        var n = new string(Environment.MachineName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray()).Trim('-');
        return n.Length > 0 ? n : "client";
    }

    private static async Task<bool> StartStoreAsync(string ssh, string host, int port, string caDir, X509Certificate2 ca, TextWriter stdout,
        List<RootStep> root, CancellationToken ct)
    {
        var remote = new Remote(new HostConfig("store", ssh, 1));
        var probe = await remote.RunScriptAsync(remote.NewScript().Line("""
            echo "user=$(id -un)"
            if command -v docker >/dev/null 2>&1; then docker info >/dev/null 2>&1 && echo docker=ok || echo docker=denied; else echo docker=missing; fi
            if command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then echo firewall=firewalld
            elif command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then echo firewall=ufw; fi
            c="$HOME/.config/flock/redis/tls/node.crt"; [ -f "$c" ] && echo "cert=$(base64 -w0 < "$c")"
            exit 0
            """), ct);
        if (!probe.Ok)
        {
            stdout.WriteLine($"store: cannot reach {ssh}: {probe.ErrorText}");
            return false;
        }
        var kv = probe.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        var user = kv.GetValueOrDefault("user", "?");
        switch (kv.GetValueOrDefault("docker"))
        {
            case "missing":
                root.Add(new RootStep("Redis runs in Docker", "sudo apt-get install -y docker.io && sudo systemctl enable --now docker", $"on {host}"));
                root.Add(new RootStep("Redis runs in Docker", $"sudo usermod -aG docker {user}   # then run flock fleet init again", $"on {host}"));
                return false;
            case "denied":
                root.Add(new RootStep("this user may not use Docker", $"sudo usermod -aG docker {user}   # then run flock fleet init again", $"on {host}"));
                return false;
        }
        switch (kv.GetValueOrDefault("firewall"))
        {
            case "firewalld":
                root.Add(new RootStep("let the fleet reach Redis", $"sudo firewall-cmd --permanent --add-port={port}/tcp && sudo firewall-cmd --reload", $"on {host}"));
                break;
            case "ufw":
                root.Add(new RootStep("let the fleet reach Redis", $"sudo ufw allow {port}/tcp", $"on {host}"));
                break;
        }

        string caPem = File.ReadAllText(Path.Combine(caDir, FleetCerts.CaCert)), certPem, keyPem;
        var keep = kv.TryGetValue("cert", out var b64) && AddMachine.CertificateFits(System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(b64)), ca, "redis", [host]);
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
            .Var("BIND", bind).Var("IMAGE", RedisImage).Line("""
            umask 077
            d="$HOME/.config/flock/redis"
            mkdir -p "$d/tls" "$d/data" && chmod 700 "$d" || exit 1
            printf '%s\n' "$CA" > "$d/tls/ca.crt"
            if [ -n "$CERT" ]; then printf '%s\n' "$CERT" > "$d/tls/node.crt"; printf '%s\n' "$KEY" > "$d/tls/node.key"; fi
            chmod 644 "$d/tls/ca.crt" "$d/tls/node.crt"; chmod 600 "$d/tls/node.key"
            docker rm -f flock-redis >/dev/null 2>&1
            docker run -d --name flock-redis --restart unless-stopped --network host --user "$(id -u):$(id -g)" \
              -v "$d/tls:/tls:ro" -v "$d/data:/data" "$IMAGE" redis-server --port 0 --tls-port "$PORT" --bind "$BIND" \
              --tls-cert-file /tls/node.crt --tls-key-file /tls/node.key --tls-ca-cert-file /tls/ca.crt --tls-auth-clients yes \
              --appendonly yes --appendfsync everysec --dir /data >/dev/null || exit 1
            sleep 3
            [ "$(docker inspect -f '{{.State.Running}} {{.RestartCount}}' flock-redis)" = "true 0" ] \
              || { echo "Redis did not stay up:" >&2; docker logs flock-redis 2>&1 | tail -n 5 >&2; exit 1; }
            """), ct);
        if (!start.Ok)
        {
            stdout.WriteLine($"store: could not start Redis on {ssh}: {start.ErrorText}");
            return false;
        }
        stdout.WriteLine($"store: Redis {RedisImage} running on {host}:{port} (mutual TLS, AOF in ~/.config/flock/redis/data, restarts with Docker); certificate {(keep ? "kept" : "issued")}");
        return true;
    }

    private static void Print(TextWriter stdout, IReadOnlyList<RootStep> steps)
    {
        if (steps.Count == 0)
            return;
        stdout.WriteLine("run these with root (not done by flock):");
        foreach (var where in steps.DistinctBy(s => s.Command).GroupBy(s => s.Where ?? "here"))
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
}
