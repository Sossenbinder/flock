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

    [Theory]
    [InlineData("net10.0", null)]
    [InlineData("net9.0", "net9.0 needs the .NET 9.0 runtime (Microsoft.NETCore.App), which this machine does not have (it has 8.0.3, 10.0.16). Test other frameworks only (flock test -f <framework>, or \"frameworks\" in .flock.json), or install it:\n    curl -fsSL https://dot.net/v1/dotnet-install.sh | sudo bash -s -- --runtime dotnet --channel 9.0 --install-dir /usr/lib/dotnet")]
    [InlineData("net10.1", "net10.1 needs")]
    [InlineData("net8.0-linux", null)]
    [InlineData("netcoreapp3.1", "netcoreapp3.1 needs")]
    [InlineData("net48", null)] // not known here
    [InlineData(null, null)]
    public void A_missing_runtime_is_known_before_the_build(string? framework, string? expected)
    {
        var installed = MissingRuntime.Parse("""
            Microsoft.AspNetCore.App 9.0.1 [/usr/lib/dotnet/shared/Microsoft.AspNetCore.App]
            Microsoft.NETCore.App 8.0.3 [/usr/lib/dotnet/shared/Microsoft.NETCore.App]
            Microsoft.NETCore.App 10.0.16 [/usr/lib/dotnet/shared/Microsoft.NETCore.App]
            root /usr/lib/dotnet
            """)!;
        if (expected is null)
            Assert.Null(installed.Lacks(framework));
        else
            Assert.StartsWith(expected, installed.Lacks(framework));
        Assert.Null(MissingRuntime.Parse("root /usr/lib/dotnet\n")); // no answer is no reason to leave tests out
        Assert.DoesNotContain("sudo", MissingRuntime.Parse("Microsoft.NETCore.App 10.0.1 [/x]\nroot /home/a b/.dotnet\nwritable\n")!.Lacks("net8.0")!);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_runtime_goes_where_dotnet_has_its_own_and_not_next_to_a_shim()
    {
        using var home = new TempDir();
        using var tools = new TempDir();
        var dotnet = tools.Combine("dotnet");
        async Task<string?> LacksAsync(string where)
        {
            await File.WriteAllTextAsync(dotnet, $"#!/bin/bash\necho 'Microsoft.NETCore.App 10.0.1 [{where}]'\n", Ct);
            File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return (await MissingRuntime.InstalledAsync(new Remote(new HostConfig("local", null, 1, dotnet), home.Path), Ct))?.Lacks("net8.0");
        }
        Assert.EndsWith($" | bash -s -- --runtime dotnet --channel 8.0 --install-dir {home.Path}", await LacksAsync($"{home.Path}/shared/Microsoft.NETCore.App"));
        Assert.EndsWith(" | sudo bash -s -- --runtime dotnet --channel 8.0 --install-dir '/no such/dotnet'", await LacksAsync("/no such/dotnet/shared/Microsoft.NETCore.App"));
        Assert.EndsWith(tools.Path, (await LacksAsync("?"))!.Replace(" /private/var/", " /var/")); // macOS: a link
    }

    [Fact]
    public void One_msbuild_project_restores_and_builds_all_test_projects_each_for_its_frameworks()
    {
        var xml = System.Xml.Linq.XDocument.Parse(RemoteHostExecutor.AllTestsProject([("a b/A.csproj", "net8.0"), ("a b/A.csproj", "net10.0"), ("100%/B&C;.csproj", null)]));
        string?[] Of(string item, string attribute) => xml.Descendants(item).Select(e => (string?)e.Attribute(attribute)).ToArray();
        Assert.Equal(["$(MSBuildStartupDirectory)/a b/A.csproj", "$(MSBuildStartupDirectory)/100%25/B&C%3B.csproj"], Of("RestoreGraphProjectInputItems", "Include"));
        Assert.Equal(["$(MSBuildStartupDirectory)/a b/A.csproj", "$(MSBuildStartupDirectory)/a b/A.csproj", "$(MSBuildStartupDirectory)/100%25/B&C%3B.csproj"], Of("TestProject", "Include"));
        Assert.Equal(["TargetFramework=net8.0", "TargetFramework=net10.0", null], Of("TestProject", "AdditionalProperties"));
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
              build*all-tests.proj*) ! grep -q Bad "$2";;
              build*Bad*) echo "Bad.cs(1,1): error CS1002: ; expected [Bad.csproj]"; exit 1;;
              test*net8.0*) cat <<'EOF'
            {{Output}}
            EOF
              exit 1;;
              --list-runtimes) echo "Microsoft.NETCore.App 10.0.1 [/x]";;
              msbuild*IsTestProject*) echo '{ "Properties": { "IsTestProject": "" } }';;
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
            Assert.Contains(log, l => l.Contains("2 test projects: not all of them build; one by one to see which"));
            Assert.Contains(log, l => l.Contains("could not build Bad.csproj") && l.Contains("error CS1002"));
            var bad = await executor.RunShardAsync(shards[0], 1, Ct);
            Assert.True(bad is { Succeeded: false, CannotRunHere: true });
            Assert.Contains("build of Bad.csproj failed", bad.Output);
            var old = await executor.RunShardAsync(shards[1], 1, Ct);
            Assert.True(old is { Succeeded: false, CannotRunHere: true });
            Assert.StartsWith("net8.0 needs the .NET 8.0 runtime", old.Output);
            Assert.True((await executor.RunShardAsync(shards[2], 1, Ct)).Succeeded);
        }

        // When all of them build, that is one build.
        log.Clear();
        await using (var good = new RemoteHostExecutor(remote, Context(shards[1..]), log.Add))
            Assert.True(await good.PrepareAsync(Ct));
        Assert.StartsWith("[local] built 1 test project (", Assert.Single(log, l => l.Contains("] buil") && !l.Contains("building")));

        // A plan that knows which runtime the tests need: said before the build, which leaves it out.
        log.Clear();
        Shard[] known = [shards[1] with { Runtime = "net8.0" }, shards[2] with { Runtime = "net10.0" }];
        await using (var early = new RemoteHostExecutor(remote, Context(known), log.Add))
        {
            Assert.True(await early.PrepareAsync(Ct));
            var said = log.FindIndex(l => l.StartsWith("[local] Good: net8.0 needs the .NET 8.0 runtime", StringComparison.Ordinal));
            Assert.InRange(said, 0, log.FindIndex(l => l.Contains("] building Good.csproj (net10.0)")));
            Assert.True(await early.RunShardAsync(known[0], 1, Ct) is { Succeeded: false, CannotRunHere: true });
            Assert.True((await early.RunShardAsync(known[1], 1, Ct)).Succeeded);
        }
        await using (var none = new RemoteHostExecutor(remote, Context(known[..1]), log.Add))
            Assert.StartsWith("net8.0 needs", (await Assert.ThrowsAsync<InvalidOperationException>(() => none.PrepareAsync(Ct))).Message);

        // The SDK that global.json pins is not here: one message with the way out, and no build.
        log.Clear();
        await File.WriteAllTextAsync(repo.Combine("global.json"), "{}", Ct);
        var pinned = await Snapshot.CreateAsync(repo.Path, Ct);
        await File.WriteAllTextAsync(dotnet, """
            #!/bin/bash
            [ -f global.json ] && [ "$1" = --version ] && { printf '%s\n' 'Requested SDK version: 11.0.101' 'Installed SDKs:' '10.0.405 [/x/sdk]'; exit 155; }
            """, Ct);
        await using (var old = new RemoteHostExecutor(remote, Context(shards) with { Commit = pinned.Commit }, log.Add))
            Assert.Equal("global.json asks for the .NET SDK 11.0.101, which this machine does not have (it has 10.0.405). Install it:\n" +
                         $"    curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --version 11.0.101 --install-dir {tools.Path}",
                (await Assert.ThrowsAsync<InvalidOperationException>(() => old.PrepareAsync(Ct))).Message.Replace(" /private/var/", " /var/")); // macOS: a link
        Assert.DoesNotContain(log, l => l.Contains("building"));
        await File.WriteAllTextAsync(dotnet, "#!/bin/bash\ncase \"$*\" in build*all-tests.proj*) exit 1;; build*) echo 'Bad.cs(1,1): error CS1002: ; expected [Bad.csproj]'; exit 1;; esac\n", Ct);

        // Nothing builds here: the host is of no use to the run.
        await using var useless = new RemoteHostExecutor(remote, Context(shards[..1]), log.Add);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => useless.PrepareAsync(Ct));
        Assert.Contains("error CS1002", ex.Message);

        // Four projects, one shared error: three builds are enough to know.
        log.Clear();
        await using var shared = new RemoteHostExecutor(remote, Context([.. Enumerable.Range(1, 4).Select(i => new Shard($"b{i}", $"Bad{i}.csproj", null, null))]), log.Add);
        await Assert.ThrowsAsync<InvalidOperationException>(() => shared.PrepareAsync(Ct));
        Assert.Equal(1 + 3, log.Count(l => l.Contains("] building")));

        RunContext Context(Shard[] of) => new("run1", new TestPlan("Repo", null, of), repo.Path, snapshot.Commit, repo.Path, null);
    }
}
