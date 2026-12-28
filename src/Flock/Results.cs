using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flock;

/// <param name="Name">The display name: for a parameterized case it carries the arguments, so it tells cases apart.</param>
/// <param name="FullyQualifiedName">
/// <c>TestMethod/@className</c> + "." + <c>TestMethod/@name</c>: the name the <c>FullyQualifiedName</c> filter
/// property matches. All cases of an xUnit theory share it.
/// </param>
public sealed record TestCaseResult(string Name, string? ClassName, string Outcome, TimeSpan Duration, string? Message,
    string? StackTrace = null, string? FullyQualifiedName = null)
{
    /// <summary>Identifies one test case across the attempts of a shard.</summary>
    public string Key => $"{ClassName}\u0001{Name}";
}

/// <param name="Aborted">
/// The test run did not finish: the test host crashed or the run was aborted, so tests may be missing from
/// <see cref="Tests"/>.
/// </param>
/// <param name="Adapter">What ran the tests, as the TRX names it (<c>executor://…/xunit.v3/3.2.2</c>).</param>
/// <param name="Unlisted">
/// How many errors it counts without naming them. xUnit v3 3.2, asked for a results file, leaves out a theory without data or a
/// test whose arguments do not fit, ends with exit code 0, and says so nowhere else.
/// </param>
public sealed record TrxReport(IReadOnlyList<TestCaseResult> Tests, bool Aborted = false, string? Adapter = null, int Unlisted = 0)
{
    public int Passed => Tests.Count(t => t.Outcome == "Passed");
    public int Failed => Tests.Count(t => IsFailure(t.Outcome));
    public int Skipped => Tests.Count - Passed - Failed;

    public IEnumerable<TestCaseResult> Failures => Tests.Where(t => IsFailure(t.Outcome));

    public static bool IsFailure(string outcome) =>
        outcome is "Failed" or "Error" or "Timeout" or "Aborted";
}

/// <summary>Reads VSTest TRX files (<c>--logger trx</c>).</summary>
public static partial class Trx
{
    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>
    /// What VSTest and the xUnit adapter print when a run dies part-way: VSTest's "Test Run Aborted" and "The active
    /// test run was aborted. Reason: Test host process crashed", xUnit v3's "[FATAL ERROR]" when its test process
    /// exits, and the runtime's "Process terminated." from <c>Environment.FailFast</c>.
    /// </summary>
    [GeneratedRegex(@"\[FATAL ERROR\]|test run was aborted|Test Run Aborted|test host process crashed|^\s*Process terminated\.",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    public static partial Regex AbortedMarker();

    /// <summary>
    /// Whether an error in the TRX's run information means that the run did not get to its end. Known to be harmless are
    /// xUnit's lines for failed tests (<c>[xUnit.net 00:00:00.76]  … [FAIL]</c>) and Microsoft.Testing.Platform's note that
    /// tests failed (exit code 2). Everything else, also xUnit's <c>[Test Class Cleanup Failure (…)]</c>, which belongs to no test, counts as an end before time, in whatever words and language: "The active
    /// test run was aborted", "Test host process pid: 123 crashed.". A retry then runs the whole shard, which costs time;
    /// the other mistake would pass tests that never ran.
    /// </summary>
    public static bool EndedEarly(string error)
    {
        var text = error.Trim();
        return AbortedMarker().IsMatch(text)
               || !(text.StartsWith("[xUnit.net ", StringComparison.Ordinal) && text.EndsWith("[FAIL]", StringComparison.Ordinal)) && !CleanExit().IsMatch(text);
    }

    [GeneratedRegex(@"'2'.*aka\.ms/testingplatform/exitcodes", RegexOptions.Singleline)]
    private static partial Regex CleanExit();

    /// <summary>The results of a project without tests.</summary>
    public const string Empty = "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results /></TestRun>";

    public static TrxReport Load(string path) => Parse(File.ReadAllText(path));

    public static TrxReport Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new FormatException("TRX has no root element");
        var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : Ns;

        var classes = new Dictionary<string, (string Class, string? Method)>(StringComparer.OrdinalIgnoreCase);
        foreach (var test in root.Descendants(ns + "UnitTest"))
        {
            var id = (string?)test.Attribute("id");
            var method = test.Element(ns + "TestMethod");
            var className = (string?)method?.Attribute("className");
            if (id is not null && className is not null)
                classes[id] = (NormalizeClassName(className), (string?)method!.Attribute("name"));
        }

        var tests = new List<TestCaseResult>();
        foreach (var r in root.Descendants(ns + "UnitTestResult"))
        {
            // Data-driven tests nest per-case results under InnerResults; count the leaves only.
            if (r.Element(ns + "InnerResults") is not null)
                continue;
            var name = (string?)r.Attribute("testName") ?? "?";
            var outcome = (string?)r.Attribute("outcome") ?? "NotExecuted";
            var duration = TimeSpan.TryParse((string?)r.Attribute("duration"), CultureInfo.InvariantCulture, out var d) ? d : TimeSpan.Zero;
            var testId = (string?)r.Attribute("testId");
            var (className, method) = testId is not null && classes.TryGetValue(testId, out var c) ? c : (null, null);
            var errorInfo = r.Element(ns + "Output")?.Element(ns + "ErrorInfo");
            var message = errorInfo?.Element(ns + "Message")?.Value;
            var stack = errorInfo?.Element(ns + "StackTrace")?.Value;
            var fqn = className is not null && !string.IsNullOrEmpty(method) ? $"{className}.{method}" : null;
            tests.Add(new TestCaseResult(name, className, outcome, duration, message?.Trim(),
                string.IsNullOrWhiteSpace(stack) ? null : stack.TrimEnd(), fqn));
        }

        var summary = root.Element(ns + "ResultSummary");
        // xUnit v3 on Microsoft.Testing.Platform only counts what went wrong outside a test (a fixture's Dispose).
        var unlisted = ((int?)summary?.Element(ns + "Counters")?.Attribute("error") ?? 0) - tests.Count(t => t.Outcome == "Error");
        var aborted = (string?)summary?.Attribute("outcome") == "Aborted"
            || (int?)summary?.Element(ns + "Counters")?.Attribute("aborted") > 0
            || unlisted > 0
            || summary?.Descendants(ns + "RunInfo").Any(i =>
                (string?)i.Attribute("outcome") == "Error" ? EndedEarly(i.Value) : AbortedMarker().IsMatch(i.Value)) == true
            || summary?.Element(ns + "Output")?.Element(ns + "StdOut")?.Value is { } stdout && AbortedMarker().IsMatch(stdout);
        return new TrxReport(tests, aborted, root.Descendants(ns + "TestMethod").Select(m => (string?)m.Attribute("adapterTypeName")).FirstOrDefault(), Math.Max(0, unlisted));
    }

    /// <summary>Written by TUnit, as its TRX names the adapter.</summary>
    public static bool IsTUnit(string path)
    {
        try { return File.ReadAllText(path).Contains("executor://TUnit", StringComparison.Ordinal); }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// Some adapters write "Namespace.Class, Assembly, Version=…": the type name only. NUnit's fixtures have commas of their own
    /// (<c>Shop("a,b",1)</c>), and so have generic types.
    /// </summary>
    private static string NormalizeClassName(string className)
    {
        var (depth, quoted) = (0, false);
        for (var i = 0; i < className.Length; i++)
        {
            var c = className[i];
            if (quoted && c == '\\')
                i++;
            else if (c == '"')
                quoted = !quoted;
            else if (quoted)
                continue;
            else if (c is '(' or '[' or '<')
                depth++;
            else if (c is ')' or ']' or '>')
                depth--;
            else if (c == ',' && depth == 0)
                return className[..i].Trim();
        }
        return className.Trim();
    }
}

// ------------------------------------------------------------------ summary

/// <param name="Passed">Counts are per test over all attempts: a test that passed on retry counts as passed.</param>
/// <param name="DurationSeconds">All attempts together.</param>
/// <param name="Flaky">Tests that failed in one attempt and passed in another.</param>
/// <param name="RetriedTests">
/// When the final attempt was a partial retry: how many tests (fully qualified names) it ran. Null when it ran the
/// whole shard.
/// </param>
/// <param name="RetriedAfter">
/// When it passed, but an earlier attempt ended without naming a failed test (its test process crashed, it took too long): how that
/// one ended. <c>dotnet test</c> would have failed. Null when only a machine was lost.
/// </param>
public sealed record ShardSummary(
    string Id,
    string Project,
    string Host,
    string Outcome,
    int Attempts,
    double DurationSeconds,
    int Passed,
    int Failed,
    int Skipped,
    int? ExitCode,
    string? Trx,
    string? Error,
    int Flaky = 0,
    int? RetriedTests = null,
    string? RetriedAfter = null);

/// <param name="Name">As the framework shows it: with its class (xUnit) or without (MSTest, NUnit, TUnit).</param>
public sealed record FailedTest(string Shard, string Host, string Name, string? Message, string? Class = null)
{
    [JsonIgnore]
    public string FullName => WithClass(Class, Name);

    internal static string WithClass(string? className, string name) =>
        className is null || name.StartsWith(className + ".", StringComparison.Ordinal) ? name : $"{className}.{name}";
}

/// <summary>A test that failed in one attempt and passed in another; it counts as passed.</summary>
public sealed record FlakyTest(string Shard, string Name, string? Class = null)
{
    [JsonIgnore]
    public string FullName => FailedTest.WithClass(Class, Name);
}

public sealed record HostSummary(string Name, string Status, string? Error);

public sealed record RunSummary(
    string RunId,
    string Commit,
    bool Success,
    int ExitCode,
    bool Cancelled,
    double DurationSeconds,
    IReadOnlyList<HostSummary> Hosts,
    IReadOnlyList<ShardSummary> Shards,
    IReadOnlyList<string> NotRun,
    IReadOnlyList<FailedTest> FailedTests,
    string ResultsDirectory,
    IReadOnlyList<FlakyTest>? FlakyTests = null);

public static class Results
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static RunSummary Summarize(string runId, string commit, IReadOnlyList<Shard> plan, ScheduleResult schedule,
        TimeSpan duration, string resultsDirectory, IReadOnlyList<HostSummary> hosts)
    {
        var shards = new List<ShardSummary>();
        var failedTests = new List<FailedTest>();
        var flakyTests = new List<FlakyTest>();
        foreach (var final in schedule.FinalAttempts(plan))
        {
            var attempts = schedule.Attempts.Where(a => a.Shard.Id == final.Shard.Id).ToList();
            var (results, error) = (MergedResults(attempts), Unreadable(final));
            var unproven = Unproven(attempts, results);
            error = unproven ?? error;
            var outcome = unproven is null ? final.Outcome : AttemptOutcome.Failed;

            if (final.Outcome == AttemptOutcome.Cancelled)
                error ??= "cancelled";
            else if (final.Outcome != AttemptOutcome.Passed && (results is null || results.Failed == 0
                     || final is { RetriedTests: not null, ExitCode: 0 })) // a partial retry that did not run its tests
                error ??= string.IsNullOrWhiteSpace(final.Output) ? $"exit code {final.ExitCode?.ToString() ?? "?"}, no failed tests reported" : final.Output.Trim();

            shards.Add(new ShardSummary(
                final.Shard.Id, final.Shard.Project, final.Host, outcome.ToString().ToLowerInvariant(), attempts.Count,
                Math.Round(attempts.Sum(a => a.Duration.TotalSeconds), 1), results?.Passed ?? 0, results?.Failed ?? 0, results?.Skipped ?? 0,
                final.ExitCode, final.TrxPath is null ? null : Path.GetRelativePath(resultsDirectory, final.TrxPath), error,
                results?.Flaky.Count() ?? 0, final.RetriedTests?.Count, outcome == AttemptOutcome.Passed ? HowItEndedBefore(attempts) : null));

            if (results is not null && outcome != AttemptOutcome.Passed)
                failedTests.AddRange(results.Failures.Select(t => new FailedTest(final.Shard.Id, final.Host, t.Name, t.Message, t.ClassName)));
            if (results is not null)
                flakyTests.AddRange(results.Flaky.Select(t => new FlakyTest(final.Shard.Id, t.Name, t.ClassName)));
        }

        // A shard may find none of its tests, a project may not: `dotnet test` fails for it.
        foreach (var parts in plan.GroupBy(s => (s.Project, s.Framework)))
        {
            var ids = parts.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var of = shards.Where(s => ids.Contains(s.Id)).ToList();
            if (of.Count == ids.Count && of.All(s => s is { Outcome: "passed", ExitCode: ShardExecution.NoTests }))
                shards = [.. shards.Select(s => ids.Contains(s.Id) ? s with { Outcome = "failed", Error = $"no test ran in {(of.Count == 1 ? "" : $"the {of.Count} parts of ")}{s.Project}{Shard.FrameworkSuffix(parts.Key.Framework)}; {ShardExecution.NoTestsFails}" } : s)];
        }

        var success = schedule.AllPassed(plan) && shards.All(s => s.Outcome == "passed");
        return new RunSummary(runId, commit, success, success ? 0 : 1, schedule.Cancelled,
            Math.Round(duration.TotalSeconds, 1), hosts, shards, schedule.NotRun.Select(s => s.Id).ToList(), failedTests,
            resultsDirectory, flakyTests);
    }

    /// <summary>How an attempt failed that names no failed test, or null: those that do are listed as flaky.</summary>
    private static string? HowItEndedBefore(IReadOnlyList<ShardAttempt> attempts)
    {
        foreach (var a in attempts.SkipLast(1))
        {
            if (a.Outcome == AttemptOutcome.TimedOut)
                return $"timed out after {a.Duration.TotalSeconds:0} s on {a.Host}";
            if (a.Outcome != AttemptOutcome.Failed || a.CannotRunHere || a.TrxPath is not null && File.Exists(a.TrxPath) && Unreadable(a) is null && Trx.Load(a.TrxPath).Failed > 0)
                continue;
            var line = Lines(a.Output).FirstOrDefault(l => Trx.AbortedMarker().IsMatch(l))?.Trim() ?? $"exit code {a.ExitCode?.ToString() ?? "?"} without a failed test";
            return $"{(line.Length > 200 ? line[..200] + "…" : line)} (on {a.Host})";
        }
        return null;
    }

    private static string? Unreadable(ShardAttempt a)
    {
        if (a.TrxPath is null || !File.Exists(a.TrxPath))
            return null;
        try { Trx.Load(a.TrxPath); return null; }
        catch (Exception ex) { return $"unreadable TRX: {ex.Message}"; }
    }

    /// <summary>
    /// Why a shard that is said to have passed cannot count as passed, or null: the results of an attempt it rests on are not here
    /// or cannot be read (the last one, and for a retry of the failed tests also the one before that ran them all), or a test failed
    /// and no later attempt passed it (one whose name changes with every run: the retry ran its method, perhaps not that case).
    /// </summary>
    private static string? Unproven(IReadOnlyList<ShardAttempt> attempts, ShardResults? results)
    {
        if (attempts[^1].Outcome != AttemptOutcome.Passed)
            return null;
        var whole = attempts.LastOrDefault(a => a.RetriedTests is null && a.Outcome is AttemptOutcome.Passed or AttemptOutcome.Failed);
        foreach (var a in new[] { whole, attempts[^1] }.OfType<ShardAttempt>().Distinct())
        {
            if (a.TrxPath is null || !File.Exists(a.TrxPath))
                return $"attempt {a.Attempt} ended on {a.Host}, but its results are not here, so nobody knows which tests ran";
            if (Unreadable(a) is { } why)
                return $"attempt {a.Attempt} ended on {a.Host}, but its results cannot be read: {why}";
        }
        return results is { Failed: > 0 and var n } ? $"{Scheduler.Plural(n, "test")} failed, and the retry passed without a test of the same name" : null;
    }

    /// <summary>
    /// The shard's per-test results over its attempts (oldest first), or null when no attempt left a readable TRX.
    /// </summary>
    public static ShardResults? MergedResults(IEnumerable<ShardAttempt> attemptsOfOneShard)
    {
        var reports = new List<TrxReport>();
        foreach (var a in attemptsOfOneShard.OrderBy(a => a.Attempt))
        {
            if (a.TrxPath is null || !File.Exists(a.TrxPath))
                continue;
            try { reports.Add(Trx.Load(a.TrxPath)); }
            catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { }
        }
        return reports.Count == 0 ? null : ShardResults.Merge(reports);
    }

    /// <summary>
    /// Builds class-timings.json in the planner's cache format:
    /// <c>{"version":1,"projects":{"&lt;csproj stem&gt;":{"&lt;FQ class&gt;":seconds}}}</c>, from each shard's
    /// per-test results merged over its attempts (a test a partial retry did not rerun keeps its first duration).
    /// A class none of whose tests ran is not in it, so no shard ever names it: a filter that selects nothing but NUnit's
    /// <c>[Explicit]</c> tests runs them, and <c>dotnet test</c> never does. It stays in the shard that takes everything else.
    /// </summary>
    public static ClassTimings ClassTimingsFrom(IReadOnlyList<Shard> plan, ScheduleResult schedule)
    {
        var projects = new SortedDictionary<string, SortedDictionary<string, double>>(StringComparer.Ordinal);
        foreach (var final in schedule.FinalAttempts(plan))
        {
            var attempts = schedule.Attempts.Where(a => a.Shard.Id == final.Shard.Id).ToList();
            // A full retry repeats every test: time the shard by that attempt alone.
            var lastFull = attempts.LastOrDefault(a => a.RetriedTests is null && a.TrxPath is not null && File.Exists(a.TrxPath));
            if (MergedResults(attempts.Where(a => lastFull is null || a.Attempt >= lastFull.Attempt)) is not { } results)
                continue;

            var stem = final.Shard.ProjectStem;
            if (!projects.TryGetValue(stem, out var classes))
                projects[stem] = classes = new SortedDictionary<string, double>(StringComparer.Ordinal);
            var ran = results.Tests.Select(t => t.Final).Where(t => t.Outcome == "Passed" || TrxReport.IsFailure(t.Outcome)).Select(t => t.ClassName).ToHashSet(StringComparer.Ordinal);
            foreach (var t in results.Tests.Select(t => t.Final).Where(t => t.ClassName is not null && ran.Contains(t.ClassName)))
                classes[t.ClassName!] = classes.GetValueOrDefault(t.ClassName!) + t.Duration.TotalSeconds;
        }

        foreach (var classes in projects.Values)
            foreach (var key in classes.Keys.ToList())
                classes[key] = Math.Round(classes[key], 3);
        return new ClassTimings(1, projects);
    }

    /// <summary>
    /// A plan that runs again only what did not pass: the failed tests of each failed shard (by fully qualified name), and
    /// whole shards that crashed, timed out or never ran. Null when everything passed.
    /// </summary>
    public static TestPlan? RerunPlan(TestPlan plan, ScheduleResult schedule, bool failedTestsOnly = true)
    {
        var shards = new List<Shard>();
        var finals = schedule.FinalAttempts(plan.Shards).ToDictionary(a => a.Shard.Id, StringComparer.Ordinal);
        foreach (var shard in plan.Shards)
        {
            if (!finals.TryGetValue(shard.Id, out var final))
            {
                shards.Add(shard);
                continue;
            }
            if (final.Outcome == AttemptOutcome.Passed)
            {
                var attempts = schedule.Attempts.Where(a => a.Shard.Id == shard.Id).ToList();
                if (Unproven(attempts, MergedResults(attempts)) is not null)
                    shards.Add(shard);
                continue;
            }
            // As for a partial retry: only when the last attempt failed cleanly (not aborted, a readable TRX naming its
            // failures); after a crash the tests that never ran would be left out.
            var failed = failedTestsOnly ? Retry.FailedTests(final) : null;
            shards.Add(failed is { Count: > 0 }
                ? shard with { Id = shard.Id + "-failed", Filter = Retry.Filter(failed), EstimatedSeconds = null }
                : shard);
        }
        return shards.Count == 0 ? null : plan with { Shards = shards };
    }

    public static void PrintTable(RunSummary s, TextWriter w)
    {
        static string Words(string outcome) => outcome switch { "hostlost" => "machine lost", "timedout" => "timed out", _ => outcome };
        var rows = s.Shards.Select(x => new[]
        {
            x.Id, x.Host, $"{x.DurationSeconds:0}s", x.Passed.ToString(), x.Failed.ToString(),
            x.Attempts <= 1 ? Words(x.Outcome)
                : x.RetriedTests is { } n ? $"{Words(x.Outcome)} (attempt {x.Attempts}: retried {Scheduler.Plural(n, "failed test")})"
                : $"{Words(x.Outcome)} (attempt {x.Attempts}: retried the whole shard)",
            x.Flaky == 0 ? "" : x.Flaky.ToString(),
        }).ToList();
        WriteTable(w, ["SHARD", "MACHINE", "DURATION", "PASSED", "FAILED", "RESULT", "FLAKY"], rows);

        foreach (var id in s.NotRun)
            w.WriteLine($"not run: {id}");

        if (s.FailedTests.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("Failed tests:");
            foreach (var (t, i) in s.FailedTests.Select((t, i) => (t, i)))
            {
                w.WriteLine($"  {t.FullName}  [{t.Shard} on {t.Host}]");
                // Enough to see what went wrong; flock ui and the TRX files have all of it.
                if (i < 50)
                    foreach (var line in Lines(t.Message).Take(6))
                        w.WriteLine($"      {(line.Length > 200 ? line[..200] + "…" : line)}");
            }
        }

        if (s.FlakyTests is { Count: > 0 } flaky)
        {
            w.WriteLine();
            w.WriteLine("Flaky tests (failed, then passed on retry; counted as passed):");
            foreach (var t in flaky)
                w.WriteLine($"  {t.FullName}  [{t.Shard}]");
        }

        var secondTry = s.Shards.Where(x => x.RetriedAfter is not null).ToList();
        if (secondTry.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("Passed only on the second try, as a whole (dotnet test would have failed; counted as passed):");
            foreach (var x in secondTry)
                w.WriteLine($"  {x.Id}: {x.RetriedAfter}");
        }

        // Shards that failed for one reason (a project that does not build, a missing runtime) say it once.
        foreach (var g in s.Shards.Where(x => x.Error is not null and not "cancelled").GroupBy(x => (x.Host, x.Error)))
        {
            w.WriteLine();
            w.WriteLine($"{string.Join(", ", g.Select(x => x.Id))} on {g.Key.Host}:");
            foreach (var line in g.Key.Error!.Split('\n').TakeLast(30))
                w.WriteLine($"  {line.TrimEnd()}");
        }

        w.WriteLine();
        var verdict = s.Cancelled ? "CANCELLED" : s.Success ? "PASSED" : "FAILED";
        var flakyCount = s.Shards.Sum(x => x.Flaky);
        // "894 passed, 0 failed" alone would not say why the run is red.
        var unfinished = s.Success || s.Cancelled ? 0 : s.NotRun.Count + s.Shards.Count(x => x.Outcome != "passed" && x.Failed == 0);
        w.WriteLine($"{verdict}: {(unfinished > 0 ? $"{Scheduler.Plural(unfinished, "shard")} did not run to the end; " : "")}{s.Shards.Sum(x => x.Passed)} passed{Notes(flakyCount, secondTry.Count)}, {s.Shards.Sum(x => x.Failed)} failed, " +
                    $"{s.Shards.Sum(x => x.Skipped)} skipped in {s.DurationSeconds:0}s (run {s.RunId}, results in {s.ResultsDirectory})");
    }

    private static string Notes(int flaky, int shards)
    {
        string[] notes = [.. flaky > 0 ? [$"{flaky} flaky"] : Array.Empty<string>(), .. shards > 0 ? [$"{Scheduler.Plural(shards, "shard")} only on the second try"] : Array.Empty<string>()];
        return notes.Length == 0 ? "" : $" ({string.Join(", ", notes)})";
    }

    private static IEnumerable<string> Lines(string? message) =>
        (message ?? "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0);

    public static void WriteTable(TextWriter w, IReadOnlyList<string> header, IReadOnlyList<string[]> rows)
    {
        var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        w.WriteLine(string.Join("  ", header.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
        foreach (var r in rows)
            w.WriteLine(string.Join("  ", r.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
    }
}

public sealed record ClassTimings(int Version, IReadOnlyDictionary<string, SortedDictionary<string, double>> Projects);
