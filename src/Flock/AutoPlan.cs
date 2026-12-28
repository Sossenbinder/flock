using System.Text.RegularExpressions;

namespace Flock;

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
        var found = await TestProjectFinder.FindAsync(repoRoot, commit, flockDir, log, ct, settings.TestProjects, settings.Exclude);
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
        var timings = TimingStore.Load(flockDir);
        var doubtful = await ExplicitTests.MaybeOnlyAsync(repoRoot, commit, timings.Projects.Values.SelectMany(p => p.Classes.Keys), ct);
        return Build(repoName, settings, projects, timings, found, slots, found.RollForward, doubtful);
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

    /// <summary>
    /// <paramref name="count"/>, or a number of shards the project ran in before, when that was clearly quicker than
    /// <paramref name="count"/> was, or <paramref name="count"/> does not promise to be clearly quicker. Start-up plus a share of the work does not describe every project: with NUnit, a shard's start-up
    /// grows with the classes in its filter. Only while every shard has a slot of its own: then the slowest is what one waits for.
    /// </summary>
    private static int Proven(TimingStore.ProjectTimings known, int slots, int count, (double Startup, double Rate) model)
    {
        var ran = known.Splits.Where(s => s.Key <= slots && s.Value.Holds(slots, known.Classes.Count)).ToDictionary(s => s.Key, s => s.Value.Seconds);
        if (ran.Count == 0 || count > slots)
            return count;
        var best = ran.MinBy(s => s.Value);
        // Staying needs no reason; an untried number has to promise a tenth less.
        return ran.TryGetValue(count, out var before) ? best.Value < 0.9 * before ? best.Key : count
            : model.Startup + model.Rate * known.Classes.Values.Sum() / count < 0.9 * best.Value ? count : best.Key;
    }

    public static Result Build(string repoName, RepoSettings settings, IReadOnlyList<string> projects, TimingStore timings,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? frameworks = null, int slots = 1, IReadOnlySet<string>? rollForward = null,
        IReadOnlySet<string>? maybeOnlyExplicit = null)
    {
        var notes = new List<string>();
        var targets = Targets(projects, frameworks, settings.Frameworks, notes);
        projects = targets.Select(t => t.Project).Distinct(StringComparer.Ordinal).ToList();
        if (projects.Count == 0 && settings.Frameworks is { Count: > 0 } asked && !frameworks!.Values.Any(f => f.Any(x => asked.Contains(x, StringComparer.OrdinalIgnoreCase))))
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
                count = Proven(known, slots, ShardCount(m.Startup, m.Rate * classes.Sum(c => c.Value), shardSeconds), m);
            else
            {
                count = 1;
                notes.Add($"{Label(project)}{suffix}: class timings but no shard wall times yet (they come from runs of flock's own plans); one shard this time");
            }
            var groups = ClassGroups(classes.Select(c => c.Key).ToList());
            // Every shard needs a class that surely has a test to run (ExplicitTests).
            bool Sure(IEnumerable<string> group) => maybeOnlyExplicit is null || !group.All(maybeOnlyExplicit.Contains);
            count = Math.Clamp(count, 1, Math.Max(1, groups.Count(Sure)));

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
            for (var i = 0; i < count; i++)
            {
                if (Sure(all[i].classes))
                    continue;
                var to = Enumerable.Range(0, count).Where(j => j != i && Sure(all[j].classes) && all[j].classes.Count > 0).MinBy(j => all[j].seconds);
                all[to].classes.AddRange(all[i].classes);
                all[to].seconds += all[i].seconds;
                all[i] = ([], 0);
            }
            var bins = all.Where(b => b.classes.Count > 0).ToArray();
            if (bins.Length < 2)
            {
                shards.Add(New(NewId(name), settings.Filter, classes.Sum(c => c.Value)));
                continue;
            }
            count = bins.Length;
            var rest = bins.FirstOrDefault(b => b.classes.Any(Unlistable)) is { classes: not null } odd ? odd : bins.OrderBy(b => b.classes.Count).Last();
            var listed = bins.Where(b => !ReferenceEquals(b.classes, rest.classes)).ToList();
            var n = 0;
            foreach (var b in listed)
                shards.Add(New(NewId($"{name}-{++n}"),
                    Combine(settings.Filter, string.Join("|", b.classes.Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName~{Retry.Escape(c + ".")}"))),
                    b.seconds) with { ByClass = true });
            shards.Add(New(NewId($"{name}-{++n}"),
                Combine(settings.Filter, string.Join("&", listed.SelectMany(b => b.classes).Order(StringComparer.Ordinal).Select(c => $"FullyQualifiedName!~{Retry.Escape(c + ".")}"))),
                rest.seconds) with { ByClass = true });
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
        var unwanted = new List<string>();
        foreach (var project in projects.Order(StringComparer.Ordinal))
        {
            var all = frameworks?.GetValueOrDefault(project) ?? [];
            if (all.Count == 0)
            {
                targets.Add((project, null));
                continue;
            }
            var wanted = all.Where(f => only is not { Count: > 0 } || only.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
            if (wanted.Count == 0)
                unwanted.Add(StemOf(project));
            var here = wanted.Where(RunsHere).ToList();
            foreach (var f in wanted.Except(here))
                (elsewhere.TryGetValue(f, out var l) ? l : elsewhere[f] = []).Add(StemOf(project));
            targets.AddRange(here.Select(f => (project, all.Count == 1 ? null : f)));
        }
        foreach (var (f, names) in elsewhere)
            notes.Add($"{f} left out, it does not run on Linux: {Some(names)}");
        if (unwanted.Count > 0 && targets.Count > 0)
            notes.Add($"left out, without a target framework of {string.Join(", ", only!)}: {Some(unwanted)}");
        return targets;

        static string Some(List<string> names) => $"{string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" and {names.Count - 3} more" : "")}";
    }

    public static bool RunsHere(string framework) => Regex.IsMatch(framework, @"^net(coreapp)?\d+\.\d+(-linux.*)?$", RegexOptions.IgnoreCase);

    /// <summary>
    /// Fixtures whose names NUnit's filter cannot take apart, <c>TestFixture(TestName = "Fast path")</c> or one with a quote in its arguments.
    /// They stay together (<see cref="ClassGroups"/>) in the shard of what the others do not list, so no filter names them.
    /// </summary>
    private static bool Unlistable(string className) => className.Any(c => c is '"' or '\\' || char.IsWhiteSpace(c) || char.IsControl(c));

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
                if (i != j && (Unlistable(classes[i]) && Unlistable(classes[j]) || (classes[j] + ".").Contains(classes[i] + ".", StringComparison.OrdinalIgnoreCase)))
                    parent[Find(i)] = Find(j);
        return Enumerable.Range(0, classes.Count).GroupBy(Find)
            .Select(g => (IReadOnlyList<string>)g.Select(i => classes[i]).Order(StringComparer.Ordinal).ToList())
            .ToList();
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
