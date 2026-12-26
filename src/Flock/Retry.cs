namespace Flock;

/// <summary>
/// Partial retries: when an attempt failed cleanly (its TRX lists the failed tests and the run was not aborted), the
/// retry runs only those tests instead of the whole shard.
/// </summary>
public static class Retry
{
    /// <summary>
    /// The tests to retry after <paramref name="attempt"/>, as fully qualified names, or null for a full-shard retry:
    /// when the attempt timed out or crashed, its TRX is missing, unreadable or lists no failed test, or a failed
    /// test has no fully qualified name in the TRX.
    /// </summary>
    public static IReadOnlyList<string>? FailedTests(ShardAttempt attempt)
    {
        if (attempt.Outcome != AttemptOutcome.Failed || attempt.TrxPath is null || !File.Exists(attempt.TrxPath))
            return null;
        if (attempt.Output is { } output && Trx.AbortedMarker().IsMatch(output))
            return null;
        // 1: VSTest's failed tests. 2: Microsoft.Testing.Platform's. Anything else ended early (a crash, an abort, a signal).
        if (attempt.ExitCode is not (null or 1 or 2))
            return null;

        TrxReport report;
        try { report = Trx.Load(attempt.TrxPath); }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return null; }

        var failures = report.Failures.ToList();
        if (report.Aborted || failures.Count == 0 || failures.Any(t => t.FullyQualifiedName is null))
            return null;
        return failures.Select(t => t.FullyQualifiedName!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A VSTest filter that selects exactly these tests: <c>FullyQualifiedName=a|FullyQualifiedName=b</c>. It
    /// travels in the runsettings file like every shard filter, so its length does not matter.
    /// </summary>
    public static string Filter(IReadOnlyList<string> fullyQualifiedNames)
    {
        ArgumentOutOfRangeException.ThrowIfZero(fullyQualifiedNames.Count);
        return string.Join('|', fullyQualifiedNames.Select(n => $"FullyQualifiedName={Escape(n)}"));
    }

    /// <summary>
    /// Escapes the characters VSTest's filter syntax gives a meaning to (<c>\ ( ) &amp; | = ! ~</c>) with a backslash,
    /// as <c>FilterHelper.Escape</c> in Microsoft.TestPlatform does. Nested classes (<c>Outer+Inner</c>), generic
    /// arity (<c>Base`1</c>) and NUnit-style argument lists (<c>Case(1,"a")</c>) pass through otherwise unchanged.
    /// </summary>
    public static string Escape(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// For a partial retry that exited 0: null when every retried test ran, otherwise why the retry cannot count as
    /// passed (no TRX, or a test the filter did not select, which would otherwise pass silently).
    /// </summary>
    public static string? CheckCoverage(string? trxPath, IReadOnlyList<string> tests)
    {
        if (trxPath is null || !File.Exists(trxPath))
            return "the partial retry wrote no TRX";
        TrxReport report;
        try { report = Trx.Load(trxPath); }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException)
        {
            return $"the partial retry's TRX is unreadable: {ex.Message}";
        }

        var ran = report.Tests.Select(t => t.FullyQualifiedName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var missing = tests.Where(t => !ran.Contains(t)).ToList();
        return missing.Count == 0
            ? null
            : $"the partial retry did not run {missing.Count} of the {tests.Count} retried tests: {string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? ", …" : "")}";
    }
}

/// <summary>One test case of a shard, after all of the shard's attempts.</summary>
/// <param name="Final">
/// The result that counts: the latest passing one if any attempt passed, otherwise the latest one.
/// </param>
/// <param name="Flaky">It failed in one attempt and passed in another.</param>
public sealed record MergedTest(TestCaseResult Final, bool Flaky);

/// <summary>The per-test results of one shard, merged over its attempts (a partial retry reruns only some tests).</summary>
public sealed record ShardResults(IReadOnlyList<MergedTest> Tests)
{
    public int Passed => Tests.Count(t => t.Final.Outcome == "Passed");
    public int Failed => Tests.Count(t => TrxReport.IsFailure(t.Final.Outcome));
    public int Skipped => Tests.Count - Passed - Failed;
    public IEnumerable<TestCaseResult> Failures => Tests.Where(t => TrxReport.IsFailure(t.Final.Outcome)).Select(t => t.Final);
    public IEnumerable<TestCaseResult> Flaky => Tests.Where(t => t.Flaky).Select(t => t.Final);

    /// <summary>Merges the TRX reports of one shard's attempts, oldest first. A test counts as passed if any attempt passed it.</summary>
    public static ShardResults Merge(IEnumerable<TrxReport> attemptsOldestFirst)
    {
        var order = new List<string>();
        var latest = new Dictionary<string, TestCaseResult>(StringComparer.Ordinal);
        var passed = new Dictionary<string, TestCaseResult>(StringComparer.Ordinal);
        var failedOnce = new HashSet<string>(StringComparer.Ordinal);
        foreach (var report in attemptsOldestFirst)
        {
            foreach (var t in report.Tests)
            {
                if (!latest.ContainsKey(t.Key))
                    order.Add(t.Key);
                latest[t.Key] = t;
                if (t.Outcome == "Passed")
                    passed[t.Key] = t;
                else if (TrxReport.IsFailure(t.Outcome))
                    failedOnce.Add(t.Key);
            }
        }

        return new ShardResults(order.Select(k =>
        {
            var hasPass = passed.TryGetValue(k, out var p);
            return new MergedTest(hasPass ? p! : latest[k], hasPass && failedOnce.Contains(k));
        }).ToList());
    }
}
