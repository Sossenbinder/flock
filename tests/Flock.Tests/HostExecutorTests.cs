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

    [Theory(Timeout = TestTimeout.Ms)]
    [InlineData("$(MSBuildThisFileDirectory)own.runsettings")]
    [InlineData("../own.runsettings")] // from the project, as VSTest takes it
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
        // What dotnet test prints when it starts VSTest, and nothing else.
        const string says = "<Target Name=\"Says\" BeforeTargets=\"VSTest\"><Message Importance=\"High\" Text=\"Test run for Lib.dll\" /></Target>";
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
        var over = new TaskCompletionSource();
        RemoteHostExecutor Third() => new(remote, context, m =>
        {
            log.Add(m);
            if (m.Contains("waiting for one"))
                waits.TrySetResult();
        }, prepareWorktree: (_, _) => Task.FromResult(new ScriptResult(0, "", ""))) { RunOver = over.Task };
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
            over.SetResult();
            await Assert.ThrowsAsync<OperationCanceledException>(() => fourth.PrepareAsync(Ct));
        }
    }
}
