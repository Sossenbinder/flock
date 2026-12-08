using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace Flock;

public sealed record TestCaseResult(string Name, string? ClassName, string Outcome, TimeSpan Duration, string? Message, string? StackTrace = null);

public sealed record TrxReport(IReadOnlyList<TestCaseResult> Tests)
{
    public int Passed => Tests.Count(t => t.Outcome == "Passed");
    public int Failed => Tests.Count(t => IsFailure(t.Outcome));
    public int Skipped => Tests.Count - Passed - Failed;

    public IEnumerable<TestCaseResult> Failures => Tests.Where(t => IsFailure(t.Outcome));

    public static bool IsFailure(string outcome) =>
        outcome is "Failed" or "Error" or "Timeout" or "Aborted";
}

/// <summary>Reads VSTest TRX files (<c>--logger trx</c>).</summary>
public static class Trx
{
    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    public static TrxReport Load(string path) => Parse(File.ReadAllText(path));

    public static TrxReport Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new FormatException("TRX has no root element");
        var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : Ns;

        var classes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var test in root.Descendants(ns + "UnitTest"))
        {
            var id = (string?)test.Attribute("id");
            var className = (string?)test.Element(ns + "TestMethod")?.Attribute("className");
            if (id is not null && className is not null)
                classes[id] = NormalizeClassName(className);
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
            var className = testId is not null && classes.TryGetValue(testId, out var c) ? c : null;
            var errorInfo = r.Element(ns + "Output")?.Element(ns + "ErrorInfo");
            var message = errorInfo?.Element(ns + "Message")?.Value;
            var stack = errorInfo?.Element(ns + "StackTrace")?.Value;
            tests.Add(new TestCaseResult(name, className, outcome, duration, message?.Trim(), string.IsNullOrWhiteSpace(stack) ? null : stack.TrimEnd()));
        }

        return new TrxReport(tests);
    }

    // Some adapters write "Namespace.Class, Assembly, Version=..."; keep the type name only.
    private static string NormalizeClassName(string className)
    {
        var comma = className.IndexOf(',');
        return (comma >= 0 ? className[..comma] : className).Trim();
    }
}

// ------------------------------------------------------------------ summary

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
    string? Error);

public sealed record FailedTest(string Shard, string Host, string Name, string? Message);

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
    string ResultsDirectory);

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
        foreach (var final in schedule.FinalAttempts(plan))
        {
            var attempts = schedule.Attempts.Count(a => a.Shard.Id == final.Shard.Id);
            TrxReport? report = null;
            string? error = null;
            if (final.TrxPath is not null && File.Exists(final.TrxPath))
            {
                try { report = Trx.Load(final.TrxPath); }
                catch (Exception ex) { error = $"unreadable TRX: {ex.Message}"; }
            }

            if (final.Outcome == AttemptOutcome.Cancelled)
                error ??= "cancelled";
            else if (final.Outcome != AttemptOutcome.Passed && (report is null || report.Failed == 0))
                error ??= string.IsNullOrWhiteSpace(final.Output) ? $"exit code {final.ExitCode?.ToString() ?? "?"}, no failed tests reported" : final.Output.Trim();

            shards.Add(new ShardSummary(
                final.Shard.Id, final.Shard.Project, final.Host, final.Outcome.ToString().ToLowerInvariant(), attempts,
                Math.Round(final.Duration.TotalSeconds, 1), report?.Passed ?? 0, report?.Failed ?? 0, report?.Skipped ?? 0,
                final.ExitCode, final.TrxPath is null ? null : Path.GetRelativePath(resultsDirectory, final.TrxPath), error));

            if (report is not null && final.Outcome != AttemptOutcome.Passed)
                failedTests.AddRange(report.Failures.Select(t => new FailedTest(final.Shard.Id, final.Host, t.Name, t.Message)));
        }

        var success = schedule.AllPassed(plan);
        return new RunSummary(runId, commit, success, success ? 0 : 1, schedule.Cancelled,
            Math.Round(duration.TotalSeconds, 1), hosts, shards, schedule.NotRun.Select(s => s.Id).ToList(), failedTests,
            resultsDirectory);
    }

    /// <summary>
    /// Builds class-timings.json in the planner's cache format:
    /// <c>{"version":1,"projects":{"&lt;csproj stem&gt;":{"&lt;FQ class&gt;":seconds}}}</c>, from each shard's final TRX.
    /// </summary>
    public static ClassTimings ClassTimingsFrom(IReadOnlyList<Shard> plan, ScheduleResult schedule)
    {
        var projects = new SortedDictionary<string, SortedDictionary<string, double>>(StringComparer.Ordinal);
        foreach (var final in schedule.FinalAttempts(plan))
        {
            if (final.TrxPath is null || !File.Exists(final.TrxPath))
                continue;
            TrxReport report;
            try { report = Trx.Load(final.TrxPath); }
            catch { continue; }

            var stem = final.Shard.ProjectStem;
            if (!projects.TryGetValue(stem, out var classes))
                projects[stem] = classes = new SortedDictionary<string, double>(StringComparer.Ordinal);
            foreach (var t in report.Tests.Where(t => t.ClassName is not null))
                classes[t.ClassName!] = classes.GetValueOrDefault(t.ClassName!) + t.Duration.TotalSeconds;
        }

        foreach (var classes in projects.Values)
            foreach (var key in classes.Keys.ToList())
                classes[key] = Math.Round(classes[key], 3);
        return new ClassTimings(1, projects);
    }

    public static void PrintTable(RunSummary s, TextWriter w)
    {
        var rows = s.Shards.Select(x => new[]
        {
            x.Id, x.Host, $"{x.DurationSeconds:0}s", x.Passed.ToString(), x.Failed.ToString(),
            x.Attempts > 1 ? $"{x.Outcome} (attempt {x.Attempts})" : x.Outcome,
        }).ToList();
        WriteTable(w, ["SHARD", "HOST", "DURATION", "PASSED", "FAILED", "RESULT"], rows);

        foreach (var id in s.NotRun)
            w.WriteLine($"not run: {id}");

        if (s.FailedTests.Count > 0)
        {
            w.WriteLine();
            w.WriteLine("Failed tests:");
            foreach (var t in s.FailedTests)
                w.WriteLine($"  {t.Name}  [{t.Shard} on {t.Host}]");
        }

        foreach (var x in s.Shards.Where(x => x.Error is not null))
        {
            w.WriteLine();
            w.WriteLine($"{x.Id} on {x.Host}:");
            foreach (var line in x.Error!.Split('\n').TakeLast(30))
                w.WriteLine($"  {line.TrimEnd()}");
        }

        w.WriteLine();
        var verdict = s.Cancelled ? "CANCELLED" : s.Success ? "PASSED" : "FAILED";
        w.WriteLine($"{verdict}: {s.Shards.Sum(x => x.Passed)} passed, {s.Shards.Sum(x => x.Failed)} failed, " +
                    $"{s.Shards.Sum(x => x.Skipped)} skipped in {s.DurationSeconds:0}s (run {s.RunId}, results in {s.ResultsDirectory})");
    }

    public static void WriteTable(TextWriter w, IReadOnlyList<string> header, IReadOnlyList<string[]> rows)
    {
        var widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
        w.WriteLine(string.Join("  ", header.Select((h, i) => h.PadRight(widths[i]))).TrimEnd());
        foreach (var r in rows)
            w.WriteLine(string.Join("  ", r.Select((c, i) => c.PadRight(widths[i]))).TrimEnd());
    }
}

public sealed record ClassTimings(int Version, IReadOnlyDictionary<string, SortedDictionary<string, double>> Projects);
