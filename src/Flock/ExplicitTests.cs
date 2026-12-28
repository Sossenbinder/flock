using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// NUnit and TUnit run a test marked <c>[Explicit]</c> when a filter selects nothing else, so a shard that lists classes with only
/// such tests would run what <c>dotnet test</c> leaves out. That a class had other tests last time says nothing about now, so this
/// looks at the source: a class counts on having some when it is declared there, in no file that says <c>Explicit</c>.
/// </summary>
public static partial class ExplicitTests
{
    private const string Marker = @"(^|[^A-Za-z0-9_])Explicit(Attribute)?[[:space:]]*($|[](,>;={])";
    private const string Declaration = @"(^|[^A-Za-z0-9_])(class|Class|record|struct|type|module|Module)[[:space:]]+[A-Za-z_]";

    [GeneratedRegex(@"(?:^|\W)(?:class|record|struct|type|module)\s+(?:(?:struct|class|public|private|internal|rec)\s+)*(\w+)(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Declared();

    [GeneratedRegex(@"\w+")]
    private static partial Regex Word();

    /// <summary>Which of <paramref name="classes"/> (full names, as results files have them) may have only explicit tests; empty when the sources never say <c>Explicit</c>.</summary>
    public static async Task<IReadOnlySet<string>> MaybeOnlyAsync(string repoRoot, string commit, IEnumerable<string> classes, CancellationToken ct)
    {
        var asked = classes.Distinct(StringComparer.Ordinal).ToList();
        if (asked.Count == 0)
            return new HashSet<string>();
        var marked = await GrepAsync(repoRoot, commit, Marker, ct);
        if (marked.Count == 0)
            return new HashSet<string>();
        var declared = await GrepAsync(repoRoot, commit, Declaration, ct);
        var own = OwnAttributes(marked.Select(m => m.File).ToHashSet(StringComparer.Ordinal), declared);
        if (own.Count > 0)
            marked.AddRange(await GrepAsync(repoRoot, commit, $@"(^|[^A-Za-z0-9_])({string.Join('|', own)})(Attribute)?[[:space:]]*($|[](,>])", ct));
        if (marked.Any(m => m.Line.Contains("assembly", StringComparison.OrdinalIgnoreCase)))
            return asked.ToHashSet(StringComparer.Ordinal);
        return MaybeOnly(asked, marked.Select(m => m.File).ToHashSet(StringComparer.Ordinal), declared);
    }

    /// <summary>
    /// Attributes of one's own that may say it, too, without their ending: those derived from <c>ExplicitAttribute</c>, those in a file that
    /// says <c>Explicit</c> (one may set <c>RunState.Explicit</c>), and what derives from either.
    /// </summary>
    private static IReadOnlyCollection<string> OwnAttributes(IReadOnlySet<string> markedFiles, IEnumerable<(string File, string Line)> declarations)
    {
        static string Short(string name) => name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length ? name[..^"Attribute".Length] : name;
        var all = declarations.Select(d => (d.File, Match: Declared().Match(d.Line))).Where(d => d.Match.Success)
            .Select(d => (d.File, Name: Short(d.Match.Groups[1].Value), Ends: d.Match.Groups[1].Value.EndsWith("Attribute", StringComparison.Ordinal),
                Bases: Word().Matches(d.Match.Groups[2].Value).Select(w => Short(w.Value)).ToList())).ToList();
        var own = all.Where(d => d.Bases.Contains("Explicit") || d.Ends && markedFiles.Contains(d.File)).Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        for (var before = -1; before != own.Count;)
        {
            before = own.Count;
            own.UnionWith(all.Where(d => d.Bases.Any(own.Contains)).Select(d => d.Name).ToList());
        }
        return own;
    }

    public static IReadOnlySet<string> MaybeOnly(IEnumerable<string> classes, IReadOnlySet<string> markedFiles, IEnumerable<(string File, string Line)> declarations)
    {
        var sound = new HashSet<string>(StringComparer.Ordinal);
        var doubtful = new HashSet<string>(StringComparer.Ordinal);
        var bases = new List<(string Name, string[] Bases)>();
        foreach (var (file, line) in declarations)
        {
            if (Declared().Match(line) is not { Success: true } m)
                continue;
            var name = m.Groups[1].Value;
            (markedFiles.Contains(file) ? doubtful : sound).Add(name);
            bases.Add((name, [.. Word().Matches(m.Groups[2].Value).Select(w => w.Value)]));
        }
        // Tests are inherited, explicit ones too.
        for (var before = -1; before != doubtful.Count;)
        {
            before = doubtful.Count;
            doubtful.UnionWith(bases.Where(b => b.Bases.Any(doubtful.Contains)).Select(b => b.Name).ToList());
        }
        return classes.Where(c => SimpleName(c) is var n && (doubtful.Contains(n) || !sound.Contains(n))).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary><c>Ns.Outer+Inner`1</c>, <c>Ns.Fixture("a.b")</c>: Inner, Fixture.</summary>
    private static string SimpleName(string name)
    {
        var end = name.IndexOfAny(['(', '<', '`', '[']);
        return (end < 0 ? name : name[..end]).Split('.', '+')[^1];
    }

    private static async Task<List<(string File, string Line)>> GrepAsync(string repoRoot, string commit, string pattern, CancellationToken ct)
    {
        var found = await Git.GrepAsync(repoRoot, ["-a", "-z", "--full-name", "-e", pattern, commit, "--", ":(top)*.cs", ":(top)*.fs", ":(top)*.vb"], ct);
        // "<commit>:<file>\0<line>\n"
        return [.. found.Split('\n').Select(l => l.Split('\0', 2)).Where(p => p.Length == 2).Select(p => (p[0][(p[0].IndexOf(':') + 1)..], p[1]))];
    }
}
