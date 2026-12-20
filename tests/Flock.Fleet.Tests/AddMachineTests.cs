using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class AddMachineTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("stefan@192.168.178.71", "192.168.178.71")]
    [InlineData("desktop", "desktop")]
    [InlineData("ssh://dev@127.0.0.1:2222", "127.0.0.1")]
    [InlineData("ssh://dev@[fe80::1]:2222", "fe80::1")]
    public void The_ssh_host_is_the_default_advertise_address(string ssh, string host) =>
        Assert.Equal(host, AddMachine.SshHost(ssh));

    [Fact]
    public void The_probe_is_read_from_key_value_lines()
    {
        var p = MachineProbe.Parse("user=stefan\nusersystemd=yes\nlinger=no\nfirewall=firewalld\nflockhash=abc\nnoise\n");
        Assert.Equal("stefan", p.User);
        Assert.True(p.UserSystemd);
        Assert.False(p.Linger);
        Assert.Equal("firewalld", p.Firewall);
        Assert.Equal("abc", p.FlockHash);
        Assert.Null(p.NodeCert);
    }

    [Fact]
    public void Root_steps_are_printed_for_linger_and_the_firewall_and_nothing_else()
    {
        var o = new MachineSettings("192.168.178.71", "r:6390", 1, 11111, 30000, false);
        var steps = AddMachine.RootStepsFor(new MachineProbe("stefan", true, false, "firewalld", null, null, null), o);
        Assert.Contains(steps, s => s.Command == "sudo loginctl enable-linger stefan");
        Assert.Contains(steps, s => s.Command.Contains("--add-port=11111/tcp --add-port=30000/tcp"));
        Assert.Empty(AddMachine.RootStepsFor(new MachineProbe("stefan", true, true, null, null, null, null), o));
        Assert.Contains(AddMachine.RootStepsFor(new MachineProbe("u", true, true, "ufw", null, null, null), o),
            s => s.Command == "sudo ufw allow 11111,30000/tcp");
    }

    [Fact]
    public void The_client_port_is_opened_on_this_machine_when_a_firewall_is_active()
    {
        Assert.Equal("sudo ufw allow 7480,7481,7482,7483/tcp", Assert.Single(AddMachine.ClientRootSteps("ufw", 7480)).Command);
        Assert.Contains("--add-port=7480/tcp", Assert.Single(AddMachine.ClientRootSteps("firewalld", 7480)).Command);
        Assert.Empty(AddMachine.ClientRootSteps(null, 7480));
        // Installed, but unreadable without root (ufw status needs it): both commands, marked as conditional.
        var unknown = Assert.Single(AddMachine.ClientRootSteps("unknown", 7480));
        Assert.Contains("sudo ufw allow 7480,7481,7482,7483/tcp", unknown.Command);
        Assert.Contains("--add-port=7480/tcp", unknown.Command);
        Assert.Contains("unreadable without root", unknown.Reason);
    }

    [Fact]
    public void A_certificate_is_kept_only_when_it_is_from_this_ca_for_this_name_and_has_every_address()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "t");
        FleetCerts.CreateCa(_dir.Combine("other"), "o");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("d"), "desktop", ["192.168.178.71"]);
        FleetCerts.Issue(_dir.Combine("other"), _dir.Combine("x"), "desktop", ["192.168.178.71"]);
        using var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(_dir.Combine("ca", "ca.crt"));
        var pem = File.ReadAllText(_dir.Combine("d", "node.crt"));
        Assert.True(AddMachine.CertificateFits(pem, ca, "desktop", ["192.168.178.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "laptop", ["192.168.178.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "desktop", ["192.168.178.99"]));
        Assert.False(AddMachine.CertificateFits(File.ReadAllText(_dir.Combine("x", "node.crt")), ca, "desktop", []));
        Assert.False(AddMachine.CertificateFits("not a certificate", ca, "desktop", []));
    }

    [Fact]
    public void The_machines_fleet_json_takes_cluster_and_store_from_this_one()
    {
        var local = new FleetConfig("home", "192.168.178.91:6390", "/x", "192.168.178.91", ClientPort: 7480);
        var set = MachineSettings.Resolve(new AddMachineOptions("desktop", "s@192.168.178.71", [], Slots: 2, Transient: true), local, null);
        var json = AddMachine.RemoteFleetJson(local, "desktop", set, "/home/s/.dotnet/dotnet");
        var path = _dir.Combine("fleet.json");
        File.WriteAllText(path, json);
        var cfg = FleetConfig.Load(path);
        Assert.Equal(("home", "192.168.178.91:6390", "192.168.178.71", "desktop", 2), (cfg.ClusterId, cfg.Redis, cfg.Advertise, cfg.Name, cfg.Slots));
        Assert.True(cfg.Transient);
        Assert.Equal("/home/s/.dotnet/dotnet", cfg.Dotnet);
        Assert.EndsWith(Path.Combine(".config", "flock", "fleet"), cfg.TlsDir);
    }

    [Fact]
    public void Running_it_again_keeps_what_the_machines_fleet_json_says_unless_an_option_overrides_it()
    {
        var local = new FleetConfig("home", "192.168.178.91:6390", "/x", "192.168.178.91");
        var remote = Bootstrap.ReadJsonObject("""
            {
              // tuned by hand
              "clusterId": "home", "redis": "store.lan:6390", "advertise": "192.168.178.71", "slots": 3,
              "siloPort": 11200, "gatewayPort": 30200, "transient": true, "flockHome": "/data/flock", "probeTimeoutSeconds": 5,
            }
            """);
        var again = MachineSettings.Resolve(new AddMachineOptions("desktop", "s@desktop", []), local, remote);
        Assert.Equal(new MachineSettings("192.168.178.71", "store.lan:6390", 3, 11200, 30200, true), again);
        var overridden = MachineSettings.Resolve(new AddMachineOptions("desktop", "s@desktop", [], Slots: 1, Transient: false, Redis: "10.0.0.1:6390"), local, remote);
        Assert.Equal((1, false, "10.0.0.1:6390", 11200), (overridden.Slots, overridden.Transient, overridden.Redis, overridden.SiloPort));

        var path = _dir.Combine("fleet.json");
        File.WriteAllText(path, AddMachine.RemoteFleetJson(local, "desktop", again, "/d/dotnet", remote));
        var cfg = FleetConfig.Load(path);
        Assert.Equal(("/data/flock", 5.0, 3, 11200), (cfg.FlockHome, cfg.ProbeTimeoutSeconds, cfg.Slots, cfg.SiloPort));
        Assert.Equal("/d/dotnet", cfg.Dotnet);
    }

    [Fact]
    public void Without_anything_given_or_recorded_the_defaults_and_the_ssh_host_apply()
    {
        var local = new FleetConfig("home", "192.168.178.91:6390", "/x", "192.168.178.91");
        // Not 11111/30000: Orleans' UseLocalhostClustering() binds those, and NEXT's tests do.
        Assert.Equal(new MachineSettings("desktop.lan", "192.168.178.91:6390", 1, 11311, 30311, false),
            MachineSettings.Resolve(new AddMachineOptions("desktop", "ssh://s@desktop.lan:2222", []), local, null));
        Assert.Equal("10.0.0.7", MachineSettings.Resolve(new AddMachineOptions("d", "s@desktop", ["desktop.lan", "10.0.0.7"]), local, null).Advertise);
    }

    [Fact]
    public void The_probe_reports_key_presence_key_match_and_the_current_fleet_json()
    {
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"slots\": 4}"));
        var p = MachineProbe.Parse($"user=u\nnodekey=yes\nkeymatch=no\nfleetjson={b64}\n");
        Assert.Equal((true, (bool?)false, "{\"slots\": 4}"), (p.NodeKey, p.KeyMatch, p.FleetJson));
        var q = MachineProbe.Parse("user=u\n");
        Assert.Equal((false, (bool?)null, (string?)null), (q.NodeKey, q.KeyMatch, q.FleetJson));
    }

    [Fact]
    public void Only_a_status_reported_after_the_restart_counts_as_joined()
    {
        var started = AddMachine.StartedAt("noise\nstarted=1766167200.250000000\n")!.Value;
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1766167200250), started);
        Assert.Null(AddMachine.StartedAt("nothing"));
        MachineView V(DateTimeOffset at, bool online = true) =>
            new(new MachineStatus("desktop", "s", "v", 3, 4, 0, 1, 1, 1, 0, false, null, [], [], at), online);
        Assert.False(AddMachine.Joined(V(started.AddSeconds(-1)), "desktop", started)); // the old agent, not yet dropped
        Assert.True(AddMachine.Joined(V(started.AddSeconds(4)), "desktop", started));
        Assert.False(AddMachine.Joined(V(started.AddSeconds(4), online: false), "desktop", started));
        Assert.False(AddMachine.Joined(V(started.AddSeconds(4)), "laptop", started));
        Assert.True(AddMachine.Joined(V(started.AddSeconds(-1)), "desktop", null));
    }

    [Fact]
    public void Host_setup_advice_about_hosts_json_is_not_shown_for_a_fleet_machine() =>
        Assert.Equal(["dotnet: x is still missing"], AddMachine.FleetSetupNotes(
        [
            "flock uses no dotnet (none on PATH) on this host; set \"dotnet\": \"~/.dotnet/dotnet\" for desktop in hosts.json",
            "dotnet: x is still missing",
        ]));

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_plan_that_cannot_be_read_stops_add_machine_before_anything_else()
    {
        var log = new StringWriter();
        var rc = await AddMachine.RunAsync(new AddMachineOptions("desktop", "nobody@unreachable.invalid", [],
            FleetFile: _dir.Combine("no-fleet.json"), PlanPath: _dir.Combine("missing-plan.json")), new StringWriter(), log, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Usage, rc);
        Assert.Contains("--plan", log.ToString());
    }

    [Fact]
    public void A_plan_install_always_carries_the_runtime_flock_runs_on()
    {
        // A repository on .NET 8: its install alone would give ~/.dotnet no runtime 10, and the agent runs from there.
        var plan = new SetupRequirements("8.0.400", "latestFeature", null, [8], ["global.json"]);
        var req = AddMachine.WithFlockRuntime(plan);
        Assert.Equal([8, 10], req.RuntimeMajors);
        Assert.Equal("8.0.400", req.SdkVersion);
        Assert.Equal([11], AddMachine.WithFlockRuntime(plan with { RuntimeMajors = [11, 10] }).RuntimeMajors.Except([10]));
    }

    [Fact]
    public void The_missing_tools_script_names_what_is_not_there()
    {
        using var home = new TempDir();
        Directory.CreateDirectory(home.Combine(".cache", "ms-playwright", "chromium_headless_shell-1248"));
        var psi = new System.Diagnostics.ProcessStartInfo("bash") { RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(AddMachine.MissingToolsScript);
        psi.Environment["HOME"] = home.Path;
        psi.Environment["REQS"] = "bash\nno-such-tool-x\n~/.cache/ms-playwright/chromium_headless_shell-1248\n~/.cache/ms-playwright/chromium-*\n\n";
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(["no-such-tool-x", "~/.cache/ms-playwright/chromium-*"], stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void The_root_steps_of_a_machine_come_as_one_ssh_command_too()
    {
        var steps = new[]
        {
            new RootStep("ICU", "sudo apt-get update && sudo apt-get install -y libicu-dev"),
            new RootStep("linger", "sudo loginctl enable-linger dev"),
            new RootStep("client port", "sudo ufw allow 7480/tcp", "on this machine"),
            new RootStep("quote", "echo 'x'"),
            new RootStep("advice", "# e.g. sudo loginctl enable-linger dev   (needs systemd)"),
        };
        Assert.Equal("""ssh -t dev@desktop 'sudo apt-get update && sudo apt-get install -y libicu-dev && sudo loginctl enable-linger dev && echo '\''x'\'''""",
            AddMachine.RootOneLiner("dev@desktop", steps));
        Assert.Null(AddMachine.RootOneLiner("dev@desktop", [steps[2], steps[4]]));
    }
}
