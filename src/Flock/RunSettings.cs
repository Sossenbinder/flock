using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flock;

/// <summary>
/// Builds the per-shard runsettings file. Shard filters can be far larger than the 128 KiB Linux allows for a single
/// exec argument, so the filter travels as <c>RunConfiguration/TestCaseFilter</c> instead of <c>--filter</c>.
/// </summary>
public static partial class RunSettings
{
    public const string Minimal = "<RunSettings />";

    /// <summary>
    /// True for every test, and NUnit's adapter behaves with it. It runs the tests it found for a filter by a list of their names, and
    /// loses without a word those whose name XML cannot hold (<c>[TestCase("\u0001")]</c>); and it runs <c>[Explicit]</c> tests when the
    /// filter finds nothing else. With a category in the filter it hands the filter itself to NUnit, and leaves explicit tests out as it does
    /// without any filter. The other adapters take a property they do not know for one that is different.
    /// </summary>
    public const string Always = "TestCategory!=flock-none";

    /// <summary>
    /// The filter of a shard that flock planned (<see cref="Shard.ByClass"/>), for a project with NUnit alone: <c>~Ns.A.</c> becomes
    /// <c>=Ns.A</c>, which NUnit takes for the class with all its tests. For <c>~</c> it makes a regular expression of each class and
    /// tries them all on each test: 400 s instead of 100 s for the 21,000 tests of MathNet.Numerics.
    /// <c>=</c> and <c>!=</c> are opposites, so every test still runs in one of the shards, whatever its class is called.
    /// </summary>
    public static string ExactClasses(string filter)
    {
        var classes = filter.LastIndexOf(")&(", StringComparison.Ordinal) is >= 0 and var at ? at + 3 : 0; // after a filter of the user's
        return filter[..classes] + ContainsClass().Replace(filter[classes..], "FullyQualifiedName$1=$2");
    }

    [GeneratedRegex(@"FullyQualifiedName(!?)~((?:\\.|[^\\|&()])+)\.(?=[|&)]|$)")]
    private static partial Regex ContainsClass();

    /// <summary><c>TreatNoTestsAsError</c>.</summary>
    public static bool NoTestsFails(string? xml)
    {
        try { return string.IsNullOrWhiteSpace(xml) ? false : XDocument.Parse(xml.TrimStart('\uFEFF')).Root?.Element("RunConfiguration")?.Element("TreatNoTestsAsError")?.Value.Trim().ToLowerInvariant() is "true" or "1"; }
        catch (System.Xml.XmlException) { return false; } // WithFilter says so
    }

    /// <summary>
    /// Returns <paramref name="baseXml"/> (or a minimal document) with <paramref name="filter"/> injected as
    /// <c>RunSettings/RunConfiguration/TestCaseFilter</c>. Every other setting is kept unchanged. If the base already
    /// has a TestCaseFilter, both must hold: <c>(base)&amp;(filter)</c>. <see cref="Always"/> goes along.
    /// NUnit's adapter gives up on a filter that selects more than <c>AssemblySelectLimit</c> tests (2000 unless set): it
    /// then runs the whole assembly and reports only the selected ones, so every shard would take as long as all of them.
    /// </summary>
    public static string WithFilter(string? baseXml, string filter)
    {
        ArgumentException.ThrowIfNullOrEmpty(filter);

        XDocument doc;
        try
        {
            doc = XDocument.Parse(string.IsNullOrWhiteSpace(baseXml) ? Minimal : baseXml.TrimStart('\uFEFF'), // Visual Studio writes a byte order mark
                LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new PlanException($"runsettings is not valid XML: {ex.Message}");
        }

        var root = doc.Root;
        if (root is null || root.Name.LocalName != "RunSettings" || root.Name.Namespace != XNamespace.None)
            throw new PlanException("runsettings root element must be <RunSettings>");

        var config = root.Element("RunConfiguration");
        if (config is null)
        {
            config = new XElement("RunConfiguration");
            root.Add(config);
        }

        var existing = config.Element("TestCaseFilter");
        if (existing is null)
        {
            config.Add(new XElement("TestCaseFilter", $"({filter})&({Always})"));
        }
        else
        {
            var current = existing.Value.Trim();
            existing.Value = current.Length == 0 ? $"({filter})&({Always})" : $"({current})&({filter})&({Always})";
        }
        // Of a part of a project it says nothing: the part's classes may be gone. All parts together: RemoteHostExecutor.
        config.Element("TreatNoTestsAsError")?.SetValue("false");

        var nunit = root.Element("NUnit");
        if (nunit is null)
            root.Add(nunit = new XElement("NUnit"));
        if (nunit.Element("AssemblySelectLimit") is null)
            nunit.Add(new XElement("AssemblySelectLimit", 1_000_000));

        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"; // whatever the base was in, this is written as UTF-8
        return declaration + "\n" + root.ToString(SaveOptions.DisableFormatting) + "\n";
    }
}
