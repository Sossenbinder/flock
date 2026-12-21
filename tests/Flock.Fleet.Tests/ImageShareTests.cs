using Flock.Fleet;

namespace Flock.Fleet.Tests;

/// <summary>
/// A script that answers like <c>docker</c> from a directory: an image is <c>&lt;ref&gt;.json</c> (what <c>image inspect</c>
/// prints) and <c>&lt;ref&gt;.tar</c> (what <c>save</c> prints: its reference on the first line, then its bytes).
/// </summary>
public sealed class FakeDocker
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FakeDocker> Machines = new(StringComparer.Ordinal);

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "flock-fake-docker-" + Guid.NewGuid().ToString("N")[..10]);
    public ImageShare Share { get; }

    public FakeDocker()
    {
        Directory.CreateDirectory(Path.Combine(Dir, "images"));
        var script = Path.Combine(Dir, "docker");
        File.WriteAllText(script, $$"""
            #!/usr/bin/env bash
            cd '{{Dir}}/images' || exit 9
            file() { echo "${1//\//_}"; }
            case "$1 $2" in
              "image inspect") cat "$(file "$3").json" 2>/dev/null || { echo "No such image: $3" >&2; exit 1; } ;;
              "container inspect") cat ../containers; exit 1 ;;
              "version --format") echo linux/amd64 ;;
              "load --quiet")
                cat > "load.$$"
                ref="$(head -n 1 "load.$$" | tr -d '\0')"
                f="$(file "$ref")"
                mv "load.$$" "$f.tar"
                printf '[{"Id":"sha256:loaded","Os":"linux","Architecture":"amd64","Size":%s,"RepoDigests":["x@sha256:loaded"]}]' "$(stat -c %s "$f.tar")" > "$f.json" ;;
              "save "*) cat "$(file "$2").tar"; [ ! -e "$(file "$2").broken" ] || { echo "unexpected end" >&2; exit 1; } ;;
              "events "*) cat ../events; exec sleep 60 ;;
              *) echo "fake docker: $*" >&2; exit 2 ;;
            esac
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Share = new ImageShare(Path.Combine(Dir, "lists"), script);
    }

    /// <summary>The Docker of one of the test cluster's machines.</summary>
    public static FakeDocker Of(string machine) => Machines.GetOrAdd(machine, _ => new FakeDocker());

    public static ImageShare ShareOf(string machine) => Of(machine).Share;

    private string FileOf(string image) => Path.Combine(Dir, "images", image.Replace('/', '_'));

    public byte[] Add(string image, int size = 1000, bool built = false, bool broken = false)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        byte[] tar = [.. System.Text.Encoding.UTF8.GetBytes(image + "\n"), .. data];
        File.WriteAllBytes(FileOf(image) + ".tar", tar);
        File.WriteAllText(FileOf(image) + ".json",
            $$$"""[{"Id":"sha256:aa","Os":"linux","Architecture":"amd64","Size":{{{size}}},"Identity":{"{{{(built ? "Build" : "Pull")}}}":[{}]}}]""");
        if (broken)
            File.WriteAllText(FileOf(image) + ".broken", "");
        return tar;
    }

    public byte[]? Read(string image) => File.Exists(FileOf(image) + ".tar") ? File.ReadAllBytes(FileOf(image) + ".tar") : null;
}

public sealed class ImageShareTests
{
    [Theory]
    [InlineData("postgres:18.3", "postgres:18.3")]
    [InlineData("docker.io/library/postgres:18.3", "postgres:18.3")]
    [InlineData("docker.io/testcontainers/ryuk:0.14.0", "testcontainers/ryuk:0.14.0")]
    [InlineData("redis", "redis:latest")]
    [InlineData("registry.local:5000/team/app", "registry.local:5000/team/app:latest")]
    [InlineData("mcr.microsoft.com/mssql/server:2025-latest", "mcr.microsoft.com/mssql/server:2025-latest")]
    [InlineData("testcontainers/ryuk:0.14.0@sha256:7c1a8a9a47c780ed0f983770a662f80deb115d95cce3e2daa3d12115b8cd28f0", null)]
    [InlineData("postgres@sha256:7e32e9833a6fb1c92c32552794cb6ed569d51b445a54907d35fc112ef39684db", null)]
    [InlineData("sha256:7e32e9833a6fb1c92c32552794cb6ed569d51b445a54907d35fc112ef39684db", null)]
    [InlineData("7e32e9833a6f", null)]
    [InlineData("localhost/testcontainers/abc:1", null)]
    [InlineData("--output=/etc/passwd", null)]
    [InlineData("a b", null)]
    [InlineData(null, null)]
    public void An_image_is_named_as_docker_lists_it_and_ids_digests_and_options_are_refused(string? image, string? expected) =>
        Assert.Equal(expected, ImageShare.Normalize(image));

    [Fact]
    public void Only_containers_of_testcontainers_and_aspire_count_as_the_repositorys()
    {
        Assert.Equal("postgres:17", ImageShare.FromEvent("""{"image":"postgres:17","name":"x","org.testcontainers":"true"}"""));
        Assert.Equal("postgres:17", ImageShare.FromEvent("""{"image":"docker.io/library/postgres:17","com.microsoft.developer.usvc-dev.uid":"1"}"""));
        Assert.Null(ImageShare.FromEvent("""{"image":"grafana/grafana:11","com.docker.compose.project":"mine"}"""));
        Assert.Null(ImageShare.FromEvent("not json"));

        // Aspire names the creating process: only one that flock started counts, and one that is gone gets the benefit of the doubt.
        const string aspire = """{"image":"grafana/grafana:11","com.microsoft.developer.usvc-dev.creatorProcessId":"77"}""";
        Assert.Null(ImageShare.FromEvent(aspire, pid => pid == 77 ? "HOME=/home/me\0NOT_FLOCK_AGENT=1\0" : null));
        Assert.Equal("grafana/grafana:11", ImageShare.FromEvent(aspire, _ => "HOME=/home/me\0FLOCK_AGENT=agent-1\0"));
        Assert.Equal("grafana/grafana:11", ImageShare.FromEvent(aspire, _ => null));
    }

    [Theory]
    // Docker 29: it says so itself, whatever the digests look like.
    [InlineData("""{"Id":"sha256:a","RepoDigests":["p@sha256:a"],"Identity":{"Pull":[{"Repository":"docker.io/library/p"}]}""", true)]
    [InlineData("""{"Id":"sha256:a","RepoDigests":["p@sha256:a"],"Identity":{"Build":[{"Ref":"x"}]}""", false)]
    // Loaded, or a containerd store that does not say: unknown, so not offered.
    [InlineData("""{"Id":"sha256:a","RepoDigests":["p@sha256:a"],"Identity":null""", false)]
    [InlineData("""{"Id":"sha256:a","RepoDigests":["p@sha256:a"]""", false)]
    // The classic store: a registry digest means pulled.
    [InlineData("""{"Id":"sha256:config","RepoDigests":["p@sha256:manifest"]""", true)]
    [InlineData("""{"Id":"sha256:config","RepoDigests":[]""", false)]
    public void Only_a_pulled_image_counts_as_the_registrys(string start, bool pulled)
    {
        var found = ImageShare.ParseInspect("p:1", $"[{start},\"Os\":\"linux\",\"Architecture\":\"arm64\",\"Size\":7}}]");
        Assert.Equal(pulled, found!.Value.Pulled);
        Assert.Equal(("linux/arm64", 7), (found.Value.Offer.Platform, found.Value.Offer.Size));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_agent_notes_the_images_of_new_test_containers_and_of_the_warm_environment()
    {
        var docker = new FakeDocker();
        File.WriteAllLines(Path.Combine(docker.Dir, "events"),
        [
            """{"image":"neo4j:5","org.testcontainers":"true"}""", """{"image":"mailpit:1"}""", """{"image":"neo4j:5","org.testcontainers":"true"}""",
        ]);
        using var stop = new CancellationTokenSource();
        var watching = docker.Share.WatchAsync("Repo", DateTimeOffset.UtcNow, stop.Token);
        while (docker.Share.Recorded("Repo").Count == 0)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await watching;
        Assert.Equal(["neo4j:5"], docker.Share.Recorded("Repo"));

        File.WriteAllText(Path.Combine(docker.Dir, "containers"), "docker.io/library/postgres:18.3\n");
        var list = Path.Combine(docker.Dir, "env-containers");
        await File.WriteAllTextAsync(list, $"key1 {new string('a', 64)}\n", TestContext.Current.CancellationToken);
        await docker.Share.RecordContainersAsync("Repo", list, TestContext.Current.CancellationToken);
        Assert.Equal(["neo4j:5", "postgres:18.3"], docker.Share.Recorded("Repo"));
        Assert.Empty(docker.Share.Recorded("Other"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_image_nobody_used_for_a_month_is_no_longer_offered()
    {
        var docker = new FakeDocker();
        docker.Add("old:1");
        docker.Add("new:1");
        docker.Share.Record("Repo", ["old:1"], DateTimeOffset.UtcNow - ImageShare.Forget - TimeSpan.FromMinutes(1));
        docker.Share.Record("Repo", ["new:1"]);
        Assert.Equal(["new:1"], (await docker.Share.OfferedAsync("Repo", TestContext.Current.CancellationToken)).Select(o => o.Ref));
    }
}

[Collection(nameof(FleetCluster))]
public sealed class ImageCopyTests(FleetClusterFixture fixture)
{
    private readonly string _repo = "Repo" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _log = [];
    private IGrainFactory Grains => fixture.Cluster.Client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (string[] Names, FakeDocker[] Dockers) Machines()
    {
        var names = fixture.Cluster.GetActiveSilos().Select(s => s.Name).Order(StringComparer.Ordinal).ToArray();
        return (names, [.. names.Select(FakeDocker.Of)]);
    }

    private Task<List<TransferSource>> Fetch(FakeDocker me, params string[] peers) =>
        me.Share.FetchAsync(Grains, peers, _repo, m => { lock (_log) _log.Add(m); }, Ct);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_new_machine_gets_a_peers_images_byte_for_byte_and_passes_them_on()
    {
        var (names, d) = Machines();
        var (big, small, built, mine) = ($"{_repo.ToLowerInvariant()}/big:1", $"{_repo.ToLowerInvariant()}/small:1", $"{_repo.ToLowerInvariant()}/built:1", $"{_repo.ToLowerInvariant()}/mine:1");
        var tar = d[0].Add(big, 11 * 1024 * 1024 + 17);
        d[0].Add(small);
        d[0].Add(built, built: true);
        d[0].Add(mine);
        d[0].Share.Record(_repo, [big, small, built, mine]);
        var own = d[1].Add(mine); // another version under the same name: stays

        var copied = await Fetch(d[1], names[0]);
        Assert.Equal([big, small], copied.Select(c => c.What));
        Assert.All(copied, c => Assert.Equal(names[0], c.From));
        Assert.Equal(tar, d[1].Read(big));
        Assert.Equal(own, d[1].Read(mine));
        Assert.Null(d[1].Read(built));
        Assert.Empty(await Fetch(d[1], names[0]));

        // The first machine is gone: the second offers what it loaded.
        Assert.Equal([big, mine, small], (await Fetch(d[2], names[1])).Select(c => c.What));
        Assert.Equal(tar, d[2].Read(big));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_save_that_breaks_off_loads_nothing_and_the_next_peer_is_asked()
    {
        var (names, d) = Machines();
        var image = $"{_repo.ToLowerInvariant()}/db:1";
        d[0].Add(image, 3 * 1024 * 1024, broken: true);
        d[0].Share.Record(_repo, [image]);
        Assert.Empty(await Fetch(d[2], names[0]));
        Assert.Null(d[2].Read(image));
        Assert.Contains(_log, l => l.Contains("unexpected end", StringComparison.Ordinal));

        var good = d[1].Add(image, 3 * 1024 * 1024);
        d[1].Share.Record(_repo, [image]);
        Assert.Equal(names[1], Assert.Single(await Fetch(d[2], names[0], names[1])).From);
        Assert.Equal(good, d[2].Read(image));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_peer_hands_out_only_what_it_offers_for_that_repository()
    {
        var (names, d) = Machines();
        var image = $"{_repo.ToLowerInvariant()}/private:1";
        d[0].Add(image);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in Grains.GetGrain<IContentGrain>(names[0]).Image(_repo, image).WithCancellation(Ct)) { }
        });
    }
}
