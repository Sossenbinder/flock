using CliWrap;
using CliWrap.Buffered;

namespace Flock.Tests;

/// <summary>
/// Every flock run builds a new snapshot commit. With <see cref="RemoteHostExecutor.BuildProperties"/>, a build of an
/// unchanged tree at a new commit must not recompile anything (before, the commit hash in every assembly's
/// InformationalVersion made the whole project graph recompile on every run).
/// </summary>
public sealed class IncrementalBuildTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private async Task<BufferedCommandResult> Run(string file, params string[] args)
    {
        var r = await Cli.Wrap(file).WithArguments(args).WithWorkingDirectory(_dir.Path)
            .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1"))
            .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        Assert.True(r.ExitCode == 0, $"{file} {string.Join(' ', args)}: {r.StandardOutput}{r.StandardError}");
        return r;
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Source_generators_run_and_analyzers_do_not()
    {
        File.WriteAllText(_dir.Combine("Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(_dir.Combine("Class1.cs"), "public static partial class Class1 { [System.Text.RegularExpressions.GeneratedRegex(\"a\")] public static partial System.Text.RegularExpressions.Regex A(); }");
        File.WriteAllText(_dir.Combine(".editorconfig"), "root = true\n[*.cs]\ndotnet_diagnostic.CA1050.severity = error\n"); // types belong in namespaces
        File.WriteAllText(_dir.Combine("global.json"), "{}");
        File.WriteAllText(_dir.Combine("Directory.Build.props"), "<Project />");
        string[] build = ["build", "Lib.csproj", "-c", "Release"];
        var with = await Cli.Wrap("dotnet").WithArguments(build).WithWorkingDirectory(_dir.Path).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(TestContext.Current.CancellationToken);
        Assert.Contains("error CA1050", with.StandardOutput);
        await Run("dotnet", [.. build, .. RemoteHostExecutor.BuildProperties]);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_new_commit_of_the_same_tree_builds_without_recompiling()
    {
        File.WriteAllText(_dir.Combine("Lib.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(_dir.Combine("Class1.cs"), "namespace Lib; public static class Class1 { public const int X = 1; }");
        // Keep the Flock repo's global.json and Directory.Build.* out of this throwaway project.
        File.WriteAllText(_dir.Combine("global.json"), "{}");
        File.WriteAllText(_dir.Combine("Directory.Build.props"), "<Project />");
        await Run("git", "init", "-q", "-b", "main");
        await Run("git", "-c", "user.name=t", "-c", "user.email=t@t", "add", "-A");
        await Run("git", "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "one");

        string[] build = ["build", "Lib.csproj", "-c", "Release", .. RemoteHostExecutor.BuildProperties];
        await Run("dotnet", build);
        var dll = _dir.Combine("bin", "Release", "net10.0", "Lib.dll");
        var first = File.GetLastWriteTimeUtc(dll);

        // What the next flock run does: a new commit of the same tree, checked out.
        await Run("git", "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "two");
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        await Run("dotnet", build);
        Assert.Equal(first, File.GetLastWriteTimeUtc(dll));
    }
}
