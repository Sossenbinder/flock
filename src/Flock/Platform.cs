using System.CommandLine.Parsing;

namespace Flock;

/// <summary>
/// What flock does where: everything on Linux; on macOS a run on this machine or on Linux machines over SSH, <c>plan</c> and
/// <c>ui</c>; nothing on Windows, whose processes know no signals and no process groups. Said in one line, not as a stack trace.
/// </summary>
public static class Platform
{
    /// <summary>Why this command does not run here, or null when it does.</summary>
    /// <param name="command">Without <c>flock</c>, e.g. <c>["fleet", "init"]</c>; empty for a call without a command.</param>
    public static string? Refuses(PlatformID os, IReadOnlyList<string> command, bool fleet)
    {
        if (command.Count == 0 || os == PlatformID.Unix)
            return null;
        if (os != PlatformID.MacOSX)
            return "flock does not run on Windows. It runs on Linux, also in WSL 2 (https://learn.microsoft.com/windows/wsl/install), and on macOS";
        if (command[0] is "agent" or "fleet" || fleet)
            return "a fleet is made of Linux machines only, and this is macOS. flock test runs the tests on this Mac, or on Linux machines over SSH (docs/ssh-hosts.md)";
        return command[0] == "env" ? "warm environments need Linux, and this is macOS" : null;
    }

    public static PlatformID Current =>
        OperatingSystem.IsWindows() ? PlatformID.Win32NT : OperatingSystem.IsMacOS() ? PlatformID.MacOSX : PlatformID.Unix;

    /// <summary>The names of the command and its parents, without the root.</summary>
    public static List<string> CommandPath(CommandResult? result)
    {
        var path = new List<string>();
        for (var r = result; r?.Parent is not null; r = r.Parent as CommandResult)
            path.Insert(0, r.Command.Name);
        return path;
    }
}
