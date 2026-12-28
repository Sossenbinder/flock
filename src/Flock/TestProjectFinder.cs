using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

/// <summary>
/// The repository's test projects: every tracked or new <c>.csproj</c> in the snapshot whose MSBuild evaluation says
/// <c>IsTestProject</c> or <c>IsTestingPlatformApplication</c> (read from the project file when evaluation says nothing, e.g. before a restore). The answer is
/// kept in <c>.flock/test-projects.json</c> until a project, props or targets file changes.
/// </summary>
public static partial class TestProjectFinder
{
    /// <param name="Guessed">
    /// Projects whose answer was read from the file, not evaluated, with the file a restore writes: asked again once that is there,
    /// or, when it is not known, next time.
    /// </param>
    /// <param name="Projects">Test projects with their target frameworks.</param>
    private sealed record Cache(string Key, SortedDictionary<string, List<string>> Projects, SortedDictionary<string, string?>? Guessed = null, SortedSet<string>? RollForward = null);

    /// <summary>Each test project with its target frameworks (empty: unknown).</summary>
    /// <param name="rollForward">Projects whose tests may run on another major version than the one they target.</param>
    public sealed class Found(IDictionary<string, IReadOnlyList<string>> projects, IReadOnlySet<string> rollForward)
        : System.Collections.ObjectModel.ReadOnlyDictionary<string, IReadOnlyList<string>>(projects)
    {
        public IReadOnlySet<string> RollForward => rollForward;
    }

    /// <summary>Next to a project, what it says goes into the built runtimeconfig.json, <c>rollForward</c> among it.</summary>
    private const string RuntimeConfigTemplate = "runtimeconfig.template.json";

    [GeneratedRegex("""Microsoft\.NET\.Test\.Sdk|<IsTestProject>\s*true|Sdk\s*=\s*"MSTest\.Sdk|Include\s*=\s*"(xunit|xunit\.v3(\.mtp-v\d+)?|NUnit|MSTest|MSTest\.TestFramework|TUnit)"\s""", RegexOptions.IgnoreCase)]
    private static partial Regex TestMarker();

    [GeneratedRegex(@"^(Microsoft\.NET\.Test\.Sdk|xunit|xunit\.v3(\.mtp-v\d+)?|NUnit|MSTest|MSTest\.TestFramework|TUnit)$", RegexOptions.IgnoreCase)]
    private static partial Regex TestPackage();

    /// <param name="named">The repository's own list (<c>testProjects</c>): only these, and only their frameworks are asked.</param>
    public static async Task<Found> FindAsync(string repoRoot, string commit, string flockDir, Action<string> log,
        CancellationToken ct, IReadOnlyList<string>? named = null)
    {
        // -z: paths outside ASCII would otherwise come back C-quoted ("t\303\253sts/...csproj") and not end in .csproj.
        var tree = await Git.RunAsync(repoRoot, ["ls-tree", "-r", "-z", "--full-tree", commit], ct);
        var relevant = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t', 2))
            .Where(p => p.Length == 2 && (IsProjectFile(p[1]) ||
                                          p[1].EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith(".targets", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith("global.json", StringComparison.Ordinal) ||
                                          p[1].EndsWith(RuntimeConfigTemplate, StringComparison.Ordinal)))
            .ToList();
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', relevant.Select(p => p[0] + p[1]).Append("frameworks, roll forward, each framework, either platform").Concat(named ?? [])))));
        var cacheFile = Path.Combine(flockDir, "test-projects.json");
        Cache? cached = null;
        try
        {
            if (File.Exists(cacheFile) && JsonSerializer.Deserialize<Cache>(File.ReadAllText(cacheFile), Results.Json) is { } c && c.Key == key)
                cached = c;
        }
        catch (JsonException) { }
        var again = cached?.Guessed?.Where(g => g.Value is null || File.Exists(g.Value)).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        if (cached is not null && again is null or { Count: 0 })
            return Answer(cached!.Projects, cached.RollForward);

        var csprojs = named ?? relevant.Select(p => p[1]).Where(IsProjectFile).ToList();
        // MSBuild's answers stay until a project file changes; answers read from a file (no restore yet, or no dotnet)
        // can change without that.
        var ask = cached is not null ? again! : (IReadOnlyCollection<string>)csprojs;
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(
            cached is null ? [] : cached.Projects.Where(p => !again!.Contains(p.Key)), StringComparer.Ordinal);
        if (cached is null)
            log($"finding the test projects among {Scheduler.Plural(csprojs.Count, "project file")} (kept until a project file changes)");
        var globalJson = Path.Combine(repoRoot, "global.json");
        var testingPlatform = File.Exists(globalJson) && TestingPlatform.Selected(await File.ReadAllTextAsync(globalJson, ct));
        var guessed = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(
            cached is null ? [] : cached.Guessed!.Where(g => !again!.Contains(g.Key)), StringComparer.Ordinal);
        var rolls = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in cached?.RollForward ?? [])
            rolls[p] = true;
        var unread = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(ask, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (p, token) =>
        {
            var (isTest, evaluated, frameworks, roll, assets) = await IsTestProjectAsync(repoRoot, p, testingPlatform, unread, token);
            if (isTest || named is not null)
                found[p] = frameworks;
            if (roll)
                rolls[p] = true;
            if (!evaluated)
                guessed[p] = assets;
        });
        var projects = new SortedDictionary<string, List<string>>(found, StringComparer.Ordinal);
        // Not one could be read: the SDK is missing, not a project broken. The text alone misses every project that gets its
        // test packages from a Directory.Build.props, and a run without them would still end green.
        if (named is null && csprojs.Count > 0 && unread.Count == csprojs.Count)
            throw new PlanException(NoSdk(unread.OrderBy(p => p.Key, StringComparer.Ordinal).First().Value)
                                    + $"; install it, or name the test projects in {RepoSettings.FileName} (\"testProjects\")");
        if (!unread.IsEmpty && named is null)
            log($"dotnet msbuild could not read {Scheduler.Plural(unread.Count, "project file")} ({string.Join(", ", unread.Keys.Order(StringComparer.Ordinal).Take(3))}" +
                $"{(unread.Count > 3 ? ", …" : "")}); flock went by the text");
        FlockDir.Ensure(flockDir);
        AtomicFile.Write(cacheFile, JsonSerializer.Serialize(new Cache(key, projects, new(guessed, StringComparer.Ordinal), [.. rolls.Keys]), Results.Json));
        return Answer(projects, [.. rolls.Keys]);

        static Found Answer(SortedDictionary<string, List<string>> p, SortedSet<string>? roll) =>
            new(p.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal), roll ?? []);
    }

    private static async Task<(bool IsTest, bool Evaluated, List<string> Frameworks, bool RollForward, string? Assets)> IsTestProjectAsync(string repoRoot, string project, bool testingPlatform,
        System.Collections.Concurrent.ConcurrentDictionary<string, string> unread, CancellationToken ct)
    {
        var full = Path.Combine(repoRoot, project);
        List<string> frameworks = [];
        var roll = File.Exists(Path.Combine(Path.GetDirectoryName(full)!, RuntimeConfigTemplate));
        var error = "";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            Task<BufferedCommandResult> AskAsync(params string[] more) => Cli.Wrap("dotnet")
                .WithArguments(["msbuild", full, "-nologo", "-getProperty:IsTestProject", "-getProperty:IsTestingPlatformApplication", "-getItem:PackageReference", "-getProperty:ProjectAssetsFile",
                    "-getProperty:MSBuildProjectExtensionsPath", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-getProperty:RollForward", .. more])
                .WithWorkingDirectory(repoRoot)
                .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1").Set("DOTNET_CLI_UI_LANGUAGE", "en"))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            var r = await AskAsync();
            if (r.ExitCode == 0)
            {
                frameworks = Frameworks(r.StandardOutput);
                roll |= Property(r.StandardOutput, "RollForward").Contains("Major", StringComparison.OrdinalIgnoreCase);
                var answer = Evaluated(r.StandardOutput);
                // With several frameworks, the project as a whole need not know: what Microsoft.NET.Test.Sdk 18 says, say, it
                // says for each framework only.
                if (answer == false && Property(r.StandardOutput, "IsTestProject").Length == 0 && Property(r.StandardOutput, "TargetFrameworks").Length > 0)
                    foreach (var framework in frameworks.Where(AutoPlan.RunsHere))
                    {
                        if (await AskAsync($"-p:TargetFramework={framework}") is not { ExitCode: 0 } one || Evaluated(one.StandardOutput) != true)
                            continue;
                        answer = true;
                        roll |= Property(one.StandardOutput, "RollForward").Contains("Major", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                // A project that says it is no test project may still be a Microsoft.Testing.Platform application, which dotnet test
                // then runs; its packages say so, once they are restored.
                if (testingPlatform && Property(r.StandardOutput, "IsTestProject").Equals("false", StringComparison.OrdinalIgnoreCase)
                    && (ReferencesTestPackage(r.StandardOutput) || IsTestProjectText(await File.ReadAllTextAsync(full, ct))))
                {
                    var restored = await AskAsync(["-restore", .. frameworks.Where(AutoPlan.RunsHere).Take(frameworks.Count > 1 ? 1 : 0).Select(f => $"-p:TargetFramework={f}")]);
                    // Without an answer it goes along, and is asked again next time.
                    if (restored.ExitCode != 0 || Evaluated(restored.StandardOutput) is not { } says)
                        return (true, false, frameworks, roll, null);
                    answer = says;
                }
                if (answer is { } known)
                    return (known, true, frameworks, roll, null);
                // Not restored yet: the packages say it, also those a Directory.Build.props adds.
                var folder = Property(r.StandardOutput, "MSBuildProjectExtensionsPath");
                return (ReferencesTestPackage(r.StandardOutput) || IsTestProjectText(await File.ReadAllTextAsync(full, ct)), false, frameworks, roll,
                    folder.Length > 0 ? Path.Combine(Path.GetDirectoryName(full)!, folder, "project.assets.json") : null);
            }
            error = r.StandardError + r.StandardOutput;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // dotnet missing or the evaluation failed: read the file.
            error = ex is OperationCanceledException ? "dotnet msbuild took longer than 60 s" : "dotnet was not found";
        }
        unread[project] = error;
        var text = File.Exists(full) ? await File.ReadAllTextAsync(full, ct) : "";
        if (frameworks.Count == 0 && FrameworksElement().Match(text) is { Success: true } m && !m.Groups[1].Value.Contains('$'))
            frameworks = Split(m.Groups[1].Value);
        return (IsTestProjectText(text), false, frameworks, true, null); // what it says about roll-forward is not known
    }

    /// <summary>What <c>dotnet</c> said when it could not read a project, in one line.</summary>
    public static string NoSdk(string error) => RequestedSdk().Match(error) is { Success: true } m
        ? $"this repository asks for the .NET SDK {m.Groups[1].Value} (global.json), which is not installed here"
        : "the .NET SDK here cannot read this repository's projects: " + (error.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no message");

    [GeneratedRegex(@"Requested SDK version: (\S+)")]
    private static partial Regex RequestedSdk();

    [GeneratedRegex("<TargetFrameworks?>([^<]+)</TargetFrameworks?>")]
    private static partial Regex FrameworksElement();

    private static List<string> Split(string frameworks) =>
        frameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The target frameworks in MSBuild's <c>-getProperty</c> answer; empty when it names none.</summary>
    public static List<string> Frameworks(string json) =>
        Split(Property(json, "TargetFrameworks") is { Length: > 0 } several ? several : Property(json, "TargetFramework"));

    public static string Property(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("Properties").TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return ""; }
    }

    /// <summary>Whether MSBuild's <c>-getItem:PackageReference</c> answer names a test SDK or framework.</summary>
    public static bool ReferencesTestPackage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray()
                .Any(p => p.TryGetProperty("Identity", out var id) && TestPackage().IsMatch(id.GetString() ?? ""));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }

    public static bool IsProjectFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";

    public static bool IsTestProjectText(string csproj) => TestMarker().IsMatch(csproj);

    /// <summary>
    /// MSBuild's answer, or null when it cannot be trusted: an empty <c>IsTestProject</c> means "no" only once the project
    /// is restored (a test SDK referenced through a package sets it only then). One that says <c>IsTestingPlatformApplication</c>
    /// (xUnit v3 without Microsoft.NET.Test.Sdk) counts whatever else it says: on Microsoft.Testing.Platform <c>dotnet test</c> runs
    /// it, elsewhere it fails for it, and a run that left it out would be green.
    /// </summary>
    public static bool? Evaluated(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var props = doc.RootElement.GetProperty("Properties");
            var value = props.TryGetProperty("IsTestProject", out var v) ? v.GetString() ?? "" : "";
            var assets = props.TryGetProperty("ProjectAssetsFile", out var a) ? a.GetString() ?? "" : "";
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (props.TryGetProperty("IsTestingPlatformApplication", out var app) && "true".Equals(app.GetString(), StringComparison.OrdinalIgnoreCase))
                return true;
            if (value.Equals("false", StringComparison.OrdinalIgnoreCase))
                return false;
            return assets.Length > 0 && File.Exists(assets) ? false : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
