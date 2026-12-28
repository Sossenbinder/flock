using System.Text.RegularExpressions;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

/// <summary>
/// NUnit and TUnit run a test marked <c>[Explicit]</c> when a filter selects nothing else, so a shard that lists classes with only
/// such tests would run what <c>dotnet test</c> leaves out. That a class had other tests last time says nothing about now, so this
/// looks at the source: a class counts on having some when it is declared there, in no file that says <c>Explicit</c>.
/// </summary>
public static partial class ExplicitTests
{
    private const string Marker = @"(^|[^A-Za-z0-9_])Explicit(Attribute)?[ \t]*($|[](,>;={])";
    private const string Declaration = @"(^|[^A-Za-z0-9_])(class|Class|record|struct|type|module|Module)[ \t]+[A-Za-z_]";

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
        // An attribute of one's own may say it, too: derived from ExplicitAttribute, or one that sets RunState.Explicit.
        var files = marked.Select(m => m.File).ToHashSet(StringComparer.Ordinal);
        var own = declared.Where(d => files.Contains(d.File)).Select(d => Declared().Match(d.Line).Groups[1].Value)
            .Where(n => n.EndsWith("Attribute", StringComparison.Ordinal) && n.Length > "Attribute".Length).Select(n => n[..^"Attribute".Length]).Distinct(StringComparer.Ordinal).ToList();
        if (own.Count > 0)
            marked.AddRange(await GrepAsync(repoRoot, commit, $@"(^|[^A-Za-z0-9_])({string.Join('|', own)})(Attribute)?[ \t]*($|[](,>])", ct));
        if (marked.Any(m => m.Line.Contains("assembly", StringComparison.OrdinalIgnoreCase)))
            return asked.ToHashSet(StringComparer.Ordinal);
        return MaybeOnly(asked, marked.Select(m => m.File).ToHashSet(StringComparer.Ordinal), declared);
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
        var r = await Cli.Wrap("git").WithWorkingDirectory(repoRoot)
            .WithArguments(["grep", "-a", "-E", "-z", "--full-name", "-e", pattern, commit, "--", ":(top)*.cs", ":(top)*.fs", ":(top)*.vb"])
            .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
        if (r.ExitCode > 1) // 1: nothing found
            throw new GitException($"git grep failed ({r.ExitCode}): {r.StandardError.Trim()}");
        // "<commit>:<file>\0<line>\n"
        return [.. r.StandardOutput.Split('\n').Select(l => l.Split('\0', 2)).Where(p => p.Length == 2).Select(p => (p[0][(p[0].IndexOf(':') + 1)..], p[1]))];
    }
}
