namespace Flock.Tests;

public sealed class HostSetupDecisionTests
{
    private static SetupRequirements Req(string? version = null, string rollForward = "patch", int? minMajor = null, params int[] runtimes) =>
        new(version, rollForward, minMajor, runtimes, []);

    private static DotnetInstall Install(string[] sdks, params (string, string)[] runtimes) => new("/d/dotnet", sdks, runtimes, null);

    [Theory]
    [InlineData("10.0.100", "10.0.100", "patch", true)]
    [InlineData("10.0.105", "10.0.100", "patch", true)]
    [InlineData("10.0.105", "10.0.100", "latestPatch", true)]
    [InlineData("10.0.200", "10.0.100", "patch", false)] // another feature band
    [InlineData("10.0.405", "10.0.100", "latestFeature", true)]
    [InlineData("10.0.405", "10.0.100", "feature", true)]
    [InlineData("10.1.100", "10.0.100", "latestFeature", false)]
    [InlineData("10.1.100", "10.0.100", "minor", true)]
    [InlineData("11.0.100", "10.0.100", "latestMinor", false)]
    [InlineData("11.0.100", "10.0.100", "latestMajor", true)]
    [InlineData("10.0.099", "10.0.100", "latestMajor", false)] // older never satisfies
    [InlineData("10.0.101", "10.0.100", "disable", false)]
    [InlineData("10.0.100", "10.0.100", "disable", true)]
    [InlineData("11.0.100-preview.1.25001.1", "11.0.100", "latestFeature", false)] // a preview is older than its release
    public void Sdk_roll_forward_follows_global_json(string installed, string requested, string rollForward, bool expected) =>
        Assert.Equal(expected, HostSetup.SdkSatisfies(installed, requested, rollForward));

    [Fact]
    public void Global_json_version_and_roll_forward_are_read()
    {
        Assert.Equal(("10.0.100", "latestFeature"),
            HostSetup.ParseGlobalJson("""
                { // pinned
                  "sdk": { "version": "10.0.100", "rollForward": "latestFeature" },
                }
                """));
        Assert.Equal(("9.0.300", null), HostSetup.ParseGlobalJson("""{ "sdk": { "version": "9.0.300" } }"""));
        Assert.Equal((null, null), HostSetup.ParseGlobalJson("""{ "msbuild-sdks": { "X": "1.0" } }"""));
        Assert.Equal((null, null), HostSetup.ParseGlobalJson("not json"));
    }

    [Fact]
    public void Pinned_sdk_installs_the_exact_version_and_rolling_ones_the_newest_of_their_line()
    {
        Assert.Equal([["--version", "10.0.100"]], HostSetup.StepsFor(null, Req("10.0.100")).Select(s => s.Arguments));
        Assert.Equal([["--version", "10.0.100"]], HostSetup.StepsFor(null, Req("10.0.100", "disable")).Select(s => s.Arguments));
        Assert.Equal([["--channel", "10.0"]], HostSetup.StepsFor(null, Req("10.0.100", "latestFeature")).Select(s => s.Arguments));
        Assert.Equal([["--channel", "11.0"]], HostSetup.StepsFor(null, Req(minMajor: 11, runtimes: 11)).Select(s => s.Arguments));
    }

    [Fact]
    public void Runtimes_of_other_majors_are_installed_with_both_shared_frameworks_and_nothing_present_twice()
    {
        var steps = HostSetup.StepsFor(null, Req("10.0.100", "latestFeature", null, 8, 10));
        Assert.Equal(
        [
            ["--channel", "10.0"],
            ["--channel", "8.0", "--runtime", "dotnet"],
            ["--channel", "8.0", "--runtime", "aspnetcore"],
        ], steps.Select(s => s.Arguments));

        var partly = Install(["10.0.405"], ("Microsoft.NETCore.App", "10.0.16"), ("Microsoft.AspNetCore.App", "10.0.16"), ("Microsoft.NETCore.App", "8.0.22"));
        Assert.Equal([["--channel", "8.0", "--runtime", "aspnetcore"]],
            HostSetup.StepsFor(partly, Req("10.0.100", "latestFeature", null, 8, 10)).Select(s => s.Arguments));

        var complete = partly with { Runtimes = [.. partly.Runtimes, ("Microsoft.AspNetCore.App", "8.0.22")] };
        Assert.Empty(HostSetup.StepsFor(complete, Req("10.0.100", "latestFeature", null, 8, 10)));
        Assert.True(HostSetup.Satisfies(complete, Req("10.0.100", "latestFeature", null, 8, 10)));
        Assert.False(HostSetup.Satisfies(complete with { Broken = "Couldn't find a valid ICU package" }, Req("10.0.100", "latestFeature")));
    }

    [Fact]
    public void Root_commands_use_the_hosts_package_manager()
    {
        var inv = new HostInventory("dev", "pacman", null, ["flock", "setsid"], CanFetch: false, Docker: "missing",
            null, new DotnetInstall("/h/.dotnet/dotnet", [], [], "Process terminated. Couldn't find a valid ICU package installed on the system."), "/h/.dotnet");

        var cmds = HostSetup.RootCommandsFor(inv).Select(c => c.Command).ToList();

        Assert.Equal(
        [
            "sudo pacman -S --needed --noconfirm git util-linux curl",
            "sudo pacman -S --needed --noconfirm icu",
            "sudo pacman -S --needed --noconfirm docker",
            "sudo systemctl enable --now docker.service",
            "sudo usermod -aG docker dev",
        ], cmds);

        var apt = inv with { PackageManager = "apt-get", Git = "2.43.0", MissingTools = [], CanFetch = true, Home = null, Docker = "denied" };
        Assert.Equal(["sudo usermod -aG docker dev"], HostSetup.RootCommandsFor(apt).Select(c => c.Command));
        Assert.Equal(["sudo systemctl enable --now docker.service"], HostSetup.RootCommandsFor(apt with { Docker = "down" }).Select(c => c.Command));
        Assert.Empty(HostSetup.RootCommandsFor(apt with { Docker = "ok" }));
        Assert.Equal("sudo apt-get update && sudo apt-get install -y docker.io",
            HostSetup.RootCommandsFor(apt with { Docker = "missing" })[0].Command);
    }

    [Theory]
    [InlineData("ssh: connect to host 192.0.2.10 port 22: Connection timed out", "connection timed out", "sudo systemctl enable --now sshd")]
    [InlineData("ssh: connect to host h port 22: Connection refused", "connection refused", "sudo systemctl enable --now sshd")]
    [InlineData("dev@h: Permission denied (publickey).", "key is not authorized", "ssh-copy-id dev@h")]
    [InlineData("Host key verification failed.", "host key is not known", "ssh dev@h true")]
    [InlineData("ssh: Could not resolve hostname h: Name or service not known", "does not resolve", "edit the \"ssh\"")]
    public void Ssh_failures_say_what_to_do_and_where(string error, string problem, string command)
    {
        var (text, commands) = HostSetup.UnreachableHelp(new HostConfig("desktop", "dev@h", 2), error);

        Assert.Contains(problem, text);
        Assert.Contains(commands, c => c.Command.StartsWith(command, StringComparison.Ordinal));
        Assert.All(commands, c => Assert.NotNull(c.Where));
    }

    [Fact]
    public void In_the_fleet_the_advice_names_the_fleet_command_and_never_hosts_json()
    {
        const string again = "flock fleet add-machine desktop --ssh dev@h";
        foreach (var error in new[] { "Connection timed out", "Connection refused", "Permission denied (publickey).", "Host key verification failed.", "Could not resolve hostname h" })
            Assert.All(HostSetup.UnreachableHelp(new HostConfig("desktop", "dev@h", 1), error, again).Commands,
                c => Assert.DoesNotContain("hosts", c.Command, StringComparison.Ordinal));
        Assert.Contains(HostSetup.UnreachableHelp(new HostConfig("desktop", "dev@h", 1), "Connection refused", again).Commands, c => c.Command == again);
        Assert.Equal("flock fleet add-machine desktop --ssh dev@<its LAN address>",
            Assert.Single(HostSetup.UnreachableHelp(new HostConfig("desktop", "dev@h", 1), "Could not resolve hostname h", again).Commands).Command);
        Assert.Equal("flock fleet init --store-ssh dev@<its LAN address>",
            Assert.Single(HostSetup.UnreachableHelp(new HostConfig("store", "dev@h", 1), "Could not resolve hostname h", "flock fleet init --store-ssh dev@h").Commands).Command);
    }

    [Fact]
    public void Target_frameworks_come_from_the_project_or_the_nearest_directory_build_props()
    {
        using var repo = new TempDir();
        Directory.CreateDirectory(repo.Combine("src", "tests", "A"));
        Directory.CreateDirectory(repo.Combine("src", "tests", "B"));
        File.WriteAllText(repo.Combine("Directory.Build.props"), "<Project><PropertyGroup><TargetFramework>net6.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(repo.Combine("src", "Directory.Build.props"), "<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(repo.Combine("src", "tests", "A", "A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFrameworks>net8.0; net10.0</TargetFrameworks></PropertyGroup></Project>");
        File.WriteAllText(repo.Combine("src", "tests", "B", "B.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>$(LibTfm)</TargetFramework></PropertyGroup></Project>");

        Assert.Equal(["net8.0", "net10.0"], HostSetup.ReadTargetFrameworks(repo.Path, "src/tests/A/A.csproj"));
        Assert.Equal(["net11.0"], HostSetup.ReadTargetFrameworks(repo.Path, "src/tests/B/B.csproj"));
        Assert.Equal(["net9.0"], HostSetup.ParseEvaluated("""{ "Properties": { "TargetFramework": "net9.0", "TargetFrameworks": "" } }"""));
        Assert.Equal(["net8.0", "net9.0"], HostSetup.ParseEvaluated("""{ "Properties": { "TargetFramework": "", "TargetFrameworks": "net8.0;net9.0" } }"""));
    }
}

/// <summary>
/// <see cref="HostSetup.SetUpAsync"/> against this machine, with a fake dotnet-install.sh that records what it was
/// asked for and a fake <c>docker</c>, so nothing is downloaded.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HostSetupLocalTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private const string FakeInstall = """
        #!/bin/bash
        # Fake dotnet-install.sh: records each call and keeps a list of what is "installed" next to a fake dotnet.
        dir= version= channel= runtime=
        while [ $# -gt 0 ]; do
          case "$1" in
            --install-dir) dir="$2"; shift ;;
            --version) version="$2"; shift ;;
            --channel) channel="$2"; shift ;;
            --runtime) runtime="$2"; shift ;;
          esac
          shift
        done
        mkdir -p "$dir"
        echo "$*${version:+version=$version}${channel:+ channel=$channel}${runtime:+ runtime=$runtime}" >> "$dir/../calls"
        state="$dir/.state"
        case "$runtime" in
          dotnet) echo "runtime Microsoft.NETCore.App $channel.5" >> "$state" ;;
          aspnetcore) echo "runtime Microsoft.AspNetCore.App $channel.5" >> "$state" ;;
          *)
            v="${version:-$channel.105}"; m="${v%%.*}"
            echo "sdk $v" >> "$state"
            echo "runtime Microsoft.NETCore.App $m.0.5" >> "$state"
            echo "runtime Microsoft.AspNetCore.App $m.0.5" >> "$state" ;;
        esac
        cat > "$dir/dotnet" <<'X'
        #!/bin/bash
        s="$(dirname "$0")/.state"
        case "$1" in
          --list-sdks) awk '$1 == "sdk" { print $2 " [sdk]" }' "$s" ;;
          --list-runtimes) awk '$1 == "runtime" { print $2 " " $3 " [shared]" }' "$s" ;;
          msbuild) echo 17.0 ;;
        esac
        X
        chmod +x "$dir/dotnet"
        """;

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Installs_what_is_missing_into_the_install_dir_once_and_reports_docker()
    {
        var tools = Directory.CreateDirectory(_dir.Combine("tools")).FullName;
        File.WriteAllText(Path.Combine(tools, "docker"), "#!/bin/sh\necho 'permission denied while trying to connect to the Docker daemon socket' >&2\nexit 1\n");
        File.SetUnixFileMode(Path.Combine(tools, "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var script = _dir.Combine("dotnet-install.sh");
        File.WriteAllText(script, FakeInstall);
        var installDir = _dir.Combine("home", ".dotnet");
        // The configured dotnet does not exist; its directory puts the fake docker first on PATH.
        var host = new HostConfig("local", null, 1, Path.Combine(tools, "dotnet"));
        var remote = new Remote(host, _dir.Combine("flock-home"));
        var req = new SetupRequirements("10.0.100", "latestFeature", null, [8, 10], []);

        var first = await HostSetup.SetUpAsync(remote, req, Ct, script, installDir);

        Assert.Equal(
        [
            "installed SDK 10.0 (newest, for global.json 10.0.100) into " + installDir,
            "installed runtime Microsoft.NETCore.App 8.0 into " + installDir,
            "installed runtime Microsoft.AspNetCore.App 8.0 into " + installDir,
            $"dotnet ok: {installDir}/dotnet has SDK 10.0.105, runtimes 8.0, 10.0",
        ], first.Done.Take(4));
        Assert.Contains(first.Done, d => d.StartsWith("git ", StringComparison.Ordinal));
        Assert.Contains("docker: ", first.Done.Last());
        Assert.Contains(first.Notes, n => n.Contains($"set \"dotnet\": \"{installDir}/dotnet\" for local in hosts.json"));
        Assert.Equal("needs root", first.Result);
        Assert.Contains(first.RootCommands, c => c.Command.StartsWith("sudo usermod -aG docker", StringComparison.Ordinal));
        Assert.Equal(3, File.ReadAllLines(_dir.Combine("home", "calls")).Length);

        // Run again: nothing to install.
        var second = await HostSetup.SetUpAsync(remote, req, Ct, script, installDir);
        Assert.DoesNotContain(second.Done, d => d.StartsWith("installed", StringComparison.Ordinal));
        Assert.Equal(3, File.ReadAllLines(_dir.Combine("home", "calls")).Length);

        // Once hosts.json points at the install, the host uses it and the hosts.json note goes away.
        var pointed = new Remote(host with { Dotnet = installDir + "/dotnet" }, _dir.Combine("flock-home"));
        var third = await HostSetup.SetUpAsync(pointed, req, Ct, script, installDir);
        Assert.DoesNotContain(third.Notes, n => n.Contains("hosts.json"));
        Assert.Equal(3, File.ReadAllLines(_dir.Combine("home", "calls")).Length);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_failed_install_fails_the_host()
    {
        var script = _dir.Combine("broken-install.sh");
        File.WriteAllText(script, "#!/bin/bash\necho 'dotnet-install: Could not find `.NET Core SDK` with version = 99.0.100' >&2\nexit 1\n");
        var remote = new Remote(new HostConfig("local", null, 1, _dir.Combine("none", "dotnet")), _dir.Combine("flock-home"));

        var report = await HostSetup.SetUpAsync(remote, new SetupRequirements("99.0.100", "patch", null, [], []), Ct, script, _dir.Combine("d"));

        Assert.Equal("failed", report.Result);
        Assert.Contains(report.Notes, n => n.Contains("install failed: SDK 99.0.100: dotnet-install: Could not find"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_dotnet_that_dies_without_ICU_is_reported_with_the_package_to_install()
    {
        // A bare Ubuntu: the SDK lists itself (the native host needs no ICU), but anything managed dies, and timeout
        // reports only "dumped core" as the last line.
        var installDir = Directory.CreateDirectory(_dir.Combine("home", ".dotnet")).FullName;
        File.WriteAllText(Path.Combine(installDir, "dotnet"), """
            #!/bin/bash
            case "$1" in
              --list-sdks) echo "10.0.105 [sdk]" ;;
              --list-runtimes) echo "Microsoft.NETCore.App 10.0.5 [shared]"; echo "Microsoft.AspNetCore.App 10.0.5 [shared]" ;;
              *) echo "Process terminated."
                 echo "Couldn't find a valid ICU package installed on the system. Please install libicu (or icu-libs) using your package manager and try again."
                 echo "   at System.Environment.FailFast(System.String)"
                 echo "timeout: the monitored command dumped core" >&2
                 exit 134 ;;
            esac
            """);
        File.SetUnixFileMode(Path.Combine(installDir, "dotnet"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var remote = new Remote(new HostConfig("local", null, 1, _dir.Combine("none", "dotnet")), _dir.Combine("flock-home"));
        var script = _dir.Combine("dotnet-install.sh");
        File.WriteAllText(script, "#!/bin/bash\nexit 0\n");

        var report = await HostSetup.SetUpAsync(remote, new SetupRequirements("10.0.100", "latestFeature", null, [], []), Ct, script, installDir);

        Assert.Equal("failed", report.Result);
        Assert.Contains(report.Notes, n => n.Contains("does not run: Couldn't find a valid ICU package"));
        Assert.Contains(report.RootCommands, c => c.Reason == ".NET needs ICU");
    }
}
