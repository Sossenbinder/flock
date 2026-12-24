using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

/// <summary>
/// A repository's own defaults for <c>flock test</c> without <c>--plan</c>: <c>.flock.json</c> at the repository root,
/// checked in. Every field is optional; a repository without the file still gets a plan.
/// </summary>
public sealed record RepoSettings(
    string? RepoName = null,
    string? Runsettings = null,
    string? Filter = null,
    EnvironmentSpec? Environment = null,
    IReadOnlyList<string>? Requires = null,
    IReadOnlyList<string>? TestProjects = null,
    IReadOnlyList<string>? Exclude = null,
    double ShardSeconds = RepoSettings.DefaultShardSeconds,
    IReadOnlyDictionary<string, ProjectSettings>? Projects = null)
{
    public const string FileName = ".flock.json";

    /// <summary>
    /// The wall time a shard aims at, its start-up included: a project whose tests take longer is split by class. (NEXT's
    /// Cloud.Tests, about 50 s of start-up and 1,130 s of work, gets 6 shards.)
    /// </summary>
    public const double DefaultShardSeconds = 240;
}

/// <summary>Per test project (keyed by the csproj file name without extension) in <c>.flock.json</c>.</summary>
public sealed record ProjectSettings(int? Shards = null, IReadOnlyList<string>? Requires = null);

public static class RepoSettingsFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private sealed class Raw
    {
        public string? RepoName { get; set; }
        public string? Runsettings { get; set; }
        public string? Filter { get; set; }
        public RawEnvironment? Environment { get; set; }
        public List<string?>? Requires { get; set; }
        public List<string?>? TestProjects { get; set; }
        public List<string?>? Exclude { get; set; }
        public double? ShardSeconds { get; set; }
        public Dictionary<string, RawProject?>? Projects { get; set; }
    }

    private sealed class RawEnvironment
    {
        public string? AppHost { get; set; }
        public int? ReadyTimeoutSeconds { get; set; }
    }

    private sealed class RawProject
    {
        public int? Shards { get; set; }
        public List<string?>? Requires { get; set; }
    }

    /// <summary>Keys the file has and flock does not know (a typo would otherwise be a setting that silently does nothing).</summary>
    public static IReadOnlyList<string> UnknownKeys(string json)
    {
        static HashSet<string> Known(Type t) => t.GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToHashSet(StringComparer.Ordinal);
        var unknown = new List<string>();
        void Check(JsonElement o, Type t, string at)
        {
            if (o.ValueKind == JsonValueKind.Object)
                unknown.AddRange(o.EnumerateObject().Select(p => p.Name).Where(n => n != "$schema" && !Known(t).Contains(n)).Select(n => at + n));
        }
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            Check(root, typeof(Raw), "");
            if (root.ValueKind != JsonValueKind.Object)
                return unknown;
            if (root.TryGetProperty("environment", out var env))
                Check(env, typeof(RawEnvironment), "environment.");
            if (root.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Object)
                foreach (var p in projects.EnumerateObject())
                    Check(p.Value, typeof(RawProject), $"projects.{p.Name}.");
        }
        catch (JsonException) { /* Parse says it */ }
        return unknown;
    }

    public static RepoSettings Load(string repoRoot)
    {
        var path = Path.Combine(repoRoot, RepoSettings.FileName);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : new RepoSettings();
    }

    public static RepoSettings Parse(string json)
    {
        Raw? raw;
        try { raw = JsonSerializer.Deserialize<Raw>(json, Options); }
        catch (JsonException ex) { throw new PlanException($"{RepoSettings.FileName} is not valid JSON: {ex.Message}"); }
        if (raw is null)
            return new RepoSettings();

        var f = RepoSettings.FileName;
        if (raw.RepoName is not null && !PlanParser.SafeName().IsMatch(raw.RepoName))
            throw new PlanException($"{f}: repoName '{raw.RepoName}' may only contain letters, digits, '.', '_' and '-'");
        if (raw.Runsettings is not null)
            PlanParser.ValidateRelativePath(raw.Runsettings, $"{f}: runsettings");
        foreach (var p in raw.TestProjects ?? [])
        {
            PlanParser.ValidateRelativePath(p ?? "", $"{f}: testProjects entry");
            if (!p!.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                throw new PlanException($"{f}: testProjects entry '{p}' must be a .csproj file");
        }
        if (raw.ShardSeconds is { } s && (double.IsNaN(s) || s < 10))
            throw new PlanException($"{f}: shardSeconds must be at least 10");

        var environment = raw.Environment is { } env ? PlanParser.ParseEnvironment(env.AppHost, env.ReadyTimeoutSeconds, $"{f}: environment") : null;

        var projects = new Dictionary<string, ProjectSettings>(StringComparer.Ordinal);
        foreach (var (name, p) in raw.Projects ?? [])
        {
            if (p is null)
                continue;
            if (p.Shards is < 1)
                throw new PlanException($"{f}: projects.{name}.shards must be at least 1");
            projects[name] = new ProjectSettings(p.Shards, PlanParser.ParseRequires(p.Requires, $"{f}: projects.{name}.requires").ToList());
        }

        return new RepoSettings(
            raw.RepoName,
            raw.Runsettings,
            string.IsNullOrWhiteSpace(raw.Filter) ? null : raw.Filter.Trim(),
            environment,
            PlanParser.ParseRequires(raw.Requires, $"{f}: requires").ToList(),
            raw.TestProjects?.Select(p => p!).ToList(),
            raw.Exclude?.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim()).ToList(),
            raw.ShardSeconds ?? RepoSettings.DefaultShardSeconds,
            projects);
    }
}

/// <summary>
/// What earlier runs measured, per test project: each class's summed test durations, and per shard its wall time
/// against the class time it held (so a shard's wall time can be estimated as start-up plus a share of the class time;
/// xUnit runs classes in parallel, so class time is not wall time). <c>.flock/timings.json</c>, updated after every run.
/// </summary>
public sealed class TimingStore
{
    public const string FileName = "timings.json";

    public int Version { get; set; } = 1;
    public SortedDictionary<string, ProjectTimings> Projects { get; set; } = new(StringComparer.Ordinal);

    public sealed class ProjectTimings
    {
        public SortedDictionary<string, double> Classes { get; set; } = new(StringComparer.Ordinal);
        /// <summary>The last run's shards of this project that ran in full on their first attempt.</summary>
        public List<ShardSample> Shards { get; set; } = [];
    }

    public sealed record ShardSample(double WallSeconds, double ClassSeconds);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>
    /// The store in <paramref name="flockDir"/>, or, the first time, one seeded from the class-timings.json files of
    /// earlier runs (oldest first, so the newest value of a class wins).
    /// </summary>
    public static TimingStore Load(string flockDir)
    {
        var path = Path.Combine(flockDir, FileName);
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<TimingStore>(File.ReadAllText(path), Json) is { } s)
                return s;
        }
        catch (JsonException) { }

        var store = new TimingStore();
        var runs = Path.Combine(flockDir, "runs");
        if (!Directory.Exists(runs))
            return store;
        string[] runDirs;
        try { runDirs = Directory.GetDirectories(runs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return store; }
        foreach (var file in runDirs.Order(StringComparer.Ordinal)
                     .Select(d => Path.Combine(d, "class-timings.json")).Where(File.Exists))
        {
            try
            {
                if (JsonSerializer.Deserialize<ClassTimings>(File.ReadAllText(file), Results.Json) is not { } ct)
                    continue;
                foreach (var (project, classes) in ct.Projects)
                {
                    var p = store.Projects.TryGetValue(project, out var x) ? x : store.Projects[project] = new ProjectTimings();
                    foreach (var (c, sec) in classes)
                        p.Classes[c] = sec;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        store.SeedSamplesFromTrx(runs);
        return store;
    }

    /// <summary>
    /// Wall-time samples for projects that have none, from the TRX files of the newest earlier run that has them: each
    /// first attempt's file (not <c>.attemptN.trx</c>) gives the run's start-to-finish time against its tests' time.
    /// So a repository with runs from before flock planned (a plan from elsewhere) is split from its first planned run.
    /// </summary>
    public void SeedSamplesFromTrx(string runsDir)
    {
        var want = Projects.Where(p => p.Value.Shards.Count == 0).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        if (want.Count == 0 || !Directory.Exists(runsDir))
            return;
        string[] runs;
        try { runs = Directory.GetDirectories(runsDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        // The newest few runs only: a project whose assembly name is not its csproj name is never found, and must not
        // cost a walk through every run there ever was.
        foreach (var run in runs.OrderDescending(StringComparer.Ordinal).Take(10))
        {
            var found = new Dictionary<string, List<ShardSample>>(StringComparer.Ordinal);
            try
            {
                foreach (var trx in Directory.EnumerateFiles(run, "*.trx", SearchOption.AllDirectories)
                             .Where(f => !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f), @"\.attempt\d+\.trx$")))
                {
                    if (TrxSample(trx) is { } x && want.Contains(x.Project))
                        (found.TryGetValue(x.Project, out var l) ? l : found[x.Project] = []).Add(x.Sample);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var (project, samples) in found)
            {
                // A run that covered only part of the project (a filtered plan) would give an absurd rate.
                if (samples.Sum(x => x.ClassSeconds) < 0.5 * Projects[project].Classes.Values.Sum())
                    continue;
                Projects[project].Shards = samples;
                want.Remove(project);
            }
            if (want.Count == 0)
                return;
        }
    }

    /// <summary>The project (assembly name), and wall time against summed test time, of one TRX file; null when unreadable.</summary>
    public static (string Project, ShardSample Sample)? TrxSample(string path)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Load(path);
            var ns = doc.Root!.Name.Namespace;
            var times = doc.Root.Element(ns + "Times");
            var codeBase = doc.Root.Descendants(ns + "TestMethod").Select(m => (string?)m.Attribute("codeBase")).FirstOrDefault(c => c is not null);
            if (times is null || codeBase is null ||
                !DateTimeOffset.TryParse((string?)times.Attribute("start"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var start) ||
                !DateTimeOffset.TryParse((string?)times.Attribute("finish"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var finish))
                return null;
            var testSeconds = doc.Root.Descendants(ns + "UnitTestResult")
                .Select(r => TimeSpan.TryParse((string?)r.Attribute("duration"), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d.TotalSeconds : 0).Sum();
            var wall = (finish - start).TotalSeconds;
            if (wall <= 0 || testSeconds <= 0)
                return null;
            var project = Path.GetFileNameWithoutExtension(codeBase.Replace('\\', '/').Split('/')[^1]);
            return (project, new ShardSample(Math.Round(wall, 1), Math.Round(testSeconds, 3)));
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException) { return null; }
    }

    public void Save(string flockDir)
    {
        FlockDir.Ensure(flockDir);
        AtomicFile.Write(Path.Combine(flockDir, FileName), JsonSerializer.Serialize(this, Json));
    }

    /// <summary>
    /// Takes in one run. With <paramref name="wholeProjects"/> (a plan flock made, whose shards cover each project), a
    /// project every shard of which left results gets this run's class list (classes that are gone drop out), and shards
    /// whose first attempt ran in full become its wall-time samples. Otherwise (a plan from elsewhere, a rerun of failed
    /// tests) the classes are only merged in and the samples kept.
    /// </summary>
    public void Record(IReadOnlyList<Shard> plan, ScheduleResult schedule, ClassTimings run, bool wholeProjects = true)
    {
        // Keyed by the project's path: two test projects of one name in different folders keep their own timings.
        // (class-timings.json, the planner cache format, is keyed by name, so it is computed per project here.)
        foreach (var group in plan.GroupBy(s => s.Project))
        {
            var key = group.Key;
            var stem = group.First().ProjectStem;
            if (!Results.ClassTimingsFrom([.. group], schedule).Projects.TryGetValue(stem, out var classes) || classes.Count == 0)
                continue;
            // An entry under the bare name (from before, or seeded from old runs) moves to the path, when only one project
            // of the plan has that name; shared by several, it belongs to none of them and goes.
            if (!Projects.ContainsKey(key) && Projects.Remove(stem, out var old) && plan.Select(s => s.Project).Distinct().Count(p => AutoPlan.StemOf(p) == stem) == 1)
                Projects[key] = old;
            var p = Projects.TryGetValue(key, out var x) ? x : Projects[key] = new ProjectTimings();
            var shardIds = group.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var finals = schedule.Attempts.Where(a => shardIds.Contains(a.Shard.Id)).GroupBy(a => a.Shard.Id).ToList();
            // A shard whose classes are all gone may pass without a TRX: it is still covered.
            var complete = finals.Count == shardIds.Count &&
                           finals.All(g => g.Any(a => a.Outcome == AttemptOutcome.Passed || (a.TrxPath is not null && File.Exists(a.TrxPath))));
            if (complete && wholeProjects)
                p.Classes = new SortedDictionary<string, double>(classes, StringComparer.Ordinal);
            else
                // A partial run (a rerun of failed tests) saw only some of a class's tests: never shrink a class by it.
                foreach (var (c, sec) in classes)
                    p.Classes[c] = Math.Max(p.Classes.GetValueOrDefault(c), sec);

            var samples = new List<ShardSample>();
            foreach (var g in finals)
            {
                var first = g.OrderBy(a => a.Attempt).First();
                if (first.Attempt != 1 || first.Outcome is not (AttemptOutcome.Passed or AttemptOutcome.Failed) ||
                    Results.MergedResults([first]) is not { } r)
                    continue;
                var classSeconds = r.Tests.Sum(t => t.Final.Duration.TotalSeconds);
                if (classSeconds > 0)
                    samples.Add(new ShardSample(Math.Round(first.Duration.TotalSeconds, 1), Math.Round(classSeconds, 3)));
            }
            if (samples.Count > 0 && wholeProjects && complete)
                p.Shards = samples;
        }
    }
}

/// <summary>A repository's <c>.flock/</c>: created ignoring itself, whatever the repository's .gitignore says.</summary>
public static class FlockDir
{
    public static void Ensure(string flockDir)
    {
        Directory.CreateDirectory(flockDir);
        var ignore = Path.Combine(flockDir, ".gitignore");
        if (!File.Exists(ignore))
            File.WriteAllText(ignore, "*\n");
    }
}

/// <summary>
/// Makes the shard plan for <c>flock test</c> without <c>--plan</c>: the repository's test projects, each split by
/// class into shards of about <see cref="RepoSettings.ShardSeconds"/> from the timings of earlier runs.
/// </summary>
public static class AutoPlan
{
    public sealed record Result(TestPlan Plan, IReadOnlyList<string> Notes);

    public static async Task<Result> CreateAsync(string repoRoot, string commit, Action<string> log, CancellationToken ct)
    {
        var settings = RepoSettingsFile.Load(repoRoot);
        var settingsPath = Path.Combine(repoRoot, RepoSettings.FileName);
        if (File.Exists(settingsPath) && RepoSettingsFile.UnknownKeys(await File.ReadAllTextAsync(settingsPath, ct)) is { Count: > 0 } unknown)
            log($"warning: {RepoSettings.FileName}: unknown setting(s) ignored: {string.Join(", ", unknown)} (README.md lists the known ones)");
        var globalJson = Path.Combine(repoRoot, "global.json");
        if (File.Exists(globalJson) && SelectsTestingPlatform(await File.ReadAllTextAsync(globalJson, ct)))
            throw new PlanException("this repository's global.json makes dotnet test use Microsoft.Testing.Platform (test.runner), which flock cannot run yet: it needs dotnet test with VSTest");
        var flockDir = Path.Combine(repoRoot, ".flock");
        var projects = settings.TestProjects ?? await TestProjectFinder.FindAsync(repoRoot, commit, flockDir, log, ct);
        var excluded = settings.Exclude ?? [];
        var strangers = (settings.Projects?.Keys ?? []).Concat(excluded).Where(k => !projects.Contains(k, StringComparer.Ordinal) && projects.All(p => StemOf(p) != k)).Distinct().ToList();
        if (strangers.Count > 0)
            log($"warning: {RepoSettings.FileName}: no test project named {string.Join(", ", strangers)}");
        projects = projects.Where(p => !excluded.Contains(p, StringComparer.Ordinal) &&
                                       !excluded.Contains(StemOf(p), StringComparer.Ordinal)).ToList();
        if (projects.Count == 0)
            throw new PlanException($"no test projects found in this repository (name them in {RepoSettings.FileName}: \"testProjects\")");
        var repoName = settings.RepoName ?? SafeId(Path.GetFileName(repoRoot.TrimEnd('/')));
        return Build(repoName, settings, projects, TimingStore.Load(flockDir));
    }

    /// <summary>
    /// With this in global.json, <c>dotnet test</c> takes other arguments (<c>--project</c>, no <c>--logger</c>, filters of the
    /// test framework): every shard would fail at once.
    /// </summary>
    public static bool SelectsTestingPlatform(string globalJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(globalJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.Object
                   && test.TryGetProperty("runner", out var runner) && runner.ValueKind == JsonValueKind.String
                   && runner.GetString()!.Equals("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    public static string StemOf(string project) => Path.GetFileNameWithoutExtension(project.Split('/')[^1]);

    private static string SafeId(string s)
    {
        var id = Regex.Replace(s, "[^A-Za-z0-9._-]", "-").TrimStart('.', '_', '-');
        return id.Length == 0 ? "repo" : id;
    }

    /// <summary>Wall seconds of a shard holding <c>classSeconds</c> of tests: start-up plus a rate, fitted to the samples.</summary>
    public static (double Startup, double Rate)? Model(IReadOnlyList<TimingStore.ShardSample> samples)
    {
        var s = samples.Where(x => x.ClassSeconds > 0 && x.WallSeconds > 0).ToList();
        if (s.Count == 0)
            return null;
        var mean = (c: s.Average(x => x.ClassSeconds), w: s.Average(x => x.WallSeconds));
        var cov = s.Sum(x => (x.ClassSeconds - mean.c) * (x.WallSeconds - mean.w));
        var var_ = s.Sum(x => (x.ClassSeconds - mean.c) * (x.ClassSeconds - mean.c));
        if (s.Count >= 2 && var_ > 1e-9 && cov / var_ is var rate and > 0 && mean.w - rate * mean.c is var startup and >= 0)
            return (startup, rate);
        return (0, s.Sum(x => x.WallSeconds) / s.Sum(x => x.ClassSeconds));
    }

    public static Result Build(string repoName, RepoSettings settings, IReadOnlyList<string> projects, TimingStore timings)
    {
        var notes = new List<string>();
        var shards = new List<Shard>();
        // A project's name, or its path when another test project has the same name.
        string Label(string project) => projects.Count(p => StemOf(p) == StemOf(project)) == 1 ? StemOf(project) : project;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects.Order(StringComparer.Ordinal))
        {
            var stem = StemOf(project);
            var own = settings.Projects?.GetValueOrDefault(project) ?? settings.Projects?.GetValueOrDefault(stem);
            var requires = (settings.Requires ?? []).Concat(own?.Requires ?? []).Distinct(StringComparer.Ordinal).ToList();
            // By path; by name only when no other test project has that name (old stores and seeded timings are by name).
            var known = timings.Projects.GetValueOrDefault(project)
                        ?? (projects.Count(p => StemOf(p) == stem) == 1 ? timings.Projects.GetValueOrDefault(stem) : null);
            var classes = known?.Classes.Where(c => c.Value >= 0).ToList() ?? [];
            var model = known is null ? null : Model(known.Shards);

            int count;
            if (classes.Count == 0)
                count = 1;
            else if (own?.Shards is { } fixedCount)
                count = fixedCount;
            else if (model is { } m)
                // Work per shard: what the target leaves after start-up, but never less than the start-up itself, so
                // splitting never spends more on starting shards than on running tests.
                count = (int)Math.Ceiling(m.Rate * classes.Sum(c => c.Value) / Math.Max(1, Math.Max(settings.ShardSeconds - m.Startup, m.Startup)) - 1e-6);
            else
            {
                count = 1;
                notes.Add($"{Label(project)}: class timings but no shard wall times yet (they come from runs of flock's own plans); one shard this time");
            }
            var groups = ClassGroups(classes.Select(c => c.Key).ToList());
            count = Math.Clamp(count, 1, Math.Max(1, groups.Count));

            string NewId(string id)
            {
                var safe = SafeId(id);
                var unique = safe;
                for (var i = 2; !ids.Add(unique); i++)
                    unique = $"{safe}.{i}";
                return unique;
            }

            double? Estimate(double classSeconds) => model is { } mm ? Math.Round(mm.Startup + mm.Rate * classSeconds, 1) : null;
            var weights = classes.ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);

            if (count == 1)
            {
                shards.Add(new Shard(NewId(stem), project, settings.Filter, Estimate(classes.Sum(c => c.Value)), requires.Count == 0 ? null : requires));
                continue;
            }

            // Longest group first onto the lightest shard. The last shard is "everything not in the others", so a class
            // added since the timings were taken still runs, there.
            var all = Enumerable.Range(0, count).Select(_ => (classes: new List<string>(), seconds: 0.0)).ToArray();
            foreach (var g in groups.OrderByDescending(g => g.Sum(c => weights[c])).ThenBy(g => g[0], StringComparer.Ordinal))
            {
                var i = Enumerable.Range(0, count).MinBy(i => (all[i].seconds, all[i].classes.Count));
                all[i].classes.AddRange(g);
                all[i].seconds += g.Sum(c => weights[c]);
            }
            var bins = all.Where(b => b.classes.Count > 0).ToArray();
            if (bins.Length < 2)
            {
                shards.Add(new Shard(NewId(stem), project, settings.Filter, Estimate(classes.Sum(c => c.Value)), requires.Count == 0 ? null : requires));
                continue;
            }
            count = bins.Length;
            var rest = bins.OrderBy(b => b.classes.Count).Last();
            var listed = bins.Where(b => !ReferenceEquals(b.classes, rest.classes)).ToList();
            var n = 0;
            foreach (var b in listed)
                shards.Add(new Shard(NewId($"{stem}-{++n}"), project,
                    Combine(settings.Filter, string.Join("|", b.classes.Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName~{Retry.Escape(c + ".")}"))),
                    Estimate(b.seconds), requires.Count == 0 ? null : requires));
            shards.Add(new Shard(NewId($"{stem}-{++n}"), project,
                Combine(settings.Filter, string.Join("&", listed.SelectMany(b => b.classes).Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName!~{Retry.Escape(c + ".")}"))),
                Estimate(rest.seconds), requires.Count == 0 ? null : requires));
            notes.Add($"{Label(project)} in {count} shards by the class timings of earlier runs");
        }

        foreach (var p in projects.Where(p => !timings.Projects.ContainsKey(p) &&
                                              !(timings.Projects.ContainsKey(StemOf(p)) && projects.Count(q => StemOf(q) == StemOf(p)) == 1)).Order(StringComparer.Ordinal))
            notes.Add($"{Label(p)}: no timings yet, one shard (later runs split it when it is long)");
        return new Result(new TestPlan(repoName, settings.Runsettings, shards, settings.Environment), notes);
    }

    private static string Combine(string? baseFilter, string part) => baseFilter is null ? part : $"({baseFilter})&({part})";

    /// <summary>
    /// Classes grouped so that no class's filter (<c>FullyQualifiedName~Ns.A.</c>, a substring match) can match a test of
    /// a class in another group: <c>Tests.A</c> and <c>Integration.Tests.A</c> stay together.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> ClassGroups(IReadOnlyList<string> classes)
    {
        var parent = Enumerable.Range(0, classes.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        for (var i = 0; i < classes.Count; i++)
            for (var j = 0; j < classes.Count; j++)
                // VSTest's ~ compares without case.
                if (i != j && (classes[j] + ".").Contains(classes[i] + ".", StringComparison.OrdinalIgnoreCase))
                    parent[Find(i)] = Find(j);
        return Enumerable.Range(0, classes.Count).GroupBy(Find)
            .Select(g => (IReadOnlyList<string>)g.Select(i => classes[i]).Order(StringComparer.Ordinal).ToList())
            .ToList();
    }
}

/// <summary>
/// The repository's test projects: every tracked or new <c>.csproj</c> in the snapshot whose MSBuild evaluation says
/// <c>IsTestProject</c> (read from the project file when evaluation says nothing, e.g. before a restore). The answer is
/// kept in <c>.flock/test-projects.json</c> until a project, props or targets file changes.
/// </summary>
public static partial class TestProjectFinder
{
    /// <param name="Guessed">Projects whose answer was read from the file, not evaluated: asked again next time.</param>
    private sealed record Cache(string Key, List<string> Projects, List<string>? Guessed = null);

    [GeneratedRegex("""Microsoft\.NET\.Test\.Sdk|<IsTestProject>\s*true|Sdk\s*=\s*"MSTest\.Sdk|Include\s*=\s*"(xunit|xunit\.v3|NUnit|MSTest|MSTest\.TestFramework|TUnit)"\s""", RegexOptions.IgnoreCase)]
    private static partial Regex TestMarker();

    public static async Task<IReadOnlyList<string>> FindAsync(string repoRoot, string commit, string flockDir, Action<string> log, CancellationToken ct)
    {
        // -z: paths outside ASCII would otherwise come back C-quoted ("t\303\253sts/...csproj") and not end in .csproj.
        var tree = await Git.RunAsync(repoRoot, ["ls-tree", "-r", "-z", "--full-tree", commit], ct);
        var relevant = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t', 2))
            .Where(p => p.Length == 2 && (p[1].EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith(".targets", StringComparison.OrdinalIgnoreCase) ||
                                          p[1].EndsWith("global.json", StringComparison.Ordinal)))
            .ToList();
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', relevant.Select(p => p[0] + p[1])))));
        var cacheFile = Path.Combine(flockDir, "test-projects.json");
        Cache? cached = null;
        try
        {
            if (File.Exists(cacheFile) && JsonSerializer.Deserialize<Cache>(File.ReadAllText(cacheFile), Results.Json) is { } c && c.Key == key)
                cached = c;
        }
        catch (JsonException) { }
        if (cached is { Guessed: null or { Count: 0 } })
            return cached.Projects;

        var csprojs = relevant.Select(p => p[1]).Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
        // MSBuild's answers stay until a project file changes; answers read from a file (no restore yet, or no dotnet)
        // can change without that, so those projects are asked again every time.
        var ask = cached is not null ? cached.Guessed! : csprojs;
        var found = new System.Collections.Concurrent.ConcurrentBag<string>(cached is null ? [] : cached.Projects.Except(cached.Guessed!));
        if (cached is null)
            log($"finding the test projects among {csprojs.Count} project files (kept until a project file changes)");
        var guessed = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(ask, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (p, token) =>
        {
            var (isTest, evaluated) = await IsTestProjectAsync(repoRoot, p, token);
            if (isTest)
                found.Add(p);
            if (!evaluated)
                guessed.Add(p);
        });
        var projects = found.Distinct().Order(StringComparer.Ordinal).ToList();
        if (!guessed.IsEmpty)
            log($"{Scheduler.Plural(guessed.Count, "project file")} read rather than evaluated ({string.Join(", ", guessed.Order(StringComparer.Ordinal).Take(3))}" +
                $"{(guessed.Count > 3 ? ", …" : "")}; a restore gives an exact answer)");
        FlockDir.Ensure(flockDir);
        AtomicFile.Write(cacheFile, JsonSerializer.Serialize(new Cache(key, projects, guessed.Order(StringComparer.Ordinal).ToList()), Results.Json));
        return projects;
    }

    private static async Task<(bool IsTest, bool Evaluated)> IsTestProjectAsync(string repoRoot, string project, CancellationToken ct)
    {
        var full = Path.Combine(repoRoot, project);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var r = await Cli.Wrap("dotnet")
                .WithArguments(["msbuild", full, "-nologo", "-getProperty:IsTestProject", "-getProperty:ProjectAssetsFile"])
                .WithWorkingDirectory(repoRoot)
                .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1"))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            if (r.ExitCode == 0 && Evaluated(r.StandardOutput) is { } answer)
                return (answer, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // dotnet missing or the evaluation failed: read the file.
        }
        return (File.Exists(full) && IsTestProjectText(await File.ReadAllTextAsync(full, ct)), false);
    }

    public static bool IsTestProjectText(string csproj) => TestMarker().IsMatch(csproj);

    /// <summary>
    /// MSBuild's answer, or null when it cannot be trusted: an empty <c>IsTestProject</c> means "no" only once the project
    /// is restored (a test SDK referenced through a package sets it only then).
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

/// <summary><c>flock plan</c>: the plan <c>flock test</c> would make in this repository, printed or written.</summary>
public static class PlanCommand
{
    public static async Task<int> RunAsync(string? outPath, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        try
        {
            var repoRoot = await Git.TopLevelAsync(Environment.CurrentDirectory, ct);
            var snapshot = await Snapshot.CreateAsync(repoRoot, ct);
            var auto = await AutoPlan.CreateAsync(repoRoot, snapshot.Commit, m => log.WriteLine(m), ct);
            var p = auto.Plan;
            log.WriteLine($"{Scheduler.Plural(p.Shards.Count, "shard")} from {Scheduler.Plural(p.Shards.Select(x => x.Project).Distinct().Count(), "test project")}" +
                          (p.Shards.All(x => x.EstimatedSeconds is null) ? "" : $", about {p.Shards.Sum(x => x.EstimatedSeconds ?? 0):0} s of shard time"));
            foreach (var n in auto.Notes)
                log.WriteLine($"  {n}");
            var json = PlanParser.Serialize(p);
            if (outPath is null)
                await stdout.WriteAsync(json);
            else
                await File.WriteAllTextAsync(outPath, json, ct);
            return ExitCodes.Passed;
        }
        catch (GitException ex)
        {
            log.WriteLine($"flock: {(ex.Message.Contains("rev-parse", StringComparison.Ordinal) ? "not inside a git repository" : ex.Message)}");
            return ExitCodes.Usage;
        }
        catch (PlanException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
    }
}
