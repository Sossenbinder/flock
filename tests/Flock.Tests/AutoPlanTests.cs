namespace Flock.Tests;

public sealed class AutoPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimingStore Timings(string stem, Dictionary<string, double> classes, params (double Wall, double Class)[] shards) => new()
    {
        Projects =
        {
            [stem] = new TimingStore.ProjectTimings
            {
                Classes = new SortedDictionary<string, double>(classes, StringComparer.Ordinal),
                Shards = shards.Select(s => new TimingStore.ShardSample(s.Wall, s.Class)).ToList(),
            },
        },
    };

    [Fact]
    public void Without_timings_each_test_project_is_one_shard_with_the_repos_filter_and_requires()
    {
        var settings = RepoSettingsFile.Parse("""
            { "repoName": "Demo", "runsettings": "src/tests.runsettings", "filter": "Category!=Flaky", "requires": ["git"],
              "projects": { "Web.Tests": { "requires": ["ffmpeg"] } } }
            """);
        var r = AutoPlan.Build("ignored", settings with { RepoName = null }, ["src/Web.Tests/Web.Tests.csproj", "src/Core.Tests/Core.Tests.csproj"], new TimingStore());
        var plan = PlanParser.Parse(PlanParser.Serialize(r.Plan with { RepoName = "Demo" }));
        Assert.Equal(["Core.Tests", "Web.Tests"], plan.Shards.Select(s => s.Id));
        Assert.All(plan.Shards, s => Assert.Equal("Category!=Flaky", s.Filter));
        Assert.Equal(["git"], plan.Shards[0].Requires!);
        Assert.Equal(["git", "ffmpeg"], plan.Shards[1].Requires!);
        Assert.Equal("src/tests.runsettings", plan.Runsettings);
        Assert.All(plan.Shards, s => Assert.Null(s.EstimatedSeconds));
        Assert.Contains(r.Notes, n => n.StartsWith("Core.Tests: no timings yet", StringComparison.Ordinal));
    }

    [Fact]
    public void A_long_project_is_split_by_class_and_the_last_shard_takes_every_class_not_listed()
    {
        // 600 s of class time at a fitted rate of 0.5 plus 10 s start-up: 300 s of work; 120 s shards leave 110 s of
        // work each, so 3 shards.
        var classes = Enumerable.Range(1, 12).ToDictionary(i => $"Ns.C{i:00}", _ => 50.0);
        var timings = Timings("Big.Tests", classes, (110, 200), (210, 400));
        var r = AutoPlan.Build("Demo", new RepoSettings(Filter: "Category!=Flaky", ShardSeconds: 120), ["Big.Tests/Big.Tests.csproj"], timings);
        Assert.Equal(["Big.Tests-1", "Big.Tests-2", "Big.Tests-3"], r.Plan.Shards.Select(s => s.Id));
        Assert.All(r.Plan.Shards, s => Assert.Equal(110, s.EstimatedSeconds!.Value, 1));
        var listed = r.Plan.Shards.Take(2).Select(s => s.Filter!).ToList();
        Assert.All(listed, f => Assert.StartsWith("(Category!=Flaky)&(FullyQualifiedName~Ns.C", f));
        var rest = r.Plan.Shards[2].Filter!;
        Assert.StartsWith("(Category!=Flaky)&(FullyQualifiedName!~Ns.C", rest);
        // Every class of the first two shards is excluded from the last one, and nothing else is.
        var inListed = listed.SelectMany(f => System.Text.RegularExpressions.Regex.Matches(f, @"~(Ns\.C\d+)\.").Select(m => m.Groups[1].Value)).ToHashSet();
        var excluded = System.Text.RegularExpressions.Regex.Matches(rest, @"!~(Ns\.C\d+)\.").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(8, inListed.Count);
        Assert.Equal(inListed, excluded);
        Assert.Contains("Big.Tests in 3 shards by the class timings of earlier runs", r.Notes);
    }

    [Fact]
    public void Every_test_belongs_to_a_shard_whatever_it_is_called_and_a_known_class_to_exactly_one()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            var r = new Random(seed);
            string Name() => string.Concat(Enumerable.Range(0, r.Next(1, 4)).Select(_ => r.GetItems(["A", "a", "B", "Tests", "+", "`1", "(1,\"x|y\")", " ", "ß", "\\", "&", "=x", "!", "~", "_", "[System.Int32]", "."], 1)[0])).Trim('.', ' ') is { Length: > 0 } n ? n : "C";
            string Class() => string.Join('.', Enumerable.Range(0, r.Next(1, 4)).Select(_ => Name()));
            var known = Enumerable.Range(0, r.Next(2, 25)).Select(_ => Class()).Distinct().ToList();
            var settings = new RepoSettings(Projects: new Dictionary<string, ProjectSettings> { ["T"] = new(Shards: r.Next(2, 6)) });
            var shards = AutoPlan.Build("Demo", settings, ["T/T.csproj"], Timings("T", known.ToDictionary(c => c, _ => (double)r.Next(100)), (110, 200), (210, 400))).Plan.Shards;
            int In(string test) => shards.Count(s => s.Filter is not { } f || TestingPlatform.Parse(f)!.All(any => any.Any(c =>
                test.Contains(c.Value, StringComparison.OrdinalIgnoreCase) == (c.Operator == "~"))));
            Assert.All(known, c => Assert.True(In($"{c}.{Name()}(1)") >= 1 && In($"{c}.M") == 1, $"seed {seed}: {c}"));
            Assert.All(Enumerable.Range(0, 20).Select(_ => $"{Class()}.{Name()}"), t => Assert.True(In(t) >= 1, $"seed {seed}: {t}"));
        }
    }

    [Fact]
    public void Every_shard_has_a_class_that_surely_has_tests_to_run()
    {
        for (var seed = 0; seed < 100; seed++)
        {
            var r = new Random(seed);
            var known = Enumerable.Range(0, r.Next(2, 12)).Select(i => $"N.C{i}").ToList();
            var doubtful = known.Where(_ => r.Next(2) == 0).ToHashSet();
            var settings = new RepoSettings(Projects: new Dictionary<string, ProjectSettings> { ["T"] = new(Shards: r.Next(2, 6)) });
            var shards = AutoPlan.Build("Demo", settings, ["T/T.csproj"], Timings("T", known.ToDictionary(c => c, _ => (double)r.Next(100)), (110, 200), (210, 400)),
                maybeOnlyExplicit: doubtful).Plan.Shards;
            var sure = known.Where(c => !doubtful.Contains(c)).ToList();
            bool Selects(Shard s, string c) => s.Filter is not { } f || TestingPlatform.Parse(f)!.All(any => any.Any(x => $"{c}.M".Contains(x.Value) == (x.Operator == "~")));
            Assert.True(shards.Count == 1 || shards.All(s => sure.Any(c => Selects(s, c))), $"seed {seed}");
            Assert.All(known, c => Assert.Single(shards, s => Selects(s, c)));
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_class_that_may_have_only_explicit_tests_is_known_from_the_sources()
    {
        using var repo = new TempDir();
        async Task<string[]> DoubtfulAsync(params (string File, string Text)[] files)
        {
            foreach (var (file, text) in files)
                await File.WriteAllTextAsync(repo.Combine(file), text, TestContext.Current.CancellationToken);
            var commit = (await Snapshot.CreateAsync(repo.Path, TestContext.Current.CancellationToken)).Commit;
            return [.. (await ExplicitTests.MaybeOnlyAsync(repo.Path, commit, ["N.Plain", "N.Slow", "N.Slow+Inner`1", "N.Child(1,\"a.b\")", "N.Gone", "N.F"], TestContext.Current.CancellationToken)).Order(StringComparer.Ordinal)];
        }
        await Git.RunAsync(repo.Path, ["init", "-q"], TestContext.Current.CancellationToken);
        Assert.Empty(await DoubtfulAsync(("a.cs", "public class Plain { /* explicit, inExplicit = true */ }")));
        Assert.Contains("N.Plain", await DoubtfulAsync(("a.cs", "[TestFixture(Explicit = true)] public class Plain { }")));
        await DoubtfulAsync(("a.cs", "public class Plain { }"), ("own.cs", "class DangerAttribute : ExplicitAttribute { }"));
        Assert.Contains("N.F", await DoubtfulAsync(("f.cs", "[Danger] class F { }")));
        await DoubtfulAsync(("own.cs", "class Manual\t:\tExplicitAttribute\r\n{\r\n}\r\n"), ("derived.cs", "class SlowAttribute : Manual { }"), ("f.cs", "class F { }"));
        Assert.Contains("N.F", await DoubtfulAsync(("f.cs", "[Slow] class F { }")));
        File.Delete(repo.Combine("derived.cs"));
        File.Delete(repo.Combine("own.cs"));
        File.Delete(repo.Combine("f.cs"));
        Assert.Equal(["N.Child(1,\"a.b\")", "N.Gone", "N.Slow", "N.Slow+Inner`1"], await DoubtfulAsync(("b.cs", "[Test, Explicit]\nclass Slow\n{ class Inner<T> { } }"),
            ("c c.cs", "sealed class Child : Slow { }"), ("d.fs", "type F() =\n  member _.X = 1")));
        Assert.Equal(6, (await DoubtfulAsync(("e.cs", "[assembly: Explicit(\"all\")]"))).Length);
    }

    [Fact]
    public void A_solution_lists_projects_and_no_comments_or_folders()
    {
        Assert.Equal(["a/A.csproj", "R&D/B.fsproj"], TestProjectFinder.ProjectsIn("""
            \uFEFF<Solution>
              <!-- <Project Path="Old/Old.csproj" /> -->
              <Folder Name="/a/"><Project Path="a/A.csproj"><BuildDependency Project="Gone.csproj" /></Project></Folder>
              <Project Path="R&amp;D/B.fsproj" /><Project Path="web/web.esproj" />
            </Solution>
            """.Replace("\\uFEFF", "\uFEFF"), xml: true));
        Assert.Equal([@"a\A.csproj", @"b b\B.vbproj"], TestProjectFinder.ProjectsIn(
            "Microsoft Visual Studio Solution File\r\n# Project(\"{1}\") = \"Old\", \"Old.csproj\", \"{2}\"\r\nProject(\"{1}\") = \"A\", \"a\\A.csproj\", \"{3}\"\r\n\tEndProject\r\n" +
            "\tProject(\"{1}\")=\"B\",\"b b\\B.vbproj\", \"{4}\"\r\nProject(\"{5}\") = \"docs\", \"docs\", \"{6}\"\r\n", xml: false));
        Assert.Null(TestProjectFinder.ProjectsIn("<Solution>", xml: true));
        Assert.Null(TestProjectFinder.ProjectsIn("<Solution><Project Path=\"A.csproj\" /><Folder Name=\"/a/\"><Project Path=\"A.csproj\" /></Folder></Solution>", xml: true));
        Assert.Null(TestProjectFinder.ProjectsIn("<Solution><Project Path=\"T/A.csproj\" /><Project Path=\"T\\A.csproj\" /></Solution>", xml: true));
    }

    [Theory]
    [InlineData("""<Solution><Project Path="A.csproj" /></Solution>""", 0)]
    [InlineData("""<Solution><Project Path="A.csproj"><BuildType Solution="Debug|*" Project="Release" /><Platform Solution="*|x64" Project="x64" /></Project></Solution>""", 0)]
    [InlineData("""<Solution><Project Path="A.csproj"><BuildType Solution="Release|*" Project="Debug" /></Project></Solution>""", 1)]
    [InlineData("""<Solution><Project Path="A.csproj"><Build Project="false" /></Project><Project Path="web.esproj"><Build Project="false" /></Project></Solution>""", 1)]
    [InlineData("""<Solution><Configurations><Platform Name="x64" /></Configurations><Project Path="A.csproj"><Platform Project="x64" /></Project></Solution>""", 1)]
    [InlineData("""<Solution><Configurations><Platform Name="Any CPU" /><Platform Name="x64" /></Configurations><Project Path="A.csproj"><Platform Solution="*|x64" Project="x64" /></Project></Solution>""", 0)]
    [InlineData("Release|Any CPU:Release|Any CPU", 0)]
    [InlineData("Release|Any CPU:Release|Any CPU,Release|x64:Release|x64", 0)]
    [InlineData("Release|x64:Release|x64", 1)]
    [InlineData("Release|Any CPU:Debug|Any CPU", 1)]
    public void A_solution_may_build_a_project_otherwise_than_as_Release_for_any_CPU(string solution, int count)
    {
        var xml = solution[0] == '<';
        if (!xml)
        {
            var maps = solution.Split(',').Select(m => m.Split(':')).ToList();
            solution = "Project(\"{1}\") = \"A\", \"A.csproj\", \"{A-1}\"\r\nEndProject\r\nProject(\"{2}\") = \"docs\", \"docs\", \"{D-1}\"\r\nEndProject\r\nGlobal\r\n" +
                string.Concat(maps.Select(m => $"\t\t{m[0]} = {m[0]}\r\n")) + string.Concat(maps.Select(m => $"\t\t{{A-1}}.{m[0]}.ActiveCfg = {m[1]}\r\n\t\t{{A-1}}.{m[0]}.Build.0 = {m[1]}\r\n"));
        }
        Assert.Equal(count, TestProjectFinder.BuiltOtherwise(solution, xml));
    }

    [Fact]
    public void Start_up_never_outweighs_the_work_of_a_shard()
    {
        // A large project as measured: 49 s start-up, 0.276 s of wall per class second, 4,096 class seconds.
        var classes = Enumerable.Range(1, 100).ToDictionary(i => $"Ns.C{i:000}", _ => 40.96);
        var timings = Timings("Shop.Tests", classes, (334.7, 1018.646), (240.5, 725.397), (357, 1061.899), (393, 1289.95));
        Assert.Equal(6, AutoPlan.Build("Demo", new RepoSettings(), ["Shop.Tests.csproj"], timings).Plan.Shards.Count);
        // A 60 s target with 49 s of start-up: shards still get 49 s of work each, not 11 s.
        Assert.Equal(24, AutoPlan.Build("Demo", new RepoSettings(ShardSeconds: 60), ["Shop.Tests.csproj"], timings).Plan.Shards.Count);
    }

    [Fact]
    public void A_number_of_shards_that_proved_quicker_wins_over_what_the_model_expects()
    {
        // As measured: NUnit, whose start-up grows with the classes in a shard's filter. The model says two shards; four took 52 s.
        var classes = Enumerable.Range(1, 100).ToDictionary(i => $"Ns.C{i:000}", _ => 0.76);
        (double, double)[] shards = [(31.2, 28.5), (40.6, 16.3), (46.8, 16.1), (52.3, 15.4), (83.6, 71.9)];
        int Count(int slots, params (int Shards, double Seconds)[] ran)
        {
            var timings = Timings("Tiny.Tests", classes, shards);
            foreach (var (n, seconds) in ran)
                timings.Projects["Tiny.Tests"].Splits[n] = new TimingStore.Split(seconds, 4, 100);
            return AutoPlan.Build("Demo", new RepoSettings(), ["Tiny.Tests.csproj"], timings, slots: slots).Plan.Shards.Count;
        }
        Assert.Equal(2, Count(4));
        Assert.Equal(4, Count(4, (1, 83.6), (4, 52.3)));
        Assert.Equal(4, Count(4, (1, 83.6), (4, 52.3), (2, 135)));
        Assert.Equal(1, Count(4, (1, 50), (4, 90), (2, 80)));
        Assert.Equal(2, Count(4, (2, 80), (4, 76))); // no more than a tenth: stay
        Assert.Equal(2, Count(3, (4, 52.3))); // other machines than then
    }

    [Fact]
    public void Test_projects_of_one_name_in_different_folders_keep_their_own_timings()
    {
        var timings = new TimingStore
        {
            Projects =
            {
                ["a/Tests.csproj"] = new() { Classes = new(Enumerable.Range(1, 10).ToDictionary(i => $"A.C{i}", _ => 100.0)), Shards = [new(1000, 1000)] },
                ["b/Tests.csproj"] = new() { Classes = new() { ["B.Only"] = 1 }, Shards = [new(5, 1)] },
            },
        };
        var r = AutoPlan.Build("Demo", new RepoSettings(), ["a/Tests.csproj", "b/Tests.csproj"], timings);
        Assert.Equal(5, r.Plan.Shards.Count(s => s.Project == "a/Tests.csproj"));
        Assert.Single(r.Plan.Shards, s => s.Project == "b/Tests.csproj");
        Assert.All(r.Plan.Shards.Where(s => s.Project == "a/Tests.csproj"), s => Assert.DoesNotContain("B.Only", s.Filter ?? ""));

        // An old entry under the bare name is not used for either: it is ambiguous, and both say they have no timings.
        var old = new TimingStore { Projects = { ["Tests"] = new() { Classes = new() { ["X.Y"] = 1000 }, Shards = [new(1000, 1000)] } } };
        var both = AutoPlan.Build("Demo", new RepoSettings(), ["a/Tests.csproj", "b/Tests.csproj"], old);
        Assert.Equal(2, both.Plan.Shards.Count);
        Assert.Equal(2, both.Notes.Count(n => n.EndsWith("no timings yet, one shard (later runs split it when it is long)", StringComparison.Ordinal)));
    }

    [Fact]
    public void A_fixed_shard_count_wins_and_is_capped_by_the_number_of_classes()
    {
        var timings = Timings("Big.Tests", new() { ["A.X"] = 1, ["A.Y"] = 1 }, (5, 2));
        var settings = RepoSettingsFile.Parse("""{ "projects": { "Big.Tests": { "shards": 6 } } }""");
        var r = AutoPlan.Build("Demo", settings, ["Big.Tests/Big.Tests.csproj"], timings);
        Assert.Equal(2, r.Plan.Shards.Count);
        Assert.Equal("FullyQualifiedName!~A.X.", r.Plan.Shards[1].Filter);
    }

    [Fact]
    public void Class_names_contained_in_one_another_stay_in_one_group()
    {
        var groups = AutoPlan.ClassGroups(["Tests.A", "Integration.Tests.A", "Tests.B", "Tests.AB"]);
        Assert.Contains(groups, g => g.SequenceEqual(["Integration.Tests.A", "Tests.A"]));
        Assert.Contains(groups, g => g.SequenceEqual(["Tests.B"]));
        Assert.Contains(groups, g => g.SequenceEqual(["Tests.AB"]));
    }

    [Fact]
    public void A_fixture_whose_name_NUnits_filter_cannot_read_is_in_no_filter()
    {
        var store = new TimingStore();
        string[] odd = ["Fast path", "Ns.F(\"x\\\"y\")"];
        store.Projects["T.csproj"] = new TimingStore.ProjectTimings { Classes = new(((string[])["Ns.A", "Ns.B", "Ns.C", "Ns.D", .. odd]).ToDictionary(c => c, _ => 10.0), StringComparer.Ordinal), Shards = [new(60, 60)] };
        var shards = AutoPlan.Build("r", new RepoSettings { Projects = new Dictionary<string, ProjectSettings> { ["T"] = new(3) } }, ["T.csproj"], store).Plan.Shards;
        Assert.Equal(3, shards.Count);
        Assert.All(shards, s => Assert.DoesNotMatch("Fast|Ns.F", s.Filter));
        Assert.DoesNotContain("FullyQualifiedName~", shards[^1].Filter);
    }

    [Fact]
    public void An_empty_IsTestProject_means_no_only_once_the_project_is_restored()
    {
        using var tmp = new TempDir();
        var assets = tmp.Combine("project.assets.json");
        string Json(string value, string assetsFile) => $$"""{ "Properties": { "IsTestProject": "{{value}}", "ProjectAssetsFile": "{{assetsFile}}" } }""";
        Assert.True(TestProjectFinder.Evaluated(Json("true", "")));
        Assert.False(TestProjectFinder.Evaluated(Json("false", "")));
        Assert.Null(TestProjectFinder.Evaluated(Json("", assets)));
        File.WriteAllText(assets, "{}");
        Assert.False(TestProjectFinder.Evaluated(Json("", assets)));
        // Restored, but before it had this package.
        var withPackages = Json("", assets)[..^2] + """, "Items": { "PackageReference": [ { "Identity": "FSharp.Core", "IsImplicitlyDefined": "true" }, { "Identity": "Own.Testing" } ] } }""";
        Assert.Null(TestProjectFinder.Evaluated(withPackages));
        File.WriteAllText(assets, """{ "libraries": { "own.testing/1.0.0": {} } }""");
        Assert.False(TestProjectFinder.Evaluated(withPackages));
        Assert.Null(TestProjectFinder.Evaluated("not json"));
    }

    [Fact]
    public void A_testing_platform_application_counts_whatever_else_it_says()
    {
        const string xunitV3 = """{ "Properties": { "IsTestProject": "", "IsTestingPlatformApplication": "true", "ProjectAssetsFile": "/dev/null" } }""";
        Assert.True(TestProjectFinder.Evaluated(xunitV3));
        Assert.True(TestProjectFinder.Evaluated("""{ "Properties": { "IsTestProject": "false", "IsTestingPlatformApplication": "true" } }"""));
    }

    [Theory]
    [InlineData("Microsoft.NET.Test.Sdk", true)]
    [InlineData("xunit.v3.mtp-v2", true)]
    [InlineData("xunit.v3.core.mtp-v1", true)]
    [InlineData("TUnit", true)]
    [InlineData("xunit.v3.assert", false)]
    [InlineData("NUnit.Analyzers", false)]
    public void Before_a_restore_the_package_references_say_whether_it_is_a_test_project(string package, bool expected) =>
        Assert.Equal(expected, TestProjectFinder.ReferencesTestPackage($$"""{ "Properties": {}, "Items": { "PackageReference": [ { "Identity": "X" }, { "Identity": "{{package}}" } ] } }"""));

    [Fact]
    public void Class_names_that_differ_only_in_case_stay_together_too() =>
        Assert.Single(AutoPlan.ClassGroups(["Ns.Api.X", "Ns.API.X"]));

    [Fact]
    public void The_wall_time_model_fits_start_up_and_rate_and_falls_back_to_a_ratio()
    {
        var (startup, rate) = AutoPlan.Model([new(110, 200), new(210, 400)])!.Value;
        Assert.Equal((10, 0.5), (Math.Round(startup, 3), Math.Round(rate, 3)));
        Assert.Equal((0, 0.5), AutoPlan.Model([new(100, 200)])!.Value);
        Assert.Null(AutoPlan.Model([]));
    }

    [Fact]
    public void Filter_values_are_escaped()
    {
        var timings = Timings("T", new() { ["N.A=1"] = 500, ["N.B(2)"] = 500 }, (500, 1000));
        var r = AutoPlan.Build("Demo", new RepoSettings(), ["T.csproj"], timings);
        Assert.Equal([@"FullyQualifiedName~N.A\=1.", @"FullyQualifiedName!~N.A\=1."], r.Plan.Shards.Select(s => s.Filter));
    }

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="17" /></ItemGroup></Project>""", true)]
    [InlineData("""<Project Sdk="MSTest.Sdk/3.6.0"></Project>""", true)]
    [InlineData("""<Project><ItemGroup><PackageReference Include="xunit.v3" Version="3" /></ItemGroup></Project>""", true)]
    [InlineData("""<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>""", true)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="xunit.v3.assert" Version="3" /></ItemGroup></Project>""", false)]
    public void A_project_file_says_whether_it_is_a_test_project(string csproj, bool expected) =>
        Assert.Equal(expected, TestProjectFinder.IsTestProjectText(csproj));

    [Theory]
    [InlineData("""{ "shardSeconds": 5 }""", "shardSeconds")]
    [InlineData("""{ "shardTimeoutMinutes": 0 }""", "shardTimeoutMinutes")]
    [InlineData("""{ "projects": { "X": { "shards": 0 } } }""", "projects.X.shards")]
    [InlineData("""{ "testProjects": ["../x.csproj"] }""", "testProjects")]
    [InlineData("""{ "environment": { "appHost": "x.txt" } }""", "environment.appHost")]
    [InlineData("""{ "repoName": "a b" }""", "repoName")]
    public void Bad_repo_settings_name_the_field(string json, string field) =>
        Assert.Contains(field, Assert.Throws<PlanException>(() => RepoSettingsFile.Parse(json)).Message);

    [Fact]
    public void The_timing_store_is_seeded_from_earlier_runs_newest_last()
    {
        using var tmp = new TempDir();
        foreach (var (run, sec) in new[] { ("20260101-000000-a", 1.0), ("20260102-000000-b", 2.0) })
        {
            Directory.CreateDirectory(tmp.Combine("runs", run));
            File.WriteAllText(tmp.Combine("runs", run, "class-timings.json"),
                $$"""{ "version": 1, "projects": { "T": { "N.A": {{sec}} } } }""");
        }
        Assert.Equal(2.0, TimingStore.Load(tmp.Path).Projects["T"].Classes["N.A"]);
        new TimingStore { Projects = { ["T"] = new() { Classes = { ["N.B"] = 3 } } } }.Save(tmp.Path);
        Assert.Equal(["N.B"], TimingStore.Load(tmp.Path).Projects["T"].Classes.Keys);
    }

    [Fact]
    public void Runs_from_before_flock_planned_give_wall_time_samples_from_their_TRX_files()
    {
        using var tmp = new TempDir();
        var run = tmp.Combine("runs", "20261216-055501-46b38c");
        Directory.CreateDirectory(Path.Combine(run, "desktop"));
        File.WriteAllText(Path.Combine(run, "class-timings.json"), """{ "version": 1, "projects": { "Shop.Tests": { "Shop.Tests.Media.UploadTests": 1.75 } } }""");
        File.Copy(TestPaths.TestData("sample.trx"), Path.Combine(run, "desktop", "Shop.Tests-shard-1.trx"));
        File.Copy(TestPaths.TestData("sample.trx"), Path.Combine(run, "desktop", "Shop.Tests-shard-1.attempt2.trx"));
        var sample = Assert.Single(TimingStore.Load(tmp.Path).Projects["Shop.Tests"].Shards);
        Assert.Equal(9, sample.WallSeconds);
        Assert.True(sample.ClassSeconds > 0);

        // A run that covered only a sliver of the project (a filtered plan) gives no samples: its rate would be absurd.
        File.WriteAllText(Path.Combine(run, "class-timings.json"), """{ "version": 1, "projects": { "Shop.Tests": { "Shop.Tests.Media.UploadTests": 1000 } } }""");
        Assert.Empty(TimingStore.Load(tmp.Path).Projects["Shop.Tests"].Shards);
    }

    [Fact]
    public async Task Test_projects_are_found_in_the_snapshot_and_remembered_until_a_project_file_changes()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        Directory.CreateDirectory(repo.Combine("A.Tests"));
        Directory.CreateDirectory(repo.Combine("Lib"));
        Directory.CreateDirectory(repo.Combine("tësts"));
        // Evaluated by MSBuild: kept until a project file changes.
        const string sdkProject = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>""";
        File.WriteAllText(repo.Combine("A.Tests", "A.Tests.csproj"), sdkProject);
        File.WriteAllText(repo.Combine("tësts", "Ü.Tests.csproj"), sdkProject);
        File.WriteAllText(repo.Combine("Lib", "Lib.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>false</IsTestProject></PropertyGroup></Project>""");
        var snap = await Snapshot.CreateAsync(repo.Path, Ct);
        var logged = new List<string>();
        var flockDir = repo.Combine(".flock");
        string[] both = ["A.Tests/A.Tests.csproj", "tësts/Ü.Tests.csproj"];
        Assert.Equal(both, (await TestProjectFinder.FindAsync(repo.Path, snap.Commit, flockDir, logged.Add, Ct)).Keys.Order(StringComparer.Ordinal));
        Assert.Single(logged);
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(flockDir, ".gitignore")));
        Assert.Equal(both, (await TestProjectFinder.FindAsync(repo.Path, snap.Commit, flockDir, logged.Add, Ct)).Keys.Order(StringComparer.Ordinal));
        Assert.Single(logged);

        // What says which runtime a project may use counts as one.
        File.WriteAllText(repo.Combine("A.Tests", "runtimeconfig.template.json"), """{ "rollForward": "Major" }""");
        snap = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.Equal(["A.Tests/A.Tests.csproj"], (await TestProjectFinder.FindAsync(repo.Path, snap.Commit, flockDir, logged.Add, Ct)).RollForward);

        // Not valid for MSBuild: the file is read, and that answer is not kept (a restore can change it).
        File.WriteAllText(repo.Combine("Lib", "Lib.csproj"), """<Project><ItemGroup><PackageReference Include="NUnit" Version="4" /></ItemGroup>""");
        snap = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.Equal(["A.Tests/A.Tests.csproj", "Lib/Lib.csproj", "tësts/Ü.Tests.csproj"],
            (await TestProjectFinder.FindAsync(repo.Path, snap.Commit, flockDir, logged.Add, Ct)).Keys.Order(StringComparer.Ordinal));
        Assert.Contains(logged, l => l.StartsWith("dotnet msbuild could not read 1 project file", StringComparison.Ordinal));
        var count = logged.Count;
        await TestProjectFinder.FindAsync(repo.Path, snap.Commit, flockDir, logged.Add, Ct);
        Assert.True(logged.Count > count);
    }

    [Fact]
    public async Task A_restored_project_of_several_frameworks_is_asked_for_each_and_an_unrestored_one_not_again()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "obj/\n", Ct);
        // As with Microsoft.NET.Test.Sdk 18 after a restore: only the build for one framework says that it is a test project.
        foreach (var (name, test) in new[] { ("A.Tests", "true"), ("Lib", "") })
        {
            Directory.CreateDirectory(repo.Combine(name, "obj"));
            await File.WriteAllTextAsync(repo.Combine(name, "obj", "project.assets.json"), "{}", Ct);
            await File.WriteAllTextAsync(repo.Combine(name, $"{name}.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net48;net10.0</TargetFrameworks><ProjectAssetsFile>$(MSBuildProjectDirectory)/obj/project.assets.json</ProjectAssetsFile>
                <IsTestProject Condition="'$(TargetFramework)' == 'net10.0'">{test}</IsTestProject></PropertyGroup></Project>
                """, Ct);
        }
        Directory.CreateDirectory(repo.Combine("New.Tests"));
        await File.WriteAllTextAsync(repo.Combine("New.Tests", "New.Tests.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup></Project>""", Ct);
        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        var log = new List<string>();
        async Task<string[]> FindAsync() => [.. (await TestProjectFinder.FindAsync(repo.Path, commit, repo.Combine(".flock"), log.Add, Ct)).Keys.Order(StringComparer.Ordinal)];
        Assert.Equal(["A.Tests/A.Tests.csproj", "New.Tests/New.Tests.csproj"], await FindAsync());

        // Not restored: known by its package, and asked again once it is.
        var cache = repo.Combine(".flock", "test-projects.json");
        var written = File.GetLastWriteTimeUtc(cache);
        Assert.Equal(["A.Tests/A.Tests.csproj", "New.Tests/New.Tests.csproj"], await FindAsync());
        Assert.Equal(written, File.GetLastWriteTimeUtc(cache)); // nobody asked
        Directory.CreateDirectory(repo.Combine("New.Tests", "obj"));
        await File.WriteAllTextAsync(repo.Combine("New.Tests", "obj", "project.assets.json"), "{}", Ct);
        await FindAsync();
        Assert.NotEqual(written, File.GetLastWriteTimeUtc(cache));
    }

    [Fact]
    public async Task Test_projects_in_FSharp_and_Visual_Basic_count_too()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        foreach (var name in new[] { "F.Tests.fsproj", "V.Tests.vbproj" })
        {
            Directory.CreateDirectory(repo.Combine(name[..1]));
            File.WriteAllText(repo.Combine(name[..1], name),
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="xunit" Version="2.9.3" /></ItemGroup></Project>""");
        }
        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        Assert.Equal(["F/F.Tests.fsproj", "V/V.Tests.vbproj"],
            (await TestProjectFinder.FindAsync(repo.Path, commit, repo.Combine(".flock"), _ => { }, Ct)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["F/F.Tests.fsproj"], RepoSettingsFile.Parse("""{ "testProjects": ["F/F.Tests.fsproj"] }""").TestProjects);
    }

    [Fact]
    public void Retries_can_be_switched_off_in_the_repository_or_for_one_run()
    {
        var options = new TestRunOptions(null, false, null, false);
        Assert.Equal(2, options.Scheduling(new RepoSettings()).MaxAttempts);
        Assert.Equal(1, options.Scheduling(RepoSettingsFile.Parse("""{ "retry": false }""")).MaxAttempts);
        Assert.Equal(1, (options with { NoRetry = true }).Scheduling(RepoSettingsFile.Parse("""{ "retry": true }""")).MaxAttempts);
    }

    [Fact]
    public void The_plan_names_the_runtime_each_shard_needs_unless_the_project_rolls_forward()
    {
        var frameworks = new Dictionary<string, IReadOnlyList<string>> { ["A.csproj"] = ["net8.0", "net10.0"], ["B.csproj"] = ["net8.0"], ["C.csproj"] = ["net8.0"], ["D.csproj"] = [] };
        var plan = AutoPlan.Build("Demo", new RepoSettings(), [.. frameworks.Keys], new TimingStore(), frameworks, rollForward: new HashSet<string> { "C.csproj" }).Plan;
        Assert.Equal([("A-net8.0", "net8.0"), ("A-net10.0", "net10.0"), ("B", "net8.0"), ("C", null), ("D", null)], plan.Shards.Select(s => (s.Id, s.Runtime)));
        Assert.Equal(plan.Shards.Select(s => s.Runtime), PlanParser.Parse(PlanParser.Serialize(plan)).Shards.Select(s => s.Runtime));
    }

    [Fact]
    public async Task A_suite_that_other_machines_do_not_speed_up_runs_here_once_that_is_known()
    {
        var store = new TimingStore();
        store.RecordRun("fleet", 300, 240, ["a", "b"]);
        Assert.Null(store.SecondsIn("fleet")); // their first builds overlap with the tests
        store.RecordRun("fleet", 90, 14, ["b", "a"]);
        store.RecordRun("fleet", 68, 14, ["a", "b"]);
        Assert.Equal(68, store.SecondsIn("fleet"));
        Assert.Null(store.QuickerHere("fleet"));
        store.RecordRun(TimingStore.Local, 160, 105, ["local"]);
        Assert.Equal((65, 68), store.QuickerHere("fleet")); // without most of the first build
        Assert.Null(store.QuickerHere("ssh"));

        // The next runs replace the guess, and a suite that has grown goes back.
        store.RecordRun(TimingStore.Local, 73, 8, ["local"]);
        Assert.Null(store.QuickerHere("fleet"));
        for (var i = 0; i < 9; i++)
            store.RecordRun("fleet", 100 + i, 14, ["a"]);
        Assert.Equal((73, 107), store.QuickerHere("fleet"));
        Assert.Equal(5, store.Runs.Count(r => r.Mode == "fleet"));
        using var dir = new TempDir();
        store.Save(dir.Path);
        Assert.Equal((73, 107), TimingStore.Load(dir.Path).QuickerHere("fleet"));

        // Runs of another size of the suite (a branch, say) or on other machines than those set up now do not count.
        TimingStore Known(int here, int there, string machines)
        {
            var s = new TimingStore();
            foreach (var _ in new[] { 1, 2 })
                s.RecordRun("fleet", 100, 14, ["a"], there, machines);
            s.RecordRun(TimingStore.Local, 60, 8, ["local"], here);
            return s;
        }
        Assert.Equal((60, 100), Known(1000, 1050, "a:1").QuickerHere("fleet", "a:1"));
        Assert.Null(Known(3000, 1000, "a:1").QuickerHere("fleet", "a:1"));
        Assert.Null(Known(1000, 1000, "a:1").QuickerHere("fleet", "a:1 b:2"));
        var grown = Known(1000, 1000, "a:1");
        grown.RecordRun("fleet", 40, 30, ["a", "b"], 1000, "a:1 b:2");
        Assert.Null(grown.QuickerHere("fleet", "a:1 b:2")); // its first run there has builds in it

        var log = new List<string>();
        await File.WriteAllTextAsync(dir.Combine("fleet.json"), "{}", Ct);
        var options = new TestRunOptions(null, false, null, false, FleetFile: dir.Combine("fleet.json"));
        Assert.Equal(RunMode.Local, (await ModeSelection.ResolveAsync(options, log.Add, Ct, store)).Mode);
        Assert.Equal(["mode: this machine only: this suite takes 73 s here and 107 s on the fleet (--fleet runs it there)"], log);
        Assert.Equal(RunMode.Fleet, (await ModeSelection.ResolveAsync(options with { Mode = RunMode.Fleet }, log.Add, Ct, store)).Mode);
    }

    [Fact]
    public void This_machine_alone_is_estimated_from_the_shards_of_other_machines()
    {
        var store = Timings("A", new() { ["N.A"] = 40, ["N.B"] = 20 }, (35, 40), (20, 20));
        Shard[] plan = [new("a-1", "A.csproj", null, null), new("a-2", "A.csproj", null, null)];
        store.Projects["A.csproj"] = store.Projects["A"];
        Assert.Equal(10 + 5 + 0.75 * 60, store.EstimateHere(plan, 1));
        Assert.Null(store.EstimateHere([.. plan, new("b", "B.csproj", null, null)], 1));
    }

    [Fact]
    public void A_target_framework_nobody_has_is_answered_with_those_there_are()
    {
        var error = Assert.Throws<PlanException>(() => AutoPlan.Build("Demo", new RepoSettings { Frameworks = ["net7.0"] }, ["A.csproj"], new TimingStore(),
            new Dictionary<string, IReadOnlyList<string>> { ["A.csproj"] = ["net8.0", "net10.0"] }));
        Assert.Equal("no test project targets net7.0; they target net10.0, net8.0", error.Message);
    }

    [Fact]
    public async Task Without_the_sdk_the_repository_asks_for_there_is_no_plan_rather_than_half_of_one()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        File.WriteAllText(repo.Combine("global.json"), """{ "sdk": { "version": "99.0.100", "rollForward": "disable" } }""");
        File.WriteAllText(repo.Combine("A.Tests.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" Version="2" /></ItemGroup></Project>""");
        File.WriteAllText(repo.Combine("B.Tests.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />"""); // its packages come from a props file
        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        var error = await Assert.ThrowsAsync<PlanException>(() => TestProjectFinder.FindAsync(repo.Path, commit, repo.Combine(".flock"), _ => { }, Ct));
        Assert.Equal("this repository asks for the .NET SDK 99.0.100 (global.json), which is not installed here; install it, or name the test projects in .flock.json (\"testProjects\")", error.Message);
        Assert.Equal(["B.Tests.csproj"], (await TestProjectFinder.FindAsync(repo.Path, commit, repo.Combine(".flock"), _ => { }, Ct, ["B.Tests.csproj"])).Keys);
    }

    [Fact]
    public async Task Docker_is_asked_for_only_where_the_tests_look_like_they_need_it()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        File.WriteAllText(repo.Combine("A.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        await Git.RunAsync(repo.Path, ["add", "-A"], Ct);
        var plan = new TestPlan("A", null, [new Shard("a", "A.csproj", null, null)]);
        Assert.False((await HostSetup.DiscoverAsync(repo.Path, plan, null, Ct)).Docker);
        Assert.True((await HostSetup.DiscoverAsync(repo.Path, plan with { Environment = new EnvironmentSpec("H.csproj") }, null, Ct)).Docker);
        Assert.True((await HostSetup.DiscoverAsync(repo.Path, plan with { Shards = [new Shard("a", "A.csproj", null, null, ["docker"])] }, null, Ct)).Docker);
        Assert.True((await HostSetup.DiscoverAsync(repo.Path, null, null, Ct)).Docker);
        File.WriteAllText(repo.Combine("Directory.Packages.props"), """<Project><ItemGroup><PackageVersion Include="Testcontainers.PostgreSql" Version="4.0.0" /></ItemGroup></Project>""");
        await Git.RunAsync(repo.Path, ["add", "-A"], Ct);
        Assert.True((await HostSetup.DiscoverAsync(repo.Path, plan, null, Ct)).Docker);

        var bare = new HostInventory("dev", "apt-get", "2.43", [], true, "missing", null, null, "~/.dotnet");
        Assert.NotEmpty(HostSetup.RootCommandsFor(bare));
        Assert.Empty(HostSetup.RootCommandsFor(bare, docker: false));
    }

    [Fact]
    public void Misspelled_settings_are_named()
    {
        Assert.Equal(["shardSecond", "environment.apphost", "projects.Shop.Tests.shard"], RepoSettingsFile.UnknownKeys("""
            { // comment
              "$schema": "x", "shardSecond": 100, "filter": "a", "environment": { "apphost": "x" }, "projects": { "Shop.Tests": { "shard": 2, "requires": [] } },
            }
            """));
        Assert.Empty(RepoSettingsFile.UnknownKeys("""{ "repoName": "a", "runsettings": "r", "requires": [], "testProjects": [], "exclude": [], "shardSeconds": 60 }"""));
        Assert.Empty(RepoSettingsFile.UnknownKeys("not json"));
    }

    [Fact]
    public void A_suite_whose_shards_take_long_to_start_gets_no_more_of_them_than_help_and_keeps_its_plan()
    {
        // As measured: 21,000 tiny NUnit tests, 76 s in one piece; a quarter of the work still takes 40 s.
        var classes = Enumerable.Range(0, 60).ToDictionary(i => $"N.C{i:00}", _ => 1.1);
        TimingStore.ShardSample whole = new(76, 66);
        TimingStore.ShardSample[] split = [new(40, 17), new(41, 16), new(39, 16), new(42, 17)];
        var samples = TimingStore.Keep(split, [whole]);
        int Shards(IReadOnlyList<TimingStore.ShardSample> s) => AutoPlan.Build("Demo", new RepoSettings(), ["T.csproj"],
            Timings("T", classes, [.. s.Select(x => (x.WallSeconds, x.ClassSeconds))]), slots: 2).Plan.Shards.Count;
        Assert.Equal(2, Shards(samples)); // more would each cost their 30 s of start-up again
        // The next runs' samples, all of one length, do not make it forget.
        for (var i = 0; i < 30; i++)
            samples = TimingStore.Keep([new(52 + i % 3, 33), new(53, 33)], samples);
        Assert.Equal(TimingStore.KeptSamples, samples.Count);
        Assert.Contains(whole, samples);
        Assert.Equal(2, Shards(samples));
    }

    [Fact]
    public void A_short_suite_in_one_project_is_split_for_the_machines_there_are()
    {
        // 90 s in one project: far below the default of 240 s a shard.
        var classes = Enumerable.Range(0, 30).ToDictionary(i => $"N.C{i:00}", _ => 3.0);
        var timings = Timings("Shop.Tests", classes, (90, 90));
        int Shards(int slots, RepoSettings? s = null) => AutoPlan.Build("Demo", s ?? new RepoSettings(), ["Shop.Tests.csproj"], timings, slots: slots).Plan.Shards.Count;

        Assert.Equal(1, Shards(1)); // nobody to share with
        Assert.Equal(4, Shards(2)); // two each; a fifth would leave one of them waiting
        Assert.Equal(5, Shards(8)); // 20 s each: less would be mostly start-up
        Assert.Equal(1, Shards(8, new RepoSettings(ShardSeconds: 240))); // the repository's word counts
        // A long suite keeps the default.
        var known = new TimingStore.ProjectTimings { Classes = new(classes.ToDictionary(c => c.Key, _ => 100.0)), Shards = [new(3000, 3000)] };
        Assert.Equal(240, AutoPlan.TargetSeconds([known, null], 4));
        Assert.Equal(125, AutoPlan.TargetSeconds([known], 8));
    }

    [Fact]
    public async Task Without_fleet_json_or_hosts_json_the_run_stays_on_this_machine()
    {
        using var tmp = new TempDir();
        var lines = new List<string>();
        var (mode, _) = await ModeSelection.ResolveAsync(
            new TestRunOptions(null, false, null, false, HostsConfigPath: tmp.Combine("hosts.json"), FleetFile: tmp.Combine("fleet.json")), lines.Add, Ct);
        Assert.Equal(RunMode.Local, mode);
        Assert.Equal("mode: this machine only (no fleet.json or hosts.json)", Assert.Single(lines));

        File.WriteAllText(tmp.Combine("hosts.json"), """[{ "name": "a", "ssh": "u@a" }]""");
        File.WriteAllText(tmp.Combine("fleet.json"), """{ "clusterId": "x", "redis": "127.0.0.1:1", "tlsDir": "/nonexistent" }""");
        lines.Clear();
        (mode, _) = await ModeSelection.ResolveAsync(
            new TestRunOptions(null, false, null, false, HostsConfigPath: tmp.Combine("hosts.json"), FleetFile: tmp.Combine("fleet.json")), lines.Add, Ct);
        Assert.Equal(RunMode.Ssh, mode);
        Assert.StartsWith("fleet: ", Assert.Single(lines));
        Assert.EndsWith($"running on the SSH hosts of {tmp.Combine("hosts.json")}", lines[0]);
    }

    [Fact]
    public void A_failed_run_leaves_a_plan_of_only_its_failed_tests_and_unfinished_shards_and_its_timings()
    {
        using var tmp = new TempDir();
        var trx = tmp.Combine("s1.trx");
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        File.WriteAllText(tmp.Combine("s3.trx"), Trx.Empty);
        var s1 = new Shard("s1", "src/Shop.Tests/Shop.Tests.csproj", "A=1", 10, ["ffmpeg"]);
        var crashed = new Shard("s2", "src/Other.Tests/Other.Tests.csproj", "A=2", 5);
        var passed = new Shard("s3", "src/Other.Tests/Other.Tests.csproj", "A=3", 5);
        var notRun = new Shard("s4", "src/Other.Tests/Other.Tests.csproj", "A=4", 5);
        var plan = new TestPlan("Demo", null, [s1, crashed, passed, notRun]);
        var schedule = new ScheduleResult(
            [
                new ShardAttempt(s1, "a", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(9), 1, trx, null),
                new ShardAttempt(crashed, "a", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(1), 1, null, "crash"),
                new ShardAttempt(passed, "a", 1, AttemptOutcome.Passed, TimeSpan.FromSeconds(1), 0, tmp.Combine("s3.trx"), null),
            ],
            [new HostRunStatus("a", true, null)], [notRun], false);

        var rerun = PlanParser.Parse(PlanParser.Serialize(Results.RerunPlan(plan, schedule)!));
        Assert.Equal(["s1-failed", "s2", "s4"], rerun.Shards.Select(s => s.Id));
        // An attempt that aborted after a failure: the tests after the crash never ran, so the whole shard goes again.
        var aborted = schedule with { Attempts = [schedule.Attempts[0] with { Output = "Test Run Aborted." }, .. schedule.Attempts.Skip(1)] };
        Assert.Equal("s1", Results.RerunPlan(plan, aborted)!.Shards[0].Id);
        Assert.Equal("FullyQualifiedName=Shop.Tests.Media.UploadTests.Rejects_empty_file", rerun.Shards[0].Filter);
        Assert.Equal(["ffmpeg"], rerun.Shards[0].Requires!);
        Assert.Null(Results.RerunPlan(new TestPlan("Demo", null, [passed]), schedule));

        // Only s1 left timings: Shop.Tests gets its classes and one wall-time sample; Other.Tests nothing.
        var store = new TimingStore();
        store.Record(plan.Shards, schedule, Results.ClassTimingsFrom(plan.Shards, schedule));
        Assert.Equal(["src/Shop.Tests/Shop.Tests.csproj"], store.Projects.Keys);
        Assert.Equal(9, Assert.Single(store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Shards).WallSeconds);

        // A rerun (or any plan from elsewhere) adds classes but never drops or shrinks them, nor replaces the samples.
        store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Classes["Shop.Tests.Gone"] = 1;
        store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Classes["Shop.Tests.Media.UploadTests"] = 300;
        store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Shards = [new(100, 50)];
        store.Record(plan.Shards, schedule, Results.ClassTimingsFrom(plan.Shards, schedule), wholeProjects: false);
        Assert.Contains("Shop.Tests.Gone", store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Classes.Keys);
        Assert.Equal(300, store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Classes["Shop.Tests.Media.UploadTests"]);
        Assert.Equal(100, Assert.Single(store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Shards).WallSeconds);
        store.Record(plan.Shards, schedule, Results.ClassTimingsFrom(plan.Shards, schedule));
        Assert.DoesNotContain("Shop.Tests.Gone", store.Projects["src/Shop.Tests/Shop.Tests.csproj"].Classes.Keys);
    }

    [Fact]
    public void The_progress_line_counts_shards_done_failed_and_running()
    {
        var p = new RunProgress(4);
        Assert.Equal("progress: preparing (agents, builds, environments), no shard started yet, 0:40 so far", p.Line(TimeSpan.FromSeconds(40)));
        p.Observe(new RunEvent { Type = EventTypes.ShardStarted, Shard = "a", Host = "desktop" });
        p.Observe(new RunEvent { Type = EventTypes.ShardStarted, Shard = "b", Host = "server" });
        p.Observe(new RunEvent { Type = EventTypes.ShardFinished, Shard = "a", Outcome = "passed" });
        p.Observe(new RunEvent { Type = EventTypes.ShardFinished, Shard = "b", Outcome = "failed" });
        p.Observe(new RunEvent { Type = EventTypes.ShardRetried, Shard = "b" });
        p.Observe(new RunEvent { Type = EventTypes.ShardStarted, Shard = "b", Host = "desktop" });
        p.Observe(new RunEvent { Type = EventTypes.ShardStarted, Shard = "c", Host = "server" });
        Assert.Equal("progress: 1 of 4 shards done, 2 running (b on desktop, c on server), 2:05 so far", p.Line(TimeSpan.FromSeconds(125)));
        p.Observe(new RunEvent { Type = EventTypes.ShardFinished, Shard = "c", Outcome = "failed" });
        Assert.StartsWith("progress: 2 of 4 shards done (1 failed), 1 running", p.Line(TimeSpan.Zero));
        p.Observe(new RunEvent { Type = EventTypes.ShardTimedOut, Shard = "b" });
        Assert.StartsWith("progress: 3 of 4 shards done (2 failed), 0 running", p.Line(TimeSpan.Zero));
    }

    [Fact]
    public void A_project_with_several_frameworks_runs_once_per_framework_that_runs_here()
    {
        var frameworks = new Dictionary<string, IReadOnlyList<string>>
        {
            ["a/Many.Tests.csproj"] = ["net462", "net8.0", "net10.0", "net10.0-windows"], ["b/One.Tests.csproj"] = ["net10.0"],
            ["c/Win.Tests.csproj"] = ["net48"], ["d/Unknown.Tests.csproj"] = [],
        };
        var timings = new TimingStore
        {
            Projects = { ["a/Many.Tests.csproj (net8.0)"] = new() { Classes = { ["N.A"] = 100, ["N.B"] = 100 }, Shards = [new(210, 200)] } },
        };
        var r = AutoPlan.Build("Demo", new RepoSettings(ShardSeconds: 120), [.. frameworks.Keys], timings, frameworks);
        Assert.Equal(["Many.Tests-net8.0-1", "Many.Tests-net8.0-2", "Many.Tests-net10.0", "One.Tests", "Unknown.Tests"], r.Plan.Shards.Select(s => s.Id));
        Assert.Equal(["net8.0", "net8.0", "net10.0", null, null], r.Plan.Shards.Select(s => s.Framework));
        Assert.Contains(r.Notes, n => n.StartsWith("net462 left out", StringComparison.Ordinal));
        Assert.Contains(r.Notes, n => n == "net48 left out, it does not run on Linux: Win.Tests");
        // The framework survives the plan file, and reaches dotnet test.
        var again = PlanParser.Parse(PlanParser.Serialize(r.Plan));
        Assert.Equal(r.Plan.Shards.Select(s => s.Framework), again.Shards.Select(s => s.Framework));
        var (cmd, _) = RemoteHostExecutor.ShardCommand(again.Shards[2], "j", "t.trx", null, null);
        Assert.Contains("-f net10.0", string.Join(' ', cmd));

        var one = AutoPlan.Build("Demo", new RepoSettings(Frameworks: ["net10.0"]), [.. frameworks.Keys], new TimingStore(), frameworks).Plan;
        Assert.Equal(["Many.Tests-net10.0", "One.Tests", "Unknown.Tests"], one.Shards.Select(s => s.Id));
        Assert.Contains("net48", Assert.Throws<PlanException>(() => AutoPlan.Build("Demo", new RepoSettings(), ["c/Win.Tests.csproj"], new TimingStore(), frameworks)).Message);
        Assert.Throws<PlanException>(() => PlanParser.Parse("""{ "repoName": "R", "shards": [ { "id": "a", "project": "A.csproj", "framework": "net10.0; rm" } ] }"""));
    }

    [Fact]
    public void A_TUnit_project_is_not_split()
    {
        var timings = new TimingStore { Projects = { ["T.csproj"] = new() { Whole = true, Classes = { ["N.A"] = 1000, ["N.B"] = 1000 }, Shards = [new(2000, 2000)] } } };
        Assert.Equal("T", Assert.Single(AutoPlan.Build("Demo", new RepoSettings(ShardSeconds: 60), ["T.csproj"], timings).Plan.Shards).Id);
    }

    [Fact]
    public async Task The_projects_are_those_of_a_Release_build_and_asked_again_when_a_file_they_import_changes()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        Directory.CreateDirectory(repo.Combine("B"));
        await File.WriteAllTextAsync(repo.Combine("B", "B.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <Import Project="..\tests.settings.xml" />
            </Project>
            """, Ct);
        await File.WriteAllTextAsync(repo.Combine("A.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net10.0</TargetFrameworks>
            <TargetFrameworks Condition="'$(Configuration)' == 'Release'">net9.0;net10.0</TargetFrameworks><IsTestProject>true</IsTestProject></PropertyGroup></Project>
            """, Ct);
        await File.WriteAllTextAsync(repo.Combine("tests.settings.xml"), """<Project><Import Project="$(MSBuildThisFileDirectory)more.xml" /></Project>""", Ct);
        async Task<TestProjectFinder.Found> FindAsync(string isTest)
        {
            await File.WriteAllTextAsync(repo.Combine("more.xml"), $"<Project><PropertyGroup><IsTestProject>{isTest}</IsTestProject></PropertyGroup></Project>", Ct);
            return await TestProjectFinder.FindAsync(repo.Path, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit, repo.Combine(".flock"), _ => { }, Ct);
        }
        var found = await FindAsync("false");
        Assert.Equal(["net9.0", "net10.0"], Assert.Single(found).Value);
        Assert.Equal(["A.csproj", "B/B.csproj"], (await FindAsync("true")).Keys.Order(StringComparer.Ordinal));
        // A file that only has to be there.
        Assert.Single(await FindAsync("$([System.IO.File]::Exists('$(MSBuildThisFileDirectory)tests.json'))"));
        await File.WriteAllTextAsync(repo.Combine("tests.json"), "{}", Ct);
        Assert.Equal(2, (await FindAsync("$([System.IO.File]::Exists('$(MSBuildThisFileDirectory)tests.json'))")).Count);
        // Two answers to one question: MSBuild builds the single framework.
        await File.WriteAllTextAsync(repo.Combine("Directory.Build.props"), "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", Ct);
        Assert.Equal(["net10.0"], (await FindAsync("true"))["A.csproj"]);
        await File.WriteAllTextAsync(repo.Combine("all.slnx"), "<Solution>\n<<<<<<< HEAD\n</Solution>", Ct);
        Assert.Contains("all.slnx is not valid XML or", (await Assert.ThrowsAsync<PlanException>(() => FindAsync("true "))).Message);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_project_that_only_a_restore_makes_a_test_project_is_restored_and_found()
    {
        using var repo = new TempDir();
        using var feed = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        // A package that says of the projects that use it that they have tests, as a company's own might.
        const string itHasTests = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>";
        foreach (var (id, version, props) in new[] { ("Own.Testing", "1.0.0", itHasTests), ("Later.Testing", "1.0.0", "<Project />"), ("Later.Testing", "2.0.0", itHasTests) })
        {
            await using var package = await System.IO.Compression.ZipFile.OpenAsync(feed.Combine($"{id}.{version}.nupkg".ToLowerInvariant()), System.IO.Compression.ZipArchiveMode.Create, Ct);
            foreach (var (name, text) in new[]
                     {
                         ($"{id}.nuspec", $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>{version}</version><authors>t</authors><description>t</description></metadata></package>"""),
                         ($"build/{id}.props", props), ($"buildTransitive/{id}.props", props),
                     })
            {
                await using var entry = await package.CreateEntry(name).OpenAsync(Ct);
                await entry.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text), Ct);
            }
        }
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "obj/\npackages/\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("Directory.Build.props"), $"""
            <Project><PropertyGroup><TargetFramework>net10.0</TargetFramework><RestoreSources>{feed.Path}</RestoreSources>
            <RestorePackagesPath>{repo.Combine("packages")}</RestorePackagesPath></PropertyGroup></Project>
            """, Ct);
        async Task ProjectAsync(string name, string reference)
        {
            Directory.CreateDirectory(repo.Combine(name));
            await File.WriteAllTextAsync(repo.Combine(name, $"{name}.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{reference}</ItemGroup></Project>""", Ct);
        }
        await ProjectAsync("Own", """<PackageReference Include="Own.Testing" Version="1.0.0" />""");
        await ProjectAsync("Broken", """<PackageReference Include="Not.There" Version="1.0.0" />""");
        await ProjectAsync("Later", """<PackageReference Include="Later.Testing" Version="1.0.0" />""");
        await ProjectAsync("ViaOwn", """<ProjectReference Include="../Own/Own.csproj" />""");
        await ProjectAsync("ViaLater", """<ProjectReference Include="../Later/Later.csproj" />""");
        await File.WriteAllTextAsync(repo.Combine("App.slnx"), """<Solution><Project Path="Own/Own.csproj" /></Solution>""", Ct);
        var log = new List<string>();
        async Task FindsAsync(params string[] names)
        {
            log.Clear();
            var found = await TestProjectFinder.FindAsync(repo.Path, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit, repo.Combine(".flock"), log.Add, Ct);
            Assert.True(found.Keys.Order(StringComparer.Ordinal).SequenceEqual(names.Select(n => $"{n}/{n}.csproj")), string.Join('\n', log.Concat(found.Keys)));
        }
        await FindsAsync("Own", "ViaOwn");
        Assert.Contains(log, l => l.StartsWith("could not restore 1 project here (Broken/Broken.csproj)", StringComparison.Ordinal));
        // Restored, but not since the package changed.
        await ProjectAsync("Later", """<PackageReference Include="Later.Testing" Version="2.0.0" />""");
        await FindsAsync("Later", "Own", "ViaLater", "ViaOwn");
        // `dotnet test` fails for a project of the solution that it cannot restore.
        await File.WriteAllTextAsync(repo.Combine("App.slnx"), """<Solution><Project Path="Broken/Broken.csproj" /></Solution>""", Ct);
        await FindsAsync("Broken", "Later", "Own", "ViaLater", "ViaOwn");
        // Whatever the user's git prints; one that is not there; two of a name, of which the solution has the other one; and one that
        // NuGet cannot make sense of at all, which keeps the others from being restored with it.
        await Git.RunAsync(repo.Path, ["config", "grep.lineNumber", "true"], Ct);
        await Git.RunAsync(repo.Path, ["config", "color.ui", "always"], Ct);
        await File.WriteAllTextAsync(repo.Combine("App.slnx"), """<Solution><Project Path="R&amp;D/Broken.csproj" /><Project Path="Gone/Gone.csproj" /></Solution>""", Ct);
        Directory.CreateDirectory(repo.Combine("R&D"));
        File.Copy(repo.Combine("Broken", "Broken.csproj"), repo.Combine("R&D", "Broken.csproj"));
        await ProjectAsync("Template", """<PackageReference Include="Own.Testing" Version="{{version}}" />""");
        foreach (var name in new[] { "Later", "Own", "ViaLater", "ViaOwn", "Broken" })
            Directory.Delete(repo.Combine(name, "obj"), recursive: true);
        log.Clear();
        var last = await TestProjectFinder.FindAsync(repo.Path, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit, repo.Combine(".flock"), log.Add, Ct);
        Assert.True(last.Keys.Order(StringComparer.Ordinal).SequenceEqual(["Gone/Gone.csproj", "Later/Later.csproj", "Own/Own.csproj", "R&D/Broken.csproj", "ViaLater/ViaLater.csproj", "ViaOwn/ViaOwn.csproj"]),
            string.Join('\n', log.Concat(last.Keys)));
        Assert.Contains(log, l => l.StartsWith("App.slnx names 1 project that is not there", StringComparison.Ordinal));
    }

    [Theory(Timeout = TestTimeout.Ms)]
    [InlineData("<IsTestProject Condition=\"'$(TargetFramework)' == 'net10.0'\">true</IsTestProject>")]
    [InlineData("<IsTestProject>false</IsTestProject><IsTestProject Condition=\"'$(TargetFramework)' == 'net10.0'\">true</IsTestProject>")]
    public async Task A_project_with_tests_in_one_of_its_frameworks_is_a_test_project(string says)
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        await File.WriteAllTextAsync(repo.Combine("M.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup></Project>""", Ct);
        await File.WriteAllTextAsync(repo.Combine("Directory.Build.targets"), $"<Project><PropertyGroup>{says}</PropertyGroup></Project>", Ct);
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "obj/\n", Ct);
        Assert.Equal(["M.csproj"], (await TestProjectFinder.FindAsync(repo.Path, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit, repo.Combine(".flock"), _ => { }, Ct)).Keys);
    }

    [Theory]
    [InlineData("src/A/A.csproj", "src", "README.md", "src/global.json", "src/App.slnx")]
    [InlineData("src/A/A.csproj", null, "App.slnx", "src/global.json")]
    [InlineData("src/A/A.csproj", null, "global.json", "src/global.json")]
    [InlineData("tests/A/A.csproj", null, "src/global.json")]
    [InlineData("src/A/A.csproj", "src/A", "src/A/global.json", "src/global.json")]
    public void The_folder_dotnet_runs_in_is_that_of_the_global_json_unless_one_works_at_the_root(string project, string? folder, params string[] files) =>
        Assert.Equal(folder, TestProjectFinder.BelowGlobalJson(files, project));

    [Fact]
    public void The_plan_names_the_projects_that_the_wanted_frameworks_leave_out()
    {
        var frameworks = new Dictionary<string, IReadOnlyList<string>> { ["A.csproj"] = ["net10.0"], ["B.csproj"] = ["net9.0"] };
        var r = AutoPlan.Build("Demo", new RepoSettings(Frameworks: ["net10.0"]), ["A.csproj", "B.csproj"], new TimingStore(), frameworks);
        Assert.Equal("A", Assert.Single(r.Plan.Shards).Id);
        Assert.Contains("left out, without a target framework of net10.0: B", r.Notes);
    }

    [Fact]
    public void Halves_of_class_names_an_earlier_flock_stored_are_dropped()
    {
        using var tmp = new TempDir();
        new TimingStore { Projects = { ["T"] = new() { Classes = { ["Shop(\"en\""] = 3, ["Shop(\"en\",1)"] = 3, ["Cart"] = 1 } } } }.Save(tmp.Path);
        Assert.Equal(["Cart", "Shop(\"en\",1)"], TimingStore.Load(tmp.Path).Projects["T"].Classes.Keys);
    }
}
