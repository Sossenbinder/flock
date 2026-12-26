namespace Flock.Tests;

[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class MissingRuntimeTests
{
    private const string Output = """
        Testhost process for source(s) '/x/A.Tests.dll' exited with error: You must install or update .NET to run this application.
        App: /x/testhost.dll
        Architecture: x64
        Framework: 'Microsoft.NETCore.App', version '8.0.0' (x64)
        .NET location: /usr/lib/dotnet/
        The following frameworks were found:
          10.0.16 at [/usr/lib/dotnet/shared/Microsoft.NETCore.App]
        Learn more:
        https://aka.ms/dotnet/app-launch-failed
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Names_the_runtime_what_the_machine_has_and_the_way_out()
    {
        var text = MissingRuntime.Describe(Output)!;
        Assert.StartsWith("net8.0 needs the .NET 8.0 runtime (Microsoft.NETCore.App), which this machine does not have (it has 10.0.16).", text);
        Assert.Contains("flock test -f <framework>", text);
        Assert.Null(MissingRuntime.Describe("Framework: 'Microsoft.NETCore.App', version '8.0.0'"));
        Assert.Null(MissingRuntime.Describe(null));
    }

    /// <summary>A stand-in for dotnet: project Bad does not build, framework net8.0 has no runtime, the rest passes.</summary>
    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_project_that_does_not_build_fails_its_own_shards_only()
    {
        using var home = new TempDir();
        using var tools = new TempDir();
        using var repo = new TempDir();
        var dotnet = tools.Combine("dotnet");
        await File.WriteAllTextAsync(dotnet, $$"""
            #!/bin/bash
            case "$*" in
              build*Bad*) echo "Bad.cs(1,1): error CS1002: ; expected [Bad.csproj]"; exit 1;;
              test*net8.0*) cat <<'EOF'
            {{Output}}
            EOF
              exit 1;;
            esac
            """, Ct);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "one\n", Ct);
        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);
        Shard[] shards = [new("bad", "Bad.csproj", null, null), new("old", "Good.csproj", null, null) { Framework = "net8.0" }, new("new", "Good.csproj", null, null) { Framework = "net10.0" }];
        var log = new List<string>();
        var remote = new Remote(new HostConfig("local", null, 1, dotnet), home.Path);

        await using (var executor = new RemoteHostExecutor(remote, Context(shards), log.Add))
        {
            Assert.True(await executor.PrepareAsync(Ct));
            Assert.Contains(log, l => l.Contains("could not build Bad.csproj") && l.Contains("error CS1002"));
            var bad = await executor.RunShardAsync(shards[0], 1, Ct);
            Assert.True(bad is { Succeeded: false, CannotRunHere: true });
            Assert.Contains("build of Bad.csproj failed", bad.Output);
            var old = await executor.RunShardAsync(shards[1], 1, Ct);
            Assert.True(old is { Succeeded: false, CannotRunHere: true });
            Assert.StartsWith("net8.0 needs the .NET 8.0 runtime", old.Output);
            Assert.True((await executor.RunShardAsync(shards[2], 1, Ct)).Succeeded);
        }

        // Nothing builds here: the host is of no use to the run.
        await using var useless = new RemoteHostExecutor(remote, Context(shards[..1]), log.Add);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => useless.PrepareAsync(Ct));
        Assert.Contains("error CS1002", ex.Message);

        // Four projects, one shared error: three builds are enough to know.
        log.Clear();
        await using var shared = new RemoteHostExecutor(remote, Context([.. Enumerable.Range(1, 4).Select(i => new Shard($"b{i}", $"Bad{i}.csproj", null, null))]), log.Add);
        await Assert.ThrowsAsync<InvalidOperationException>(() => shared.PrepareAsync(Ct));
        Assert.Equal(3, log.Count(l => l.Contains("] building")));

        RunContext Context(Shard[] of) => new("run1", new TestPlan("Repo", null, of), repo.Path, snapshot.Commit, repo.Path, null);
    }
}
