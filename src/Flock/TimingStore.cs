using System.Text.Json;

namespace Flock;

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
        /// <summary>By the number of shards: how long the slowest took when the project last ran in that many.</summary>
        public SortedDictionary<int, Split> Splits { get; set; } = [];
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

    /// <param name="Slots">How many shards the machines of that run ran at once.</param>
    /// <param name="Classes">How many test classes the project had.</param>
    public sealed record Split(double Seconds, int Slots, int Classes)
    {
        /// <summary>Whether it still says something: as many slots, and about as many classes.</summary>
        public bool Holds(int slots, int classes) => Slots == slots && Math.Abs(Classes - classes) <= 0.1 * Math.Max(Classes, classes);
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
            {
                // An earlier flock cut the names of NUnit's fixtures with arguments at the comma; NUnit fails on a filter with half of one.
                foreach (var p in s.Projects.Values)
                    foreach (var half in p.Classes.Keys.Where(c => c.Contains('(') && !c.Contains(')')).ToList())
                        p.Classes.Remove(half);
                return s;
            }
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
    public void Record(IReadOnlyList<Shard> plan, ScheduleResult schedule, ClassTimings run, bool wholeProjects = true, int slots = 1)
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
            if (samples.Count == shardIds.Count && wholeProjects && complete)
                p.Splits[samples.Count] = new Split(samples.Max(s => s.WallSeconds), slots, p.Classes.Count);
        }
    }
}
