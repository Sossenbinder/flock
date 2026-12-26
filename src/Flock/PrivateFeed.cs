using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// A NuGet feed that refused a machine because it has no login for it. flock copies no logins between machines, so each machine
/// that restores from such a feed needs its own (docs/usage.md, "Private NuGet feeds").
/// </summary>
public static partial class PrivateFeed
{
    /// <summary>Which feed, and how to log this machine in, or null when <paramref name="output"/> does not say so.</summary>
    public static string? Describe(string? output)
    {
        if (output is null || !Refused().IsMatch(output) || Source().Match(output) is not { Success: true } m)
            return null;
        var url = Redact(m.Groups[1].Value);
        return $"the NuGet feed {url} asks for a login, and this machine has none that it accepts. flock does not copy logins; on this machine:\n" +
               $"    cd ~ && dotnet nuget add source {url} --name <its name in nuget.config> --username <user> --password <token> --store-password-in-clear-text";
    }

    /// <summary><paramref name="text"/> without the logins of URLs like <c>https://&lt;user&gt;:&lt;token&gt;@host/</c>.</summary>
    public static string Redact(string text) => Login().Replace(text, "$1***@");

    [GeneratedRegex(@"\b40[13] \((?:Unauthorized|Forbidden)\)")]
    private static partial Regex Refused();

    [GeneratedRegex(@"(?:Unable to load the service index for source |from remote source ')(https?://[^\s']+?)(?:\.?\s|')")]
    private static partial Regex Source();

    [GeneratedRegex(@"\b(https?://)[^\s/@'""]+@")]
    private static partial Regex Login();
}
