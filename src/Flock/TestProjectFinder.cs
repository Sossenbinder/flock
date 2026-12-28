using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

/// <summary>
/// The repository's test projects: every tracked or new <c>.csproj</c> in the snapshot whose MSBuild evaluation says
/// <c>IsTestProject</c> or <c>IsTestingPlatformApplication</c> (read from the project file when evaluation says nothing, e.g. before a restore). The answer is
/// kept in <c>.flock/test-projects.json</c> until a project file, or a file one may import, changes.
/// </summary>
public static partial class TestProjectFinder
{
    /// <param name="Guessed">
    /// Projects whose answer was read from the file, not evaluated, with the file a restore writes: asked again once that is there,
    /// or, when it is not known, next time.
    /// </param>
    /// <param name="Projects">Test projects with their target frameworks.</param>
    private sealed record Cache(string Key, SortedDictionary<string, List<string>> Projects, SortedDictionary<string, string?>? Guessed = null, SortedSet<string>? RollForward = null, string? Note = null);

    /// <summary>Each test project with its target frameworks (empty: unknown).</summary>
    /// <param name="rollForward">Projects whose tests may run on another major version than the one they target.</param>
    public sealed class Found(IDictionary<string, IReadOnlyList<string>> projects, IReadOnlySet<string> rollForward)
        : System.Collections.ObjectModel.ReadOnlyDictionary<string, IReadOnlyList<string>>(projects)
    {
        public IReadOnlySet<string> RollForward => rollForward;
    }

    /// <summary>Next to a project, what it says goes into the built runtimeconfig.json, <c>rollForward</c> among it.</summary>
    private const string RuntimeConfigTemplate = "runtimeconfig.template.json";

    [GeneratedRegex("""Microsoft\.NET\.Test\.Sdk|<IsTestProject>\s*true|Sdk\s*=\s*"MSTest\.Sdk|Include\s*=\s*"(xunit|xunit\.v3(\.core)?(\.mtp-(v\d+|off))?|NUnit|MSTest|MSTest\.TestFramework|TUnit)"\s""", RegexOptions.IgnoreCase)]
    private static partial Regex TestMarker();

    [GeneratedRegex(@"^(Microsoft\.NET\.Test\.Sdk|xunit|xunit\.v3(\.core)?(\.mtp-(v\d+|off))?|NUnit|MSTest|MSTest\.TestFramework|TUnit)$", RegexOptions.IgnoreCase)]
    private static partial Regex TestPackage();

    /// <param name="named">The repository's own list (<c>testProjects</c>): only these, and only their frameworks are asked.</param>
    public static async Task<Found> FindAsync(string repoRoot, string commit, string flockDir, Action<string> log,
        CancellationToken ct, IReadOnlyList<string>? named = null, IReadOnlyList<string>? exclude = null)
    {
        // -z: paths outside ASCII would otherwise come back C-quoted ("t\303\253sts/...csproj") and not end in .csproj.
        var tree = await Git.RunAsync(repoRoot, ["ls-tree", "-r", "-z", "--full-tree", commit], ct);
        var files = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 2)).Where(p => p.Length == 2).ToList();
        var imported = await ImportableAsync(repoRoot, commit, ct);
        var relevant = files
            .Where(p => imported.Contains(p[1]) || (IsProjectFile(p[1]) ||
                                          p[1].EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith(".targets", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith("global.json", StringComparison.Ordinal) ||
                                          p[1].EndsWith("nuget.config", StringComparison.OrdinalIgnoreCase) || IsSolution(p[1]) ||
                                          p[1].EndsWith(RuntimeConfigTemplate, StringComparison.Ordinal)))
            .ToList();
        // A condition may ask whether some other file exists (xunit.runner.json); it will hardly ask for one of the sources.
        var names = files.Select(p => p[1]).Where(p => Path.GetExtension(p).ToLowerInvariant() is not (".cs" or ".fs" or ".vb" or ".md" or ".razor" or ".cshtml" or ".ts" or ".tsx" or ".js" or ".css" or ".png" or ".svg"));
        // Another build of flock may answer differently.
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', relevant.Select(p => p[0] + p[1]).Concat(names).Append(typeof(TestProjectFinder).Module.ModuleVersionId.ToString()).Concat(named ?? [])))));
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
        {
            if (cached!.Note is { } note)
                log(note);
            return Answer(cached.Projects, cached.RollForward);
        }

        var csprojs = named ?? relevant.Select(p => p[1]).Where(IsProjectFile).ToList();
        // MSBuild's answers stay until a project file changes; answers read from a file (no restore yet, or no dotnet)
        // can change without that.
        var ask = cached is not null ? again! : (IReadOnlyCollection<string>)csprojs;
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(
            cached is null ? [] : cached.Projects.Where(p => !again!.Contains(p.Key)), StringComparer.Ordinal);
        if (cached is null)
            log($"finding the test projects among {Scheduler.Plural(csprojs.Count, "project file")} (kept until a project file changes)");
        // `dotnet` runs in the directory of the global.json that counts for a project.
        var platforms = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        (string Folder, bool TestingPlatform) RunsIn(string project)
        {
            var folder = Path.Combine(repoRoot, BelowGlobalJson(files.Select(f => f[1]), project) ?? "");
            return (folder, platforms.GetOrAdd(folder, f => Path.Combine(f, "global.json") is var json && File.Exists(json) && TestingPlatform.Selected(File.ReadAllText(json))));
        }
        var guessed = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(
            cached is null ? [] : cached.Guessed!.Where(g => !again!.Contains(g.Key)), StringComparer.Ordinal);
        var rolls = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in cached?.RollForward ?? [])
            rolls[p] = true;
        var unread = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        // Those whose packages decide, with what their last restore left behind.
        var byPackages = new System.Collections.Concurrent.ConcurrentDictionary<string, (string? Assets, bool Known)>(StringComparer.Ordinal);
        Task AskAsync(IEnumerable<string> which) => Parallel.ForEachAsync(which, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (p, token) =>
        {
            var a = await IsTestProjectAsync(repoRoot, commit, p, RunsIn(p), unread, token);
            if (a.IsTest || named is not null)
                found[p] = a.Frameworks;
            if (a.RollForward)
                rolls[p] = true;
            guessed.TryRemove(p, out _);
            if (!a.Evaluated)
                guessed[p] = a.Assets;
            byPackages.TryRemove(p, out _);
            if (a.PackagesDecide)
                byPackages[p] = (a.Assets, a.Evaluated);
        });
        await AskAsync(ask);
        var broken = new List<string>();
        if (named is null && !byPackages.IsEmpty)
        {
            // Any package may make a test project of them, also one that comes with a project they reference. `dotnet test` would
            // restore them too; where everything is up to date, that takes a moment.
            var before = byPackages.ToDictionary(p => p.Key, p => (p.Value.Known, Written: Written(p.Value.Assets)), StringComparer.Ordinal);
            if (before.Count(p => !p.Value.Known) is > 0 and var fresh)
                log($"restoring {Scheduler.Plural(fresh, "project")} here, to know whether there are tests in {(fresh == 1 ? "it" : "them")}");
            var all = before.Keys.Order(StringComparer.Ordinal).ToList();
            var done = await RestoreAsync(repoRoot, all, ct);
            await AskAsync(all.Where(p => !before[p].Known || Written(byPackages[p].Assets) != before[p].Written).ToList());
            // One that MSBuild or NuGet cannot make sense of at all keeps the others from being restored: find it.
            List<string> Left() => [.. byPackages.Where(p => !p.Value.Known && !Failed(p.Value.Assets)).Select(p => p.Key).Order(StringComparer.Ordinal)];
            if (done is null)
                log("`dotnet restore` did not come to an end within 5 minutes (does a package source not answer?); going on without it");
            if (done is false && all.Count > 1 && Left() is { Count: > 0 } left)
            {
                await RestoreHalvesAsync(left);
                await AskAsync(left);
            }

            async Task RestoreHalvesAsync(List<string> some)
            {
                foreach (var half in some.Count == 1 ? [some] : some.Chunk((some.Count + 1) / 2).Select(h => h.ToList()))
                    if (await RestoreAsync(repoRoot, half, ct) is false && half.Count > 1)
                        await RestoreHalvesAsync(half);
            }
            broken = byPackages.Where(p => !p.Value.Known).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
            if (broken.Count > 0)
                log($"could not restore {Scheduler.Plural(broken.Count, "project")} here ({Some(broken)}); `dotnet restore` says why");
        }
        // Not one could be read: the SDK is missing, not a project broken. The text alone misses every project that gets its
        // test packages from a Directory.Build.props, and a run without them would still end green.
        if (named is null && csprojs.Count > 0 && unread.Count == csprojs.Count)
            throw new PlanException(NoSdk(unread.OrderBy(p => p.Key, StringComparer.Ordinal).First().Value)
                                    + $"; install it, or name the test projects in {RepoSettings.FileName} (\"testProjects\")");
        if (!unread.IsEmpty && named is null)
            log($"dotnet msbuild could not read {Scheduler.Plural(unread.Count, "project file")} ({Some(unread.Keys.Order(StringComparer.Ordinal).ToList())}); flock went by the text");
        var solution = named is null ? await SolutionAsync(repoRoot, commit, files.Select(f => f[1]).ToList(), ct) : null;
        // `dotnet test` fails for such a project of the solution. Nobody knows whether it has tests, so it counts as having some, and
        // its machine says what is wrong with it.
        if (named is null && broken.Concat(unread.Keys).Where(p => !found.ContainsKey(p)).ToList() is { Count: > 0 } doubtful)
        {
            // Of what a sparse checkout left out, only what is called a test; the machines have the files.
            var along = doubtful.Where(p => solution?.Projects.Contains(p) != false && (File.Exists(Path.Combine(repoRoot, p)) || p.Split('/')[^1].Contains("test", StringComparison.OrdinalIgnoreCase)))
                .Order(StringComparer.Ordinal).ToList();
            foreach (var p in along)
                (found[p], guessed[p]) = (FrameworksInText(await TextAsync(repoRoot, commit, p, ct)), null);
            along.RemoveAll(p => exclude?.Any(e => e == p || e == AutoPlan.StemOf(p)) == true); // it need not be announced
            if (along.Count > 0)
                log($"{(along.Count == 1 ? "it runs" : "they run")} like a test project, for there may be tests in {(along.Count == 1 ? "it" : "them")}: {Some(along)} (\"exclude\" in {RepoSettings.FileName} leaves one out)");
        }
        // So it does for one that is not there, or that git ignores.
        if (solution?.Missing is { Count: > 0 } missing)
        {
            foreach (var p in missing)
                found[p] = [];
            log($"{solution.File} names {Scheduler.Plural(missing.Count, "project")} that {(missing.Count == 1 ? "is" : "are")} not there, or ignored by git: {Some(missing)}");
        }
        var otherwise = solution is not { Otherwise: > 0 } o ? null : $"note: Release of {o.File} is another configuration or platform for {Scheduler.Plural(o.Otherwise, "project")}; " +
            "flock builds every project as Release and for the platform it names itself, so `dotnet test` may run them differently";
        if (otherwise is not null)
            log(otherwise);
        var projects = new SortedDictionary<string, List<string>>(found, StringComparer.Ordinal);
        FlockDir.Ensure(flockDir);
        AtomicFile.Write(cacheFile, JsonSerializer.Serialize(new Cache(key, projects, new(guessed, StringComparer.Ordinal), [.. rolls.Keys], otherwise), Results.Json));
        return Answer(projects, [.. rolls.Keys]);

        static Found Answer(SortedDictionary<string, List<string>> p, SortedSet<string>? roll) =>
            new(p.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal), roll ?? []);
    }

    private static string Some(IReadOnlyList<string> projects) => string.Join(", ", projects.Take(3)) + (projects.Count > 3 ? ", …" : "");

    private static DateTime? Written(string? file) => file is not null && File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null;

    private static List<string> FrameworksInText(string project) =>
        FrameworksElement().Match(project) is { Success: true } m && !m.Groups[1].Value.Contains('$') ? Split(m.Groups[1].Value) : [];

    /// <summary>The project file here, or the snapshot's where a sparse checkout left it out.</summary>
    private static async Task<string> TextAsync(string repoRoot, string commit, string project, CancellationToken ct) =>
        Path.Combine(repoRoot, project) is var file && File.Exists(file) ? await File.ReadAllTextAsync(file, ct) : await Git.RunAsync(repoRoot, ["cat-file", "blob", $"{commit}:{project}"], ct);

    /// <summary>
    /// The files that a project may import, whatever they are called (<c>tests.settings.xml</c>, or a name MSBuild puts together): each
    /// has <c>&lt;Project&gt;</c> at its top.
    /// </summary>
    private static async Task<HashSet<string>> ImportableAsync(string repoRoot, string commit, CancellationToken ct)
    {
        var found = await Git.GrepAsync(repoRoot, ["-l", "-z", "-a", "-i", "<Project([[:space:]>]|$)", commit, "--", ":(top)", ":(top,exclude)*.cs", ":(top,exclude)*.fs", ":(top,exclude)*.vb", ":(top,exclude)*.md", .. Git.NotMedia], ct);
        return found.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(f => f[(f.IndexOf(':') + 1)..]).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>What <c>dotnet test</c> would test in this repository, and which of it is not in the snapshot.</summary>
    /// <param name="Otherwise">How many of them it does not build as Release for any CPU (<see cref="BuiltOtherwise"/>).</param>
    private sealed record Solution(string File, IReadOnlySet<string> Projects, IReadOnlyList<string> Missing, int Otherwise);

    private static bool IsSolution(string file) => Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx";

    /// <summary>
    /// The projects of the solutions at the root or, when there are none, of all of them; null when the repository has no solution.
    /// One that is missing counts only where there is no doubt which solution <c>dotnet test</c> takes.
    /// </summary>
    private static async Task<Solution?> SolutionAsync(string repoRoot, string commit, IReadOnlyList<string> files, CancellationToken ct)
    {
        var solutions = files.Where(IsSolution).ToList();
        if (solutions.Where(s => !s.Contains('/')).ToList() is { Count: > 0 } atRoot)
            solutions = atRoot;
        if (solutions.Count == 0)
            return null;
        var projects = new HashSet<string>(StringComparer.Ordinal);
        var otherwise = 0;
        foreach (var solution in solutions)
        {
            var text = await Git.RunAsync(repoRoot, ["cat-file", "blob", $"{commit}:{solution}"], ct);
            var folder = Path.Combine("/", Path.GetDirectoryName(solution)!);
            var listed = ProjectsIn(text, solution.EndsWith("x", StringComparison.OrdinalIgnoreCase));
            // `dotnet test` fails for one it cannot read, with conflict markers in it, say. Which of several it would take, nobody knows.
            if (solutions.Count == 1 && listed is null)
                throw new PlanException($"{solution} is not valid XML or lists a project twice, so dotnet cannot read it either");
            otherwise += BuiltOtherwise(text, solution.EndsWith("x", StringComparison.OrdinalIgnoreCase));
            foreach (var path in listed ?? [])
                projects.Add(Path.GetRelativePath("/", Path.GetFullPath(Path.Combine(folder, path.Replace('\\', '/')))));
        }
        var there = files.ToHashSet(OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return new(solutions[0], projects, solutions.Count == 1 ? [.. projects.Where(p => !there.Contains(p)).Order(StringComparer.Ordinal)] : [], solutions.Count == 1 ? otherwise : 0);
    }

    /// <summary>
    /// How many of its projects a solution, asked for Release, builds in another configuration, for another platform than any CPU, or not at all.
    /// </summary>
    public static int BuiltOtherwise(string solution, bool xml)
    {
        static bool Any(string? platform) => platform is null || platform.Replace(" ", "").Equals("AnyCPU", StringComparison.OrdinalIgnoreCase);
        // MSBuild's choice when nobody names one.
        static string Platform(IReadOnlyList<string> all) => all.Count == 0 || all.Any(p => Any(p)) ? "Any CPU" : all.FirstOrDefault(p => p == "Mixed Platforms") ?? all[0];
        if (!xml)
        {
            var platform = Platform([.. ReleasePlatform().Matches(solution).Select(m => m.Groups[1].Value)]);
            var projects = ProjectWithId().Matches(solution).Where(m => IsProjectFile(m.Groups[1].Value)).Select(m => m.Groups[2].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return ActiveConfiguration().Matches(solution).Count(m => projects.Contains(m.Groups[1].Value) && m.Groups[2].Value == platform && !(m.Groups[3].Value == "Release" && Any(m.Groups[4].Value)));
        }
        XElement? root;
        try { root = XDocument.Parse(solution.TrimStart('\uFEFF')).Root; }
        catch (System.Xml.XmlException) { return 0; }
        var chosen = Platform([.. root!.Elements("Configurations").Elements("Platform").Select(p => (string?)p.Attribute("Name") ?? "")]);
        bool Applies(XElement rule) => (((string?)rule.Attribute("Solution") ?? "*|*").Split('|') is [var c, var p]) && c is "*" or "Release" && (p == "*" || p == chosen || Any(p) && Any(chosen));
        return root.Descendants("Project").Where(p => IsProjectFile((string?)p.Attribute("Path") ?? "")).Count(p => p.Elements().Where(Applies).Any(r => (r.Name.LocalName, (string?)r.Attribute("Project")) switch
        {
            ("BuildType", var type) => type != "Release",
            ("Platform", var platform) => !Any(platform),
            ("Build", var build) => "false".Equals(build, StringComparison.OrdinalIgnoreCase),
            _ => false,
        }));
    }

    [GeneratedRegex(@"^[ \t]*Release\|([^=\r\n]+?)[ \t]*=", RegexOptions.Multiline)]
    private static partial Regex ReleasePlatform();

    [GeneratedRegex(@"^[ \t]*Project\([^)\r\n]*\)[ \t]*=[ \t]*""[^""\r\n]*""[ \t]*,[ \t]*""([^""\r\n]+)""[ \t]*,[ \t]*""([^""\r\n]+)""", RegexOptions.Multiline)]
    private static partial Regex ProjectWithId();

    [GeneratedRegex(@"^[ \t]*(\{[^}\r\n]+\})\.Release\|([^.\r\n]+)\.ActiveCfg[ \t]*=[ \t]*([^|\r\n]+)\|([^\r\n]*?)[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex ActiveConfiguration();

    /// <summary>The C#, F# and Visual Basic projects a solution lists, as it writes them; null when <c>dotnet</c> cannot read it.</summary>
    public static IReadOnlyList<string>? ProjectsIn(string solution, bool xml)
    {
        try
        {
            var listed = (xml ? XDocument.Parse(solution.TrimStart('\uFEFF')).Descendants().Where(e => e.Name.LocalName == "Project").Select(e => (string?)e.Attribute("Path") ?? "")
                : ProjectLine().Matches(solution).Select(m => m.Groups[1].Value)).Where(IsProjectFile).ToList();
            return xml && listed.Select(p => p.Replace('\\', '/')).Distinct(StringComparer.OrdinalIgnoreCase).Count() < listed.Count ? null : listed;
        }
        catch (System.Xml.XmlException) { return null; }
    }

    [GeneratedRegex(@"^[ \t]*Project\([^)\r\n]*\)[ \t]*=[ \t]*""[^""\r\n]*""[ \t]*,[ \t]*""([^""\r\n]+)""", RegexOptions.Multiline)]
    private static partial Regex ProjectLine();

    /// <summary>Whether a restore wrote down that it failed.</summary>
    private static bool Failed(string? assets) =>
        assets is not null && File.Exists(assets) && File.ReadAllText(assets).Contains("\"level\": \"Error\"", StringComparison.Ordinal);

    /// <summary>Restores what it can of them, all at once, as the SDK restores a solution. Which ones it could, their next evaluation tells. Null: it took too long.</summary>
    private static async Task<bool?> RestoreAsync(string repoRoot, IReadOnlyList<string> projects, CancellationToken ct)
    {
        // Nobody else writes there, and MSBuild takes no Directory.Build.rsp from above it: the temp folder may be everybody's.
        var folder = Directory.CreateTempSubdirectory("flock-restore-").FullName;
        var file = Path.Combine(folder, "all.proj");
        try
        {
            await File.WriteAllTextAsync(file, RemoteHostExecutor.AllTestsProject(projects.Select(p => (p, (string?)null))), ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            string[] rsp = File.Exists(Path.Combine(repoRoot, "Directory.Build.rsp")) ? ["@Directory.Build.rsp"] : [];
            var r = await Cli.Wrap("dotnet").WithArguments(["msbuild", file, "-noAutoResponse", .. rsp, "-t:Restore", "-p:Configuration=Release", "-nologo", "-v:quiet", "-nodeReuse:false"]).WithWorkingDirectory(repoRoot)
                .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1"))
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(timeout.Token);
            return r.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <param name="Evaluated">MSBuild said so; else it is from the text and may be asked again (<see cref="Cache"/>).</param>
    /// <param name="PackagesDecide">
    /// It is a test project if one of its packages says so, its own or a referenced project's, and nothing else decides it: the
    /// answer is only as good as the last restore (<paramref name="Assets"/>).
    /// </param>
    private sealed record ProjectAnswer(bool IsTest, bool Evaluated, List<string> Frameworks, bool RollForward, string? Assets = null, bool PackagesDecide = false);

    private static async Task<ProjectAnswer> IsTestProjectAsync(string repoRoot, string commit, string project, (string Folder, bool TestingPlatform) runsIn,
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
                .WithArguments(["msbuild", full, "-nologo", "-p:Configuration=Release", "-getProperty:IsTestProject", "-getProperty:IsTestingPlatformApplication", "-getItem:PackageReference", "-getProperty:ProjectAssetsFile",
                    "-getProperty:MSBuildProjectExtensionsPath", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-getProperty:RollForward", .. more])
                .WithWorkingDirectory(runsIn.Folder)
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
                // says for each framework only, and it may have tests in one of them.
                if (answer == false && Property(r.StandardOutput, "TargetFramework").Length == 0)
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
                if (runsIn.TestingPlatform && Property(r.StandardOutput, "IsTestProject").Equals("false", StringComparison.OrdinalIgnoreCase)
                    && (ReferencesTestPackage(r.StandardOutput) || IsTestProjectText(await File.ReadAllTextAsync(full, ct))))
                {
                    var restored = await AskAsync(["-restore", .. frameworks.Where(AutoPlan.RunsHere).Take(frameworks.Count > 1 ? 1 : 0).Select(f => $"-p:TargetFramework={f}")]);
                    // Without an answer it goes along, and is asked again next time.
                    if (restored.ExitCode != 0 || Evaluated(restored.StandardOutput) is not { } says)
                        return new(true, false, frameworks, roll);
                    answer = says;
                }
                var folder = Property(r.StandardOutput, "MSBuildProjectExtensionsPath");
                var assets = Property(r.StandardOutput, "ProjectAssetsFile") is { Length: > 0 } a ? a
                    : folder.Length > 0 ? Path.Combine(Path.GetDirectoryName(full)!, folder, "project.assets.json") : null;
                if (answer is { } known)
                    return new(known, true, frameworks, roll, assets, !known && !Property(r.StandardOutput, "IsTestProject").Equals("false", StringComparison.OrdinalIgnoreCase));
                // Not restored yet: the packages say it, also those a Directory.Build.props adds.
                var named = ReferencesTestPackage(r.StandardOutput) || IsTestProjectText(await File.ReadAllTextAsync(full, ct));
                return new(named, false, frameworks, roll, assets, !named);
            }
            error = r.StandardError + r.StandardOutput;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // dotnet missing or the evaluation failed: read the file.
            error = ex is OperationCanceledException ? "dotnet msbuild took longer than 60 s" : "dotnet was not found";
        }
        unread[project] = error;
        var text = await TextAsync(repoRoot, commit, project, ct);
        if (frameworks.Count == 0)
            frameworks = FrameworksInText(text);
        return new(IsTestProjectText(text), false, frameworks, true); // what it says about roll-forward is not known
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

    /// <summary>The target frameworks in MSBuild's <c>-getProperty</c> answer; empty when it names none. With both, MSBuild builds the single one.</summary>
    public static List<string> Frameworks(string json) =>
        Split(Property(json, "TargetFramework") is { Length: > 0 } one ? one : Property(json, "TargetFrameworks"));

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
    public static bool ReferencesTestPackage(string json) => Packages(json).Any(p => TestPackage().IsMatch(p));

    /// <summary>The packages in MSBuild's <c>-getItem:PackageReference</c> answer, without those the SDK adds by itself.</summary>
    private static List<string> Packages(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray()
                .Where(p => !(p.TryGetProperty("IsImplicitlyDefined", out var i) && "true".Equals(i.GetString(), StringComparison.OrdinalIgnoreCase)))
                .Select(p => p.TryGetProperty("Identity", out var id) ? id.GetString() ?? "" : "").Where(p => p.Length > 0).ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
    }

    /// <summary>
    /// Whether a restore wrote <paramref name="assets"/> without an error, and for these packages: after a pull the file may be from
    /// before the project had any.
    /// </summary>
    private static bool Restored(string assets, IReadOnlyList<string> packages)
    {
        try
        {
            if (assets.Length == 0 || !File.Exists(assets))
                return false;
            var text = File.ReadAllText(assets);
            return !Failed(assets) && packages.All(p => text.Contains($"\"{p}\"", StringComparison.OrdinalIgnoreCase) || text.Contains($"\"{p}/", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The folder of the global.json that counts for a project when the repository's root has none, or null for the root. One works
    /// in <c>src</c> when global.json and the solution are there, and there it chooses the SDK and the test platform. With a
    /// global.json, a solution or a project at the root, one works at the root, and others further down count for nothing.
    /// </summary>
    /// <param name="files">The repository's files; those at the root and every global.json are enough.</param>
    public static string? BelowGlobalJson(IEnumerable<string> files, string project)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
            if (f.LastIndexOf('/') is var slash and >= 0)
            {
                if (f.EndsWith("/global.json", StringComparison.Ordinal))
                    folders.Add(f[..slash]);
            }
            else if (f == "global.json" || IsProjectFile(f) || Path.GetExtension(f).ToLowerInvariant() is ".sln" or ".slnx")
                return null;
        for (var dir = Path.GetDirectoryName(project); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            if (folders.Contains(dir))
                return dir;
        return null;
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
            return Restored(assets, Packages(json)) ? false : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
