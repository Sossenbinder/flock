using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class AddMachineTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("dev@192.0.2.71", "192.0.2.71")]
    [InlineData("desktop", "desktop")]
    [InlineData("ssh://dev@127.0.0.1:2222", "127.0.0.1")]
    [InlineData("ssh://dev@[fe80::1]:2222", "fe80::1")]
    public void The_ssh_host_is_the_default_advertise_address(string ssh, string host) =>
        Assert.Equal(host, AddMachine.SshHost(ssh));

    [Fact]
    public void The_probe_is_read_from_key_value_lines()
    {
        var p = MachineProbe.Parse("user=dev\nusersystemd=yes\nlinger=no\nfirewall=firewalld\nflockhash=abc\nnoise\n");
        Assert.Equal("dev", p.User);
        Assert.True(p.UserSystemd);
        Assert.False(p.Linger);
        Assert.Equal("firewalld", p.Firewall);
        Assert.Equal("abc", p.FlockHash);
        Assert.Null(p.NodeCert);
    }

    [Fact]
    public void Root_steps_are_printed_for_linger_and_the_firewall_and_nothing_else()
    {
        static IReadOnlyList<RootStep> For(MachineProbe p, bool firewall = true) => AddMachine.RootStepsFor(p, 11111, 30000, firewall);
        var steps = For(new MachineProbe("dev", true, false, "firewalld", null, null, null));
        Assert.Contains(steps, s => s.Command == "sudo loginctl enable-linger dev");
        Assert.Contains(steps, s => s.Command.Contains("--add-port=11111/tcp --add-port=30000/tcp"));
        Assert.Empty(For(new MachineProbe("dev", true, true, null, null, null, null)));
        Assert.Empty(For(new MachineProbe("dev", true, true, "ufw", null, null, null), firewall: false)); // its ports answered
        Assert.Contains(For(new MachineProbe("u", true, true, "ufw", null, null, null)),
            s => s.Command == "sudo ufw allow 11111,30000/tcp");
    }

    [Fact]
    public void A_machine_without_ICU_or_whose_user_manager_lacks_the_docker_group_gets_the_step_for_it()
    {
        var p = MachineProbe.Parse("user=dev\nuid=1000\nusersystemd=yes\nlinger=yes\npm=apt-get\nicu=no\nstalegroups=yes\n");
        Assert.Equal(["sudo apt-get update && sudo apt-get install -y libicu-dev", "sudo systemctl restart user@1000.service"],
            AddMachine.RootStepsFor(p, 1, 2, firewall: true).Select(s => s.Command));
        // Restarting the user manager would end a desktop session: advice, never part of the one line to paste.
        var desktop = AddMachine.StaleGroupsStep(p with { Graphical = true });
        Assert.Null(AddMachine.RootOneLiner("dev@d", [desktop]));
    }

    [Theory]
    [InlineData("dev@192.0.2.71", "192.0.2.71")]
    [InlineData("ssh://dev@localhost:2222", "localhost")]
    public async Task An_address_is_taken_as_it_is(string ssh, string address) =>
        Assert.Equal((address, null), await AddMachine.AddressAsync(ssh, CancellationToken.None));

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_name_that_nobody_can_resolve_is_said_and_not_advertised()
    {
        var (address, problem) = await AddMachine.AddressAsync("dev@name-that-does-not-resolve.invalid", CancellationToken.None);
        Assert.Null(address);
        Assert.Contains("cannot resolve", problem);
        Assert.Throws<FleetConfigException>(() => FleetConfig.ResolveAdvertise("name-that-does-not-resolve.invalid"));
    }

    [Fact]
    public void A_certificate_is_kept_only_when_it_is_from_this_ca_for_this_name_and_has_every_address()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "t");
        FleetCerts.CreateCa(_dir.Combine("other"), "o");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("d"), "desktop", ["192.0.2.71"]);
        FleetCerts.Issue(_dir.Combine("other"), _dir.Combine("x"), "desktop", ["192.0.2.71"]);
        using var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(_dir.Combine("ca", "ca.crt"));
        var pem = File.ReadAllText(_dir.Combine("d", "node.crt"));
        Assert.True(AddMachine.CertificateFits(pem, ca, "desktop", ["192.0.2.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "laptop", ["192.0.2.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "desktop", ["192.0.2.99"]));
        Assert.False(AddMachine.CertificateFits(File.ReadAllText(_dir.Combine("x", "node.crt")), ca, "desktop", []));
        Assert.False(AddMachine.CertificateFits("not a certificate", ca, "desktop", []));
    }

    [Fact]
    public void The_machines_fleet_json_takes_cluster_and_store_from_this_one()
    {
        var local = new FleetConfig("home", "192.0.2.91:6390", "/x", "192.0.2.91");
        var set = MachineSettings.Resolve(new AddMachineOptions("desktop", "s@192.0.2.71", [], Slots: 2, Transient: true), local, null);
        var json = AddMachine.RemoteFleetJson(local, "desktop", set, "/home/s/.dotnet/dotnet");
        var path = _dir.Combine("fleet.json");
        File.WriteAllText(path, json);
        var cfg = FleetConfig.Load(path);
        Assert.Equal(("home", "192.0.2.91:6390", "192.0.2.71", "desktop", 2), (cfg.ClusterId, cfg.Redis, cfg.Advertise, cfg.Name, cfg.Slots));
        Assert.True(cfg.Transient);
        Assert.Equal("/home/s/.dotnet/dotnet", cfg.Dotnet);
        Assert.EndsWith(Path.Combine(".config", "flock", "fleet"), cfg.TlsDir);
    }

    [Fact]
    public void Running_it_again_keeps_what_the_machines_fleet_json_says_unless_an_option_overrides_it()
    {
        var local = new FleetConfig("home", "192.0.2.91:6390", "/x", "192.0.2.91");
        var remote = Bootstrap.ReadJsonObject("""
            {
              // tuned by hand
              "clusterId": "home", "redis": "store.lan:6390", "advertise": "192.0.2.71", "slots": 3,
              "siloPort": 11200, "gatewayPort": 30200, "transient": true, "flockHome": "/data/flock", "probeTimeoutSeconds": 5,
            }
            """);
        var again = MachineSettings.Resolve(new AddMachineOptions("desktop", "s@desktop", []), local, remote, defaultSlots: 4);
        Assert.Equal(new MachineSettings("192.0.2.71", "store.lan:6390", 3, 11200, 30200, true), again);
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
        var local = new FleetConfig("home", "192.0.2.91:6390", "/x", "192.0.2.91");
        // Not 11111/30000: Orleans' UseLocalhostClustering() binds those, and a repository's own tests may do that.
        Assert.Equal(new MachineSettings("desktop.lan", "192.0.2.91:6390", 1, 11311, 30311, false),
            MachineSettings.Resolve(new AddMachineOptions("desktop", "ssh://s@desktop.lan:2222", []), local, null));
        Assert.Equal("10.0.0.7", MachineSettings.Resolve(new AddMachineOptions("d", "s@desktop", ["desktop.lan", "10.0.0.7"]), local, null).Advertise);
        Assert.Equal("10.0.0.8", MachineSettings.Resolve(new AddMachineOptions("d", "s@desktop", []), local, null, address: "10.0.0.8").Advertise);
        // An update (the recorded --san comes along) must not move a machine off the address its fleet.json has.
        var has = Bootstrap.ReadJsonObject("""{ "advertise": "10.0.0.9" }""");
        Assert.Equal("10.0.0.9", MachineSettings.Resolve(new AddMachineOptions("d", "s@desktop", ["10.0.0.7"]), local, has, address: "10.0.0.8").Advertise);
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
        psi.ArgumentList.Add(MissingTools.Script);
        psi.Environment["HOME"] = home.Path;
        psi.Environment["REQS"] = "bash\nno-such-tool-x\n~/.cache/ms-playwright/chromium_headless_shell-1248\n~/.cache/ms-playwright/chromium-*\n\n";
        psi.Environment["LIBS"] = "libc.so.6\nlibno-such-library.so.1";
        using var p = System.Diagnostics.Process.Start(psi)!;
        var found = MissingTools.Of(p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        p.WaitForExit();
        Assert.Equal(["no-such-tool-x"], found.Commands);
        Assert.Equal(["~/.cache/ms-playwright/chromium-*"], found.Browsers);
        Assert.Equal(["libno-such-library.so.1"], found.Libraries);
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
        // A comment after a command would swallow the steps joined after it.
        Assert.Equal("ssh -t d 'a && b'", AddMachine.RootOneLiner("d", [new RootStep("1", "a   # and why"), new RootStep("2", "b")]));
    }

    [Fact]
    public void No_step_flock_makes_carries_a_comment_that_would_swallow_the_next_one()
    {
        var inv = new HostInventory("dev", "apt-get", null, ["flock", "tar"], false, "missing", null, null, "/home/dev");
        foreach (var docker in new[] { "missing", "down", "denied" })
            Assert.All(HostSetup.RootCommandsFor(inv with { Docker = docker }), s => Assert.DoesNotContain("#", s.Command));
        foreach (var fw in new[] { "ufw", "firewalld", "unknown" })
            Assert.All(Bootstrap.FirewallSteps(fw, "r", [1]), s => Assert.DoesNotContain("#", s.Command));
    }

    [Fact]
    public void A_new_machine_gets_slots_by_its_cpus_and_memory_and_the_plan_counts_them()
    {
        int Slots(int cpus, int gib) => MachineProbe.Parse($"user=dev\ncpus={cpus}\nmemkb={gib * 1024 * 1024 - 200_000}\n").DefaultSlots;
        Assert.Equal([1, 1, 2, 4, 4, 1], new[] { Slots(1, 1), Slots(2, 8), Slots(4, 6), Slots(8, 16), Slots(64, 256), Slots(16, 4) });
        Assert.Equal(1, MachineProbe.Parse("user=dev\n").DefaultSlots);

        var file = _dir.Combine("fleet.json");
        Assert.Equal(2, ModeSelection.FleetSlots(file, null)); // nothing known
        MachineRegistry.Upsert(file, new RegisteredMachine("a", "u@a", Slots: 4));
        MachineRegistry.Upsert(file, new RegisteredMachine("b", "u@b"));
        MachineRegistry.Upsert(file, new RegisteredMachine("a", "u@a"));
        Assert.Equal(5, ModeSelection.FleetSlots(file, null));
        Assert.Equal(4, ModeSelection.FleetSlots(file, ["a"]));
        Assert.Equal(2, ModeSelection.FleetSlots(file, ["b", "elsewhere"]));
    }

    [Fact]
    public void A_removed_machine_is_forgotten()
    {
        var file = _dir.Combine("fleet.json");
        MachineRegistry.Upsert(file, new RegisteredMachine("a", "u@a"));
        MachineRegistry.Upsert(file, new RegisteredMachine("b", "u@b"));
        Assert.True(MachineRegistry.Remove(file, "a"));
        Assert.False(MachineRegistry.Remove(file, "a"));
        Assert.Equal("b", Assert.Single(MachineRegistry.Load(file)).Name);
    }
}
