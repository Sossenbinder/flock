namespace Flock.Tests;

/// <summary><c>dotnet test</c> on Microsoft.Testing.Platform. The options were tried with MSTest 4.5, NUnit 4.6, TUnit 1.95 and xUnit v3 3.2.</summary>
public sealed class TestingPlatformTests
{
    [Theory]
    [InlineData("""{ "test": { "runner": "Microsoft.Testing.Platform" } }""", true)]
    [InlineData("""{ "test": { "runner": "VSTest" }, /* c */ }""", false)]
    [InlineData("""{ "sdk": { "version": "10.0.100" } }""", false)]
    [InlineData("not json", false)]
    public void Is_chosen_in_global_json(string globalJson, bool expected) => Assert.Equal(expected, TestingPlatform.Selected(globalJson));

    [Fact]
    public void The_resolved_packages_tell_the_framework()
    {
        Assert.Equal(new TestApp(TestAppKind.Runsettings, true), TestingPlatform.Describe(["\"MSTest.TestAdapter/4.5.3\"", "\"Microsoft.Testing.Extensions.TrxReport/2.5.3\""]));
        Assert.Equal(new TestApp(TestAppKind.Runsettings, false), TestingPlatform.Describe(["NUnit3TestAdapter/6.3.1", "Microsoft.Testing.Extensions.VSTestBridge/2.4.1"]));
        Assert.Equal(new TestApp(TestAppKind.TUnit, true), TestingPlatform.Describe(["TUnit.Engine/1.95.10", "Microsoft.Testing.Extensions.TrxReport/2.5.3"]));
        Assert.Equal(new TestApp(TestAppKind.XunitV3, true), TestingPlatform.Describe(["xunit.v3.assert/3.2.2", "xunit.v3.core.mtp-v1/3.2.2", ""]));
        Assert.Equal(new TestApp(TestAppKind.XunitV3, true, true), TestingPlatform.Describe(["xunit.v3.common/4.0.3"]));
        Assert.Equal(TestAppKind.Unknown, TestingPlatform.Describe([]).Kind);
    }

    [Fact]
    public void The_assertions_of_xunit_alone_make_no_xunit_project()
    {
        var pattern = new System.Text.RegularExpressions.Regex(TestingPlatform.PackagePattern);
        Assert.DoesNotMatch(pattern, "\"xunit.v3.assert/3.2.2\"");
        Assert.DoesNotMatch(pattern, "\"xunit.v3.extensibility.core/3.2.2\"");
        Assert.Matches(pattern, "\"xunit.v3.core/3.2.2\"");
        Assert.Matches(pattern, "\"xunit.v3.core.mtp-v2/3.2.2\"");
        Assert.Matches(pattern, "\"xunit.v3.runner.inproc.console/4.0.3\"");
    }

    [Fact]
    public void Msbuild_style_frameworks_take_the_filter_in_a_runsettings_file()
    {
        var shard = new Shard("s1", "A/A.csproj", "Category!=Slow", null, Framework: "net10.0");
        var (cmd, files) = TestingPlatform.ShardCommand(new TestApp(TestAppKind.Runsettings, true), shard, "job", "s1.trx", "base.runsettings", "<RunSettings><X /></RunSettings>");
        Assert.Equal("dotnet test --project A/A.csproj --no-build -c Release -f net10.0 --results-directory @FLOCK_RUN_DIR@ --no-ansi --no-progress " +
                     "--report-trx --report-trx-filename s1.trx --settings @FLOCK_RUN_DIR@/job.runsettings", string.Join(' ', cmd));
        Assert.Contains("Category!=Slow", files!["job.runsettings"]);
        Assert.Contains("<X />", files["job.runsettings"]);
        var (whole, none) = TestingPlatform.ShardCommand(new TestApp(TestAppKind.Runsettings, false), shard with { Filter = null }, "job", "s1.trx", "base.runsettings", null);
        Assert.Null(none);
        Assert.EndsWith("--no-ansi --no-progress --output Detailed --settings base.runsettings", string.Join(' ', whole));
    }

    [Theory]
    // What the planner writes: a shard's classes, everything else, both with the repository's own filter; a partial retry.
    [InlineData(@"FullyQualifiedName~N.A.|FullyQualifiedName~N.B+C.", "--filter-method *N.A.* *N.B+C.*")]
    [InlineData(@"FullyQualifiedName!~N.A.&FullyQualifiedName!~N.B.", "--filter-not-method *N.A.* *N.B.*")]
    [InlineData(@"(Category!=Slow&Category!=Flaky)&(FullyQualifiedName~N.A.|FullyQualifiedName~N.B.)", "--filter-method *N.A.* *N.B.* --filter-not-trait Category=Slow Category=Flaky")]
    [InlineData(@"FullyQualifiedName=N.A.One|FullyQualifiedName=N.A.Two\(x\)", "--filter-method N.A.One N.A.Two(x)")]
    [InlineData("Category=Unit | Category=Fast", "--filter-trait Category=Unit Category=Fast")]
    [InlineData("Smoke", "--filter-method *Smoke*")]
    // What these options cannot say.
    [InlineData("Category!=A|Category!=B", null)]
    [InlineData("(Category=A&FullyQualifiedName~X)|Category=B", null)]
    [InlineData("FullyQualifiedName~X&(FullyQualifiedName~N.A.|FullyQualifiedName~N.B.)", null)]
    [InlineData("Category~A", null)]
    [InlineData("Category=A|FullyQualifiedName~B", null)]
    [InlineData("(Category=A", null)]
    [InlineData("Category=", null)]
    public void Xunit_v3_gets_its_own_filter_options(string filter, string? expected) =>
        Assert.Equal(expected, TestingPlatform.XunitArguments(filter) is { } a ? string.Join(' ', a) : null);

    [Fact]
    public void A_filter_that_cannot_be_said_is_an_error_not_a_run_of_everything()
    {
        const string hard = "Category!=A|Category!=B";
        var shard = new Shard("s1", "A.csproj", hard, null);
        Assert.Throws<PlanException>(() => TestingPlatform.ShardCommand(new TestApp(TestAppKind.XunitV3, true), shard, "j", "t.trx", null, null));
        var (cmd, _) = TestingPlatform.ShardCommand(new TestApp(TestAppKind.XunitV3, true, VsTestFilter: true), shard, "j", "t.trx", null, null);
        Assert.Equal(["--filter", hard], cmd.TakeLast(2));
        Assert.Throws<PlanException>(() => TestingPlatform.ShardCommand(new TestApp(TestAppKind.TUnit, true), shard, "j", "t.trx", null, null));
        Assert.Throws<PlanException>(() => TestingPlatform.ShardCommand(new TestApp(TestAppKind.Unknown, false), shard, "j", "t.trx", null, null));
    }

    [Fact]
    public void A_partial_retry_becomes_one_tree_node_filter_for_TUnit()
    {
        Assert.Equal("/*/((Tu))/((A)|(A+Inner)|(Inner))/((Three*)|(Two*))",
            TestingPlatform.TUnitFilter(Retry.Filter(["Tu.A.Two", "Tu.A+Inner.Three"])));
        Assert.Equal("/*/*/*/*", TestingPlatform.TUnitFilter(Retry.Filter(["Tu.A<int>.Two"]))); // rather too many than none
        Assert.Null(TestingPlatform.TUnitFilter("FullyQualifiedName~Tu.A."));
    }

    [Fact]
    public void Console_output_gives_results_where_there_is_no_trx()
    {
        const string output = """
            Running tests from /x/ms.dll (net10.0|x64)
            passed One (18ms)
              from /x/ms.dll (net10.0|x64)
            failed Two (1s 049ms)
              from /x/ms.dll (net10.0|x64)
              Assertion failed.
              expected: 1
                at Ms.A.Two() in /x/A.cs:1
            passed Three (1) (1ms)
              from /x/ms.dll (net10.0|x64)
            passed One (2ms)
            skipped Four (0ms)
            /x/ms.dll (net10.0|x64) failed with 1 error(s) (1s 243ms)

            Test run summary: Failed!
              total: 5
            """;
        var report = Trx.Parse(TestingPlatform.TrxFromConsole(output)!);
        Assert.Equal((3, 1, 1), (report.Passed, report.Failed, report.Skipped));
        Assert.Equal(["One", "Two", "Three (1)", "One #2", "Four"], report.Tests.Select(t => t.Name));
        var failure = Assert.Single(report.Failures);
        Assert.Equal(("Assertion failed.\nexpected: 1", TimeSpan.FromMilliseconds(1049)), (failure.Message, failure.Duration));
        Assert.Contains("Ms.A.Two()", failure.StackTrace);
        Assert.Null(failure.FullyQualifiedName); // so a retry runs the whole shard
        Assert.Null(TestingPlatform.TrxFromConsole("passed One (1ms)\nUnhandled exception"));
    }
}

public sealed class BuildErrorTests
{
    [Fact]
    public void A_failed_build_shows_each_error_once_with_paths_of_the_repository()
    {
        const string wt = "/home/me/.flock/Shop/wt-0/";
        var error = $"{wt}tests/A/T.cs(5,6): error CS0246: The type 'X[]' is missing [{wt}tests/A/A.csproj]";
        var output = $"  Determining projects to restore...\n{error}\nBuild FAILED.\n\n{error}\n    0 Warning(s)\n    1 Error(s)\n";
        Assert.Equal("tests/A/T.cs(5,6): error CS0246: The type 'X[]' is missing", RemoteHostExecutor.BuildErrors(output, "Shop/wt-0"));

        var many = string.Join('\n', Enumerable.Range(1, 14).Select(i => $"{wt}a.cs({i},1): error CS1002: ; expected [{wt}A.csproj]"));
        var shown = RemoteHostExecutor.BuildErrors(many, "Shop/wt-0")!.Split('\n');
        Assert.Equal(11, shown.Length);
        Assert.Equal("… and 4 more errors", shown[^1]);

        Assert.Null(RemoteHostExecutor.BuildErrors("Segmentation fault", "Shop/wt-0"));
    }
}
