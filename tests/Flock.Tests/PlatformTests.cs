using System.CommandLine;

namespace Flock.Tests;

public class PlatformTests
{
    [Fact]
    public void Linux_runs_everything_macOS_local_and_ssh_Windows_nothing()
    {
        string[][] commands = [["test"], ["plan"], ["ui"], ["doctor"], ["env", "status"], ["agent"], ["fleet", "init"]];
        List<string> Refused(PlatformID os) => commands.Where(c => Platform.Refuses(os, c, fleet: false) is not null).Select(c => c[0]).ToList();

        Assert.Empty(Refused(PlatformID.Unix));
        Assert.Equal(["env", "agent", "fleet"], Refused(PlatformID.MacOSX));
        Assert.Equal(commands.Select(c => c[0]), Refused(PlatformID.Win32NT));
        Assert.Contains("Linux machines only", Platform.Refuses(PlatformID.MacOSX, ["test"], fleet: true));
        Assert.Contains("WSL 2", Platform.Refuses(PlatformID.Win32NT, ["test"], fleet: false));
        Assert.Null(Platform.Refuses(PlatformID.Win32NT, [], fleet: false)); // flock alone prints its help
    }

    [Fact]
    public void The_command_is_named_with_its_parents()
    {
        var root = new RootCommand { new Command("fleet") { new Command("init") }, new Command("test") };
        Assert.Equal(["fleet", "init"], Platform.CommandPath(root.Parse("fleet init").CommandResult));
        Assert.Equal(["test"], Platform.CommandPath(root.Parse("test").CommandResult));
        Assert.Empty(Platform.CommandPath(root.Parse("").CommandResult));
    }
}
