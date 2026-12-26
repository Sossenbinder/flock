using System.Text;

namespace Flock.Fleet;

/// <summary>One file of a snapshot. <see cref="Mode"/> is git's: 100644 (file), 100755 (executable) or 120000 (symlink).</summary>
public sealed record ManifestEntry(string Path, string Mode, string Id, long Size)
{
    public const string File = "100644";
    public const string Executable = "100755";
    public const string Symlink = "120000";

    public bool IsSymlink => Mode == Symlink;
}

public sealed class ManifestException(string message) : Exception(message);

/// <summary>
/// The files of a snapshot: what an agent's worktree must contain for a run. The client builds it from the snapshot's
/// tree and sends it as a blob of its own (<see cref="Id"/>), so the run spec carries only that id.
/// Format: a header line, then per file <c>&lt;mode&gt; &lt;id&gt; &lt;size&gt;\t&lt;path&gt;\0</c>, paths in byte order.
/// </summary>
public sealed class Manifest
{
    private const string Header = "flock-manifest 1\n";

    public IReadOnlyList<ManifestEntry> Entries { get; }

    public Manifest(IEnumerable<ManifestEntry> entries)
    {
        Entries = entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        string? last = null;
        foreach (var e in Entries)
        {
            Validate(e);
            if (e.Path == last)
                throw new ManifestException($"'{e.Path}' is listed twice");
            last = e.Path;
        }
    }

    /// <summary>Every content id the worktree needs, once.</summary>
    public IEnumerable<string> Ids => Entries.Select(e => e.Id).Distinct(StringComparer.Ordinal);

    public long TotalBytes => Entries.Sum(e => e.Size);

    /// <summary>The bytes of these contents, each once however many files have it.</summary>
    public long SizeOf(IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        return Entries.Where(e => wanted.Contains(e.Id)).DistinctBy(e => e.Id, StringComparer.Ordinal).Sum(e => e.Size);
    }

    public byte[] Serialize()
    {
        var sb = new StringBuilder(Header);
        foreach (var e in Entries)
            sb.Append(e.Mode).Append(' ').Append(e.Id).Append(' ').Append(e.Size).Append('\t').Append(e.Path).Append('\0');
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public string Id => ContentId.Of(Serialize());

    public static Manifest Parse(ReadOnlySpan<byte> data)
    {
        var text = Encoding.UTF8.GetString(data);
        if (!text.StartsWith(Header, StringComparison.Ordinal))
            throw new ManifestException("not a flock manifest");
        var entries = new List<ManifestEntry>();
        foreach (var record in text[Header.Length..].Split('\0'))
        {
            if (record.Length == 0)
                continue;
            var tab = record.IndexOf('\t');
            var head = tab < 0 ? [] : record[..tab].Split(' ');
            if (head.Length != 3 || !long.TryParse(head[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size))
                throw new ManifestException($"bad manifest entry '{record}'");
            entries.Add(new ManifestEntry(record[(tab + 1)..], head[0], head[1], size));
        }
        return new Manifest(entries);
    }

    /// <summary>
    /// The blobs of <paramref name="treeish"/> (a snapshot commit): <c>git ls-tree -r -l -z --full-tree</c>. Gitlinks
    /// are left out: a snapshot has the files of checked-out submodules instead (<see cref="Snapshot"/>).
    /// </summary>
    public static async Task<Manifest> FromGitAsync(string repoRoot, string treeish, CancellationToken ct)
    {
        // Records end in NUL, so the trimming of RunAsync cannot cut into a path.
        var output = await Git.RunAsync(repoRoot, ["ls-tree", "-r", "-l", "-z", "--full-tree", treeish], ct);
        return new Manifest(ParseLsTree(output));
    }

    /// <summary>Parses <c>git ls-tree -r -l -z</c>: <c>&lt;mode&gt; SP &lt;type&gt; SP &lt;id&gt; SP+ &lt;size&gt; TAB &lt;path&gt; NUL</c>.</summary>
    public static IEnumerable<ManifestEntry> ParseLsTree(string output)
    {
        foreach (var record in output.Split('\0'))
        {
            if (record.Length == 0)
                continue;
            var tab = record.IndexOf('\t');
            if (tab < 0)
                throw new ManifestException($"unexpected git ls-tree line '{record}'");
            var fields = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4)
                throw new ManifestException($"unexpected git ls-tree line '{record}'");
            if (fields[1] != "blob")
                continue;
            yield return new ManifestEntry(record[(tab + 1)..], fields[0], fields[2], long.Parse(fields[3], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Paths come from the client: relative, no empty, <c>.</c>, <c>..</c> or <c>.git</c> component, so a worktree is
    /// only ever written inside itself.
    /// </summary>
    private static void Validate(ManifestEntry e)
    {
        if (e.Mode is not (ManifestEntry.File or ManifestEntry.Executable or ManifestEntry.Symlink))
            throw new ManifestException($"'{e.Path}': unsupported mode {e.Mode}");
        if (!ContentId.IsValid(e.Id))
            throw new ManifestException($"'{e.Path}': bad content id '{e.Id}'");
        if (e.Size < 0)
            throw new ManifestException($"'{e.Path}': bad size {e.Size}");
        if (e.Path.Length == 0 || e.Path[0] == '/' || e.Path.Contains('\\') || e.Path.Contains('\0'))
            throw new ManifestException($"bad path '{e.Path}'");
        foreach (var part in e.Path.Split('/'))
            if (part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new ManifestException($"bad path '{e.Path}'");
    }
}
