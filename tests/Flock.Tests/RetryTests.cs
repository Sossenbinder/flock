using System.Security;

namespace Flock.Tests;

/// <summary>Writes small TRX files the way VSTest's TRX logger lays them out.</summary>
internal static class TrxFile
{
    public sealed record Case(string Class, string Method, string Outcome, string? Args = null, double Seconds = 1)
    {
        public string Display => $"{Class}.{Method}{(Args is null ? "" : $"({Args})")}";
        public string Fqn => $"{Class}.{Method}";
    }

    public static Case Pass(string cls, string method, string? args = null, double seconds = 1) => new(cls, method, "Passed", args, seconds);
    public static Case Fail(string cls, string method, string? args = null, double seconds = 1) => new(cls, method, "Failed", args, seconds);

    public static string Write(string path, IEnumerable<Case> cases, string? runInfo = null, string summaryOutcome = "Completed", int errors = 0)
    {
        var list = cases.ToList();
        static string X(string s) => SecurityElement.Escape(s);
        var results = list.Select((c, i) => $"""
            <UnitTestResult executionId="e{i}" testId="00000000-0000-0000-0000-{i:D12}" testName="{X(c.Display)}" duration="{TimeSpan.FromSeconds(c.Seconds):c}" outcome="{c.Outcome}">
              {(c.Outcome == "Failed" ? "<Output><ErrorInfo><Message>boom</Message></ErrorInfo></Output>" : "")}
            </UnitTestResult>
            """);
        var definitions = list.Select((c, i) => $"""
            <UnitTest name="{X(c.Display)}" id="00000000-0000-0000-0000-{i:D12}">
              <TestMethod adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="{X(c.Class)}" name="{X(c.Method)}" />
            </UnitTest>
            """);
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>{string.Join("\n", results)}</Results>
              <TestDefinitions>{string.Join("\n", definitions)}</TestDefinitions>
              <ResultSummary outcome="{summaryOutcome}">
                <Counters total="{list.Count}" error="{errors}" aborted="0" />
                {(runInfo is null ? "" : $"<RunInfos><RunInfo outcome=\"Error\"><Text>{X(runInfo)}</Text></RunInfo></RunInfos>")}
              </ResultSummary>
            </TestRun>
            """;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, xml);
        return path;
    }
}

public sealed class RetryFilterTests
{
    [Theory]
    [InlineData("A.B.C", "A.B.C")]
    [InlineData("Ns.Outer+Inner.Method", "Ns.Outer+Inner.Method")]
    [InlineData("Ns.Base`1.Method", "Ns.Base`1.Method")]
    [InlineData("Ns.C.Case(1,\"a|b=c\")", "Ns.C.Case\\(1,\"a\\|b\\=c\"\\)")]
    [InlineData("Ns.C.M(x: \"(x)&!~\\\\\")", "Ns.C.M\\(x: \"\\(x\\)\\&\\!\\~\\\\\\\\\"\\)")]
    public void Escapes_the_filter_operators_and_nothing_else(string name, string expected) =>
        Assert.Equal(expected, Retry.Escape(name));

    [Theory]
    [InlineData("a/xunit.runner.json", """{ "stopOnFail": true }""", true)]
    [InlineData("a/xunit.runner.json", """{ "stopOnFail": false }""", false)]
    [InlineData("t.runsettings", "<RunSettings><NUnit><StopOnError> true</StopOnError></NUnit></RunSettings>", true)]
    [InlineData("Directory.Build.props", "<Project><PropertyGroup><TestingPlatformCommandLineArguments>--maximum-failed-tests 1</TestingPlatformCommandLineArguments></PropertyGroup></Project>", true)]
    [InlineData("a/a.csproj", "<Project><PropertyGroup><TestingPlatformCommandLineArguments>--stop-on-fail on</TestingPlatformCommandLineArguments></PropertyGroup></Project>", true)]
    [InlineData("tests.settings.xml", "<RunSettings><NUnit><StopOnError>true</StopOnError></NUnit></RunSettings>", true)]
    [InlineData("a.runsettings", "<RunSettings><NUnit><StopOnError>\n  true\n</StopOnError></NUnit></RunSettings>", true)]
    [InlineData("a/Main.cs", "return await TestApplication.RunAsync([.. args, \"--stop-on-fail\", \"on\"]);", true)]
    [InlineData("README.md", "stopOnFail: true, --fail-fast", false)]
    public async Task Where_a_framework_stops_at_the_first_failure_the_whole_shard_runs_again(string file, string text, bool stops)
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Combine(file))!);
        await File.WriteAllTextAsync(repo.Combine(file), text, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(repo.Combine(".gitattributes"), "*.json -diff\n*.xml binary\n", TestContext.Current.CancellationToken);
        Assert.Equal(stops, await Retry.StopsEarlyAsync(repo.Path, (await Snapshot.CreateAsync(repo.Path, TestContext.Current.CancellationToken)).Commit, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Filter_selects_each_name_exactly()
    {
        Assert.Equal("FullyQualifiedName=Ns.A.X|FullyQualifiedName=Ns.Outer+Inner.Y\\(1\\)",
            Retry.Filter(["Ns.A.X", "Ns.Outer+Inner.Y(1)"]));
    }

    [Fact]
    public void Trx_gives_each_case_the_fully_qualified_name_of_its_method()
    {
        var report = Trx.Load(TestPaths.TestData("sample.trx"));

        var cases = report.Tests.Where(t => t.Name.StartsWith("Shop.Tests.Auth.LoginTests.Logs_in(")).ToList();
        Assert.Equal(2, cases.Count);
        Assert.All(cases, t => Assert.Equal("Shop.Tests.Auth.LoginTests.Logs_in", t.FullyQualifiedName));
        Assert.NotEqual(cases[0].Key, cases[1].Key);
        Assert.False(report.Aborted);
    }
}

public sealed class RetrySelectionTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly Shard Shard = new("s", "src/A/A.csproj", "Category!=Slow", 10);

    public void Dispose() => _dir.Dispose();

    private ShardAttempt Failed(string? trx, string? output = "exit 1", AttemptOutcome outcome = AttemptOutcome.Failed) =>
        new(Shard, "local", 1, outcome, TimeSpan.FromSeconds(3), 1, trx, output);

    [Fact]
    public void Failed_cases_of_a_theory_nested_and_generic_tests_become_their_method_names()
    {
        var trx = TrxFile.Write(_dir.Combine("a.trx"), [
            TrxFile.Fail("Ns.Theories", "Case", "x: 1"),
            TrxFile.Fail("Ns.Theories", "Case", "x: 2"),
            TrxFile.Pass("Ns.Theories", "Case", "x: 3"),
            TrxFile.Fail("Ns.Outer+Inner", "Nested"),
            TrxFile.Fail("Ns.Generic", "Method", "value: \"s\""),
            TrxFile.Pass("Ns.Plain", "Passes"),
        ]);

        Assert.Equal(["Ns.Generic.Method", "Ns.Outer+Inner.Nested", "Ns.Theories.Case"], Retry.FailedTests(Failed(trx)));
    }

    [Fact]
    public void Whole_shard_is_retried_when_the_trx_cannot_say_what_failed()
    {
        var clean = TrxFile.Write(_dir.Combine("clean.trx"), [TrxFile.Fail("Ns.A", "X")]);
        Assert.NotNull(Retry.FailedTests(Failed(clean)));

        // No TRX, an unreadable one, or one without failures (crash before any result, build error).
        Assert.Null(Retry.FailedTests(Failed(null)));
        Assert.Null(Retry.FailedTests(Failed(_dir.Combine("missing.trx"))));
        File.WriteAllText(_dir.Combine("bad.trx"), "<TestRun><Results>");
        Assert.Null(Retry.FailedTests(Failed(_dir.Combine("bad.trx"))));
        Assert.Null(Retry.FailedTests(Failed(TrxFile.Write(_dir.Combine("none.trx"), [TrxFile.Pass("Ns.A", "X")]))));

        // Crashes: the TRX lists the failures seen so far, but later tests never ran.
        Assert.Null(Retry.FailedTests(Failed(TrxFile.Write(_dir.Combine("xunit.trx"), [TrxFile.Fail("Ns.A", "X")],
            runInfo: "[xUnit.net 00:01:00.85]     [FATAL ERROR] Xunit.Sdk.TestPipelineException"))));
        Assert.Null(Retry.FailedTests(Failed(TrxFile.Write(_dir.Combine("aborted.trx"), [TrxFile.Fail("Ns.A", "X")], summaryOutcome: "Aborted"))));
        Assert.Null(Retry.FailedTests(Failed(clean, output: "Test Run Aborted.\nThe active test run was aborted. Reason: Test host process crashed")));

        // Nobody can read how it ended.
        Assert.Null(Retry.FailedTests(Failed(clean, output: "Fehler!      : Fehler:     1, erfolgreich:     0\n" + Remote.OtherLanguage)));

        // Timed out or lost: says nothing reliable about the tests.
        Assert.Null(Retry.FailedTests(Failed(clean, outcome: AttemptOutcome.TimedOut)));
        Assert.Null(Retry.FailedTests(Failed(clean, outcome: AttemptOutcome.HostLost)));
    }

    [Theory]
    // Seen with a failed test: xUnit.net v2 and v3 on VSTest; MSTest, NUnit and TUnit on Microsoft.Testing.Platform.
    [InlineData("[xUnit.net 00:00:00.76]     Shop.Billing.Tests.RefundTests.Refund_arrives [FAIL]", false)]
    [InlineData("Exit code indicates failure: '2'. Please refer to https://aka.ms/testingplatform/exitcodes for more information.", false)]
    // The test process died: later tests never ran, so a retry of the failed ones alone could pass without them.
    [InlineData("Test host process pid: 4711 crashed.", true)]
    [InlineData("Exit code indicates failure: '1'. Please refer to https://aka.ms/testingplatform/exitcodes for more information.", true)]
    [InlineData("Der aktive Testlauf wurde abgebrochen. Grund: Der Testhostprozess ist abgestürzt.", true)]
    [InlineData("[xUnit.net 00:01:00.85]     [FATAL ERROR] Xunit.Sdk.TestPipelineException", true)]
    // It belongs to no test, so a retry of the failed tests alone would lose it.
    [InlineData("[xUnit.net 00:00:00.15]     [Test Class Cleanup Failure (Ns.B)] System.Exception", true)]
    public void A_run_that_ended_early_is_retried_whole_in_any_language(string runInfo, bool endedEarly)
    {
        var trx = TrxFile.Write(_dir.Combine("info.trx"), [TrxFile.Fail("Ns.A", "X")], runInfo: runInfo);
        Assert.Equal(endedEarly, Trx.Load(trx).Aborted);
        Assert.Equal(endedEarly, Retry.FailedTests(Failed(trx)) is null);
    }

    [Fact]
    public void What_failed_outside_a_test_is_only_counted_on_the_testing_platform_and_retried_whole_too()
    {
        var trx = TrxFile.Write(_dir.Combine("errors.trx"), [TrxFile.Fail("Ns.A", "X")], errors: 1);
        Assert.True(Trx.Load(trx).Aborted);
        Assert.Equal(1, Trx.Load(trx).Unlisted);
        Assert.Null(Retry.FailedTests(Failed(trx)));
    }

    [Fact]
    public void A_project_may_not_be_without_tests_in_its_only_shard_or_in_all()
    {
        var plan = new[] { new Shard("a", "A.csproj", "x", null), new Shard("b", "A.csproj", "y", null), new Shard("c", "C.csproj", "x", null) };
        File.WriteAllText(_dir.Combine("none.trx"), Trx.Empty);
        RunSummary Summarize(params int[] exitCodes) => Results.Summarize("r", "c", plan,
            new ScheduleResult([.. plan.Zip(exitCodes, (s, e) => new ShardAttempt(s, "local", 1, AttemptOutcome.Passed, TimeSpan.Zero, e, _dir.Combine("none.trx"), null))], [], [], false),
            TimeSpan.Zero, _dir.Path, []);
        Assert.True(Summarize(8, 0, 0).Success);
        // With a filter that finds none, say.
        Assert.False(Summarize(0, 0, 8).Success);
        Assert.StartsWith("no test ran in C.csproj; dotnet test fails", Summarize(0, 0, 8).Shards[2].Error);
        var none = Summarize(8, 8, 0);
        Assert.False(none.Success);
        Assert.Equal(1, none.ExitCode);
        Assert.Equal(["failed", "failed", "passed"], none.Shards.Select(s => s.Outcome));
        Assert.Contains("no test ran in the 2 parts of A.csproj", none.Shards[0].Error);
    }

    [Fact]
    public void A_test_that_failed_and_was_then_skipped_has_failed()
    {
        static TestCaseResult Case(string name, string outcome) => new(name, "Ns.A", outcome, TimeSpan.FromSeconds(1), outcome == "Failed" ? "boom" : null);
        var merged = ShardResults.Merge([new TrxReport([Case("X", "Failed"), Case("S", "NotExecuted")]), new TrxReport([Case("X", "NotExecuted")])]);
        Assert.Equal((0, 1, 1), (merged.Passed, merged.Failed, merged.Skipped));
        Assert.Equal("boom", Assert.Single(merged.Failures).Message);
        // Of cases that print the same name, one skipped each time is no failure.
        merged = ShardResults.Merge([new TrxReport([Case("X", "Failed"), Case("X", "NotExecuted")]), new TrxReport([Case("X", "Passed"), Case("X", "NotExecuted")])]);
        Assert.Equal((1, 0, 1, 1), (merged.Passed, merged.Failed, merged.Skipped, merged.Flaky.Count()));

        var trx = TrxFile.Write(_dir.Combine("skipped.trx"), [new TrxFile.Case("Ns.A", "X", "NotExecuted")]);
        Assert.Equal("failed, and the retry skipped instead of passing: Ns.A.X", Retry.CheckCoverage(trx, ["Ns.A.X"]));
    }

    [Theory]
    [InlineData("Shop.Tests.CartTests, Shop.Tests, Version=1.0.0.0", "Shop.Tests.CartTests")]
    [InlineData("""Shop("en",1)""", """Shop("en",1)""")]
    [InlineData("""Shop("a)\",b",1), Tests""", """Shop("a)\",b",1)""")]
    [InlineData("Box`1[[System.Int32, mscorlib]], Tests", "Box`1[[System.Int32, mscorlib]]")]
    public void A_class_name_keeps_the_commas_of_its_arguments(string written, string expected) =>
        Assert.Equal(expected, Trx.Load(TrxFile.Write(_dir.Combine("names.trx"), [TrxFile.Pass(written, "X")])).Tests.Single().ClassName);

    [Fact]
    public void Merge_counts_a_test_that_passed_on_retry_as_passed_and_flaky()
    {
        var first = new TrxReport([
            new TestCaseResult("Ns.A.X", "Ns.A", "Failed", TimeSpan.FromSeconds(1), "boom"),
            new TestCaseResult("Ns.A.Y", "Ns.A", "Failed", TimeSpan.FromSeconds(1), "boom"),
            new TestCaseResult("Ns.A.Z", "Ns.A", "Passed", TimeSpan.FromSeconds(4), null),
            new TestCaseResult("Ns.A.S", "Ns.A", "NotExecuted", TimeSpan.Zero, null),
        ]);
        var retry = new TrxReport([
            new TestCaseResult("Ns.A.X", "Ns.A", "Passed", TimeSpan.FromSeconds(2), null),
            new TestCaseResult("Ns.A.Y", "Ns.A", "Failed", TimeSpan.FromSeconds(1), "boom again"),
        ]);

        var merged = ShardResults.Merge([first, retry]);

        Assert.Equal((2, 1, 1), (merged.Passed, merged.Failed, merged.Skipped));
        Assert.Equal(["Ns.A.X"], merged.Flaky.Select(t => t.Name));
        Assert.Equal("boom again", Assert.Single(merged.Failures).Message);
    }

    [Fact]
    public void Merge_keeps_every_case_of_a_test_whose_cases_print_the_same_name()
    {
        static TestCaseResult Case(string outcome, string? message = null) => new("Adds(...)", "Ns.A", outcome, TimeSpan.FromSeconds(1), message);

        var once = ShardResults.Merge([new TrxReport([Case("Passed"), Case("Failed", "boom"), Case("Passed")])]);
        Assert.Equal((2, 1, 0), (once.Passed, once.Failed, once.Flaky.Count()));
        Assert.Equal("boom", Assert.Single(once.Failures).Message);

        // Attempt 1 broke off after one case; attempt 2 ran all three; in attempt 3 the failed one passed.
        var broken = new TrxReport([Case("Passed")], Aborted: true);
        var failed = new TrxReport([Case("Passed"), Case("Failed"), Case("Passed")]);
        Assert.Equal((2, 1), (ShardResults.Merge([broken, failed]).Passed, ShardResults.Merge([broken, failed]).Failed));
        var retried = ShardResults.Merge([broken, failed, new TrxReport([Case("Passed"), Case("Passed"), Case("Passed")])]);
        Assert.Equal((3, 0, 1), (retried.Passed, retried.Failed, retried.Flaky.Count()));
    }
}

/// <summary>Partial retries through the scheduler with a fake executor that writes TRX files.</summary>
public sealed class PartialRetrySchedulerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly Shard Shop = new("shop", "src/Shop/Shop.csproj", "Category!=Slow&(FullyQualifiedName=Ns.A.X|FullyQualifiedName=Ns.A.Y)", 10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static readonly TrxFile.Case[] FirstAttempt =
    [
        TrxFile.Pass("Ns.A", "Passes", seconds: 5),
        TrxFile.Fail("Ns.A", "Flaky", seconds: 2),
        TrxFile.Fail("Ns.Outer+Inner", "Case", "x: 1"),
        TrxFile.Pass("Ns.Outer+Inner", "Case", "x: 2"),
        TrxFile.Fail("Ns.A", "Broken"),
    ];

    private sealed class FakeHost(Func<Shard, int, string, ShardExecution> run) : IHostExecutor
    {
        public List<(int Attempt, string? Filter)> Runs { get; } = [];
        public string Name => "local";
        public int Slots => 1;
        public Task<bool> PrepareAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct)
        {
            lock (Runs)
                Runs.Add((attempt, shard.Filter));
            return Task.FromResult(run(shard, attempt, $"{shard.Id}.a{attempt}.trx"));
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Retry_runs_only_the_failed_tests_and_the_summary_marks_the_ones_that_passed_as_flaky()
    {
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), FirstAttempt), "Failed!  - Failed: 3")
            : new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [
                TrxFile.Fail("Ns.A", "Broken"),
                TrxFile.Pass("Ns.A", "Flaky", seconds: 3),
                TrxFile.Pass("Ns.Outer+Inner", "Case", "x: 1"),
                TrxFile.Pass("Ns.Outer+Inner", "Case", "x: 2"),
            ]), "Failed!  - Failed: 1"));

        var schedule = await new Scheduler([host]).RunAsync([Shop], Ct);

        Assert.Equal([(1, Shop.Filter),
            (2, "FullyQualifiedName=Ns.A.Broken|FullyQualifiedName=Ns.A.Flaky|FullyQualifiedName=Ns.Outer+Inner.Case")], host.Runs);
        var retry = schedule.Attempts[1];
        Assert.Equal(["Ns.A.Broken", "Ns.A.Flaky", "Ns.Outer+Inner.Case"], retry.RetriedTests);
        Assert.Equal(Shop, retry.Shard); // recorded with the planned filter

        var summary = Results.Summarize("r", "c", [Shop], schedule, TimeSpan.FromSeconds(9), _dir.Path, []);
        var shard = Assert.Single(summary.Shards);
        Assert.Equal(("failed", 2, 4, 1, 0, 2, 3), (shard.Outcome, shard.Attempts, shard.Passed, shard.Failed, shard.Skipped, shard.Flaky, shard.RetriedTests));
        Assert.Null(shard.Error);
        Assert.Equal(["Ns.A.Broken"], summary.FailedTests.Select(t => t.Name));
        Assert.Equal(["Ns.A.Flaky", "Ns.Outer+Inner.Case(x: 1)"], summary.FlakyTests!.Select(t => t.Name));

        var table = new StringWriter();
        Results.PrintTable(summary, table);
        Assert.Contains("failed (attempt 2: retried 3 failed tests)", table.ToString());
        Assert.Contains("Flaky tests (failed, then passed on retry; counted as passed):", table.ToString());
        Assert.Contains("FAILED: 4 passed (2 flaky), 1 failed", table.ToString());

        // Timings: tests the retry did not rerun keep their first duration; retried ones take the passing run's.
        var timings = Results.ClassTimingsFrom([Shop], schedule);
        Assert.Equal(5 + 3 + 1, timings.Projects["Shop"]["Ns.A"]);
    }

    [Fact]
    public void A_class_in_which_nothing_ran_is_not_remembered_so_no_shard_selects_only_it()
    {
        // NUnit runs [Explicit] tests when a filter selects nothing else; dotnet test never runs them.
        var trx = TrxFile.Write(_dir.Combine("t.trx"), [TrxFile.Pass("Ns.Usual", "One"), new("Ns.Usual", "ByHand", "NotExecuted"), new("Ns.ByHand", "Hours", "NotExecuted"), TrxFile.Fail("Ns.Red", "One")]);
        var schedule = new ScheduleResult([new ShardAttempt(Shop, "a", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(9), 1, trx, null)], [], [], false);
        Assert.Equal(["Ns.Red", "Ns.Usual"], Assert.Single(Results.ClassTimingsFrom([Shop], schedule).Projects).Value.Keys);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Shard_passes_when_the_partial_retry_passes()
    {
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Passes"), TrxFile.Fail("Ns.A", "Flaky")]), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Flaky")]), null));

        var schedule = await new Scheduler([host]).RunAsync([Shop], Ct);

        Assert.True(schedule.AllPassed([Shop]));
        var summary = Results.Summarize("r", "c", [Shop], schedule, TimeSpan.FromSeconds(9), _dir.Path, []);
        Assert.Equal(("passed", 2, 0, 1, 1), (summary.Shards[0].Outcome, summary.Shards[0].Passed, summary.Shards[0].Failed, summary.Shards[0].Flaky, summary.Shards[0].RetriedTests));
        Assert.True(summary.Success);
    }

    private RunSummary Summarize(ScheduleResult schedule) => Results.Summarize("r", "c", [Shop], schedule, TimeSpan.FromSeconds(9), _dir.Path, []);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_pass_whose_results_are_missing_or_unreadable_does_not_count()
    {
        // Exit code 0, but the file never arrived (its machine went away) or is cut off.
        File.WriteAllText(_dir.Combine("cut.trx"), "<TestRun xmlns=");
        foreach (var (trx, why) in new[] { ((string?)null, "its results are not here"), (_dir.Combine("gone.trx"), "its results are not here"), (_dir.Combine("cut.trx"), "cannot be read") })
        {
            var schedule = await new Scheduler([new FakeHost((_, _, _) => new ShardExecution(0, trx, null))]).RunAsync([Shop], Ct);
            var summary = Summarize(schedule);
            Assert.False(summary.Success);
            Assert.Equal((1, "failed"), (summary.ExitCode, summary.Shards[0].Outcome));
            Assert.Contains(why, summary.Shards[0].Error);
            Assert.Equal([Shop], Results.RerunPlan(new TestPlan("r", null, [Shop], null), schedule)!.Shards);
            var table = new StringWriter();
            Results.PrintTable(summary, table);
            Assert.Contains("FAILED: 1 shard did not run to the end; 0 passed, 0 failed", table.ToString());
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_run_without_a_results_file_is_repeated()
    {
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(0, null, RemoteHostExecutor.NoResultsFile) { ResultsMissing = true }
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "One")]), null));
        var summary = Summarize(await new Scheduler([host]).RunAsync([Shop], Ct));
        Assert.True(summary.Success);
        Assert.Equal((2, 1), (summary.Shards[0].Attempts, summary.Shards[0].Passed));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_retry_of_the_failed_tests_does_not_count_when_the_results_of_the_others_are_missing()
    {
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Passes"), TrxFile.Fail("Ns.A", "Flaky")]), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Flaky")]), null));
        var schedule = await new Scheduler([host]).RunAsync([Shop], Ct);
        File.Delete(schedule.Attempts[0].TrxPath!);
        var summary = Summarize(schedule);
        Assert.False(summary.Success);
        Assert.Contains("attempt 1 ended on local, but its results are not here", summary.Shards[0].Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_failed_case_that_the_retry_did_not_run_by_that_name_stays_failed()
    {
        // Theory data made up on every run: the retry runs the method, but not the case that failed.
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [TrxFile.Fail("Ns.A", "Case", "seed: 17"), TrxFile.Pass("Ns.A", "Other")]), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Case", "seed: 99")]), null));
        var summary = Summarize(await new Scheduler([host]).RunAsync([Shop], Ct));
        Assert.False(summary.Success);
        Assert.Equal(["Ns.A.Case(seed: 17)"], summary.FailedTests.Select(t => t.Name));
        Assert.Equal("1 test failed, and the retry passed without a test of the same name", summary.Shards[0].Error);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Partial_retry_that_exits_0_without_running_its_tests_fails()
    {
        // A filter that matches nothing makes dotnet test exit 0 with an empty TRX.
        var host = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [TrxFile.Fail("Ns.A", "Flaky")]), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), []), null));

        var schedule = await new Scheduler([host]).RunAsync([Shop], Ct);

        Assert.False(schedule.AllPassed([Shop]));
        Assert.Equal(AttemptOutcome.Failed, schedule.Attempts[1].Outcome);
        var summary = Results.Summarize("r", "c", [Shop], schedule, TimeSpan.FromSeconds(9), _dir.Path, []);
        Assert.Contains("did not run 1 of the 1 retried tests: Ns.A.Flaky", summary.Shards[0].Error);
        Assert.Equal(["Ns.A.Flaky"], summary.FailedTests.Select(t => t.Name));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Timeout_and_crash_retry_the_whole_shard()
    {
        var crashed = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine("crash-" + name), [TrxFile.Fail("Ns.A", "Flaky")],
                runInfo: "[FATAL ERROR] Xunit.Sdk.TestPipelineException"), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine("crash-" + name), [TrxFile.Pass("Ns.A", "Flaky"), TrxFile.Pass("Ns.A", "Other")]), null));
        var schedule = await new Scheduler([crashed]).RunAsync([Shop], Ct);
        Assert.Equal([(1, Shop.Filter), (2, Shop.Filter)], crashed.Runs);
        Assert.Null(schedule.Attempts[1].RetriedTests);
        var summary = Results.Summarize("r", "c", [Shop], schedule, TimeSpan.FromSeconds(9), _dir.Path, []);
        Assert.Equal(("passed", 2, 1, (int?)null), (summary.Shards[0].Outcome, summary.Shards[0].Passed, summary.Shards[0].Flaky, summary.Shards[0].RetriedTests));
        var table = new StringWriter();
        Results.PrintTable(summary, table);
        Assert.Contains("passed (attempt 2: retried the whole shard)", table.ToString());
        Assert.Null(summary.Shards[0].RetriedAfter); // the test it names is listed

        // A crash that names no test: dotnet test is red, so it is said.
        var died = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine("died-" + name), [TrxFile.Pass("Ns.A", "Other")]), "x\nThe active test run was aborted. Reason: Test host process crashed\n")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine("died-" + name), [TrxFile.Pass("Ns.A", "Other")]), null));
        summary = Results.Summarize("r", "c", [Shop], await new Scheduler([died]).RunAsync([Shop], Ct), TimeSpan.FromSeconds(9), _dir.Path, []);
        Assert.True(summary.Success);
        Assert.StartsWith("The active test run was aborted. Reason: Test host process crashed (on ", summary.Shards[0].RetriedAfter);
        table = new StringWriter();
        Results.PrintTable(summary, table);
        Assert.Contains("Passed only on the second try", table.ToString());
        Assert.Contains("PASSED: 1 passed (1 shard only on the second try), 0 failed", table.ToString());

        var timedOut = new TimeoutHost();
        schedule = await new Scheduler([timedOut], new SchedulerOptions { ShardTimeout = TimeSpan.FromMilliseconds(50) }).RunAsync([Shop], Ct);
        Assert.Equal([Shop.Filter, Shop.Filter], timedOut.Filters);
        Assert.All(schedule.Attempts, a => Assert.Null(a.RetriedTests));
    }

    private sealed class TimeoutHost : IHostExecutor
    {
        public List<string?> Filters { get; } = [];
        public string Name => "local";
        public int Slots => 1;
        public Task<bool> PrepareAsync(CancellationToken ct) => Task.FromResult(true);

        public async Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct)
        {
            Filters.Add(shard.Filter);
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Option_off_retries_the_whole_shard()
    {
        var host = new FakeHost((_, attempt, name) =>
            new ShardExecution(attempt == 1 ? 1 : 0, TrxFile.Write(_dir.Combine(name), [TrxFile.Fail("Ns.A", "Flaky")]), "x"));

        await new Scheduler([host], new SchedulerOptions { RetryFailedTestsOnly = false }).RunAsync([Shop], Ct);

        Assert.Equal([(1, Shop.Filter), (2, Shop.Filter)], host.Runs);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Partial_retry_lost_with_its_host_runs_the_same_tests_elsewhere()
    {
        // "local" fails the first attempt; "b" (it joins later) takes the partial retry and loses its connection; the
        // retry comes back to "local" with the same tests.
        var a = new FakeHost((_, attempt, name) => attempt == 1
            ? new ShardExecution(1, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Passes"), TrxFile.Fail("Ns.A", "Flaky")]), "x")
            : new ShardExecution(0, TrxFile.Write(_dir.Combine(name), [TrxFile.Pass("Ns.A", "Flaky")]), null));
        var b = new FakeHost((_, _, _) => throw new HostLostException("connection lost"));

        var schedule = await new Scheduler([a, new NamedHost("b", b)]).RunAsync([Shop], Ct);

        Assert.Equal([(2, "FullyQualifiedName=Ns.A.Flaky")], b.Runs);
        Assert.Equal([(1, Shop.Filter), (3, "FullyQualifiedName=Ns.A.Flaky")], a.Runs);
        Assert.Equal(["Ns.A.Flaky"], schedule.Attempts[^1].RetriedTests);
        Assert.True(schedule.AllPassed([Shop]));
    }

    private sealed class NamedHost(string name, IHostExecutor inner) : IHostExecutor
    {
        public string Name => name;
        public int Slots => 1;

        // b joins late, so host "local" takes the shard first.
        public async Task<bool> PrepareAsync(CancellationToken ct)
        {
            await Task.Delay(100, ct);
            return true;
        }

        public Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct) => inner.RunShardAsync(shard, attempt, ct);
    }

    [Fact]
    public void Recorder_reports_merged_counts_flaky_tests_and_the_retry_scope()
    {
        var first = TrxFile.Write(_dir.Combine("a1.trx"), [TrxFile.Pass("Ns.A", "Passes"), TrxFile.Fail("Ns.A", "Flaky")]);
        var second = TrxFile.Write(_dir.Combine("a2.trx"), [TrxFile.Pass("Ns.A", "Flaky")]);
        using var log = RunEventLog.Create(_dir.Combine("state"), "r1", "/r", "R");
        var recorder = new RunRecorder(log);

        recorder.ShardFinished(new ShardAttempt(Shop, "local", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(4), 1, first, "x"), 0,
            new RetryPlan(2, ["Ns.A.Flaky"]));
        recorder.ShardFinished(new ShardAttempt(Shop, "local", 2, AttemptOutcome.Passed, TimeSpan.FromSeconds(1), 0, second, null, ["Ns.A.Flaky"]), 0, null);

        var events = EventFileReader.ReadAll(log.EventsPath);
        Assert.Equal([EventTypes.ShardFinished, EventTypes.ShardRetried, EventTypes.ShardFinished], events.Select(e => e.Type));
        Assert.Equal((1, 1, (IReadOnlyList<string>?)null), (events[0].Passed, events[0].Failed, events[0].Flaky));
        Assert.Equal(["Ns.A.Flaky"], events[1].RetriedTests);
        Assert.Equal((2, 0), (events[2].Passed, events[2].Failed));
        Assert.Equal(["Ns.A.Flaky"], events[2].Flaky);
        Assert.Equal(["Ns.A.Flaky"], events[2].RetriedTests);
    }
}
