using System.Text.Json;
using System.Xml.Linq;

namespace Flock.Tests;

public sealed class PlanParserTests
{
    [Fact]
    public void Parses_the_sample_plan()
    {
        var plan = PlanParser.Load(Path.Combine(TestPaths.RepoRoot, "samples", "plan.json"));

        Assert.Equal("Shop", plan.RepoName);
        Assert.Equal("src/tests.runsettings", plan.Runsettings);
        Assert.Equal(3, plan.Shards.Count);
        Assert.Null(plan.Shards[0].EstimatedSeconds);
        Assert.Equal(142, plan.Shards[1].EstimatedSeconds);
        Assert.Equal("Shop.Tests", plan.Shards[1].ProjectStem);
    }

    [Fact]
    public void Merges_the_plans_required_tools_into_each_shards_own()
    {
        var plan = PlanParser.Parse("""
            { "repoName": "R", "requires": ["ffmpeg"],
              "shards": [ { "id": "a", "project": "A.csproj", "requires": ["~/.cache/ms-playwright/chromium-*", "ffmpeg"] },
                          { "id": "b", "project": "B.csproj" } ] }
            """);
        Assert.Equal(["ffmpeg", "~/.cache/ms-playwright/chromium-*"], plan.Shards[0].Requires!);
        Assert.Equal(["ffmpeg"], plan.Shards[1].Requires!);
        Assert.Null(PlanParser.Parse("""{ "repoName": "R", "shards": [ { "id": "a", "project": "A.csproj" } ] }""").Shards[0].Requires);
        Assert.Throws<PlanException>(() => PlanParser.Parse("""{ "repoName": "R", "requires": [""], "shards": [ { "id": "a", "project": "A.csproj" } ] }"""));
        foreach (var bad in new[] { "~/.cache/ms-*/chromium", "~bob/tool", "ff*mpeg" })
            Assert.Throws<PlanException>(() => PlanParser.Parse($$"""{ "repoName": "R", "requires": ["{{bad}}"], "shards": [ { "id": "a", "project": "A.csproj" } ] }"""));
    }

    [Fact]
    public void Keeps_the_filter_verbatim_and_allows_missing_optional_fields()
    {
        const string filter = "Category!=Flaky&(FullyQualifiedName=Ns.A.One|FullyQualifiedName=Ns.A.Two(x: \"'$`\\\"))";
        var json = JsonSerializer.Serialize(new
        {
            repoName = "Shop",
            shards = new object[]
            {
                new { id = "a", project = "src/A/A.csproj", filter },
                new { id = "b", project = "src/B/B.csproj" },
            },
        });

        var plan = PlanParser.Parse(json);

        Assert.Null(plan.Runsettings);
        Assert.Equal(filter, plan.Shards[0].Filter);
        Assert.Null(plan.Shards[1].Filter);
        Assert.Null(plan.Shards[1].EstimatedSeconds);
    }

    [Fact]
    public void Ignores_unknown_fields()
    {
        var plan = PlanParser.Parse("""{ "repoName": "R", "extra": 1, "shards": [ { "id": "a", "project": "p.csproj", "note": "x" } ] }""");
        Assert.Single(plan.Shards);
    }

    [Theory]
    [InlineData("""{ "shards": [ { "id": "a", "project": "p.csproj" } ] }""", "repoName is required")]
    [InlineData("""{ "repoName": "../evil", "shards": [ { "id": "a", "project": "p.csproj" } ] }""", "repoName")]
    [InlineData("""{ "repoName": "R", "shards": [] }""", "at least one shard")]
    [InlineData("""{ "repoName": "R" }""", "at least one shard")]
    [InlineData("""{ "repoName": "R", "shards": [ { "project": "p.csproj" } ] }""", "id is required")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a b", "project": "p.csproj" } ] }""", "may only contain")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a", "project": "p.csproj" }, { "id": "a", "project": "q.csproj" } ] }""", "duplicated")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a" } ] }""", "project is required")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a", "project": "/abs/p.csproj" } ] }""", "relative")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a", "project": "../p.csproj" } ] }""", "'..'")]
    [InlineData("""{ "repoName": "R", "runsettings": "~/x.runsettings", "shards": [ { "id": "a", "project": "p.csproj" } ] }""", "relative")]
    [InlineData("""{ "repoName": "R", "shards": [ { "id": "a", "project": "p.csproj", "estimatedSeconds": -1 } ] }""", "non-negative")]
    [InlineData("""not json""", "not valid JSON")]
    public void Rejects_invalid_plans(string json, string expected)
    {
        var ex = Assert.Throws<PlanException>(() => PlanParser.Parse(json));
        Assert.Contains(expected, ex.Message);
    }
}

public sealed class HostsTests
{
    [Fact]
    public void Parses_the_sample_hosts()
    {
        var hosts = Hosts.Load(Path.Combine(TestPaths.RepoRoot, "samples", "hosts.json"));

        Assert.Equal(["desktop", "laptop", "local"], hosts.Select(h => h.Name));
        Assert.Equal(new HostConfig("desktop", "dev@192.0.2.71", 2), hosts[0]);
        Assert.Equal("dev@192.0.2.91", hosts[1].Ssh);
        Assert.Equal("~/.dotnet/dotnet", hosts[1].Dotnet);
        Assert.True(hosts[2].IsLocal);
        Assert.False(hosts[0].IsLocal);
    }

    [Theory]
    [InlineData("""[]""", "non-empty")]
    [InlineData("""[ { "name": "a", "slots": 0 } ]""", "slots")]
    [InlineData("""[ { "name": "a" }, { "name": "a", "ssh": "x" } ]""", "duplicated")]
    [InlineData("""[ { "name": "a" }, { "name": "b" } ]""", "at most one local")]
    [InlineData("""[ { "name": "a", "ssh": "-oProxyCommand=x" } ]""", "not a valid ssh destination")]
    [InlineData("""[ { "name": "a/b" } ]""", "name")]
    public void Rejects_invalid_hosts(string json, string expected)
    {
        var ex = Assert.Throws<HostsConfigException>(() => Hosts.Parse(json));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Select_filters_by_name_and_rejects_unknown_names()
    {
        var hosts = Hosts.Parse("""[ { "name": "a", "ssh": "u@a" }, { "name": "local" } ]""");

        Assert.Equal(["local"], Hosts.Select(hosts, ["local"]).Select(h => h.Name));
        Assert.Equal(2, Hosts.Select(hosts, null).Count);
        Assert.Contains("nope", Assert.Throws<HostsConfigException>(() => Hosts.Select(hosts, ["nope"])).Message);
    }
}

public sealed class RunSettingsTests
{
    private const string BaseRunsettings = """
        <?xml version="1.0" encoding="utf-8"?>
        <RunSettings>
          <RunConfiguration>
            <EnvironmentVariables>
              <!-- Cap glibc's per-thread malloc arenas in the test host. -->
              <MALLOC_ARENA_MAX>2</MALLOC_ARENA_MAX>
            </EnvironmentVariables>
          </RunConfiguration>
          <DataCollectionRunSettings><DataCollectors /></DataCollectionRunSettings>
        </RunSettings>
        """;

    [Fact]
    public void Injects_the_filter_and_keeps_every_other_setting()
    {
        const string filter = "Category!=Flaky&(FullyQualifiedName=Ns.A<T>.One|FullyQualifiedName=Ns.B.Two)";

        var xml = RunSettings.WithFilter(BaseRunsettings, filter);

        var doc = XDocument.Parse(xml);
        var config = doc.Root!.Element("RunConfiguration")!;
        Assert.Equal($"({filter})&(TestCategory!=flock-none)", config.Element("TestCaseFilter")!.Value);
        Assert.Equal("2", config.Element("EnvironmentVariables")!.Element("MALLOC_ARENA_MAX")!.Value);
        Assert.NotNull(doc.Root.Element("DataCollectionRunSettings"));
        Assert.Contains("<!-- Cap glibc's", xml);
        Assert.Contains("&amp;(FullyQualifiedName=Ns.A&lt;T&gt;.One", xml); // escaped, not raw
    }

    [Fact]
    public void A_part_of_a_project_may_be_without_tests() =>
        Assert.Contains("<TreatNoTestsAsError>false</TreatNoTestsAsError>",
            RunSettings.WithFilter("<RunSettings><RunConfiguration><TreatNoTestsAsError>true</TreatNoTestsAsError></RunConfiguration></RunSettings>", "A=1"));

    [Fact]
    public void Starts_from_a_minimal_document_without_a_base_file()
    {
        var doc = XDocument.Parse(RunSettings.WithFilter(null, "Category=Unit"));

        Assert.Equal("RunSettings", doc.Root!.Name.LocalName);
        Assert.Equal("(Category=Unit)&(TestCategory!=flock-none)", doc.Root.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value);
    }

    [Fact]
    public void Reads_a_file_with_a_byte_order_mark() =>
        Assert.Contains("<TestCaseFilter>(A=1)&(TestCategory!=flock-none)</TestCaseFilter>", RunSettings.WithFilter("\uFEFF" + BaseRunsettings, "A=1").Replace("&amp;", "&"));

    [Fact]
    public void Is_written_as_UTF_8_whatever_the_base_was_in() =>
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", RunSettings.WithFilter("<?xml version=\"1.0\" encoding=\"utf-16\"?><RunSettings />", "A=1"));

    [Theory]
    [InlineData("FullyQualifiedName~Ns.A.", "FullyQualifiedName=Ns.A")]
    [InlineData("FullyQualifiedName~Ns.A.|FullyQualifiedName~Ns.B+C.", "FullyQualifiedName=Ns.A|FullyQualifiedName=Ns.B+C")]
    [InlineData("(FullyQualifiedName~Ns.|Name~x.)&(FullyQualifiedName!~Ns.A\\(1.5,\"\\|\"\\).&FullyQualifiedName!~Ns.B<Int32>.)", "(FullyQualifiedName~Ns.|Name~x.)&(FullyQualifiedName!=Ns.A\\(1.5,\"\\|\"\\)&FullyQualifiedName!=Ns.B<Int32>)")]
    [InlineData("FullyQualifiedName=Ns.A.Test|FullyQualifiedName=Ns.B.Test\\(\\)", "FullyQualifiedName=Ns.A.Test|FullyQualifiedName=Ns.B.Test\\(\\)")] // a retry
    public void NUnit_gets_the_exact_names_of_the_classes(string planned, string exact) => Assert.Equal(exact, RunSettings.ExactClasses(planned));

    [Theory]
    [InlineData("<RunSettings><RunConfiguration><TreatNoTestsAsError> True </TreatNoTestsAsError></RunConfiguration></RunSettings>", true)]
    [InlineData("<RunSettings><RunConfiguration><TreatNoTestsAsError>false</TreatNoTestsAsError></RunConfiguration></RunSettings>", false)]
    [InlineData("<RunSettings />", false)]
    [InlineData(null, false)]
    public void Knows_whether_a_project_without_tests_fails(string? xml, bool fails) => Assert.Equal(fails, RunSettings.NoTestsFails(xml));

    [Fact]
    public void Adds_RunConfiguration_when_the_base_has_none()
    {
        var doc = XDocument.Parse(RunSettings.WithFilter("<RunSettings><MSTest /></RunSettings>", "A=1"));

        Assert.NotNull(doc.Root!.Element("MSTest"));
        Assert.Equal("(A=1)&(TestCategory!=flock-none)", doc.Root.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value);
    }

    [Fact]
    public void Combines_with_an_existing_TestCaseFilter()
    {
        var xml = RunSettings.WithFilter("<RunSettings><RunConfiguration><TestCaseFilter>Category!=Slow</TestCaseFilter></RunConfiguration></RunSettings>", "A=1|A=2");

        Assert.Equal("(Category!=Slow)&(A=1|A=2)&(TestCategory!=flock-none)", XDocument.Parse(xml).Root!.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value);
    }

    [Fact]
    public void Handles_filters_larger_than_the_kernel_argument_limit()
    {
        var filter = "Category!=Flaky&(" +
                     string.Join('|', Enumerable.Range(0, 4000).Select(i => $"FullyQualifiedName=Shop.Tests.Some.Long.Namespace.Class{i}.Method_{i}")) + ")";
        Assert.True(filter.Length > 200_000);

        var xml = RunSettings.WithFilter(BaseRunsettings, filter);

        Assert.Equal($"({filter})&(TestCategory!=flock-none)", XDocument.Parse(xml).Root!.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value);
    }

    [Theory]
    [InlineData(null, "1000000")]
    [InlineData("<RunSettings><NUnit><NumberOfTestWorkers>2</NumberOfTestWorkers></NUnit></RunSettings>", "1000000")]
    [InlineData("<RunSettings><NUnit><AssemblySelectLimit>5</AssemblySelectLimit></NUnit></RunSettings>", "5")]
    public void Nunit_keeps_to_the_filter_of_a_shard_with_thousands_of_tests(string? baseXml, string expected)
    {
        var nunit = XDocument.Parse(RunSettings.WithFilter(baseXml, "A=1")).Root!.Elements("NUnit").Single();
        Assert.Equal(expected, nunit.Element("AssemblySelectLimit")!.Value);
        Assert.Equal(baseXml?.Contains("Workers") == true, nunit.Element("NumberOfTestWorkers") is not null);
    }

    [Theory]
    [InlineData("<Settings />", "root element")]
    [InlineData("<RunSettings>", "not valid XML")]
    public void Rejects_bad_base_files(string xml, string expected)
    {
        Assert.Contains(expected, Assert.Throws<PlanException>(() => RunSettings.WithFilter(xml, "A=1")).Message);
    }

    [Fact]
    public void Shard_command_passes_the_filter_through_a_runsettings_file_not_argv()
    {
        var filter = new string('x', 150_000);
        var shard = new Shard("s1", "src/A/A.csproj", filter, 3);

        var (cmd, files) = RemoteHostExecutor.ShardCommand(shard, "desktop.s1.a1", "s1.trx", "src/tests.runsettings", BaseRunsettings);

        Assert.DoesNotContain("--filter", cmd);
        Assert.All(cmd, a => Assert.True(a.Length < 1000));
        Assert.Equal(
            ["dotnet", "test", "src/A/A.csproj", "--no-build", "-c", "Release", "-s", "@FLOCK_RUN_DIR@/desktop.s1.a1.runsettings",
             "--logger", "trx;LogFileName=s1.trx", "--results-directory", "@FLOCK_RUN_DIR@"],
            cmd);
        Assert.Contains(filter, files!["desktop.s1.a1.runsettings"]);
        Assert.Contains("MALLOC_ARENA_MAX", files["desktop.s1.a1.runsettings"]);
    }

    [Fact]
    public void Shard_without_filter_uses_the_plan_runsettings_only_when_present()
    {
        var shard = new Shard("s1", "src/A/A.csproj", null, null);

        var (with, f1) = RemoteHostExecutor.ShardCommand(shard, "j", "s1.trx", "src/tests.runsettings", BaseRunsettings);
        var (without, f2) = RemoteHostExecutor.ShardCommand(shard, "j", "s1.trx", null, null);

        Assert.Null(f1);
        Assert.Null(f2);
        Assert.Contains("src/tests.runsettings", with);
        Assert.DoesNotContain("-s", without);
    }
}

public sealed class TrxTests
{
    [Fact]
    public void Parses_outcomes_durations_classes_and_messages()
    {
        var report = Trx.Load(TestPaths.TestData("sample.trx"));

        Assert.Equal(5, report.Tests.Count);
        Assert.Equal(3, report.Passed);
        Assert.Equal(1, report.Failed);
        Assert.Equal(1, report.Skipped);
        var failure = Assert.Single(report.Failures);
        Assert.Equal("Shop.Tests.Media.UploadTests.Rejects_empty_file", failure.Name);
        Assert.Equal("Shop.Tests.Media.UploadTests", failure.ClassName);
        Assert.StartsWith("Assert.Equal() Failure", failure.Message);
        Assert.Equal(TimeSpan.FromSeconds(3.25), report.Tests.Single(t => t.Name.EndsWith("(user: \"b\")")).Duration);
    }

    [Fact]
    public void Failures_carry_message_and_stack_trace()
    {
        var failure = Assert.Single(Trx.Load(TestPaths.TestData("sample.trx")).Failures);

        Assert.Equal("Assert.Equal() Failure: Values differ\nExpected: 400\nActual:   500", failure.Message);
        Assert.Equal("   at Shop.Tests.Media.UploadTests.Rejects_empty_file() in /src/UploadTests.cs:line 42", failure.StackTrace);
        Assert.All(Trx.Load(TestPaths.TestData("sample.trx")).Tests.Where(t => t.Outcome == "Passed"), t => Assert.Null(t.StackTrace));
    }

    [Fact]
    public void Failure_without_error_info_and_errored_outcomes_are_still_reported()
    {
        const string xml = """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Ns.C.Crashes" duration="00:00:01" outcome="Error" />
                <UnitTestResult testId="t2" testName="Ns.C.Times_out" duration="00:00:05" outcome="Timeout">
                  <Output><ErrorInfo><Message>Test exceeded 5s</Message><StackTrace>  </StackTrace></ErrorInfo></Output>
                </UnitTestResult>
              </Results>
            </TestRun>
            """;

        var failures = Trx.Parse(xml).Failures.ToList();

        Assert.Equal(["Ns.C.Crashes", "Ns.C.Times_out"], failures.Select(f => f.Name));
        Assert.Equal((null, null), (failures[0].Message, failures[0].StackTrace));
        Assert.Equal(("Test exceeded 5s", null), (failures[1].Message, failures[1].StackTrace));
    }

    [Fact]
    public void Counts_leaf_results_of_data_driven_tests_and_strips_assembly_qualified_class_names()
    {
        const string xml = """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="t1" testName="Ns.C.M" duration="00:00:02" outcome="Failed">
                  <InnerResults>
                    <UnitTestResult testId="t1" testName="Ns.C.M (1)" duration="00:00:01" outcome="Passed" />
                    <UnitTestResult testId="t1" testName="Ns.C.M (2)" duration="00:00:01" outcome="Failed" />
                  </InnerResults>
                </UnitTestResult>
              </Results>
              <TestDefinitions>
                <UnitTest id="t1"><TestMethod className="Ns.C, Tests, Version=1.0.0.0" name="M" /></UnitTest>
              </TestDefinitions>
            </TestRun>
            """;

        var report = Trx.Parse(xml);

        Assert.Equal(2, report.Tests.Count);
        Assert.Equal(1, report.Failed);
        Assert.All(report.Tests, t => Assert.Equal("Ns.C", t.ClassName));
    }

    [Fact]
    public void Class_timings_use_the_planner_cache_format_keyed_by_project_stem()
    {
        using var tmp = new TempDir();
        var trx = tmp.Combine("s1.trx");
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        var shard = new Shard("s1", "src/tests/Shop.Tests/Shop.Tests.csproj", "A=1", 10);
        var other = new Shard("s2", "src/tests/Other.Tests/Other.Tests.csproj", "A=2", 5);
        var schedule = new ScheduleResult(
            [
                new ShardAttempt(shard, "a", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(9), 1, trx, null),
                new ShardAttempt(other, "a", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(1), 1, null, "crash"),
            ],
            [new HostRunStatus("a", true, null)], [], false);

        var timings = Results.ClassTimingsFrom([shard, other], schedule);
        var json = JsonSerializer.Serialize(timings, Results.Json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
        var projects = doc.RootElement.GetProperty("projects");
        Assert.Equal(["Shop.Tests"], projects.EnumerateObject().Select(p => p.Name));
        var classes = projects.GetProperty("Shop.Tests");
        Assert.Equal(1.75, classes.GetProperty("Shop.Tests.Media.UploadTests").GetDouble());
        Assert.Equal(5.25, classes.GetProperty("Shop.Tests.Auth.LoginTests").GetDouble());
    }

    [Fact]
    public void Summary_lists_failed_tests_and_errors_and_uses_the_final_attempt()
    {
        using var tmp = new TempDir();
        var trx = tmp.Combine("a", "s1.trx");
        Directory.CreateDirectory(tmp.Combine("a"));
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        var s1 = new Shard("s1", "src/Shop.Tests/Shop.Tests.csproj", "A=1", 10);
        var s2 = new Shard("s2", "src/Shop.Tests/Shop.Tests.csproj", "A=2", 5);
        var s3 = new Shard("s3", "src/Shop.Tests/Shop.Tests.csproj", "A=3", 1);
        var schedule = new ScheduleResult(
            [
                new ShardAttempt(s1, "b", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(9), 1, null, "first"),
                new ShardAttempt(s1, "a", 2, AttemptOutcome.Failed, TimeSpan.FromSeconds(9), 1, trx, "second"),
                new ShardAttempt(s2, "a", 1, AttemptOutcome.TimedOut, TimeSpan.FromSeconds(900), null, null, "timed out after 900 s"),
            ],
            [new HostRunStatus("a", true, null), new HostRunStatus("b", true, null)], [s3], false);

        var summary = Results.Summarize("run1", "abc", [s1, s2, s3], schedule, TimeSpan.FromSeconds(20), tmp.Path, []);

        Assert.False(summary.Success);
        Assert.Equal(1, summary.ExitCode);
        Assert.Equal(["s3"], summary.NotRun);
        var first = summary.Shards[0];
        Assert.Equal(("a", 2, 3, 1, "a/s1.trx"), (first.Host, first.Attempts, first.Passed, first.Failed, first.Trx));
        Assert.Equal("timedout", summary.Shards[1].Outcome);
        Assert.Equal("timed out after 900 s", summary.Shards[1].Error);
        var failed = Assert.Single(summary.FailedTests);
        Assert.Equal(("s1", "a", "Shop.Tests.Media.UploadTests.Rejects_empty_file"), (failed.Shard, failed.Host, failed.Name));

        var table = new StringWriter();
        Results.PrintTable(summary, table);
        Assert.Contains("Failed tests:", table.ToString());
        Assert.Contains($"  Shop.Tests.Media.UploadTests.Rejects_empty_file  [s1 on a]{Environment.NewLine}      {failed.Message!.Split('\n')[0]}", table.ToString());
        Assert.Contains("not run: s3", table.ToString());
        Assert.Contains("FAILED: 2 shards did not run to the end; 3 passed, 1 failed", table.ToString());
    }

    [Fact]
    public void A_test_whose_name_lacks_its_class_is_shown_with_it()
    {
        Assert.Equal("N.A.Works", new FailedTest("s", "h", "Works", null, "N.A").FullName);
        Assert.Equal("N.A.Works(x: 1)", new FailedTest("s", "h", "N.A.Works(x: 1)", null, "N.A").FullName);
        Assert.Equal("Works", new FlakyTest("s", "Works").FullName);
    }
}

public sealed class DoctorParsingTests
{
    [Theory]
    [InlineData("<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", 10)]
    [InlineData("<Project><PropertyGroup><TargetFrameworks>net8.0;net11.0</TargetFrameworks></PropertyGroup></Project>", 11)]
    [InlineData("<Project><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>", null)]
    [InlineData("<Project />", null)]
    public void Reads_the_target_framework_major(string xml, int? expected) =>
        Assert.Equal(expected, Doctor.TargetFrameworkMajor(xml));
}
