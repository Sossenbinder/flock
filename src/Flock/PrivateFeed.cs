using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// A NuGet feed that refused a machine because it has no login for it. flock copies no logins between machines, so each machine
/// that restores from such a feed needs its own (docs/usage.md, "Private NuGet feeds").
/// </summary>
public static partial class PrivateFeed
{
    /// <summary>Which feed, and how to log this machine in, or null when <paramref name="output"/> does not say so.</summary>
    /// <param name="dotnet">How to call dotnet there, see <see cref="DotnetHere"/>.</param>
    public static string? Describe(string? output, string dotnet = "dotnet")
    {
        if (output is null || !Refused().IsMatch(output) || Source().Match(output) is not { Success: true } m)
            return null;
        var url = Redact(m.Groups[1].Value);
        return $"the NuGet feed {url} asks for a login, and this machine has none that it accepts.\n" +
               "flock copies no logins (docs/usage.md, \"Private NuGet feeds\"). On this machine, with the feed's name from the repository's nuget.config:\n" +
               $"    cd ~ && {dotnet} nuget add source {url} --name <name> --username <user> --password <token> --store-password-in-clear-text" +
               (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? " --allow-insecure-connections" : "");
    }

    /// <summary>
    /// <c>dotnet</c>, or its path when it is the one flock installs into ~/.dotnet: a shell on that machine does not find that one.
    /// </summary>
    public static string DotnetHere(string? path, string home) =>
        (path ?? "").Split(':').FirstOrDefault(d => d.Length > 0 && File.Exists(Path.Combine(d, "dotnet"))) is { } dir
        && Path.TrimEndingDirectorySeparator(dir) == Path.Combine(home, ".dotnet") ? "~/.dotnet/dotnet" : "dotnet";

    /// <summary><paramref name="text"/> without the logins in URLs: user and token, in front of the @.</summary>
    public static string Redact(string text) => Login().Replace(text, "$1***@");

    [GeneratedRegex(@"\b40[13] \((?:Unauthorized|Forbidden)\)")]
    private static partial Regex Refused();

    [GeneratedRegex(@"(?:Unable to load the service index for source |from remote source ')(https?://[^\s']+?)(?:\.?\s|')")]
    private static partial Regex Source();

    [GeneratedRegex(@"\b(https?://)[^\s/@'""]+@")]
    private static partial Regex Login();
}
