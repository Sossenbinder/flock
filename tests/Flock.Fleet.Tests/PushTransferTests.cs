using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class PushTransferTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("stefan@desktop", "/home/stefan/.flock/NEXT/mirror.git", "ssh://stefan@desktop/home/stefan/.flock/NEXT/mirror.git")]
    [InlineData("ssh://dev@127.0.0.1:2224", "/h/.flock/R/mirror.git", "ssh://dev@127.0.0.1:2224/h/.flock/R/mirror.git")]
    [InlineData("ssh://dev@127.0.0.1:2224/", "/h/x", "ssh://dev@127.0.0.1:2224/h/x")]
    public void The_git_url_points_at_the_absolute_mirror_path(string ssh, string path, string expected) =>
        Assert.Equal(expected, PushTransfer.GitUrl(ssh, path));

    [Theory]
    [InlineData("stefan@desktop", "", "stefan@desktop:/r/a.trx")]
    [InlineData("ssh://dev@127.0.0.1:2224", "2224", "dev@127.0.0.1:/r/a.trx")]
    [InlineData("ssh://dev@host", "", "dev@host:/r/a.trx")]
    public void Scp_gets_the_port_as_an_option(string ssh, string port, string source)
    {
        var (args, src) = PushTransfer.ScpSource(ssh, "/r/a.trx");
        Assert.Equal(port.Length == 0 ? [] : ["-P", port], args);
        Assert.Equal(source, src);
    }

    [Fact]
    public void A_push_fleet_asks_for_no_firewall_step_on_the_client()
    {
        // The rest of add-machine's root steps are unchanged; the client's own port step is the only one that goes.
        var pull = FleetConfig.Load(Write("""{ "clusterId": "home", "redis": "r:6390" }"""));
        var push = FleetConfig.Load(Write("""{ "clusterId": "home", "redis": "r:6390", "transfer": "push" }"""));
        Assert.Null(pull.Transfer);
        Assert.Equal("push", push.Transfer);
    }

    private string Write(string json)
    {
        var p = _dir.Combine(Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(p, json);
        return p;
    }
}

public sealed class PushResultTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_push_runs_record_names_the_agent_path_and_the_client_reads_its_copy()
    {
        var shard = new Shard("s1", "A.Tests/A.Tests.csproj", null, null);
        Directory.CreateDirectory(_dir.Combine("desktop"));
        File.WriteAllText(_dir.Combine("desktop", "s1.trx"), "<TestRun />");
        var record = new AttemptRecord("s1", "desktop", 1, "passed", 3, 0, "/home/dev/.flock/fleet-results/r1/desktop/s1.trx", null, null, 0);
        var a = FleetRun.ToShardAttempt(record, new Dictionary<string, Shard> { ["s1"] = shard }, _dir.Path);
        Assert.Equal(_dir.Combine("desktop", "s1.trx"), a.TrxPath);
        // A relative path stays refused.
        Assert.Null(FleetRun.ToShardAttempt(record with { TrxFile = "../x.trx" }, new Dictionary<string, Shard> { ["s1"] = shard }, _dir.Path).TrxPath);
    }
}

public sealed class LocalPushTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_agent_on_the_clients_machine_gets_a_local_push_and_its_results_are_copied()
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(repo);
        await Git.RunAsync(repo, ["init", "-q", "-b", "main"], ct);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a");
        await Git.RunAsync(repo, ["add", "-A"], ct);
        await Git.RunAsync(repo, ["-c", "user.name=t", "-c", "user.email=t@x", "commit", "-qm", "a"], ct);
        var sha = await Git.RunAsync(repo, ["rev-parse", "HEAD"], ct);

        var home = _dir.Combine("flock-home");
        var r = await PushTransfer.PushAsync(new RegisteredMachine("laptop", ""), home, "R", repo, sha, "run1", ct);
        Assert.True(r.Ok, r.ErrorText);
        Assert.Equal(sha, await Git.RunAsync(Path.Combine(home, "R", "mirror.git"), ["rev-parse", "refs/flock/run1"], ct));

        File.WriteAllText(_dir.Combine("s1.trx"), "<TestRun />");
        Assert.True(await PushTransfer.FetchFileAsync(null, _dir.Combine("s1.trx"), _dir.Combine("out", "laptop", "s1.trx"), ct));
        Assert.False(await PushTransfer.FetchFileAsync("", _dir.Combine("gone.trx"), _dir.Combine("out", "laptop", "gone.trx"), ct));
    }
}

public sealed class ReviewFixRound8Tests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("/home/dev/.flock/fleet-results/r1/desktop/s1.trx", true)]
    [InlineData("/home/dev/.flock/fleet-results/r2/desktop/s1.trx", false)]
    [InlineData("/home/dev/.ssh/id_ed25519", false)]
    [InlineData("/home/dev/.flock/fleet-results/r1/../../../.ssh/x.trx", false)]
    [InlineData("/home/dev/.flock/fleet-results/r1/desktop/s1.txt", false)]
    [InlineData("/home/dev/.flockother/r1/s1.trx", false)]
    public void Only_a_trx_of_this_run_under_the_agents_flock_home_is_copied(string path, bool ok) =>
        Assert.Equal(ok, PushTransfer.IsResultPath(path, "/home/dev/.flock", "r1"));

    [Fact]
    public async Task Store_on_a_machine_with_a_fleet_json_but_no_CA_does_not_start_a_new_fleet()
    {
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, """{ "clusterId": "work", "redis": "r:6390" }""");
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await AddMachine.RunAsync(new AddMachineOptions("server", "u@server", [], CaDir: _dir.Combine("ca"), FleetFile: fleetFile, Store: true),
            stdout, stderr, CancellationToken.None);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("no fleet CA", stderr.ToString());
        Assert.False(Directory.Exists(_dir.Combine("ca")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Each_playwright_version_in_the_build_output_installs_its_own_browser()
    {
        if (OperatingSystem.IsWindows())
            return;
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        var log = _dir.Combine("installs.log");
        foreach (var (project, version) in new[] { ("A", "1.50.0"), ("B", "1.56.0"), ("C", "1.56.0") })
        {
            var pw = _dir.Combine("wt", project, "bin", "Release", "net10.0", ".playwright");
            Directory.CreateDirectory(Path.Combine(pw, "package"));
            Directory.CreateDirectory(Path.Combine(pw, "node", arch));
            File.WriteAllText(Path.Combine(pw, "package", "cli.js"), "");
            File.WriteAllText(Path.Combine(pw, "package", "package.json"), $$"""{ "version": "{{version}}" }""");
            var node = Path.Combine(pw, "node", arch, "node");
            File.WriteAllText(node, $"#!/bin/sh\necho \"{version} $3\" >> \"{log}\"\n");
            File.SetUnixFileMode(node, (UnixFileMode)0b111_101_101);
        }
        var r = await ToolInstaller.InstallAsync(_dir.Combine("wt"), ["~/.cache/ms-playwright/chromium-1"], new ToolCheck(() => "/x", _dir.Path), CancellationToken.None);
        Assert.Equal(["1.50.0 chromium", "1.56.0 chromium"], File.ReadAllLines(log).Order(StringComparer.Ordinal));
        Assert.Empty(r.Installed); // the stand-in installs nothing
    }
}

public sealed class PushedSizeTests
{
    [Fact]
    public void The_size_comes_from_gits_last_writing_line()
    {
        const string stderr = "Enumerating objects: 9, done.\rCounting objects: 100% (9/9), done.\nWriting objects:  44% (4/9)\rWriting objects: 100% (9/9), 1.20 MiB | 4.00 MiB/s, done.\nTotal 9 (delta 0)\n";
        Assert.Equal((9, "1.20 MiB"), PushTransfer.PushedSize(stderr));
        Assert.Equal((3, ""), PushTransfer.PushedSize("Writing objects: 100% (3/3), done.\n"));
        Assert.Null(PushTransfer.PushedSize("Everything up-to-date\n"));
    }
}
