namespace Flock.Tests;

/// <summary>What a host does with a shard, with real <c>dotnet</c> calls in a temporary FLOCK_HOME.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HostExecutorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private const string Library = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>{0}</PropertyGroup>{1}</Project>";

    private async Task<ShardExecution> RunAsync(Shard shard, params (string File, string Content)[] files)
    {
        var plan = new TestPlan("repo", null, [shard], null);
        var context = new RunContext("run", plan, "", "", _dir.Combine("results"), null);
        await using var executor = new RemoteHostExecutor(new Remote(new HostConfig("local", null, 1), _dir.Combine("home")), context, _ => { },
            prepareWorktree: (wt, _) =>
            {
                foreach (var (file, content) in files)
                {
                    var path = _dir.Combine("home", "repo", $"wt-{wt}", file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, content);
                }
                return Task.FromResult(new ScriptResult(0, "", ""));
            });
        await executor.PrepareAsync(Ct);
        return await executor.RunShardAsync(shard, 1, Ct);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task With_global_json_and_the_solution_in_a_folder_dotnet_runs_there()
    {
        var dotnet = _dir.Combine("dotnet");
        File.WriteAllText(dotnet, $"#!/bin/sh\n[ \"$1\" = msbuild ] || echo \"${{PWD##*/}} $*\" >> '{_dir.Combine("calls")}'\n");
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Shard[] shards = [new("a", "src/A/A.csproj", null, null), new("b", "src/B/B.csproj", null, null), new("c", "tools/C.csproj", null, null)];
        var context = new RunContext("run", new TestPlan("repo", "my.runsettings", shards, null), "", "", _dir.Combine("results"), null);
        await using var executor = new RemoteHostExecutor(new Remote(new HostConfig("local", null, 1, dotnet), _dir.Combine("home")), context, _ => { },
            prepareWorktree: (wt, _) =>
            {
                Directory.CreateDirectory(_dir.Combine("home", "repo", $"wt-{wt}", "src"));
                // Also when it is a link to one elsewhere.
                File.WriteAllText(_dir.Combine("home", "repo", $"wt-{wt}", "shared.json"), "{}");
                File.CreateSymbolicLink(_dir.Combine("home", "repo", $"wt-{wt}", "src", "global.json"), "../shared.json");
                return Task.FromResult(new ScriptResult(0, "", ""));
            });
        Assert.True(await executor.PrepareAsync(Ct));
        await executor.RunShardAsync(shards[0], 1, Ct);
        await executor.RunShardAsync(shards[2], 1, Ct);
        var calls = File.ReadAllLines(_dir.Combine("calls")).Where(c => c.Contains(".csproj", StringComparison.Ordinal)).Select(c => string.Join(' ', c.Split(' ').Take(7))).ToList();
        Assert.Contains("src test A/A.csproj --no-build -c Release -s", calls);
        Assert.Contains("wt-0 test tools/C.csproj --no-build -c Release -s", calls);
        Assert.Contains(calls, c => c.StartsWith("src build B/B.csproj ", StringComparison.Ordinal));
        Assert.Contains("-s ../my.runsettings", File.ReadAllText(_dir.Combine("calls")));
        Assert.Contains("-s my.runsettings", File.ReadAllText(_dir.Combine("calls")));
    }

    [Theory(Timeout = TestTimeout.Ms)]
    [InlineData("$(MSBuildThisFileDirectory)own.runsettings")]
    [InlineData("../own.runsettings")] // from the project, as VSTest takes it
    [InlineData("nothing.runsettings</RunSettingsFilePath><VSTestSetting>$(MSBuildThisFileDirectory)own.runsettings</VSTestSetting><RunSettingsFilePath>nothing.runsettings")]
    public async Task A_shard_with_a_filter_keeps_the_run_settings_its_project_names(string path)
    {
        var result = await RunAsync(new Shard("s", "Lib/Lib.csproj", "FullyQualifiedName~A.", null),
            ("global.json", "{}"),
            ("Directory.Build.props", $"<Project><PropertyGroup><RunSettingsFilePath>{path}</RunSettingsFilePath></PropertyGroup></Project>"),
            ("own.runsettings", "\uFEFF<RunSettings><RunConfiguration><MaxCpuCount>3</MaxCpuCount><TestCaseFilter>Category!=Slow</TestCaseFilter></RunConfiguration></RunSettings>"),
            ("Lib/Lib.csproj", string.Format(Library, "", "")));

        var settings = File.ReadAllText(_dir.Combine("home", "runs", "run", "local.s.a1.runsettings"));
        Assert.Contains("<MaxCpuCount>3</MaxCpuCount>", settings);
        Assert.Contains("(Category!=Slow)&amp;(FullyQualifiedName~A.)", settings);
        // No test project, so dotnet test starts nothing: no tests, and that is known.
        Assert.True(result.Succeeded);
        Assert.Empty(Trx.Load(result.TrxPath!).Tests);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Exit_code_0_without_a_results_file_is_no_pass()
    {
        // What dotnet test prints when it starts VSTest, in the user's language, and nothing else.
        const string says = "<Target Name=\"Says\" BeforeTargets=\"VSTest\"><Message Importance=\"High\" Text=\"Testlauf für /a/Lib.dll (.NETCoreApp,Version=v10.0)\" /></Target>";
        var result = await RunAsync(new Shard("s", "Lib/Lib.csproj", null, null), ("global.json", "{}"), ("Directory.Build.props", "<Project />"),
            ("Lib/Lib.csproj", string.Format(Library, "", says)));
        Assert.Equal((0, null, true), (result.ExitCode, result.TrxPath, result.ResultsMissing));
        Assert.False(result.Succeeded);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_third_run_waits_for_a_checkout_until_one_is_free_or_its_run_is_over()
    {
        var remote = new Remote(new HostConfig("local", null, 1), _dir.Combine("home"));
        var context = new RunContext("run", new TestPlan("repo", null, [], null), "", "", _dir.Combine("results"), null);
        var log = new List<string>();
        var waits = new TaskCompletionSource();
        RemoteHostExecutor Third() => new(remote, context, m =>
        {
            log.Add(m);
            if (m.Contains("waiting for one"))
                waits.TrySetResult();
        }, prepareWorktree: (_, _) => Task.FromResult(new ScriptResult(0, "", "")));
        var first = await remote.AcquireWorktreeAsync("repo", 2, Ct);
        await using var second = await remote.AcquireWorktreeAsync("repo", 2, Ct);

        await using (var third = Third())
        {
            var preparing = third.PrepareAsync(Ct);
            await waits.Task.WaitAsync(Ct);
            Assert.False(preparing.IsCompleted);
            await first!.DisposeAsync();
            Assert.True(await preparing);
            Assert.Equal(0, third.WorktreeIndex);
            Assert.Single(log, m => m.Contains("waiting for one"));

            await using var fourth = Third();
            preparing = fourth.PrepareAsync(Ct);
            while (!fourth.Waiting)
                await Task.Delay(20, Ct);
            fourth.RunOver();
            await Assert.ThrowsAsync<OperationCanceledException>(() => preparing);
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_clock_set_back_during_the_build_means_building_again_from_an_empty_checkout()
    {
        var dotnet = _dir.Combine("dotnet");
        File.WriteAllText(dotnet, "#!/bin/sh\ncase \"$*\" in build*) echo built >> output;; esac\n");
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var setBack = 0L;
        var log = new List<string>();
        var remote = new Remote(new HostConfig("local", null, 1, dotnet), _dir.Combine("home")) { TimesSetBack = () => setBack };
        var context = new RunContext("run", new TestPlan("repo", null, [new Shard("s", "T.csproj", null, null)], null), "", "", _dir.Combine("results"), null);
        var worktree = _dir.Combine("home", "repo", "wt-0");
        var written = 0;
        await using var executor = new RemoteHostExecutor(remote, context, m =>
        {
            log.Add(m);
            if (m.Contains("] building T.csproj") && setBack == 0)
                setBack = 1;
        }, prepareWorktree: (_, _) =>
        {
            written++;
            Assert.False(File.Exists(Path.Combine(worktree, "output")));
            Directory.CreateDirectory(worktree);
            return Task.FromResult(new ScriptResult(0, "", ""));
        });

        Assert.True(await executor.PrepareAsync(Ct));
        Assert.Equal(2, written);
        Assert.Equal("built\n", File.ReadAllText(Path.Combine(worktree, "output")));
        Assert.Single(log, m => m.Contains("set back while it built"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_a_build_that_was_cut_off_leaves_behind_is_not_built_on()
    {
        var dotnet = _dir.Combine("dotnet");
        // Gen starts a tool that the kernel kills, with half a file written; `dotnet build` lives on and says so.
        File.WriteAllText(dotnet, """
            #!/bin/sh
            [ "$1" = build ] || exit 0
            [ ! -e half ] || echo "$2" >> ../on-half
            case "$2" in *.proj) grep -q Gen.csproj "$2" ;; *) [ "$2" = Gen.csproj ] ;; esac || exit 0
            echo x > half; echo '/x/Gen.csproj(7,5): error MSB3073: The command "gen.sh" exited with code 137.'; exit 1
            """);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Shard[] shards = [new("a", "A.csproj", null, null), new("g", "Gen.csproj", null, null), new("b", "B.csproj", null, null), new("c", "C.csproj", null, null)];
        var context = new RunContext("run", new TestPlan("repo", null, shards, null), "", "", _dir.Combine("results"), null);
        var written = 0;
        await using var executor = new RemoteHostExecutor(new Remote(new HostConfig("local", null, 1, dotnet), _dir.Combine("home")), context, _ => { }, prepareWorktree: (wt, _) =>
        {
            written++;
            Directory.CreateDirectory(_dir.Combine("home", "repo", $"wt-{wt}"));
            return Task.FromResult(new ScriptResult(0, "", ""));
        });

        Assert.True(await executor.PrepareAsync(Ct));
        Assert.False(File.Exists(_dir.Combine("home", "repo", "on-half")));
        Assert.Equal(3, written); // all together, one by one as far as Gen, and the others
        Assert.True((await executor.RunShardAsync(shards[1], 1, Ct)).CannotRunHere);
        Assert.False((await executor.RunShardAsync(shards[2], 1, Ct)).CannotRunHere);
        Assert.Empty(Directory.GetFiles(_dir.Combine("home", "repo"), "*unfinished*"));
    }

    /// <summary>A repository for an SDK before 10: <c>dotnet test</c> runs the tests through the VSTest target and passes no logger on.</summary>
    [Theory(Timeout = TestTimeout.Ms)]
    [InlineData("<IsTestingPlatformApplication>true</IsTestingPlatformApplication><TestingPlatformDotnetTestSupport>true</TestingPlatformDotnetTestSupport>", false)]
    [InlineData("<IsTestProject>true</IsTestProject>", false)]
    [InlineData("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>", false)]
    [InlineData("<IsTestProject>false</IsTestProject>", true)]
    public async Task No_results_are_only_right_when_the_project_says_it_has_no_tests(string says, bool right)
    {
        // Nothing dotnet test prints is evidence: this target replaces the one that would run the tests.
        var result = await RunAsync(new Shard("s", "Lib/Lib.csproj", null, null), ("global.json", "{}"), ("Directory.Build.props", "<Project />"),
            ("Lib/Lib.csproj", string.Format(Library, says, "")), ("Directory.Build.targets", "<Project><Target Name=\"VSTest\" /></Project>"));
        Assert.Equal((0, right), (result.ExitCode, result.Succeeded));
        Assert.Equal(!right, result.ResultsMissing);
    }
}
