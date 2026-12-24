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

/// <summary>ContentDistribution against a fake machine whose store asks for a blob again halfway through.</summary>
public sealed class UploadRestartTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    /// <summary>A content grain over a real store that answers Restart once, for the first chunk past the start of a blob.</summary>
    private sealed class RestartOnce(ContentStore store, string flaky) : IContentGrain
    {
        public int Restarts { get; private set; }

        public Task<string[]> Missing(string[] ids) => Task.FromResult(store.Missing(ids));

        public Task<PutResult> Put(string writer, ContentChunk[] chunks)
        {
            if (Restarts == 0 && chunks.FirstOrDefault(c => c.Id == flaky && c.Offset > 0) is not null)
            {
                Restarts++;
                // As a store that lost the temporary file would: that blob from 0 again.
                File.Delete(Path.Combine(store.Root, "tmp", $"{flaky}.{writer}"));
                var rest = store.Put(writer, [.. chunks.Where(c => c.Id != flaky)]);
                return Task.FromResult(new PutResult(rest.Completed, [flaky]));
            }
            return Task.FromResult(store.Put(writer, chunks));
        }

        public Task<ContentChunk[]> Read(ContentRead[] reads) => Task.FromResult(store.Read(reads));
        public Task<CopyResult> CopyFrom(string peer, string[] ids, TimeSpan budget) => throw new NotSupportedException();
        public Task<Traffic> Traffic() => throw new NotSupportedException();
        public Task<string?> PackageManifest(string repo) => throw new NotSupportedException();
        public Task<string?> ToolFolder(string requirement) => throw new NotSupportedException();
        public Task<ImageOffer[]> Images(string repo) => throw new NotSupportedException();
        public IAsyncEnumerable<ContentChunk> Image(string repo, string image, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public class Factory : System.Reflection.DispatchProxy
    {
        public object? Grain { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method is { Name: "GetGrain", IsGenericMethod: true } ? Grain : throw new NotSupportedException(method?.Name);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_blob_restarted_halfway_is_sent_again_from_the_start_not_given_up()
    {
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(repo);
        async Task Git(params string[] args) => await CliWrap.Cli.Wrap("git").WithWorkingDirectory(repo).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_AUTHOR_NAME", "t").Set("GIT_AUTHOR_EMAIL", "t@t").Set("GIT_COMMITTER_NAME", "t").Set("GIT_COMMITTER_EMAIL", "t@t"))
            .ExecuteAsync();
        await Git("init", "-q");
        var big = new byte[ContentDistribution.ChunkBytes * 3 + 500];
        Random.Shared.NextBytes(big);
        File.WriteAllBytes(Path.Combine(repo, "big.bin"), big);
        File.WriteAllText(Path.Combine(repo, "small.txt"), "small");
        await Git("add", "-A");
        await Git("commit", "-q", "-m", "x");
        var manifest = await Manifest.FromGitAsync(repo, "HEAD", CancellationToken.None);

        var store = new ContentStore(_dir.Combine("store"));
        var grain = new RestartOnce(store, ContentId.Of(big));
        var factory = System.Reflection.DispatchProxy.Create<IGrainFactory, Factory>();
        ((Factory)(object)factory).Grain = grain;
        var report = await new ContentDistribution(factory, repo, manifest, "run").SyncAsync("m", CancellationToken.None);
        Assert.Equal(1, grain.Restarts);
        Assert.Equal(big, store.ReadAll(ContentId.Of(big)));
        Assert.Empty(store.Missing(manifest.Ids));
        Assert.Equal(3, report.Files);
    }
}

/// <summary>Two fake machines joining at the same moment: the one that has everything answers its inventory slowly.</summary>
public sealed class InventoryRaceTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private sealed class Machine(ContentStore store, TimeSpan inventoryDelay, Dictionary<string, Machine> all) : IContentGrain
    {
        public ContentStore Store => store;

        public async Task<string[]> Missing(string[] ids)
        {
            await Task.Delay(inventoryDelay);
            return store.Missing(ids);
        }

        public Task<PutResult> Put(string writer, ContentChunk[] chunks) => Task.FromResult(store.Put(writer, chunks));
        public Task<ContentChunk[]> Read(ContentRead[] reads) => Task.FromResult(store.Read(reads));

        public Task<CopyResult> CopyFrom(string peer, string[] ids, TimeSpan budget)
        {
            var source = all[peer].Store;
            foreach (var id in ids.Where(i => !store.Has(i)))
            {
                var data = source.ReadAll(id);
                store.Put("peer", [ContentChunk.Pack(id, 0, data.Length, data)]);
            }
            return Task.FromResult(new CopyResult(ids, ids.Sum(i => (long)store.ReadAll(i).Length), null));
        }

        public Task<Traffic> Traffic() => throw new NotSupportedException();
        public Task<string?> PackageManifest(string repo) => throw new NotSupportedException();
        public Task<string?> ToolFolder(string requirement) => throw new NotSupportedException();
        public Task<ImageOffer[]> Images(string repo) => throw new NotSupportedException();
        public IAsyncEnumerable<ContentChunk> Image(string repo, string image, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public class Factory : System.Reflection.DispatchProxy
    {
        public Dictionary<string, object> Grains { get; } = [];

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method is { Name: "GetGrain", IsGenericMethod: true } ? Grains[(string)args![0]!] : throw new NotSupportedException(method?.Name);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_machine_that_joins_with_one_that_has_it_all_copies_from_it_not_from_the_client()
    {
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(repo);
        async Task Git(params string[] args) => await CliWrap.Cli.Wrap("git").WithWorkingDirectory(repo).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_AUTHOR_NAME", "t").Set("GIT_AUTHOR_EMAIL", "t@t").Set("GIT_COMMITTER_NAME", "t").Set("GIT_COMMITTER_EMAIL", "t@t"))
            .ExecuteAsync();
        await Git("init", "-q");
        for (var i = 0; i < 20; i++)
            File.WriteAllText(Path.Combine(repo, $"f{i}.txt"), $"{Guid.NewGuid()} {i}");
        await Git("add", "-A");
        await Git("commit", "-q", "-m", "x");
        var manifest = await Manifest.FromGitAsync(repo, "HEAD", CancellationToken.None);

        var machines = new Dictionary<string, Machine>();
        var full = new Machine(new ContentStore(_dir.Combine("full")), TimeSpan.FromMilliseconds(400), machines);
        var empty = new Machine(new ContentStore(_dir.Combine("empty")), TimeSpan.Zero, machines);
        (machines["full"], machines["empty"]) = (full, empty);
        var factory = System.Reflection.DispatchProxy.Create<IGrainFactory, Factory>();
        foreach (var (name, m) in machines)
            ((Factory)(object)factory).Grains[name] = m;
        // "full" already has the snapshot and its manifest (an earlier run of the same commit).
        await new ContentDistribution(factory, repo, manifest, "earlier").SyncAsync("full", CancellationToken.None);

        var content = new ContentDistribution(factory, repo, manifest, "run");
        var reports = await Task.WhenAll(content.SyncAsync("full", CancellationToken.None), content.SyncAsync("empty", CancellationToken.None));
        Assert.Equal(0, reports[0].Files);
        Assert.Equal(0, reports[1].FromClient);
        Assert.True(reports[1].FromPeers["full"] > 0);
        Assert.Empty(empty.Store.Missing([.. manifest.Ids, content.ManifestId]));

        // The new machine joins first and the full one has not joined at all: the run's survey of online machines finds it.
        var fresh = new Machine(new ContentStore(_dir.Combine("fresh")), TimeSpan.Zero, machines);
        machines["fresh"] = fresh;
        ((Factory)(object)factory).Grains["fresh"] = fresh;
        var next = new ContentDistribution(factory, repo, manifest, "next");
        next.Survey(["full", "fresh"]);
        var r = await next.SyncAsync("fresh", CancellationToken.None);
        Assert.Equal(0, r.FromClient);
        Assert.Empty(fresh.Store.Missing([.. manifest.Ids, next.ManifestId]));
    }

    [Fact]
    public void A_store_deleted_while_its_agent_runs_fills_again()
    {
        var store = new ContentStore(_dir.Combine("deleted"));
        var data = "content"u8.ToArray();
        var id = ContentId.Of(data);
        Assert.Equal([id], store.Put("w", [ContentChunk.Pack(id, 0, data.Length, data)]).Completed);
        Directory.Delete(store.Root, recursive: true);
        Assert.Equal([id], store.Missing([id]));
        Assert.Equal([id], store.Put("w", [ContentChunk.Pack(id, 0, data.Length, data)]).Completed);
        Assert.True(store.Has(id));
    }
}
