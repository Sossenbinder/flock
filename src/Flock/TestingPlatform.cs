using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flock;

/// <summary>How a test project takes filters and writes results when <c>dotnet test</c> runs it on Microsoft.Testing.Platform.</summary>
public enum TestAppKind
{
    /// <summary>MSTest, NUnit, xUnit v2: filters travel in a runsettings file, as with VSTest.</summary>
    Runsettings,
    /// <summary>xUnit.net v3: its own filter options.</summary>
    XunitV3,
    /// <summary>TUnit: tree-node filters.</summary>
    TUnit,
    Unknown,
}

/// <param name="Trx">It can write a TRX file. Without, its results are read from its console output.</param>
/// <param name="VsTestFilter">xUnit v3 from version 4: <c>--filter</c> takes VSTest's syntax.</param>
public sealed record TestApp(TestAppKind Kind, bool Trx, bool VsTestFilter = false);

/// <summary>
/// <c>dotnet test</c> on Microsoft.Testing.Platform, which a repository chooses in its global.json. It takes other arguments
/// than VSTest, and which ones depends on the test framework, so flock looks at the packages the project resolved.
/// </summary>
public static partial class TestingPlatform
{
    /// <summary>
    /// <c>"test": { "runner": "Microsoft.Testing.Platform" }</c> in global.json.
    /// </summary>
    public static bool Selected(string globalJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(globalJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.Object
                   && test.TryGetProperty("runner", out var runner) && runner.ValueKind == JsonValueKind.String
                   && runner.GetString()!.Equals("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The packages that tell the framework apart, as an extended regular expression for <c>grep</c> on project.assets.json.</summary>
    public const string PackagePattern =
        """"(xunit\.v3\.[a-z0-9.-]+|TUnit\.Engine|NUnit3TestAdapter|MSTest\.TestAdapter|Microsoft\.Testing\.Extensions\.(TrxReport|VSTestBridge))/[0-9][^"]*"""";

    /// <param name="packages">Lines <c>name/version</c>, quoted or not.</param>
    public static TestApp Describe(IEnumerable<string> packages)
    {
        var found = packages.Select(p => p.Trim().Trim('"').Split('/')).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.OrdinalIgnoreCase);
        var trx = found.ContainsKey("Microsoft.Testing.Extensions.TrxReport");
        if (found.ContainsKey("TUnit.Engine"))
            return new TestApp(TestAppKind.TUnit, trx);
        if (found.FirstOrDefault(p => p.Key.StartsWith("xunit.v3.", StringComparison.OrdinalIgnoreCase)) is { Value: { } version })
            return new TestApp(TestAppKind.XunitV3, Trx: true, VsTestFilter: int.TryParse(version.Split('.')[0], out var major) && major >= 4);
        if (found.ContainsKey("MSTest.TestAdapter") || found.ContainsKey("NUnit3TestAdapter") || found.ContainsKey("Microsoft.Testing.Extensions.VSTestBridge"))
            return new TestApp(TestAppKind.Runsettings, trx);
        return new TestApp(TestAppKind.Unknown, trx);
    }

    /// <summary>
    /// The <c>dotnet test</c> invocation of one shard attempt. A filter flock cannot express for the framework is an error:
    /// running without it would run the wrong tests.
    /// </summary>
    public static (IReadOnlyList<string> Command, IReadOnlyDictionary<string, string>? Files) ShardCommand(
        TestApp app, Shard shard, string job, string trxFileName, string? planRunsettings, string? baseRunsettings)
    {
        List<string> cmd = ["dotnet", "test", "--project", shard.Project, "--no-build", "-c", "Release"];
        if (shard.Framework is not null)
            cmd.AddRange(["-f", shard.Framework]);
        cmd.AddRange(["--results-directory", Remote.RunDirToken, "--no-ansi", "--no-progress"]);
        // 8: no test ran. With a filter that is no failure, as with VSTest: the shard's classes are gone. A whole project
        // without tests fails, as it does with plain `dotnet test`.
        if (shard.Filter is not null)
            cmd.AddRange(["--ignore-exit-code", "8"]);
        if (app is { Trx: true, Kind: TestAppKind.XunitV3 })
            cmd.AddRange(["--report-xunit-trx", "--report-xunit-trx-filename", trxFileName]);
        else if (app.Trx)
            cmd.AddRange(["--report-trx", "--report-trx-filename", trxFileName]);
        else
            cmd.AddRange(["--output", "Detailed"]);

        Dictionary<string, string>? files = null;
        switch (app.Kind)
        {
            case TestAppKind.Runsettings when shard.Filter is not null:
                var name = $"{job}.runsettings";
                files = new Dictionary<string, string> { [name] = RunSettings.WithFilter(baseRunsettings, shard.Filter) };
                cmd.AddRange(["--settings", $"{Remote.RunDirToken}/{name}"]);
                break;
            case TestAppKind.Runsettings when planRunsettings is not null:
                cmd.AddRange(["--settings", planRunsettings]);
                break;
            case TestAppKind.XunitV3 when shard.Filter is not null:
                if (XunitArguments(shard.Filter) is { } args)
                    cmd.AddRange(args);
                else if (app.VsTestFilter && shard.Filter.Length < 100_000) // one argument can be 128 KiB
                    cmd.AddRange(["--filter", shard.Filter]);
                else
                    throw new PlanException($"xUnit.net v3 before version 4 cannot take this filter on Microsoft.Testing.Platform: {Short(shard.Filter)}");
                break;
            case TestAppKind.TUnit when shard.Filter is not null:
                cmd.AddRange(["--treenode-filter", TUnitFilter(shard.Filter)
                    ?? throw new PlanException($"flock cannot express this filter for TUnit: {Short(shard.Filter)}")]);
                break;
            case TestAppKind.Unknown when shard.Filter is not null:
                throw new PlanException($"flock does not know how to filter the tests of {shard.Project} on Microsoft.Testing.Platform (known: MSTest, NUnit, TUnit, xUnit.net v3)");
        }
        return (cmd, files);
    }

    private static string Short(string s) => s.Length <= 200 ? s : s[..200] + "…";

    // ---------------------------------------------------------------- filters

    /// <summary>One condition of a VSTest filter.</summary>
    public sealed record Condition(string Property, string Operator, string Value);

    /// <summary>
    /// A VSTest filter as "all of these groups, any condition of a group", or null when it is not of that form.
    /// Every filter flock writes is; so are the usual ones in <c>.flock.json</c> (<c>Category!=Slow&amp;Category!=Flaky</c>).
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Condition>>? Parse(string filter)
    {
        var at = 0;
        var all = All();
        return at == filter.Length ? all : null;

        // or := and ('|' and)*      and := term ('&' term)*      term := '(' or ')' | condition
        List<IReadOnlyList<Condition>>? All()
        {
            var parts = new List<List<IReadOnlyList<Condition>>>();
            do
            {
                if (And() is not { } and)
                    return null;
                parts.Add(and);
            } while (Eat('|'));
            if (parts.Count == 1)
                return parts[0];
            // An OR of single groups is one bigger group; an OR of ANDs is not of the form.
            return parts.All(p => p.Count == 1) ? [parts.SelectMany(p => p[0]).ToList()] : null;
        }

        List<IReadOnlyList<Condition>>? And()
        {
            var groups = new List<IReadOnlyList<Condition>>();
            do
            {
                if (Eat('('))
                {
                    if (All() is not { } inner || !Eat(')'))
                        return null;
                    groups.AddRange(inner);
                }
                else if (One() is { } c)
                    groups.Add([c]);
                else
                    return null;
            } while (Eat('&'));
            return groups;
        }

        bool Eat(char c)
        {
            while (at < filter.Length && filter[at] == ' ')
                at++;
            if (at >= filter.Length || filter[at] != c)
                return false;
            at++;
            while (at < filter.Length && filter[at] == ' ')
                at++;
            return true;
        }

        Condition? One()
        {
            var property = Text();
            string op;
            if (at < filter.Length && filter[at] == '!' && at + 1 < filter.Length && filter[at + 1] is '=' or '~')
                op = "!" + filter[at + 1];
            else if (at < filter.Length && filter[at] is '=' or '~')
                op = filter[at].ToString();
            else
                return property.Length > 0 ? new Condition("FullyQualifiedName", "~", property) : null; // VSTest: a bare word
            at += op.Length;
            var value = Text();
            return property.Length > 0 && value.Length > 0 ? new Condition(property, op, value) : null;
        }

        string Text()
        {
            var sb = new System.Text.StringBuilder();
            for (; at < filter.Length; at++)
            {
                if (filter[at] == '\\' && at + 1 < filter.Length)
                    sb.Append(filter[++at]);
                else if (filter[at] is '(' or ')' or '&' or '|' or '=' or '~' or '!')
                    break;
                else
                    sb.Append(filter[at]);
            }
            return sb.ToString().Trim();
        }
    }

    /// <summary>The filter as xUnit v3's simple filter options, or null when they cannot say it.</summary>
    public static IReadOnlyList<string>? XunitArguments(string filter)
    {
        if (Parse(filter) is not { } groups)
            return null;
        // xUnit ORs the values of one "run these" option and ANDs different options, so each can hold one group only;
        // its "do not run these" options drop whatever any value matches.
        var run = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var not = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group.Select(c => (c.Operator[0] == '!', Option(c)?.Name)).Distinct().Count() != 1 || Option(group[0]) is not { } first)
                return null;
            var values = group.Select(c => Option(c)!.Value.Value).ToList();
            if (group[0].Operator[0] == '!')
            {
                if (group.Count > 1) // not a or not b
                    return null;
                (not.TryGetValue(first.Name, out var l) ? l : not[first.Name] = []).AddRange(values);
            }
            else if (!run.TryAdd(first.Name, values))
                return null;
        }
        return [.. run.SelectMany(o => (string[])[$"--filter-{o.Key}", .. o.Value]), .. not.SelectMany(o => (string[])[$"--filter-not-{o.Key}", .. o.Value])];

        static (string Name, string Value)? Option(Condition c)
        {
            var contains = c.Operator[^1] == '~';
            if (c.Property.Equals("FullyQualifiedName", StringComparison.OrdinalIgnoreCase))
                return ("method", contains ? $"*{c.Value}*" : c.Value);
            if (c.Property.Equals("ClassName", StringComparison.OrdinalIgnoreCase))
                return ("class", contains ? $"*{c.Value}*" : c.Value);
            if (c.Property is "DisplayName" or "Name" or "Priority" || contains)
                return null;
            return ("trait", $"{c.Property}={c.Value}");
        }
    }

    /// <summary>
    /// The tests of a partial retry (<see cref="Retry.Filter"/>) as one TUnit tree-node filter, <c>/assembly/namespace/class/method</c>.
    /// It ORs inside each level, so it may select a few tests more than asked; a retry may do that, a shard of a plan must not.
    /// </summary>
    public static string? TUnitFilter(string filter)
    {
        if (Parse(filter) is not [{ } group] || group.Any(c => c.Property != "FullyQualifiedName" || c.Operator != "="))
            return null;
        var names = group.Select(c => TestName().Match(c.Value)).ToList();
        if (names.Any(m => !m.Success))
            return "/*/*/*/*";
        string Any(IEnumerable<string> values) => $"({string.Join('|', values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(v => $"({v})"))})";
        return $"/*/{Any(names.Select(m => m.Groups["ns"].Value))}" +
               $"/{Any(names.SelectMany(m => new[] { m.Groups["class"].Value, m.Groups["class"].Value.Split('+')[^1] }))}" +
               $"/{Any(names.Select(m => m.Groups["method"].Value + "*"))}"; // Name, and Name(arguments)
    }

    [GeneratedRegex(@"^(?<ns>[\w.]+)\.(?<class>[\w+]+)\.(?<method>\w+)$")]
    private static partial Regex TestName();

    // ---------------------------------------------------------------- results without a TRX file

    [GeneratedRegex(@"^(?<outcome>passed|failed|skipped) (?<name>.+?)(?: \((?<time>(?:\d+[a-z]+ ?)+)\))?$")]
    private static partial Regex ResultLine();

    [GeneratedRegex(@"(\d+)(ms|[dhms])")]
    private static partial Regex TimePart();

    /// <summary>
    /// The results in the console output of <c>dotnet test --output Detailed</c>, as a TRX document: names, outcomes and
    /// messages, but no classes, which that output does not name. Null when no summary is there (it crashed).
    /// </summary>
    public static string? TrxFromConsole(string output)
    {
        if (!output.Contains("Test run summary:", StringComparison.Ordinal))
            return null;
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var results = new XElement(ns + "Results");
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        XElement? failed = null;
        var details = new List<string>();
        void EndFailure()
        {
            var stack = details.FindIndex(l => l.TrimStart().StartsWith("at ", StringComparison.Ordinal));
            var message = stack < 0 ? details : details.Take(stack);
            failed?.Add(new XElement(ns + "Output", new XElement(ns + "ErrorInfo",
                new XElement(ns + "Message", Clean(string.Join('\n', message.Select(l => l.Trim())).Trim())),
                stack < 0 ? null : new XElement(ns + "StackTrace", Clean(string.Join('\n', details.Skip(stack)))))));
            failed = null;
            details.Clear();
        }
        foreach (var line in output.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (ResultLine().Match(line) is { Success: true } m)
            {
                EndFailure();
                var name = Clean(m.Groups["name"].Value);
                // Tests of different classes may share a name: number them, or they would count as one.
                var n = seen[name] = seen.GetValueOrDefault(name) + 1;
                var result = new XElement(ns + "UnitTestResult",
                    new XAttribute("testName", n == 1 ? name : $"{name} #{n}"),
                    new XAttribute("outcome", m.Groups["outcome"].Value switch { "passed" => "Passed", "failed" => "Failed", _ => "NotExecuted" }),
                    new XAttribute("duration", Duration(m.Groups["time"].Value).ToString("c", CultureInfo.InvariantCulture)));
                results.Add(result);
                if (m.Groups["outcome"].Value == "failed")
                    failed = result;
            }
            else if (line.StartsWith("  ", StringComparison.Ordinal) && failed is not null)
            {
                if (!line.StartsWith("  from ", StringComparison.Ordinal))
                    details.Add(line);
            }
            else if (line.Length > 0)
                EndFailure();
        }
        EndFailure();
        return new XDocument(new XElement(ns + "TestRun", results)).ToString();
    }

    private static string Clean(string s) => string.Concat(s.Where(System.Xml.XmlConvert.IsXmlChar));

    private static TimeSpan Duration(string s) => TimePart().Matches(s).Aggregate(TimeSpan.Zero, (sum, m) =>
    {
        var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return sum + m.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(n), "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n), _ => TimeSpan.FromDays(n),
        };
    });
}
