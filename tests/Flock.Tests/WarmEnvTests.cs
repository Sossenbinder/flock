using static Flock.Tests.EnvEventFilter;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flock.Tests;

public sealed class EnvKeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<string> Git(string dir, params string[] args) => Flock.Git.RunAsync(dir, args, Ct);

    private sealed class Repo : IDisposable
    {
        public TempDir Dir { get; } = new();

        public async Task WriteAsync(string path, string content)
        {
            var full = Dir.Combine(path.Split('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, Ct);
        }

        public void Delete(string path) => File.Delete(Dir.Combine(path.Split('/')));

        /// <summary>The envKey of the working tree as flock computes it: on a snapshot commit.</summary>
        public async Task<string> KeyAsync(string appHost = "src/tests/AppHost/AppHost.csproj")
        {
            var snapshot = await Snapshot.CreateAsync(Dir.Path, Ct);
            return await EnvKey.ComputeAsync(Dir.Path, snapshot.Commit, appHost, Ct);
        }

        public void Dispose() => Dir.Dispose();
    }

    private static async Task<Repo> NewRepoAsync()
    {
        var repo = new Repo();
        await Git(repo.Dir.Path, "init", "-q", "-b", "main");
        await repo.WriteAsync("src/tests/AppHost/AppHost.csproj", "<Project />");
        await repo.WriteAsync("src/tests/AppHost/Program.cs", "// v1");
        await repo.WriteAsync("src/tests/Other.Tests/Tests.cs", "// tests");
        await repo.WriteAsync("README.md", "readme");
        return repo;
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Key_is_16_hex_chars_and_stable_across_snapshots_of_the_same_content()
    {
        using var repo = await NewRepoAsync();

        var first = await repo.KeyAsync();
        var second = await repo.KeyAsync();

        Assert.Matches("^[0-9a-f]{16}$", first);
        Assert.Equal(first, second);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Changes_outside_the_AppHost_and_its_build_files_keep_the_key()
    {
        using var repo = await NewRepoAsync();
        var before = await repo.KeyAsync();

        await repo.WriteAsync("README.md", "changed");
        await repo.WriteAsync("src/tests/Other.Tests/Tests.cs", "// changed");
        await repo.WriteAsync("src/tests/Other.Tests/Directory.Build.props", "<Project />"); // not on the AppHost's path

        Assert.Equal(before, await repo.KeyAsync());
    }

    [Theory]
    [InlineData("src/tests/AppHost/Program.cs")]               // a file of the AppHost project
    [InlineData("src/tests/AppHost/Properties/launch.json")]   // a new file in its directory
    [InlineData("Directory.Build.props")]                       // repo root
    [InlineData("Directory.Packages.props")]
    [InlineData("global.json")]
    [InlineData("src/Directory.Build.props")]                   // a parent directory
    [InlineData("src/tests/AppHost/Directory.Build.props")]     // the AppHost's own directory
    public async Task Changing_the_AppHost_directory_or_a_build_file_on_its_path_changes_the_key(string path)
    {
        using var repo = await NewRepoAsync();
        var before = await repo.KeyAsync();

        await repo.WriteAsync(path, "<!-- new -->");
        var after = await repo.KeyAsync();

        Assert.NotEqual(before, after);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Removing_a_build_file_changes_the_key()
    {
        using var repo = await NewRepoAsync();
        await repo.WriteAsync("global.json", "{}");
        var with = await repo.KeyAsync();

        repo.Delete("global.json");

        Assert.NotEqual(with, await repo.KeyAsync());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task AppHost_at_the_repo_root_is_keyed_on_the_whole_tree()
    {
        using var repo = await NewRepoAsync();
        await repo.WriteAsync("AppHost.csproj", "<Project />");
        var before = await repo.KeyAsync("AppHost.csproj");

        await repo.WriteAsync("README.md", "changed");

        Assert.NotEqual(before, await repo.KeyAsync("AppHost.csproj"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task AppHost_missing_from_the_snapshot_is_a_plan_error()
    {
        using var repo = await NewRepoAsync();

        var ex = await Assert.ThrowsAsync<PlanException>(() => repo.KeyAsync("src/tests/Nope/Nope.csproj"));
        Assert.Contains("not in the snapshot", ex.Message);
    }
}

public sealed class EnvFileTests
{
    [Fact]
    public void Ready_file_with_variables()
    {
        var env = EnvFile.Parse("""
            { "ready": true, "variables": { "ConnectionStrings__postgres": "Host=localhost;Port=5432;Password=a\"b", "NEO4J_URI": "bolt://localhost:7687" } }
            """);

        Assert.True(env.Ready);
        Assert.Equal("Host=localhost;Port=5432;Password=a\"b", env.Variables["ConnectionStrings__postgres"]);
        Assert.Equal("bolt://localhost:7687", env.Variables["NEO4J_URI"]);
    }

    [Theory]
    [InlineData("""{ "ready": false, "variables": {} }""")]
    [InlineData("""{ "variables": { "A": "1" } }""")]
    [InlineData("""{ "ready": "true" }""")]
    public void Anything_but_ready_true_is_not_ready(string json) => Assert.False(EnvFile.Parse(json).Ready);

    [Fact]
    public void Missing_variables_is_an_empty_set() => Assert.Empty(EnvFile.Parse("""{ "ready": true }""").Variables);

    [Theory]
    [InlineData("""{ "ready": true""", "not valid JSON")]
    [InlineData("""[ "ready" ]""", "must be a JSON object")]
    [InlineData("""{ "ready": true, "variables": [ "A" ] }""", "variables must be an object")]
    [InlineData("""{ "ready": true, "variables": { "A": 1 } }""", "'A' must be a string")]
    [InlineData("""{ "ready": true, "variables": { "has space": "x" } }""", "'has space' is not a usable")]
    [InlineData("""{ "ready": true, "variables": { "1A": "x" } }""", "'1A' is not a usable")]
    [InlineData("""{ "ready": true, "variables": { "FLOCK_SHARD_ID": "x" } }""", "set by flock")]
    public void Invalid_files_are_rejected(string json, string message)
    {
        var ex = Assert.Throws<EnvFileException>(() => EnvFile.Parse(json));
        Assert.Contains(message, ex.Message);
    }
}

public sealed class EnvReadyWaitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(10);

    private static Func<CancellationToken, Task<EnvProbe>> Sequence(params EnvProbe[] probes)
    {
        var i = 0;
        return _ => Task.FromResult(probes[Math.Min(i++, probes.Length - 1)]);
    }

    private static EnvProbe Alive(string? json = null, string? log = null) => new(true, 42, 1, json, log);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Waits_until_the_file_says_ready()
    {
        var calls = 0;
        var probes = Sequence(Alive(), Alive("""{ "ready": false }"""), Alive("""{ "ready": true, "variables": { "A": "1" } }"""));

        var env = await EnvReadyWait.WaitAsync(c => { calls++; return probes(c); }, TimeSpan.FromSeconds(10), Interval, Ct);

        Assert.Equal(3, calls);
        Assert.Equal("1", env.Variables["A"]);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Times_out_with_the_end_of_the_AppHost_log()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<EnvStartException>(() =>
            EnvReadyWait.WaitAsync(Sequence(Alive(log: "pulling neo4j:5-enterprise")), TimeSpan.FromMilliseconds(300), Interval, Ct));

        Assert.StartsWith("not ready after 0 s", ex.Message);
        Assert.Contains("pulling neo4j:5-enterprise", ex.Message);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Fails_at_once_when_the_AppHost_exits()
    {
        var ex = await Assert.ThrowsAsync<EnvStartException>(() =>
            EnvReadyWait.WaitAsync(Sequence(Alive(), new EnvProbe(false, null, null, null, "Unhandled exception: port 18888 in use")),
                TimeSpan.FromMinutes(5), Interval, Ct));

        Assert.Contains("exited before it was ready", ex.Message);
        Assert.Contains("port 18888 in use", ex.Message);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Ready_file_left_by_an_AppHost_that_then_exited_still_counts()
    {
        // The probe reads env.json and the pid separately; ready wins over a race with a late exit.
        var env = await EnvReadyWait.WaitAsync(Sequence(new EnvProbe(false, null, null, """{ "ready": true }""", null)),
            TimeSpan.FromSeconds(1), Interval, Ct);
        Assert.True(env.Ready);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Unparsable_env_file_fails_at_once()
    {
        var ex = await Assert.ThrowsAsync<EnvStartException>(() =>
            EnvReadyWait.WaitAsync(Sequence(Alive("""{ "ready": true, "variables": { "A": 1 } }""")), TimeSpan.FromMinutes(5), Interval, Ct));
        Assert.Contains("must be a string", ex.Message);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Cancellation_stops_the_wait()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EnvReadyWait.WaitAsync(Sequence(Alive()), TimeSpan.FromMinutes(5), Interval, cts.Token));
    }
}

public sealed class ShardIdTests
{
    private static readonly Regex Format = new("^[a-z][a-z0-9]{0,29}$");

    [Fact]
    public void Ids_are_lowercase_alphanumeric_start_with_a_letter_and_fit_in_30_chars()
    {
        foreach (var runId in new[] { "20261209-100150-d15a18", "x", new string('r', 128) })
            foreach (var (index, attempt) in new[] { (0, 1), (5, 2), (9999, 99), (99_999, 999) })
            {
                var id = ShardIds.For(runId, index, attempt);
                Assert.Matches(Format, id);
                Assert.True(id.Length <= ShardIds.MaxLength, id);
            }
    }

    [Fact]
    public void Ids_are_unique_per_shard_attempt_and_run()
    {
        var ids = new HashSet<string>();
        foreach (var runId in new[] { "20261209-100150-d15a18", "20261209-100150-d15a19" })
            for (var index = 0; index < 200; index++)
                for (var attempt = 1; attempt <= 12; attempt++)
                    Assert.True(ids.Add(ShardIds.For(runId, index, attempt)), $"{runId} {index} {attempt}");
    }

    [Fact]
    public void Same_run_shard_and_attempt_give_the_same_id() =>
        Assert.Equal(ShardIds.For("20261209-100150-d15a18", 3, 2), ShardIds.For("20261209-100150-d15a18", 3, 2));

    [Fact]
    public void Every_shard_attempt_gets_FLOCK_SHARD_ID_and_the_environment_variables_when_there_are_some()
    {
        var with = RemoteHostExecutor.ShardEnvironment(new Dictionary<string, string> { ["ConnectionStrings__postgres"] = "Host=x" }, "run1", 4, 2);
        var without = RemoteHostExecutor.ShardEnvironment(null, "run1", 4, 2);

        Assert.Equal(ShardIds.For("run1", 4, 2), with[ShardIds.Variable]);
        Assert.Equal("Host=x", with["ConnectionStrings__postgres"]);
        Assert.Equal([ShardIds.Variable], without.Keys);
    }
}

public sealed class EnvironmentPlanTests
{
    private const string Shards = """ "shards": [ { "id": "a", "project": "A/A.csproj" } ] """;

    [Fact]
    public void Plan_without_environment_has_none() => Assert.Null(PlanParser.Parse($$"""{ "repoName": "R", {{Shards}} }""").Environment);

    [Fact]
    public void Environment_with_default_timeout()
    {
        var plan = PlanParser.Parse($$"""{ "repoName": "R", "environment": { "appHost": "src/tests/AppHost/AppHost.csproj" }, {{Shards}} }""");
        Assert.Equal(new EnvironmentSpec("src/tests/AppHost/AppHost.csproj", 180), plan.Environment);
    }

    [Fact]
    public void Environment_with_timeout() =>
        Assert.Equal(30, PlanParser.Parse($$"""{ "repoName": "R", "environment": { "appHost": "A.csproj", "readyTimeoutSeconds": 30 }, {{Shards}} }""")
            .Environment!.ReadyTimeoutSeconds);

    [Theory]
    [InlineData("""{ }""", "appHost is required")]
    [InlineData("""{ "appHost": "/abs/A.csproj" }""", "relative to the repository root")]
    [InlineData("""{ "appHost": "../A.csproj" }""", "must not contain '..'")]
    [InlineData("""{ "appHost": "src/AppHost" }""", "must be a .csproj")]
    [InlineData("""{ "appHost": "A.csproj", "readyTimeoutSeconds": 0 }""", "at least 1")]
    public void Invalid_environment_is_a_plan_error(string environment, string message)
    {
        var ex = Assert.Throws<PlanException>(() => PlanParser.Parse($$"""{ "repoName": "R", "environment": {{environment}}, {{Shards}} }"""));
        Assert.Contains(message, ex.Message);
    }
}

internal static class EnvEventFilter
{
    public static bool IsEnvEvent(RunEvent e) => e.Type is EventTypes.EnvStarting or EventTypes.EnvPurged or EventTypes.EnvReady
        or EventTypes.EnvReused or EventTypes.EnvFailed;
}

public sealed class EnvPortsTests
{
    private static readonly IReadOnlySet<int> None = new HashSet<int>();

    [Fact]
    public void First_environment_gets_the_first_three_ports() =>
        Assert.Equal(new EnvPorts(18888, 18889, 18890), EnvPorts.Allocate(null, None, None));

    [Fact]
    public void Listening_and_other_environments_ports_are_skipped() =>
        Assert.Equal(new EnvPorts(18890, 18893, 18894),
            EnvPorts.Allocate(null, new HashSet<int> { 18888, 18892 }, new HashSet<int> { 18889, 18891 }));

    [Fact]
    public void Previous_ports_are_reused_while_free_even_when_lower_ones_are()
    {
        var previous = new EnvPorts(18900, 18901, 18902);
        Assert.Equal(previous, EnvPorts.Allocate(previous, new HashSet<int> { 18950 }, None));
    }

    [Fact]
    public void Only_the_taken_previous_port_moves_and_never_onto_a_kept_one()
    {
        var previous = new EnvPorts(18889, 18888, 18890);

        var ports = EnvPorts.Allocate(previous, new HashSet<int> { 18889 }, None);

        Assert.Equal(new EnvPorts(18891, 18888, 18890), ports);
    }

    [Fact]
    public void Previous_port_recorded_by_another_environment_is_not_reused() =>
        Assert.Equal(new EnvPorts(18888, 18901, 18902),
            EnvPorts.Allocate(new EnvPorts(18900, 18901, 18902), None, new HashSet<int> { 18900 }));

    [Fact]
    public void No_free_port_left_is_an_environment_failure()
    {
        var all = Enumerable.Range(EnvPorts.First, EnvPorts.Last - EnvPorts.First).ToHashSet(); // leaves one
        var ex = Assert.Throws<EnvStartException>(() => EnvPorts.Allocate(null, all, None));
        Assert.Contains("no free port", ex.Message);
    }

    [Fact]
    public void Ports_json_round_trips_and_bad_files_are_ignored()
    {
        var ports = new EnvPorts(18888, 18889, 18890);
        Assert.Equal("""{"dashboard":18888,"otlp":18889,"resourceService":18890}""", ports.ToJson());
        Assert.Equal(ports, EnvPorts.TryParse(ports.ToJson()));
        Assert.Null(EnvPorts.TryParse(""));
        Assert.Null(EnvPorts.TryParse("{ nope"));
        Assert.Null(EnvPorts.TryParse("""{"dashboard":18888,"otlp":18888,"resourceService":18890}"""));
        Assert.Null(EnvPorts.TryParse("""{"dashboard":0,"otlp":18889,"resourceService":18890}"""));
    }

    [Fact]
    public void Host_query_output_is_parsed()
    {
        string B64(EnvPorts p) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(p.ToJson()));
        var q = EnvPortsQuery.Parse($"""
            previous {B64(new EnvPorts(18900, 18901, 18902))}
            reserved {B64(new EnvPorts(18888, 18889, 18890))}
            reserved not-base64
            listen 49D0
            listen 0016
            garbage
            """);

        Assert.Equal(new EnvPorts(18900, 18901, 18902), q.Previous);
        Assert.Equal(new HashSet<int> { 18888, 18889, 18890 }, q.Reserved);
        Assert.Equal(new HashSet<int> { 0x49D0, 22 }, q.Listening);
    }
}

/// <summary>The decisions of <see cref="WarmEnvironment"/>: reuse, restart, purge, and the fallback.</summary>
public sealed class WarmEnvironmentTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _state = new();
    private readonly RunEventLog _events;
    private readonly List<string> _log = [];

    public WarmEnvironmentTests() =>
        _events = RunEventLog.Create(_state.Path, "run1", "/repo", "R", _ => { });

    public void Dispose()
    {
        _events.Dispose();
        _state.Dispose();
    }

    private sealed class FakeHost : IEnvHost
    {
        public List<string> Calls { get; } = [];
        public Queue<EnvProbe> Probes { get; } = new();
        public Exception? BuildError { get; init; }
        public EnvCleanup Cleanup { get; init; } = EnvCleanup.None;
        public Exception? StopError { get; init; }
        public bool LockTimesOut { get; init; }

        public Task<IAsyncDisposable?> LockAsync(int waitSeconds, CancellationToken ct)
        {
            Calls.Add("lock");
            return Task.FromResult<IAsyncDisposable?>(LockTimesOut ? null : new Releaser(Calls));
        }

        public Task<EnvProbe> ProbeAsync(string envKey, CancellationToken ct)
        {
            Calls.Add("probe");
            return Task.FromResult(Probes.Count > 1 ? Probes.Dequeue() : Probes.Peek());
        }

        public Task<EnvCleanup> StopOthersAsync(string envKey, CancellationToken ct)
        {
            Calls.Add("stop");
            return StopError is null ? Task.FromResult(Cleanup) : Task.FromException<EnvCleanup>(StopError);
        }

        public Task BuildAsync(string envKey, CancellationToken ct)
        {
            Calls.Add("build");
            return BuildError is null ? Task.CompletedTask : Task.FromException(BuildError);
        }

        public Task<string> StartAsync(string envKey, CancellationToken ct) { Calls.Add("start"); return Task.FromResult("http://10.0.0.5:18888"); }

        public Task RecordContainersAsync(string envKey, CancellationToken ct) { Calls.Add("record"); return Task.CompletedTask; }

        public Task<string?> DashboardUrlAsync(string envKey, CancellationToken ct) => Task.FromResult<string?>("http://10.0.0.5:18888");

        private sealed class Releaser(List<string> calls) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { calls.Add("unlock"); return ValueTask.CompletedTask; }
        }
    }

    private const string ReadyJson = """{ "ready": true, "variables": { "ConnectionStrings__postgres": "Host=localhost;Port=5432" } }""";

    private WarmEnvironment Env(FakeHost host) =>
        new(host, "h1", "abc123", new EnvironmentSpec("AppHost/AppHost.csproj", 5), _events, _log.Add) { PollInterval = TimeSpan.FromMilliseconds(10) };

    private List<RunEvent> Events() => EventFileReader.ReadAll(Path.Combine(_state.Path, "runs", "run1", StateDir.EventsFile)).ToList();

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Warm_AppHost_with_a_ready_file_is_reused_without_building()
    {
        var host = new FakeHost();
        host.Probes.Enqueue(new EnvProbe(true, 42, 600, ReadyJson, null));

        var vars = await Env(host).PrepareAsync(Ct);

        Assert.Equal("Host=localhost;Port=5432", vars!["ConnectionStrings__postgres"]);
        Assert.Equal(["lock", "probe", "unlock"], host.Calls);
        var e = Assert.Single(Events(), e => IsEnvEvent(e));
        Assert.Equal(EventTypes.EnvReused, e.Type);
        Assert.Equal("abc123", e.EnvKey);
        Assert.Equal(600, e.UptimeSeconds);
        Assert.Equal("http://10.0.0.5:18888", e.DashboardUrl);
    }

    [Theory]
    [InlineData(false, ReadyJson)]                 // AppHost gone, stale file
    [InlineData(true, null)]                       // running, no file yet (a run that gave up waiting)
    [InlineData(true, """{ "ready": false }""")]
    [InlineData(true, "{ not json")]
    public async Task Anything_but_alive_and_ready_restarts_the_AppHost(bool alive, string? json)
    {
        var host = new FakeHost();
        host.Probes.Enqueue(new EnvProbe(alive, alive ? 42 : null, null, json, null));
        host.Probes.Enqueue(new EnvProbe(true, 43, 1, null, null));
        host.Probes.Enqueue(new EnvProbe(true, 43, 2, ReadyJson, null));

        var vars = await Env(host).PrepareAsync(Ct);

        Assert.NotNull(vars);
        Assert.Equal(["lock", "probe", "stop", "build", "start", "probe", "probe", "record", "unlock"], host.Calls);
        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvReady],
            Events().Where(e => IsEnvEvent(e)).Select(e => e.Type));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Changed_AppHost_purges_the_old_environment_and_says_so()
    {
        var host = new FakeHost { Cleanup = new EnvCleanup(["old123"], ["flock-shop-postgres", "flock-shop-neo4j"], ["pgdata", "neo4jdata"]) };
        host.Probes.Enqueue(new EnvProbe(false, null, null, null, null));
        host.Probes.Enqueue(new EnvProbe(true, 43, 1, ReadyJson, null));

        Assert.NotNull(await Env(host).PrepareAsync(Ct));

        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvPurged, EventTypes.EnvReady], Events().Where(IsEnvEvent).Select(e => e.Type));
        var purged = Events().Single(e => e.Type == EventTypes.EnvPurged);
        Assert.Equal("abc123", purged.EnvKey);
        Assert.Equal(["old123"], purged.PreviousEnvKeys!);
        Assert.Equal(["flock-shop-postgres", "flock-shop-neo4j"], purged.Containers!);
        Assert.Equal(["pgdata", "neo4jdata"], purged.Volumes!);
        Assert.Contains(_log, l => l.Contains("replaced environment old123: removed 2 containers and 2 volumes (flock-shop-postgres, flock-shop-neo4j)"));
        // Purged before the new AppHost is built and started.
        Assert.Equal(["lock", "probe", "stop", "build", "start", "probe", "record", "unlock"], host.Calls);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Stale_containers_that_cannot_be_removed_fail_the_environment_instead_of_starting_next_to_them()
    {
        var host = new FakeHost { StopError = new EnvStartException("could not stop the previous AppHost and remove its containers: docker not found; cannot remove container 0f3c") };
        host.Probes.Enqueue(new EnvProbe(false, null, null, null, null));

        Assert.Null(await Env(host).PrepareAsync(Ct));

        Assert.DoesNotContain("build", host.Calls);
        Assert.Contains("docker not found", Assert.Single(Events(), e => e.Type == EventTypes.EnvFailed).Error);
    }

    [Fact]
    public void Cleanup_output_is_parsed_by_kind()
    {
        var c = EnvCleanup.Parse("old k1\ncontainer flock-shop-postgres\nvolume v1\nvolume v2\nnoise\n");
        Assert.Equal(["k1"], c.PreviousEnvKeys);
        Assert.Equal(["flock-shop-postgres"], c.Containers);
        Assert.Equal(["v1", "v2"], c.Volumes);
        Assert.True(EnvCleanup.Parse("").IsEmpty);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Failed_AppHost_build_falls_back_to_no_environment_with_a_warning_event()
    {
        var host = new FakeHost { BuildError = new EnvStartException("building AppHost/AppHost.csproj failed (exit 1):\nerror CS1002") };
        host.Probes.Enqueue(new EnvProbe(false, null, null, null, null));

        var vars = await Env(host).PrepareAsync(Ct);

        Assert.Null(vars);
        var failed = Assert.Single(Events(), e => e.Type == EventTypes.EnvFailed);
        Assert.Equal("h1", failed.Host);
        Assert.Contains("error CS1002", failed.Error);
        Assert.Contains(_log, l => l.Contains("warning: environment abc123 is not available, running shards without it"));
        Assert.Equal("unlock", host.Calls[^1]);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task AppHost_that_never_gets_ready_falls_back_after_the_timeout()
    {
        var host = new FakeHost();
        host.Probes.Enqueue(new EnvProbe(false, null, null, null, null));
        host.Probes.Enqueue(new EnvProbe(true, 43, 1, null, "waiting for neo4j"));
        var env = new WarmEnvironment(host, "h1", "abc123", new EnvironmentSpec("A.csproj", 1), _events, _log.Add)
        {
            PollInterval = TimeSpan.FromMilliseconds(50),
        };

        var vars = await env.PrepareAsync(Ct);

        Assert.Null(vars);
        var failed = Assert.Single(Events(), e => e.Type == EventTypes.EnvFailed);
        Assert.Contains("not ready after 1 s", failed.Error);
        Assert.Contains("waiting for neo4j", failed.Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Lock_held_too_long_by_another_run_falls_back()
    {
        var vars = await Env(new FakeHost { LockTimesOut = true }).PrepareAsync(Ct);

        Assert.Null(vars);
        Assert.Contains("environment lock", Assert.Single(Events(), e => e.Type == EventTypes.EnvFailed).Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Cancellation_is_not_swallowed_by_the_fallback()
    {
        using var cts = new CancellationTokenSource();
        var host = new FakeHost();
        host.Probes.Enqueue(new EnvProbe(false, null, null, null, null));
        host.Probes.Enqueue(new EnvProbe(true, 43, 1, null, null));
        var prepare = Env(host).PrepareAsync(cts.Token);

        await Task.Delay(100, Ct);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepare);
        Assert.DoesNotContain(Events(), e => e.Type == EventTypes.EnvFailed);
    }
}

/// <summary>
/// The host-side env scripts against the local host, with a fake <c>dotnet</c>: <c>dotnet build</c> writes a stub
/// build output and <c>dotnet &lt;dll&gt;</c> plays an AppHost that writes the environment file.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RemoteEnvHostTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _home = new();
    private readonly TempDir _tools = new();
    private readonly TempDir _state = new();
    private readonly RunEventLog _events;
    private readonly Remote _remote;
    private readonly List<string> _log = [];
    private readonly string _hostsFile;

    private const string FakeDotnet = """
        #!/usr/bin/env bash
        if [ "$1" = build ]; then
          out=""; proj="$2"
          while [ $# -gt 0 ]; do [ "$1" = -o ] && out="$2"; shift; done
          case "$proj" in *Broken*) echo "Program.cs(3,1): error CS1002: ; expected"; exit 1 ;; esac
          mkdir -p "$out" && echo stub > "$out/Fake.AppHost.dll" && echo '{}' > "$out/Fake.AppHost.runtimeconfig.json"
          exit 0
        fi
        # dotnet <dll>: an AppHost. Creates a "persistent container" (see the fake docker) with itself as creator,
        # like DCP in the AppHost's session; becomes ready after a moment; stops on SIGTERM.
        trap 'kill "$child" "$dcp" $(cat "$(dirname "$0")/dcp-child.$$" 2>/dev/null) 2>/dev/null; exit 0' TERM
        dir="$(dirname "$0")"; state="$dir/docker-state"; mkdir -p "$state"
        creator=$$
        if [ -e "$dir/detached-dcp" ]; then
          # Aspire 13: DCP's API server in a session of its own, `--monitor <AppHost pid>` on its command line; its child
          # creates the containers.
          setsid bash -c 'sleep 300 & echo $! > "$1"; wait' dcp "$dir/dcp-child.$$" --monitor $$ & dcp=$!
          for _ in $(seq 1 200); do [ -s "$dir/dcp-child.$$" ] && break; sleep 0.05; done
          creator="$(cat "$dir/dcp-child.$$")"
        fi
        printf 'pg-%s\n%s\nvol-%s \n%s\n' $$ "$creator" $$ "$(date -Iseconds)" > "$state/cid$$"
        sleep 0.3
        printf '{"ready":true,"variables":{"DASHBOARD":"%s","ConnectionStrings__db":"Host=localhost;Password=p'"'"'q"}}' "$ASPNETCORE_URLS" > "$FLOCK_ENV_FILE.tmp"
        mv "$FLOCK_ENV_FILE.tmp" "$FLOCK_ENV_FILE"
        sleep 300 & child=$!
        wait "$child"
        """;

    /// <summary>Just enough docker for the env scripts: one file per container (name, creator pid, volumes).</summary>
    private const string FakeDocker = """
        #!/usr/bin/env bash
        dir="$(dirname "$0")"; state="$dir/docker-state"; mkdir -p "$state"
        case "$1" in
          ps) ls "$state" ;;
          inspect)
            f="$3"; id="$4"
            [ -f "$state/$id" ] || { echo "Error: No such object: $id" >&2; exit 1; }
            case "$f" in
              *Mounts*) sed -n 3p "$state/$id" ;;
              *creatorProcessId*) sed -n 2p "$state/$id" ;;
              *Created*) sed -n 4p "$state/$id" ;;
              *) echo "/$(sed -n 1p "$state/$id")" ;;
            esac ;;
          rm) id="${*: -1}"; rm "$state/$id" || exit 1 ;;
          volume) echo "$3" >> "$dir/docker-removed-volumes" ;;
        esac
        """;

    private string DockerState => _tools.Combine("docker-state");

    private string[] RecordedContainers() =>
        File.Exists(_home.Combine("R", "env", "containers")) ? File.ReadAllLines(_home.Combine("R", "env", "containers")) : [];

    public RemoteEnvHostTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "warm environments need Linux");
        var docker = _tools.Combine("docker");
        File.WriteAllText(docker, FakeDocker);
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var dotnet = _tools.Combine("dotnet");
        File.WriteAllText(dotnet, FakeDotnet);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var host = new HostConfig("local", null, 1, dotnet);
        _remote = new Remote(host, _home.Path);
        Directory.CreateDirectory(_home.Combine("R", "wt-0"));
        Directory.CreateDirectory(_home.Combine("R2", "wt-0"));
        _events = RunEventLog.Create(_state.Path, "run1", "/repo", "R", _ => { });
        _hostsFile = _state.Combine("hosts.json");
        File.WriteAllText(_hostsFile, JsonSerializer.Serialize(new[] { new { name = "local", slots = 1, dotnet } }));
    }

    public void Dispose()
    {
        // Stop whatever fake AppHost a failed test left behind.
        foreach (var pidFile in Directory.EnumerateFiles(_home.Path, "apphost.pid", SearchOption.AllDirectories))
            if (int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
                try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { /* gone */ }
        _events.Dispose();
        _home.Dispose();
        _tools.Dispose();
        _state.Dispose();
    }

    private WarmEnvironment Env(string key, string appHost = "AppHost/Fake.AppHost.csproj", string repo = "R") =>
        new(new RemoteEnvHost(_remote, repo, "run1", appHost, () => $"{repo}/wt-0"), "local", key, new EnvironmentSpec(appHost, 20), _events, _log.Add)
        {
            PollInterval = TimeSpan.FromMilliseconds(100),
        };

    private string EnvDir(string key, string repo = "R") => _home.Combine(repo, "env", key);

    private int Pid(string key, string repo = "R") => int.Parse(File.ReadAllText(Path.Combine(EnvDir(key, repo), "apphost.pid")).Trim());

    private EnvPorts Ports(string key, string repo = "R") => EnvPorts.TryParse(File.ReadAllText(Path.Combine(EnvDir(key, repo), "ports.json")))!;

    private static bool Alive(int pid)
    {
        try { return !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    private List<string> EnvEvents() => EventFileReader.ReadAll(Path.Combine(_state.Path, "runs", "run1", StateDir.EventsFile))
        .Where(e => IsEnvEvent(e)).Select(e => e.Type).ToList();

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Starts_reuses_replaces_reports_and_stops_the_AppHost()
    {
        // Start: built into the env dir, started detached with FLOCK_ENV_FILE and the dashboard URL.
        var vars = await Env("key1").PrepareAsync(Ct);
        Assert.NotNull(vars);
        Assert.Matches(@"^http://[0-9.]+:\d+$", vars["DASHBOARD"]);
        // The dashboard shows connection strings: it needs the token of the link, the same one for as long as the AppHost runs.
        var link = _log.Last(l => l.Contains("; dashboard ")).Split("; dashboard ")[1];
        Assert.Matches("^" + System.Text.RegularExpressions.Regex.Escape(vars["DASHBOARD"]) + "/login\\?t=[0-9a-f]{32}$", link);
        Assert.Equal(link, await new RemoteEnvHost(new Remote(new HostConfig("local", null, 1), _home.Path), "R", "run1", "x.csproj", () => "x").DashboardUrlAsync("key1", Ct));
        Assert.DoesNotContain("login", UiServer.WithoutDashboardToken($$"""{"dashboardUrl":"{{link}}"}"""));
        Assert.Equal("Host=localhost;Password=p'q", vars["ConnectionStrings__db"]);
        Assert.True(File.Exists(Path.Combine(EnvDir("key1"), "bin", "Fake.AppHost.dll")));
        var first = Pid("key1");
        Assert.True(Alive(first));

        // Reuse: same AppHost, nothing rebuilt.
        File.Delete(Path.Combine(EnvDir("key1"), "bin", "Fake.AppHost.runtimeconfig.json"));
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        Assert.Equal(first, Pid("key1"));
        Assert.False(File.Exists(Path.Combine(EnvDir("key1"), "bin", "Fake.AppHost.runtimeconfig.json")));

        // flock env status sees it.
        var status = new StringWriter();
        Assert.Equal(0, await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path));
        Assert.Matches(@"local\s+R\s+key1\s+running\s+yes\s+\d+ s\s+http://[0-9.]+:\d+", status.ToString());

        // A new envKey stops the old AppHost and removes its directory.
        Assert.NotNull(await Env("key2").PrepareAsync(Ct));
        Assert.False(Alive(first));
        Assert.False(Directory.Exists(EnvDir("key1")));
        var second = Pid("key2");
        Assert.True(Alive(second));

        // The AppHost outlives the run, so stopping it is flock env down's job.
        var down = new StringWriter();
        Assert.Equal(0, await EnvCommand.DownAsync(_hostsFile, null, purge: false, down, TextWriter.Null, Ct, _home.Path));
        Assert.Contains("local: stopped the AppHost of R (envKey key2)", down.ToString());
        Assert.False(Alive(second));

        status = new StringWriter();
        await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path);
        Assert.Matches(@"local\s+R\s+key2\s+stopped", status.ToString());

        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvReady, EventTypes.EnvReused, EventTypes.EnvStarting, EventTypes.EnvPurged, EventTypes.EnvReady], EnvEvents());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Containers_created_by_a_detached_DCP_are_recorded_as_the_AppHosts()
    {
        // Aspire 13 detaches DCP into its own session; only `--monitor <AppHost pid>` ties it to the AppHost.
        File.WriteAllText(_tools.Combine("detached-dcp"), "");
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var apphost = Pid("key1");
        Assert.Equal([$"key1 cid{apphost}"], RecordedContainers());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_container_older_than_its_creators_process_is_a_reused_pid_and_not_recorded()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var apphost = Pid("key1");
        // A container created long ago whose creator label happens to name this AppHost's pid now.
        File.WriteAllLines(Path.Combine(DockerState, "cidold"), ["old", apphost.ToString(), "", "2000-01-01T00:00:00+00:00"]);
        await new RemoteEnvHost(_remote, "R", "run1", "AppHost/Fake.AppHost.csproj", () => "R/wt-0").RecordContainersAsync("key1", Ct);
        Assert.DoesNotContain(RecordedContainers(), l => l.EndsWith("cidold", StringComparison.Ordinal));
        Assert.Contains($"key1 cid{apphost}", RecordedContainers());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Dead_AppHost_is_restarted()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var first = Pid("key1");
        using (var apphost = System.Diagnostics.Process.GetProcessById(first))
        {
            apphost.Kill(entireProcessTree: true);
            await apphost.WaitForExitAsync(Ct);
        }

        Assert.NotNull(await Env("key1").PrepareAsync(Ct));

        Assert.NotEqual(first, Pid("key1"));
        // Same envKey: the containers are kept (no envPurged).
        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvReady, EventTypes.EnvStarting, EventTypes.EnvReady], EnvEvents());
        Assert.True(File.Exists(Path.Combine(DockerState, $"cid{first}")));
        Assert.Contains($"key1 cid{first}", RecordedContainers());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Changed_envKey_stops_the_old_AppHost_and_purges_its_containers_before_starting()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var first = Pid("key1");
        Assert.Equal([$"key1 cid{first}"], RecordedContainers());

        Assert.NotNull(await Env("key2").PrepareAsync(Ct));
        var second = Pid("key2");

        Assert.False(Alive(first));
        Assert.False(File.Exists(Path.Combine(DockerState, $"cid{first}")));
        Assert.Equal([$"vol-{first}"], File.ReadAllLines(_tools.Combine("docker-removed-volumes")));
        Assert.True(File.Exists(Path.Combine(DockerState, $"cid{second}")));
        Assert.Equal([$"key2 cid{second}"], RecordedContainers());

        var purged = EventFileReader.ReadAll(Path.Combine(_state.Path, "runs", "run1", StateDir.EventsFile)).Single(e => e.Type == EventTypes.EnvPurged);
        Assert.Equal("key2", purged.EnvKey);
        Assert.Equal(["key1"], purged.PreviousEnvKeys!);
        Assert.Equal([$"pg-{first}"], purged.Containers!);
        Assert.Equal([$"vol-{first}"], purged.Volumes!);

        // flock env down --purge removes the rest.
        var down = new StringWriter();
        Assert.Equal(0, await EnvCommand.DownAsync(_hostsFile, null, purge: true, down, TextWriter.Null, Ct, _home.Path));
        Assert.Contains($"local: removed container pg-{second}", down.ToString());
        Assert.Contains($"local: removed volume vol-{second}", down.ToString());
        Assert.Empty(Directory.EnumerateFiles(DockerState));
        Assert.Empty(RecordedContainers());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Containers_of_an_envKey_whose_new_AppHost_failed_to_build_are_still_purged_next_time()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var first = Pid("key1");

        // The edit that changed the envKey does not compile: key1's AppHost and containers are gone anyway.
        Assert.Null(await Env("keyB", "AppHost/Broken.AppHost.csproj").PrepareAsync(Ct));
        Assert.False(Alive(first));
        Assert.False(File.Exists(Path.Combine(DockerState, $"cid{first}")));

        // Back to key1: a cold start, with nothing stale to purge.
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvReady, EventTypes.EnvStarting, EventTypes.EnvPurged, EventTypes.EnvFailed,
            EventTypes.EnvStarting, EventTypes.EnvReady], EnvEvents());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Two_repos_keep_their_environments_warm_at_once_on_their_own_ports()
    {
        var r1 = await Env("key1").PrepareAsync(Ct);
        var r2 = await Env("key9", repo: "R2").PrepareAsync(Ct);

        var (p1, p2) = (Ports("key1"), Ports("key9", "R2"));
        Assert.Empty(p1.All.Intersect(p2.All));
        Assert.EndsWith($":{p1.Dashboard}", r1!["DASHBOARD"]);
        Assert.EndsWith($":{p2.Dashboard}", r2!["DASHBOARD"]);
        Assert.True(Alive(Pid("key1")));
        Assert.True(Alive(Pid("key9", "R2")));

        // Both are reused on the next run.
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        Assert.NotNull(await Env("key9", repo: "R2").PrepareAsync(Ct));
        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvReady, EventTypes.EnvStarting, EventTypes.EnvReady, EventTypes.EnvReused, EventTypes.EnvReused],
            EnvEvents());

        var status = new StringWriter();
        await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path);
        Assert.Matches($@"local\s+R\s+key1\s+running\s+yes\s+\d+ s\s+http://[0-9.]+:{p1.Dashboard}\b", status.ToString());
        Assert.Matches($@"local\s+R2\s+key9\s+running\s+yes\s+\d+ s\s+http://[0-9.]+:{p2.Dashboard}\b", status.ToString());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Restarted_AppHost_keeps_its_ports_while_they_are_free()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        var before = Ports("key1");

        await KillAsync(Pid("key1"));
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        Assert.Equal(before, Ports("key1"));

        // Something else now listens on the dashboard port: only that one moves.
        using var squatter = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, before.Dashboard);
        squatter.Start();
        await KillAsync(Pid("key1"));
        var vars = await Env("key1").PrepareAsync(Ct);

        var after = Ports("key1");
        Assert.NotEqual(before.Dashboard, after.Dashboard);
        Assert.Equal(before.Otlp, after.Otlp);
        Assert.Equal(before.ResourceService, after.ResourceService);
        Assert.EndsWith($":{after.Dashboard}", vars!["DASHBOARD"]);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Repo_option_limits_status_and_down_to_one_repo_and_leaves_the_others_warm()
    {
        Assert.NotNull(await Env("key1").PrepareAsync(Ct));
        Assert.NotNull(await Env("key9", repo: "R2").PrepareAsync(Ct));
        var (r1, r2) = (Pid("key1"), Pid("key9", "R2"));

        var status = new StringWriter();
        Assert.Equal(0, await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path, repo: "R2"));
        Assert.Matches(@"local\s+R2\s+key9\s+running", status.ToString());
        Assert.DoesNotMatch(@"local\s+R\s+key1", status.ToString());

        status = new StringWriter();
        await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path, repo: "Nope");
        Assert.Matches(@"local\s+-\s+-\s+none", status.ToString());

        var down = new StringWriter();
        Assert.Equal(0, await EnvCommand.DownAsync(_hostsFile, null, purge: true, down, TextWriter.Null, Ct, _home.Path, repo: "R"));

        Assert.Equal($"local: stopped the AppHost of R (envKey key1)\nlocal: removed container pg-{r1}\nlocal: removed volume vol-{r1}\n",
            down.ToString().ReplaceLineEndings("\n"));
        Assert.False(Alive(r1));
        Assert.True(Alive(r2));
        Assert.False(File.Exists(Path.Combine(DockerState, $"cid{r1}")));
        Assert.True(File.Exists(Path.Combine(DockerState, $"cid{r2}")));
        Assert.Equal([$"key9 cid{r2}"], File.ReadAllLines(_home.Combine("R2", "env", "containers")));

        // R2 is still warm and is reused.
        Assert.NotNull(await Env("key9", repo: "R2").PrepareAsync(Ct));
        Assert.Equal(r2, Pid("key9", "R2"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Repo_option_rejects_names_that_are_not_repo_names()
    {
        var log = new StringWriter();
        Assert.Equal(ExitCodes.Usage, await EnvCommand.DownAsync(_hostsFile, null, purge: true, TextWriter.Null, log, Ct, _home.Path, repo: "../x"));
        Assert.Contains("is not a repo name", log.ToString());
        Assert.Equal(ExitCodes.Usage, await EnvCommand.StatusAsync(_hostsFile, null, TextWriter.Null, TextWriter.Null, Ct, _home.Path, repo: "*"));
    }

    private static async Task KillAsync(int pid)
    {
        using var p = System.Diagnostics.Process.GetProcessById(pid);
        p.Kill(entireProcessTree: true);
        await p.WaitForExitAsync(Ct);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task AppHost_that_does_not_build_falls_back()
    {
        var vars = await Env("key1", "AppHost/Broken.AppHost.csproj").PrepareAsync(Ct);

        Assert.Null(vars);
        Assert.Equal([EventTypes.EnvStarting, EventTypes.EnvFailed], EnvEvents());
        var failed = EventFileReader.ReadAll(Path.Combine(_state.Path, "runs", "run1", StateDir.EventsFile)).Single(e => e.Type == EventTypes.EnvFailed);
        Assert.Contains("error CS1002", failed.Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Status_with_no_environments_says_none()
    {
        var status = new StringWriter();
        Assert.Equal(0, await EnvCommand.StatusAsync(_hostsFile, null, status, TextWriter.Null, Ct, _home.Path));
        Assert.Matches(@"local\s+-\s+-\s+none", status.ToString());
    }
}
