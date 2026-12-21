using CliWrap;
using CliWrap.Buffered;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

[Collection(nameof(FleetCluster))]
public sealed class ContentDistributionTests(FleetClusterFixture fixture) : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private IGrainFactory Grains => fixture.Cluster.Client;

    private string[] Machines() => fixture.Cluster.GetActiveSilos().Select(s => s.Name).Order(StringComparer.Ordinal).ToArray();

    private static ContentStore StoreOf(string machine) => new(Path.Combine(FleetClusterFixture.StoreRoot, machine));

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await Cli.Wrap("git").WithWorkingDirectory(dir).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_AUTHOR_NAME", "t").Set("GIT_AUTHOR_EMAIL", "t@t").Set("GIT_COMMITTER_NAME", "t").Set("GIT_COMMITTER_EMAIL", "t@t"))
            .ExecuteBufferedAsync();
        return r.StandardOutput.Trim();
    }

    /// <summary>A repository with content no store has seen (a random seed in every file), one file over a chunk.</summary>
    private async Task<string> Repo()
    {
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await Git(repo, "init", "-q");
        var seed = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(repo, "src", $"f{i}.cs"), $"// {seed} {i}\nclass C{i} {{}}\n");
        var big = new byte[ContentDistribution.ChunkBytes * 2 + 123];
        Random.Shared.NextBytes(big);
        File.WriteAllBytes(Path.Combine(repo, "big.bin"), big);
        File.CreateSymbolicLink(Path.Combine(repo, "link"), "src/f0.cs");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "one");
        return repo;
    }

    private static long Distinct(Manifest m) => m.Entries.GroupBy(e => e.Id).Sum(g => g.First().Size);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Each_blob_leaves_the_client_once_and_the_next_run_sends_only_the_change()
    {
        var repo = await Repo();
        var manifest = await Manifest.FromGitAsync(repo, "HEAD", CancellationToken.None);
        var (m1, m2) = (Machines()[0], Machines()[1]);
        var content = new ContentDistribution(Grains, repo, manifest, "run-a");
        var manifestBytes = manifest.Serialize().Length;

        // Both machines at once: whatever one gets from the client, the other copies from it.
        var reports = await Task.WhenAll(content.SyncAsync(m1, CancellationToken.None), content.SyncAsync(m2, CancellationToken.None));
        // The manifest too: the second machine copies it from the first.
        Assert.Equal(Distinct(manifest) + manifestBytes, reports.Sum(r => r.FromClient));
        Assert.Equal(Distinct(manifest) + manifestBytes, reports.Sum(r => r.FromPeers.Values.Sum()));
        foreach (var m in new[] { m1, m2 })
            Assert.Empty(StoreOf(m).Missing([.. manifest.Ids, content.ManifestId]));

        // The worktree an agent builds from it matches the repository.
        var wt = _dir.Combine("agent", "R", "wt-0");
        await Worktree.MaterializeAsync(StoreOf(m2), Manifest.Parse(StoreOf(m2).ReadAll(content.ManifestId)), wt, CancellationToken.None);
        Assert.Equal(File.ReadAllBytes(Path.Combine(repo, "big.bin")), File.ReadAllBytes(Path.Combine(wt, "big.bin")));
        Assert.Equal("src/f0.cs", new FileInfo(Path.Combine(wt, "link")).LinkTarget);

        // One file changes: the next run sends that file and its manifest, nothing else.
        File.AppendAllText(Path.Combine(repo, "src", "f7.cs"), "// changed\n");
        await Git(repo, "commit", "-q", "-am", "two");
        var nextManifest = await Manifest.FromGitAsync(repo, "HEAD", CancellationToken.None);
        var next = new ContentDistribution(Grains, repo, nextManifest, "run-b");
        var r = await next.SyncAsync(m1, CancellationToken.None);
        Assert.Equal(2, r.Files);
        // The second machine gets both from the first: nothing more from the client.
        var r2 = await next.SyncAsync(m2, CancellationToken.None);
        Assert.Equal((2, 0L), (r2.Files, r2.FromClient));
        Assert.Equal(nextManifest.Ids.Count() + 1 - 2, r.AlreadyThere);
        var again = await next.SyncAsync(m1, CancellationToken.None);
        Assert.Equal(0, again.Files);
        Assert.Contains("up to date", FleetRun.DescribeSync(again));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_result_is_read_back_from_the_machine_that_ran_it()
    {
        var m = Machines()[^1];
        File.WriteAllText(_dir.Combine("r.trx"), $"<TestRun id=\"{Guid.NewGuid()}\" />");
        var id = StoreOf(m).Add(_dir.Combine("r.trx"));
        var target = _dir.Combine("client", "runs", m, "r.trx");
        await ContentDistribution.FetchAsync(Grains.GetGrain<IContentGrain>(m), id, target, CancellationToken.None);
        Assert.Equal(File.ReadAllText(_dir.Combine("r.trx")), File.ReadAllText(target));
        await Assert.ThrowsAsync<IOException>(() => ContentDistribution.FetchAsync(Grains.GetGrain<IContentGrain>(m), new string('e', 40),
            _dir.Combine("client", "x.trx"), CancellationToken.None));
    }

    [Fact]
    public void A_results_name_from_an_agent_becomes_a_path_only_when_it_is_a_plain_name()
    {
        var shard = new Shard("s1", "A.Tests/A.Tests.csproj", null, null);
        Directory.CreateDirectory(_dir.Combine("desktop"));
        File.WriteAllText(_dir.Combine("desktop", "s1.trx"), "<TestRun />");
        var shards = new Dictionary<string, Shard> { ["s1"] = shard };
        var record = new AttemptRecord("s1", "desktop", 1, "passed", 3, 0, "s1.trx", null, null, 0, new string('a', 40));
        Assert.Equal(_dir.Combine("desktop", "s1.trx"), FleetRun.ToShardAttempt(record, shards, _dir.Path).TrxPath);
        Assert.Null(FleetRun.ToShardAttempt(record with { TrxFile = "../x.trx" }, shards, _dir.Path).TrxPath);
        Assert.Null(FleetRun.ToShardAttempt(record with { TrxFile = "/etc/passwd" }, shards, _dir.Path).TrxPath);
    }
}
