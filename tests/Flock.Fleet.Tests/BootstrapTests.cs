using System.Diagnostics;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class BootstrapTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private async Task<(int Code, string Out, string Err)> Init(InitOptions o)
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await Bootstrap.RunAsync(o, stdout, stderr, CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Init_again_keeps_cluster_name_tls_dir_and_tuned_settings_of_a_commented_fleet_json()
    {
        var fleetFile = _dir.Combine("fleet.json");
        var tlsDir = _dir.Combine("tls");
        File.WriteAllText(fleetFile, $$"""
            {
              // from samples/fleet.json
              "clusterId": "work",
              "redis": "store.lan:6390",
              "tlsDir": "{{tlsDir}}",
              "advertise": "192.168.178.91",
              "name": "desktop",
              "slots": 3,
              "gatewayPort": 30312,
            }
            """);
        var (code, stdout, stderr) = await Init(new InitOptions(_dir.Combine("ca"), null, "192.168.178.91", FleetFile: fleetFile));
        Assert.True(code == ExitCodes.Passed, stderr);
        var cfg = FleetConfig.Load(fleetFile);
        Assert.Equal(("work", "desktop", tlsDir, 3, 30312, "store.lan:6390"), (cfg.ClusterId, cfg.Name, cfg.TlsDir, cfg.Slots, cfg.GatewayPort, cfg.Redis));
        Assert.True(File.Exists(Path.Combine(tlsDir, FleetCerts.NodeKey)));
        Assert.Contains("issued for desktop", stdout);

        // A third time: the certificate is kept and the file left as it is.
        var written = File.ReadAllText(fleetFile);
        (code, stdout, stderr) = await Init(new InitOptions(_dir.Combine("ca"), null, "192.168.178.91", FleetFile: fleetFile));
        Assert.True(code == ExitCodes.Passed, stderr);
        Assert.Contains("existing, kept", stdout);
        Assert.Contains("unchanged", stdout);
        Assert.Equal(written, File.ReadAllText(fleetFile));
    }

    [Fact]
    public async Task Init_with_another_cluster_id_is_refused_before_anything_changes()
    {
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, """{ "clusterId": "work", "redis": "r:6390" }""");
        var (code, _, stderr) = await Init(new InitOptions(_dir.Combine("ca"), "home", "192.168.178.91", FleetFile: fleetFile));
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("for fleet 'work'", stderr);
        Assert.False(Directory.Exists(_dir.Combine("ca")));
    }

    [Fact]
    public async Task Init_on_a_fleet_json_that_is_not_json_changes_nothing()
    {
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, "{ \"clusterId\": ");
        var (code, _, stderr) = await Init(new InitOptions(_dir.Combine("ca"), null, "192.168.178.91", FleetFile: fleetFile));
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("not valid JSON", stderr);
        Assert.False(Directory.Exists(_dir.Combine("ca")));
    }

    [Fact]
    public async Task A_certificate_whose_key_was_replaced_is_issued_again()
    {
        var fleetFile = _dir.Combine("fleet.json");
        var tlsDir = _dir.Combine("tls");
        File.WriteAllText(fleetFile, $$"""{ "clusterId": "home", "redis": "r:6390", "tlsDir": "{{tlsDir}}", "name": "laptop" }""");
        Assert.Equal(ExitCodes.Passed, (await Init(new InitOptions(_dir.Combine("ca"), null, "10.0.0.2", FleetFile: fleetFile))).Code);
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("other"), "laptop", ["10.0.0.2"]);
        File.Copy(_dir.Combine("other", FleetCerts.NodeKey), Path.Combine(tlsDir, FleetCerts.NodeKey), overwrite: true);
        Assert.False(Bootstrap.KeyMatches(File.ReadAllText(Path.Combine(tlsDir, FleetCerts.NodeCert)), File.ReadAllText(Path.Combine(tlsDir, FleetCerts.NodeKey))));
        var (code, stdout, _) = await Init(new InitOptions(_dir.Combine("ca"), null, "10.0.0.2", FleetFile: fleetFile));
        Assert.Equal(ExitCodes.Passed, code);
        Assert.Contains("issued for laptop", stdout);
        Assert.True(Bootstrap.KeyMatches(File.ReadAllText(Path.Combine(tlsDir, FleetCerts.NodeCert)), File.ReadAllText(Path.Combine(tlsDir, FleetCerts.NodeKey))));
    }

    [Fact]
    public async Task A_fleet_json_init_creates_names_its_ports()
    {
        // So that a later change of flock's defaults never moves a running agent and its firewall rules.
        var fleetFile = _dir.Combine("new", "fleet.json");
        Assert.Equal(ExitCodes.Passed, (await Init(new InitOptions(_dir.Combine("ca"), null, "10.0.0.2", FleetFile: fleetFile))).Code);
        var cfg = FleetConfig.Load(fleetFile);
        Assert.Equal((11311, 30311), (cfg.SiloPort, cfg.GatewayPort));
        Assert.Contains("\"siloPort\": 11311", File.ReadAllText(fleetFile));
        // Its certificate goes next to it, not into this user's ~/.config/flock/fleet.
        Assert.Equal(_dir.Combine("new", "fleet"), cfg.TlsDir);
        Assert.True(File.Exists(_dir.Combine("new", "fleet", FleetCerts.NodeKey)));
        // Code travels over the cluster's connections: nothing in the file is about how.
        Assert.DoesNotContain("transfer", File.ReadAllText(fleetFile));
        Assert.DoesNotContain("clientPort", File.ReadAllText(fleetFile));
    }

    [Fact]
    public async Task Without_advertise_init_takes_the_address_toward_the_store()
    {
        Assert.Equal("127.0.0.1", Bootstrap.LocalAddressToward("127.0.0.1"));
        Assert.Null(Bootstrap.LocalAddressToward("name-that-does-not-resolve.invalid"));
        var (code, _, stderr) = await Init(new InitOptions(_dir.Combine("ca"), null, StoreSsh: "u@name-that-does-not-resolve.invalid", FleetFile: _dir.Combine("fleet.json")));
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--advertise <this machine's LAN address>", stderr);
        Assert.False(Directory.Exists(_dir.Combine("ca")));
    }

    [Theory]
    [InlineData("192.168.178.10", 6390, "192.168.178.10:6390")]
    [InlineData("store.lan", 6390, "store.lan:6390")]
    [InlineData("fd00::10", 6390, "[fd00::10]:6390")]
    public void The_store_address_brackets_ipv6(string host, int port, string expected) =>
        Assert.Equal(expected, Bootstrap.HostPort(host, port));

    /// <summary>Runs <see cref="Bootstrap.StoreScript"/> against a fake docker that records what it was asked to do.</summary>
    private (int Code, string[] Calls, string Stdout) Store(string inspect, bool imagePresent, bool pullWorks, string cert)
    {
        var bin = _dir.Combine("bin");
        Directory.CreateDirectory(bin);
        var calls = _dir.Combine("calls");
        File.WriteAllText(calls, "");
        var docker = Path.Combine(bin, "docker");
        File.WriteAllText(docker, $$"""
            #!/usr/bin/env bash
            echo "$*" >> '{{calls}}'
            case "$1 $2" in
              "inspect -f") case "$3" in *Labels*) [ -n '{{inspect}}' ] && echo '{{inspect}}' || exit 1 ;; *) echo "true 0" ;; esac ;;
              "image inspect") {{(imagePresent ? "exit 0" : "exit 1")}} ;;
              "pull -q") {{(pullWorks ? "exit 0" : "exit 1")}} ;;
            esac
            exit 0
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(docker, (UnixFileMode)0b111_101_101);
        var home = _dir.Combine("home");
        Directory.CreateDirectory(home);
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(Bootstrap.StoreScript.Replace("sleep 3", ":"));
        psi.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["HOME"] = home;
        foreach (var (k, v) in new[] { ("CA", "ca-pem"), ("CERT", cert), ("KEY", cert.Length > 0 ? "key-pem" : ""), ("PORT", "6390"), ("BIND", "10.0.0.1"), ("IMAGE", "redis:x") })
            psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, File.ReadAllLines(calls), stdout);
    }

    private static string Want()
    {
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("ca-pem"u8))[..16];
        return $"redis:x 6390 10.0.0.1 {hash}";
    }

    [Fact]
    public void A_running_store_with_the_same_settings_and_certificate_is_left_alone()
    {
        var (code, calls, stdout) = Store($"true {Want()}", imagePresent: true, pullWorks: true, cert: "");
        Assert.Equal(0, code);
        Assert.Contains("redis=kept", stdout);
        Assert.DoesNotContain(calls, c => c.StartsWith("rm", StringComparison.Ordinal) || c.StartsWith("run", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_pull_leaves_the_running_store_untouched()
    {
        var (code, calls, _) = Store("true redis:old 6390 10.0.0.1 x", imagePresent: false, pullWorks: false, cert: "");
        Assert.NotEqual(0, code);
        Assert.Contains(calls, c => c.StartsWith("pull", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.StartsWith("rm", StringComparison.Ordinal));
    }

    [Fact]
    public void A_new_certificate_or_changed_settings_replace_the_container()
    {
        var (code, calls, stdout) = Store($"true {Want()}", imagePresent: true, pullWorks: true, cert: "new-cert");
        Assert.Equal(0, code);
        Assert.Contains("redis=started", stdout);
        Assert.Contains(calls, c => c.StartsWith("rm -f flock-redis", StringComparison.Ordinal));
        Assert.Contains(calls, c => c.StartsWith("run -d", StringComparison.Ordinal) && c.Contains($"flock.config={Want()}"));
        Assert.Equal("new-cert\n", File.ReadAllText(_dir.Combine("home", ".config", "flock", "redis", "tls", "node.crt")));
    }

    [Fact]
    public void An_unreadable_firewall_still_gets_its_steps()
    {
        var step = Assert.Single(Bootstrap.FirewallSteps("unknown", "let the fleet reach Redis", [6390]));
        Assert.Contains("sudo ufw allow 6390/tcp", step.Command);
        Assert.DoesNotContain("#", step.Command);
        Assert.Empty(Bootstrap.FirewallSteps(null, "r", [6390]));
    }

    [Fact]
    public void A_second_plain_init_keeps_the_ca()
    {
        using var w = new StringWriter();
        Assert.Equal(ExitCodes.Passed, FleetCommand.Init(_dir.Combine("ca"), "home", w, w));
        var before = File.ReadAllBytes(_dir.Combine("ca", FleetCerts.CaCert));
        Assert.Equal(ExitCodes.Passed, FleetCommand.Init(_dir.Combine("ca"), "home", w, w));
        Assert.Equal(before, File.ReadAllBytes(_dir.Combine("ca", FleetCerts.CaCert)));
        Assert.Contains("existing, kept", w.ToString());
    }
}
