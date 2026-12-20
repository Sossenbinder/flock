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
