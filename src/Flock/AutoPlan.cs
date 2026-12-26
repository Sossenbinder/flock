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
    double? ShardSeconds = null,
    IReadOnlyDictionary<string, ProjectSettings>? Projects = null,
    IReadOnlyList<string>? Frameworks = null,
    bool? Retry = null)
{
    public const string FileName = ".flock.json";

    /// <summary>
    /// The wall time a shard aims at, its start-up included, when the repository does not say: a project whose tests take
    /// longer is split by class. (One with about 50 s of start-up and 1,130 s of work gets 6 shards.) Less when there is less
    /// to do than the machines could share out, see <see cref="AutoPlan.TargetSeconds"/>.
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
        public List<string?>? Frameworks { get; set; }
        public bool? Retry { get; set; }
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
            if (!TestProjectFinder.IsProjectFile(p!))
                throw new PlanException($"{f}: testProjects entry '{p}' must be a .csproj, .fsproj or .vbproj file");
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
            raw.ShardSeconds,
            projects,
            raw.Frameworks?.Select(x => PlanParser.ParseFramework(x, $"{f}: frameworks entry")).OfType<string>().ToList(),
            raw.Retry);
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
        /// <summary>
        /// Shards of this project that ran in full on their first attempt, newest run first: at most <see cref="KeptSamples"/>,
        /// among them the longest. One run's shards are often all of one length, and one length does not tell start-up from work.
        /// </summary>
        public List<ShardSample> Shards { get; set; } = [];
        /// <summary>TUnit: its filters cannot say "every class but these", so its projects are not split.</summary>
        public bool Whole { get; set; }
    }

    public const int KeptSamples = 24;

    /// <summary>The samples to keep after a run that gave <paramref name="fresh"/>.</summary>
    public static List<ShardSample> Keep(IReadOnlyList<ShardSample> fresh, IReadOnlyList<ShardSample> older)
    {
        var kept = fresh.Concat(older).Take(KeptSamples).ToList();
        if (older.MaxBy(s => s.ClassSeconds) is { } longest && kept.All(s => s.ClassSeconds < longest.ClassSeconds))
            kept[^1] = longest;
        return kept;
    }

    public sealed record ShardSample(double WallSeconds, double ClassSeconds);

    /// <summary>Green runs of the whole suite, newest first; what decides whether other machines are worth it.</summary>
    public List<SuiteRun> Runs { get; set; } = [];

    /// <param name="Mode"><c>fleet</c>, <c>ssh</c> or <c>local</c>.</param>
    /// <param name="PrepareSeconds">Until the first shard started: transfer and build.</param>
    /// <param name="Warm">Every machine had built this repository before.</param>
    /// <param name="Tests">How many it ran: runs of a suite that has grown or shrunk since say nothing about it now.</param>
    /// <param name="Configured">The machines set up at the time (<see cref="ModeSelection.Configured"/>), whether or not they took part.</param>
    public sealed record SuiteRun(string Mode, double Seconds, double PrepareSeconds, IReadOnlyList<string> Machines, bool Warm, int Tests = 0, string Configured = "")
    {
        public bool SameSuite(SuiteRun other) => Math.Abs(Tests - other.Tests) <= 0.1 * Math.Max(Tests, other.Tests);
    }

    private const int KeptRuns = 5;

    /// <summary>Preparing a machine that has built the repository before, when no such run is known yet.</summary>
    private const double UsualPrepareSeconds = 10;

    public void RecordRun(string mode, double seconds, double prepareSeconds, IReadOnlyList<string> machines, int tests = 0, string configured = "")
    {
        var known = Runs.Where(r => r.Mode == mode).SelectMany(r => r.Machines).ToHashSet(StringComparer.Ordinal);
        Runs.Insert(0, new SuiteRun(mode, Math.Round(seconds, 1), Math.Round(prepareSeconds, 1), machines, machines.All(known.Contains), tests, configured));
        Runs = Runs.GroupBy(r => r.Mode).SelectMany(g => g.Take(KeptRuns)).ToList();
    }

    /// <summary>
    /// What the suite takes in a mode, by the last three runs (the middle one); null when they do not say. The first run on this
    /// machine alone counts without its build; the first one on several does not count, for their builds overlap with the tests.
    /// Only runs like the newest one count: about as many tests, on the same set of machines.
    /// </summary>
    public double? SecondsIn(string mode)
    {
        var runs = Runs.Where(r => r.Mode == mode).Take(3).ToList();
        runs = runs.Where(r => r.SameSuite(runs[0]) && r.Configured == runs[0].Configured).ToList();
        var warm = runs.Where(r => r.Warm).Select(r => r.Seconds).Order().ToList();
        if (warm.Count > 0)
            return warm[(warm.Count - 1) / 2];
        return mode == Local && runs.Count > 0 ? runs[0].Seconds - Math.Max(0, runs[0].PrepareSeconds - UsualPrepareSeconds) : null;
    }

    public const string Local = "local";

    /// <summary>
    /// Both are known, and this machine alone is as quick as the others together (or within a twentieth). Null, too, when the
    /// newest runs do not compare: the suite is another size by now, or other machines are set up than there were then.
    /// </summary>
    public (double Here, double There)? QuickerHere(string mode, string configured = "") =>
        Runs.FirstOrDefault(r => r.Mode == Local) is { } local && Runs.FirstOrDefault(r => r.Mode == mode) is { } others &&
        local.SameSuite(others) && others.Configured == configured &&
        SecondsIn(Local) is { } here && SecondsIn(mode) is { } there && here <= 1.05 * there ? (here, there) : null;

    /// <summary>What this machine alone would take, from the shard samples of a plan's projects; null when one has none.</summary>
    public double? EstimateHere(IReadOnlyList<Shard> plan, int slots)
    {
        var whole = plan.Select(s => s.TimingKey).Distinct(StringComparer.Ordinal).Select(k => Projects.GetValueOrDefault(k))
            .Select(p => p is null || AutoPlan.Model(p.Shards) is not { } m ? (double?)null : m.Startup + m.Rate * p.Classes.Values.Sum()).ToList();
        return whole.Count == 0 || whole.Any(w => w is null) ? null : UsualPrepareSeconds + Math.Max(whole.Max()!.Value, whole.Sum()!.Value / slots);
    }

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
        foreach (var group in plan.GroupBy(s => s.TimingKey))
        {
            var key = group.Key;
            var stem = group.First().ProjectStem;
            if (!Results.ClassTimingsFrom([.. group], schedule).Projects.TryGetValue(stem, out var classes) || classes.Count == 0)
                continue;
            // An entry under the bare name (from before, or seeded from old runs) moves to the path, when only one project
            // of the plan has that name; shared by several, it belongs to none of them and goes.
            if (!Projects.ContainsKey(key) && Projects.Remove(stem, out var old) && plan.Select(s => (s.TimingKey, s.ProjectStem)).Distinct().Count(p => p.ProjectStem == stem) == 1)
                Projects[key] = old;
            var p = Projects.TryGetValue(key, out var x) ? x : Projects[key] = new ProjectTimings();
            var shardIds = group.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var finals = schedule.Attempts.Where(a => shardIds.Contains(a.Shard.Id)).GroupBy(a => a.Shard.Id).ToList();
            // A shard whose classes are all gone may pass without a TRX: it is still covered.
            p.Whole = finals.SelectMany(g => g).Select(a => a.TrxPath).FirstOrDefault(t => t is not null && File.Exists(t)) is { } any && Trx.IsTUnit(any);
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
                p.Shards = Keep(samples, p.Shards);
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

    public static async Task<Result> CreateAsync(string repoRoot, string commit, Action<string> log, CancellationToken ct,
        IReadOnlyList<string>? frameworks = null, int slots = 1)
    {
        var settings = RepoSettingsFile.Load(repoRoot);
        if (frameworks is { Count: > 0 })
            settings = settings with { Frameworks = frameworks };
        var settingsPath = Path.Combine(repoRoot, RepoSettings.FileName);
        if (File.Exists(settingsPath) && RepoSettingsFile.UnknownKeys(await File.ReadAllTextAsync(settingsPath, ct)) is { Count: > 0 } unknown)
            log($"warning: {RepoSettings.FileName}: unknown settings ignored: {string.Join(", ", unknown)} (docs/usage.md lists the known ones)");
        var flockDir = Path.Combine(repoRoot, ".flock");
        var found = await TestProjectFinder.FindAsync(repoRoot, commit, flockDir, log, ct, settings.TestProjects);
        IReadOnlyList<string> projects = found.Keys.ToList();
        var excluded = settings.Exclude ?? [];
        var strangers = (settings.Projects?.Keys ?? []).Concat(excluded).Where(k => !projects.Contains(k, StringComparer.Ordinal) && projects.All(p => StemOf(p) != k)).Distinct().ToList();
        if (strangers.Count > 0)
            log($"warning: {RepoSettings.FileName}: no test project named {string.Join(", ", strangers)}");
        projects = projects.Where(p => !excluded.Contains(p, StringComparer.Ordinal) &&
                                       !excluded.Contains(StemOf(p), StringComparer.Ordinal)).ToList();
        if (projects.Count == 0)
            throw new PlanException($"no test projects found in this repository (name them in {RepoSettings.FileName}: \"testProjects\")");
        var repoName = settings.RepoName ?? SafeId(Path.GetFileName(repoRoot.TrimEnd('/')));
        return Build(repoName, settings, projects, TimingStore.Load(flockDir), found, slots, found.RollForward);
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

    /// <summary>
    /// How long a shard should be when the repository does not say: <see cref="RepoSettings.DefaultShardSeconds"/>, or less when
    /// all tests together are too short to give every slot a few of those. A suite of 90 s in one project would otherwise
    /// never be split, and a second machine would have nothing to do. Up to three per slot, so a slow machine can take fewer,
    /// at least 20 s each; but every shard costs its start-up, so it is the shortest length with which the whole plan still
    /// ends within a tenth of the best time.
    /// </summary>
    public static double TargetSeconds(IEnumerable<TimingStore.ProjectTimings?> projects, int slots)
    {
        if (slots < 2)
            return RepoSettings.DefaultShardSeconds;
        var known = projects.Where(p => p is { Classes.Count: > 0 }).Select(p => (Timings: p!, Model: Model(p!.Shards))).Where(p => p.Model is not null)
            .Select(p => (p.Model!.Value.Startup, Work: p.Model.Value.Rate * p.Timings.Classes.Values.Sum(),
                Longest: p.Model.Value.Rate * p.Timings.Classes.Values.Max(), p.Timings.Whole)).ToList();
        var finest = Math.Clamp(known.Sum(p => p.Startup + p.Work) / (3 * slots), 20, RepoSettings.DefaultShardSeconds);

        double Ends(double target)
        {
            // Longest first onto the first free slot, as the machines take them.
            var free = new PriorityQueue<int, double>(Enumerable.Range(0, slots).Select(i => (i, 0.0)));
            var end = 0.0;
            var shards = known.SelectMany(p =>
            {
                var n = p.Whole ? 1 : ShardCount(p.Startup, p.Work, target);
                // Before a run of several shards nobody knows the start-up; it is never nothing.
                return Enumerable.Repeat(Math.Max(p.Startup, 5) + Math.Max(p.Work / n, p.Longest), n);
            });
            foreach (var seconds in shards.OrderDescending())
            {
                free.TryDequeue(out var slot, out var at);
                free.Enqueue(slot, at + seconds);
                end = Math.Max(end, at + seconds);
            }
            return end;
        }

        var targets = new List<double>();
        for (var t = finest; t < RepoSettings.DefaultShardSeconds; t *= 1.05)
            targets.Add(t);
        targets.Add(RepoSettings.DefaultShardSeconds);
        var ends = targets.Select(Ends).ToList();
        return targets[ends.FindIndex(e => e <= 1.1 * ends.Min() + 0.001)];
    }

    /// <summary>
    /// Work per shard: what the target leaves after start-up, but never less than the start-up itself, so splitting never
    /// spends more on starting shards than on running tests.
    /// </summary>
    private static int ShardCount(double startup, double work, double target) =>
        Math.Max(1, (int)Math.Ceiling(work / Math.Max(1, Math.Max(target - startup, startup)) - 1e-6));

    public static Result Build(string repoName, RepoSettings settings, IReadOnlyList<string> projects, TimingStore timings,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? frameworks = null, int slots = 1, IReadOnlySet<string>? rollForward = null)
    {
        var notes = new List<string>();
        var targets = Targets(projects, frameworks, settings.Frameworks, notes);
        projects = targets.Select(t => t.Project).Distinct(StringComparer.Ordinal).ToList();
        if (projects.Count == 0 && notes.Count == 0 && settings.Frameworks is { Count: > 0 } asked)
            throw new PlanException($"no test project targets {string.Join(" or ", asked)}; they target " +
                                    string.Join(", ", frameworks!.Values.SelectMany(f => f).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)));
        if (projects.Count == 0)
            throw new PlanException("no test project has a target framework that runs here" + (notes.Count > 0 ? $": {string.Join("; ", notes)}" : ""));
        var shards = new List<Shard>();
        // A project's name, or its path when another test project has the same name.
        string Label(string project) => projects.Count(p => StemOf(p) == StemOf(project)) == 1 ? StemOf(project) : project;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        // By path; by name only when no other test project has that name (old stores and seeded timings are by name).
        TimingStore.ProjectTimings? Known(string project, string suffix) =>
            timings.Projects.GetValueOrDefault(project + suffix)
            ?? (projects.Count(p => StemOf(p) == StemOf(project)) == 1 ? timings.Projects.GetValueOrDefault(StemOf(project) + suffix) : null);
        var shardSeconds = settings.ShardSeconds ?? TargetSeconds(targets.Select(t => Known(t.Project, Shard.FrameworkSuffix(t.Framework))), slots);
        foreach (var (project, framework) in targets)
        {
            var suffix = Shard.FrameworkSuffix(framework);
            var stem = StemOf(project);
            var own = settings.Projects?.GetValueOrDefault(project) ?? settings.Projects?.GetValueOrDefault(stem);
            var requires = (settings.Requires ?? []).Concat(own?.Requires ?? []).Distinct(StringComparer.Ordinal).ToList();
            var known = Known(project, suffix);
            var classes = known?.Classes.Where(c => c.Value >= 0).ToList() ?? [];
            var model = known is null ? null : Model(known.Shards);

            int count;
            if (classes.Count == 0 || known!.Whole)
                count = 1;
            else if (own?.Shards is { } fixedCount)
                count = fixedCount;
            else if (model is { } m)
                count = ShardCount(m.Startup, m.Rate * classes.Sum(c => c.Value), shardSeconds);
            else
            {
                count = 1;
                notes.Add($"{Label(project)}{suffix}: class timings but no shard wall times yet (they come from runs of flock's own plans); one shard this time");
            }
            var groups = ClassGroups(classes.Select(c => c.Key).ToList());
            count = Math.Clamp(count, 1, Math.Max(1, groups.Count));

            var name = framework is null ? stem : $"{stem}-{framework}";
            string NewId(string id)
            {
                var safe = SafeId(id);
                var unique = safe;
                for (var i = 2; !ids.Add(unique); i++)
                    unique = $"{safe}.{i}";
                return unique;
            }

            var runtime = rollForward?.Contains(project) == true ? null
                : framework ?? (frameworks?.GetValueOrDefault(project) is [var only] ? only : null);
            Shard New(string id, string? filter, double classSeconds) =>
                new(id, project, filter, Estimate(classSeconds), requires.Count == 0 ? null : requires, framework, runtime);

            double? Estimate(double classSeconds) => model is { } mm ? Math.Round(mm.Startup + mm.Rate * classSeconds, 1) : null;
            var weights = classes.ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);

            if (count == 1)
            {
                shards.Add(New(NewId(name), settings.Filter, classes.Sum(c => c.Value)));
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
                shards.Add(New(NewId(name), settings.Filter, classes.Sum(c => c.Value)));
                continue;
            }
            count = bins.Length;
            var rest = bins.OrderBy(b => b.classes.Count).Last();
            var listed = bins.Where(b => !ReferenceEquals(b.classes, rest.classes)).ToList();
            var n = 0;
            foreach (var b in listed)
                shards.Add(New(NewId($"{name}-{++n}"),
                    Combine(settings.Filter, string.Join("|", b.classes.Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName~{Retry.Escape(c + ".")}"))),
                    b.seconds));
            shards.Add(New(NewId($"{name}-{++n}"),
                Combine(settings.Filter, string.Join("&", listed.SelectMany(b => b.classes).Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName!~{Retry.Escape(c + ".")}"))),
                rest.seconds));
            notes.Add($"{Label(project)}{suffix} in {count} shards by the class timings of earlier runs");
        }

        foreach (var (project, framework) in targets)
            if (!timings.Projects.ContainsKey(project + Shard.FrameworkSuffix(framework)) &&
                !(timings.Projects.ContainsKey(StemOf(project) + Shard.FrameworkSuffix(framework)) && projects.Count(q => StemOf(q) == StemOf(project)) == 1))
                notes.Add($"{Label(project)}{Shard.FrameworkSuffix(framework)}: no timings yet, one shard (later runs split it when it is long)");
        return new Result(new TestPlan(repoName, settings.Runsettings, shards, settings.Environment), notes);
    }

    /// <summary>
    /// What to run: each project once per target framework, as <c>dotnet test</c> does; the framework is null for a project
    /// with only one. Frameworks that need another operating system (.NET Framework, <c>net10.0-windows</c>) are left out and noted.
    /// </summary>
    public static IReadOnlyList<(string Project, string? Framework)> Targets(IReadOnlyList<string> projects,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? frameworks, IReadOnlyList<string>? only, List<string> notes)
    {
        var targets = new List<(string, string?)>();
        var elsewhere = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var project in projects.Order(StringComparer.Ordinal))
        {
            var all = frameworks?.GetValueOrDefault(project) ?? [];
            if (all.Count == 0)
            {
                targets.Add((project, null));
                continue;
            }
            var wanted = all.Where(f => only is not { Count: > 0 } || only.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
            var here = wanted.Where(RunsHere).ToList();
            foreach (var f in wanted.Except(here))
                (elsewhere.TryGetValue(f, out var l) ? l : elsewhere[f] = []).Add(StemOf(project));
            targets.AddRange(here.Select(f => (project, all.Count == 1 ? null : f)));
        }
        foreach (var (f, names) in elsewhere)
            notes.Add($"{f} left out, it does not run on Linux: {string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" and {names.Count - 3} more" : "")}");
        return targets;
    }

    private static bool RunsHere(string framework) => Regex.IsMatch(framework, @"^net(coreapp)?\d+\.\d+(-linux.*)?$", RegexOptions.IgnoreCase);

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
    /// <param name="Projects">Test projects with their target frameworks.</param>
    private sealed record Cache(string Key, SortedDictionary<string, List<string>> Projects, List<string>? Guessed = null, SortedSet<string>? RollForward = null);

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
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', relevant.Select(p => p[0] + p[1]).Append("frameworks, roll forward").Concat(named ?? [])))));
        var cacheFile = Path.Combine(flockDir, "test-projects.json");
        Cache? cached = null;
        try
        {
            if (File.Exists(cacheFile) && JsonSerializer.Deserialize<Cache>(File.ReadAllText(cacheFile), Results.Json) is { } c && c.Key == key)
                cached = c;
        }
        catch (JsonException) { }
        if (cached is { Guessed: null or { Count: 0 } })
            return Answer(cached.Projects, cached.RollForward);

        var csprojs = named ?? relevant.Select(p => p[1]).Where(IsProjectFile).ToList();
        // MSBuild's answers stay until a project file changes; answers read from a file (no restore yet, or no dotnet)
        // can change without that, so those projects are asked again every time.
        var ask = cached is not null ? cached.Guessed! : csprojs;
        var found = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(
            cached is null ? [] : cached.Projects.Where(p => !cached.Guessed!.Contains(p.Key)), StringComparer.Ordinal);
        if (cached is null)
            log($"finding the test projects among {Scheduler.Plural(csprojs.Count, "project file")} (kept until a project file changes)");
        var globalJson = Path.Combine(repoRoot, "global.json");
        var testingPlatform = File.Exists(globalJson) && TestingPlatform.Selected(await File.ReadAllTextAsync(globalJson, ct));
        var guessed = new System.Collections.Concurrent.ConcurrentBag<string>();
        var rolls = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        foreach (var p in cached?.RollForward ?? [])
            rolls[p] = true;
        var unread = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(ask, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (p, token) =>
        {
            var (isTest, evaluated, frameworks, roll) = await IsTestProjectAsync(repoRoot, p, testingPlatform, unread, token);
            if (isTest || named is not null)
                found[p] = frameworks;
            if (roll)
                rolls[p] = true;
            if (!evaluated)
                guessed.Add(p);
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
        AtomicFile.Write(cacheFile, JsonSerializer.Serialize(new Cache(key, projects, guessed.Order(StringComparer.Ordinal).ToList(), [.. rolls.Keys]), Results.Json));
        return Answer(projects, [.. rolls.Keys]);

        static Found Answer(SortedDictionary<string, List<string>> p, SortedSet<string>? roll) =>
            new(p.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal), roll ?? []);
    }

    private static async Task<(bool IsTest, bool Evaluated, List<string> Frameworks, bool RollForward)> IsTestProjectAsync(string repoRoot, string project, bool testingPlatform,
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
            var r = await Cli.Wrap("dotnet")
                .WithArguments(["msbuild", full, "-nologo", "-getProperty:IsTestProject", "-getProperty:IsTestingPlatformApplication", "-getItem:PackageReference", "-getProperty:ProjectAssetsFile", "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-getProperty:RollForward"])
                .WithWorkingDirectory(repoRoot)
                .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1").Set("DOTNET_CLI_UI_LANGUAGE", "en"))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            if (r.ExitCode == 0)
            {
                frameworks = Frameworks(r.StandardOutput);
                roll |= Property(r.StandardOutput, "RollForward").Contains("Major", StringComparison.OrdinalIgnoreCase);
                if (Evaluated(r.StandardOutput, testingPlatform) is { } answer)
                    return (answer, true, frameworks, roll);
                // Not restored yet: the packages say it, also those a Directory.Build.props adds. Asked again next time.
                return (ReferencesTestPackage(r.StandardOutput) || IsTestProjectText(await File.ReadAllTextAsync(full, ct)), false, frameworks, roll);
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
        return (IsTestProjectText(text), false, frameworks, true); // what it says about roll-forward is not known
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

    private static string Property(string json, string name)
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
    /// is restored (a test SDK referenced through a package sets it only then).
    /// </summary>
    /// <param name="testingPlatform">
    /// The repository runs its tests on Microsoft.Testing.Platform: <c>dotnet test</c> then also takes a project that only says
    /// <c>IsTestingPlatformApplication</c> (xUnit v3 without Microsoft.NET.Test.Sdk).
    /// </param>
    public static bool? Evaluated(string json, bool testingPlatform = false)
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
            if (testingPlatform && props.TryGetProperty("IsTestingPlatformApplication", out var app) && "true".Equals(app.GetString(), StringComparison.OrdinalIgnoreCase))
                return true;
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
    public static async Task<int> RunAsync(string? outPath, string? hostsFile, string? fleetFile, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        try
        {
            var repoRoot = await Git.TopLevelAsync(Environment.CurrentDirectory, ct);
            var snapshot = await Snapshot.CreateAsync(repoRoot, ct);
            var auto = await AutoPlan.CreateAsync(repoRoot, snapshot.Commit, m => log.WriteLine(m), ct, slots: ModeSelection.ConfiguredSlots(hostsFile, fleetFile));
            var p = auto.Plan;
            log.WriteLine($"{Scheduler.Plural(p.Shards.Count, "shard")} from {Scheduler.Plural(p.Shards.Select(x => x.Project).Distinct().Count(), "test project")}" +
                          (p.Shards.All(x => x.EstimatedSeconds is null) ? "" : $", about {p.Shards.Sum(x => x.EstimatedSeconds ?? 0):0} s of shard time"));
            foreach (var n in auto.Notes)
                log.WriteLine($"  {n}");
            // The other machines answer for themselves in a run.
            if (ModeSelection.OnlyThisMachine(hostsFile, fleetFile) && await MissingRuntime.InstalledAsync(new Remote(Hosts.ImplicitLocal()), ct) is { } installed)
                foreach (var missing in p.Shards.Select(s => installed.Lacks(s.Runtime)).OfType<string>().Distinct())
                    log.WriteLine($"  {missing}");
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
