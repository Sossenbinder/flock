using System.Xml.Linq;

namespace Flock;

/// <summary>
/// Builds the per-shard runsettings file. Shard filters can be far larger than the 128 KiB Linux allows for a single
/// exec argument, so the filter travels as <c>RunConfiguration/TestCaseFilter</c> instead of <c>--filter</c>.
/// </summary>
public static class RunSettings
{
    public const string Minimal = "<RunSettings />";

    /// <summary>
    /// Returns <paramref name="baseXml"/> (or a minimal document) with <paramref name="filter"/> injected as
    /// <c>RunSettings/RunConfiguration/TestCaseFilter</c>. Every other setting is kept unchanged. If the base already
    /// has a TestCaseFilter, both must hold: <c>(base)&amp;(filter)</c>.
    /// </summary>
    public static string WithFilter(string? baseXml, string filter)
    {
        ArgumentException.ThrowIfNullOrEmpty(filter);

        XDocument doc;
        try
        {
            doc = XDocument.Parse(string.IsNullOrWhiteSpace(baseXml) ? Minimal : baseXml, LoadOptions.PreserveWhitespace);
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
            config.Add(new XElement("TestCaseFilter", filter));
        }
        else
        {
            var current = existing.Value.Trim();
            existing.Value = current.Length == 0 ? filter : $"({current})&({filter})";
        }

        var declaration = doc.Declaration?.ToString() ?? "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        return declaration + "\n" + root.ToString(SaveOptions.DisableFormatting) + "\n";
    }
}
