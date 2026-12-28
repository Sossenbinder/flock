using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// A test project whose target framework has no runtime on the machine, or a repository whose SDK is not there: the most common
/// reasons a repository does not run on a new machine, and ones that <c>dotnet</c> buries in twenty lines of output.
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
        return Text(moniker, name, parts.Length >= 2 ? $"{parts[0]}.{parts[1]}" : version, found,
            "Install it, or choose the frameworks to test: flock test -f <framework>, or \"frameworks\" in .flock.json");
    }

    /// <summary>
    /// The SDK that global.json asks for is not on the machine: what is missing and how to install it, in place of dotnet's
    /// twenty lines. Null when <paramref name="output"/> says something else.
    /// </summary>
    public static string? Sdk(string output, Func<string, string> install)
    {
        if (Requested().Match(output) is not { Success: true } m)
            return null;
        var found = SdkLine().Matches(output).Select(x => x.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
        return $"global.json asks for the .NET SDK {m.Groups[1].Value}, which this machine does not have" +
               $"{(found.Count == 0 ? "" : $" (it has {string.Join(", ", found)})")}. Install it:\n    {install($"--version {m.Groups[1].Value}")}";
    }

    /// <summary>
    /// <see cref="Sdk(string, Func{string, string})"/>, asked of the machine in <paramref name="workDir"/> (below FLOCK_HOME); before that,
    /// whether it has what every job is started with.
    /// </summary>
    public static async Task<string?> SdkAsync(Remote remote, string workDir, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(remote.NewScript().Var("WORKDIR", workDir).Line($$"""
            [ -z "$(__flock_missing)" ] || { echo {{NoUtilLinux}}; exit 0; }
            cd "$FLOCK_HOME/$WORKDIR" || exit 0
            out="$(dotnet --version 2>&1 < /dev/null)" && exit 0
            printf '%s\n' "$out"
            {{WhereDotnetIs}}
            """), ct);
        if (r.StdOut.StartsWith(NoUtilLinux, StringComparison.Ordinal))
            return "flock needs flock and setsid of util-linux, which this machine does not have (Alpine: apk add util-linux bash git)";
        var lines = r.StdOut.Split('\n');
        return Sdk(r.StdOut, what => InstallCommand(what,
            lines.LastOrDefault(l => l.StartsWith("root /", StringComparison.Ordinal))?["root ".Length..] ?? "~/.dotnet", lines.Contains("writable")));
    }

    private const string NoUtilLinux = "no-util-linux";

    private const string WhereDotnetIs = """
        # Asked of dotnet itself first: on the PATH may be a wrapper or a version manager's shim, with the runtimes elsewhere.
        root="$(dotnet --list-runtimes 2> /dev/null < /dev/null | sed -n 's|^Microsoft\.NETCore\.App [^ ]* \[\(/.*\)/shared/Microsoft\.NETCore\.App\]$|\1|p' | tail -n 1)"
        dotnet="$(command -v dotnet)"
        while [ -L "$dotnet" ]; do link="$(readlink "$dotnet")"; case "$link" in /*) dotnet="$link" ;; *) dotnet="$(dirname "$dotnet")/$link" ;; esac; done
        [ -n "$root" ] || root="$(cd "$(dirname "$dotnet")" && pwd -P)"
        echo "root $root"; [ ! -w "$root" ] || echo writable
        """;

    private static string InstallCommand(string what, string root, bool writable) =>
        $"curl -fsSL https://dot.net/v1/dotnet-install.sh | {(writable ? "" : "sudo ")}bash -s -- {what} --install-dir {(root[0] == '~' ? root : UiActions.ShellQuote(root))}";

    private static string Text(string moniker, string name, string version, IReadOnlyCollection<string> found, string wayOut) =>
        $"{moniker} needs the {(name == "Microsoft.AspNetCore.App" ? "ASP.NET Core" : ".NET")} {version} runtime ({name}), " +
        $"which this machine does not have{(found.Count == 0 ? "" : $" (it has {string.Join(", ", found)})")}. {wayOut}";

    /// <summary>The runtimes of one machine's dotnet.</summary>
    /// <param name="Root">Where that dotnet is, and another runtime has to go.</param>
    /// <param name="Writable">Whether the user can write there.</param>
    public sealed record Installed(IReadOnlyList<Version> Versions, string Root, bool Writable)
    {
        /// <summary>
        /// What to do when the machine has no runtime for <paramref name="framework"/>, or null when it has one or that is not known.
        /// The host takes a later minor version by itself, never another major one.
        /// </summary>
        public string? Lacks(string? framework)
        {
            if (framework is null || Moniker().Match(framework) is not { Success: true } m)
                return null;
            var (major, minor) = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            if (Versions.Any(v => v.Major == major && v.Minor >= minor))
                return null;
            var install = InstallCommand($"--runtime dotnet --channel {major}.{minor}", Root, Writable);
            return Text($"net{(major < 5 ? "coreapp" : "")}{major}.{minor}", "Microsoft.NETCore.App", $"{major}.{minor}", [.. Versions.Select(v => v.ToString())],
                $"Test other frameworks only (flock test -f <framework>, or \"frameworks\" in .flock.json), or install it:\n    {install}");
        }
    }

    /// <summary>Asks the machine; null when it cannot say, or runs every project on whatever runtime there is (<c>DOTNET_ROLL_FORWARD</c>).</summary>
    public static async Task<Installed?> InstalledAsync(Remote remote, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(remote.NewScript().Line($$"""
            case "${DOTNET_ROLL_FORWARD:-}" in *[Mm]ajor*) exit 0 ;; esac
            dotnet --list-runtimes < /dev/null
            {{WhereDotnetIs}}
            """), ct);
        return r.Ok ? Parse(r.StdOut) : null;
    }

    public static Installed? Parse(string output)
    {
        var versions = Runtime().Matches(output).Select(m => new Version(m.Groups[1].Value)).Distinct().Order().ToList();
        var lines = output.Split('\n');
        return versions.Count > 0 && lines.FirstOrDefault(l => l.StartsWith("root /", StringComparison.Ordinal)) is { } root
            ? new Installed(versions, root["root ".Length..], lines.Contains("writable"))
            : null;
    }

    [GeneratedRegex(@"Requested SDK version: (\S+)")]
    private static partial Regex Requested();

    [GeneratedRegex(@"^(\d+\.\d+\.\d+\S*) \[", RegexOptions.Multiline)]
    private static partial Regex SdkLine();

    [GeneratedRegex(@"^Microsoft\.NETCore\.App (\d+\.\d+\.\d+)", RegexOptions.Multiline)]
    private static partial Regex Runtime();

    [GeneratedRegex(@"^net(?:coreapp)?(\d+)\.(\d+)")]
    private static partial Regex Moniker();

    [GeneratedRegex(@"Framework:\s+'([^']+)',\s+version\s+'([^']+)'")]
    private static partial Regex Needed();

    [GeneratedRegex(@"^\s*(\d+\.\d+\.\d+\S*) at \[", RegexOptions.Multiline)]
    private static partial Regex Found();
}
