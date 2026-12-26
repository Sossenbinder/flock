namespace Flock;

/// <summary>One failed test of a run, for the failures panel at the top of the run view.</summary>
public sealed record FailedTestView(
    string Shard,
    int Attempt,
    string? Host,
    string Name,
    string? ClassName,
    string? FullyQualifiedName,
    string Outcome,
    double DurationSeconds,
    string? Message,
    string? StackTrace,
    string? Command);

/// <summary>A shard whose latest attempt failed without naming failed tests (crash, timeout, build of the test host).</summary>
public sealed record FailedShardView(string Shard, int Attempt, string? Host, string Outcome, int? ExitCode, string? Error, string? TrxError);

/// <param name="Retrying">Shards whose failed attempt is being retried: their tests may still pass.</param>
/// <param name="RerunCommand">
/// Runs again only what failed (<c>flock test --plan …/rerun.json</c>); there once the run finished with failures.
/// </param>
public sealed record RunFailuresView(
    IReadOnlyList<FailedTestView> Tests,
    IReadOnlyList<FailedShardView> Shards,
    IReadOnlyList<string> Retrying,
    string? RerunCommand,
    string? RerunPlan);

public static class RunFailures
{
    /// <summary>
    /// The failed tests of each shard's latest finished attempt (from its TRX), the shards that failed without a TRX
    /// naming tests, and the rerun command. Null when there is no such run.
    /// </summary>
    public static RunFailuresView? Read(RunStore store, string runId)
    {
        if (store.ReadMeta(runId) is not { } meta)
            return null;
        var events = EventFileReader.ReadAll(store.EventsPath(runId));
        var started = events.FirstOrDefault(e => e.Type == EventTypes.RunStarted);
        var projects = (started?.Shards ?? []).ToDictionary(s => s.Id, s => s, StringComparer.Ordinal);
        var repo = started?.Repo ?? meta.Repo;
        var globalJson = Path.Combine(repo, "global.json");
        var testingPlatform = File.Exists(globalJson) && TestingPlatform.Selected(File.ReadAllText(globalJson));

        var last = new Dictionary<string, RunEvent>(StringComparer.Ordinal);
        var retriedTo = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (e.Shard is null)
                continue;
            if (e.Type is EventTypes.ShardFinished or EventTypes.ShardTimedOut && e.Outcome != "hostLost"
                && (!last.TryGetValue(e.Shard, out var prev) || (e.Attempt ?? 1) >= (prev.Attempt ?? 1)))
                last[e.Shard] = e;
            else if (e.Type == EventTypes.ShardRetried)
                retriedTo[e.Shard] = Math.Max(retriedTo.GetValueOrDefault(e.Shard), e.Attempt ?? 2);
        }
        var runOver = events.Any(e => e.Type == EventTypes.RunFinished) || RunStore.EffectiveState(meta) != RunStates.Running;

        var tests = new List<FailedTestView>();
        var shards = new List<FailedShardView>();
        var retrying = new List<string>();
        foreach (var (shard, e) in last.OrderBy(kv => kv.Value.Ts))
        {
            if (e.Outcome is "passed" or "cancelled")
                continue;
            var attempt = e.Attempt ?? 1;
            if (!runOver && retriedTo.GetValueOrDefault(shard) > attempt)
                retrying.Add(shard);

            string? trxError = null;
            var found = 0;
            if (e.Trx is null || !File.Exists(e.Trx))
                trxError = "no TRX file for this attempt";
            else
            {
                try
                {
                    var report = Trx.Load(e.Trx);
                    foreach (var t in report.Failures)
                    {
                        found++;
                        tests.Add(new FailedTestView(shard, attempt, e.Host, t.Name, t.ClassName, t.FullyQualifiedName, t.Outcome,
                            Math.Round(t.Duration.TotalSeconds, 3), t.Message, t.StackTrace,
                            projects.TryGetValue(shard, out var project) && t.FullyQualifiedName is { } fqn ? DotnetTestCommand(repo, project.Project, fqn, project.Framework, testingPlatform ? report.Adapter ?? "" : null) : null));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException)
                {
                    trxError = $"unreadable TRX: {ex.Message}";
                }
            }
            if (found == 0)
                shards.Add(new FailedShardView(shard, attempt, e.Host, e.Outcome ?? "failed", e.ExitCode, e.Error, trxError));
        }

        string? rerunPlan = null, rerunCommand = null;
        if (started?.ResultsDir is { } dir && Path.Combine(dir, "rerun.json") is var plan && File.Exists(plan))
        {
            rerunPlan = plan;
            var relative = Path.GetRelativePath(repo, plan);
            rerunCommand = $"cd {UiActions.ShellQuote(repo)} && flock test --plan {UiActions.ShellQuote(relative.StartsWith("..", StringComparison.Ordinal) ? plan : relative)}";
        }
        return new RunFailuresView(tests, shards, retrying, rerunCommand, rerunPlan);
    }

    /// <summary>
    /// <c>dotnet test</c> of one test, in its repository. The filter matches the fully qualified name exactly (all cases
    /// of a theory share it); characters the filter syntax treats specially are escaped.
    /// </summary>
    /// <param name="testingPlatformAdapter">Set when the repository uses Microsoft.Testing.Platform: the TRX's adapter name, which tells the filter option to use.</param>
    public static string DotnetTestCommand(string repo, string project, string fullyQualifiedName, string? framework = null, string? testingPlatformAdapter = null)
    {
        var escaped = string.Concat(fullyQualifiedName.Select(c => c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~' ? "\\" + c : c.ToString()));
        var target = UiActions.ShellQuote(project) + (framework is null ? "" : $" -f {UiActions.ShellQuote(framework)}");
        var filter = testingPlatformAdapter is null ? $"--filter {UiActions.ShellQuote("FullyQualifiedName=" + escaped)}"
            : testingPlatformAdapter.Contains("xunit.v3", StringComparison.OrdinalIgnoreCase) ? $"--filter-method {UiActions.ShellQuote(fullyQualifiedName)}"
            : testingPlatformAdapter.Contains("TUnit", StringComparison.Ordinal) ? $"--treenode-filter {UiActions.ShellQuote(TestingPlatform.TUnitFilter("FullyQualifiedName=" + escaped) ?? "/*/*/*/*")}"
            : $"--filter {UiActions.ShellQuote("FullyQualifiedName=" + escaped)}";
        return $"cd {UiActions.ShellQuote(repo)} && dotnet test {(testingPlatformAdapter is null ? "" : "--project ")}{target} {filter}";
    }
}
