using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// A test project whose target framework has no runtime on the machine: the most common reason a multi-framework
/// repository does not run on a new machine, and one that <c>dotnet</c> buries in twenty lines of output.
/// </summary>
public static partial class MissingRuntime
{
    /// <summary>What is missing and what to do about it, or null when <paramref name="output"/> does not say so.</summary>
    public static string? Describe(string? output)
    {
        if (output is null || !output.Contains("You must install or update .NET to run this application", StringComparison.Ordinal))
            return null;
        var needed = Needed().Match(output);
        if (!needed.Success)
            return null;
        var (name, version) = (needed.Groups[1].Value, needed.Groups[2].Value);
        var found = Found().Matches(output).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        var parts = version.Split('.');
        var moniker = parts.Length >= 2 ? $"net{parts[0]}.{parts[1]}" : version;
        return $"{moniker} needs the {(name == "Microsoft.AspNetCore.App" ? "ASP.NET Core" : ".NET")} {(parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version)} runtime ({name}), " +
               $"which this machine does not have{(found.Count == 0 ? "" : $" (it has {string.Join(", ", found)})")}. " +
               "Install it, or choose the frameworks to test: flock test -f <framework>, or \"frameworks\" in .flock.json";
    }

    [GeneratedRegex(@"Framework:\s+'([^']+)',\s+version\s+'([^']+)'")]
    private static partial Regex Needed();

    [GeneratedRegex(@"^\s*(\d+\.\d+\.\d+\S*) at \[", RegexOptions.Multiline)]
    private static partial Regex Found();
}
