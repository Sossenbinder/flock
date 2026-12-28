using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace Flock.Fleet;

/// <summary>What <see cref="Worktree.Materialize"/> did.</summary>
/// <param name="Leftovers">Files the previous run's tests had left in the worktree, now deleted (<see cref="Worktree.RecordBuilt"/>).</param>
public sealed record MaterializeResult(int Written, int Kept, int Deleted, long BytesWritten, int Leftovers = 0, long LeftoverBytes = 0);

/// <summary>
/// Makes an agent's worktree (<c>&lt;flock home&gt;/&lt;repo&gt;/wt-N</c>) hold exactly a <see cref="Manifest"/>'s files,
/// from the machine's <see cref="ContentStore"/>, touching only what changed: an unchanged file keeps its timestamp, so
/// the next build stays incremental. What it wrote last time (id, size, timestamp per path) is kept next to the
/// worktree in <c>wt-N.state</c>; a path that left the manifest is deleted. Build output stays; what the last run's tests
/// left behind or changed goes (<see cref="RecordBuilt"/>).
/// </summary>
public static class Worktree
{
    private const string Header = "flock-worktree 2\n";

    /// <summary>
    /// Written by a flock that gave files the timestamps they had in the store: a build may have taken an old version for the
    /// new one. Its files count as changed once, so everything is built anew.
    /// </summary>
    private const string OldHeader = "flock-worktree 1\n";

    private sealed record Recorded(string Mode, string? Id, long Size, long MtimeTicks);

    private const long Doubtful = -1;

    public static string StatePath(string worktree) => worktree.TrimEnd('/') + ".state";

    public static async Task<MaterializeResult> MaterializeAsync(ContentStore store, Manifest manifest, string worktree, CancellationToken ct)
    {
        Directory.CreateDirectory(worktree);
        var old = await LoadOrMigrateAsync(worktree, ct);
        // Until the state is saved nobody knows what lies here (Remote.StartWorktreeAsync).
        await File.WriteAllTextAsync(UnfinishedPath(worktree), "", ct);
        var (leftovers, leftoverBytes) = DeleteLeftovers(Path.GetFullPath(worktree), old);
        var result = Materialize(store, manifest, worktree, old) with { Leftovers = leftovers, LeftoverBytes = leftoverBytes };
        File.Delete(UnfinishedPath(worktree));
        await EnsureRepositoryAsync(worktree, ct);
        return result;
    }

    /// <summary>
    /// Makes the worktree a git repository with one empty commit. Tests find the repository's root by its <c>.git</c>, and
    /// version tools (Nerdbank.GitVersioning, GitVersion) fail the build without a commit. There is no history to offer: the
    /// files came through the content store. Without git on this machine the worktree stays a plain directory.
    /// </summary>
    private static async Task EnsureRepositoryAsync(string worktree, CancellationToken ct)
    {
        var git = Path.Combine(worktree, ".git");
        if (File.Exists(git) || File.Exists(Path.Combine(git, "refs", "heads", "main")))
            return;
        // Nothing of the user's own git configuration: no templates, hooks or signing.
        string[][] steps =
        [
            ["init", "-q", "--template=", "-b", "main"],
            ["-c", "user.name=flock", "-c", "user.email=flock@localhost", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null",
                "commit", "-q", "--allow-empty", "-m", "flock: a run's files, without their history"],
        ];
        try
        {
            foreach (var args in steps)
                await Cli.Wrap("git").WithWorkingDirectory(worktree).WithArguments(args)
                    .WithEnvironmentVariables(e => e.Set("GIT_DIR", null).Set("GIT_WORK_TREE", null).Set("GIT_INDEX_FILE", null))
                    .ExecuteBufferedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* no git, or one too old for -b */ }
    }

    // ------------------------------------------------------------------ what tests leave behind

    private static string UnfinishedPath(string worktree) => worktree.TrimEnd('/') + ".unfinished.files";

    private static string BuiltPath(string worktree) => worktree.TrimEnd('/') + ".built";

    /// <summary>See <see cref="Remote.NotBuiltAgainAsync"/>.</summary>
    private static string ChangedPath(string worktree) => worktree.TrimEnd('/') + ".changed";

    /// <summary>The files that tests are known to change, and a copy of them as they were built (<see cref="Remote.RecordBuiltAsync"/>).</summary>
    private static string VolatilePath(string worktree) => worktree.TrimEnd('/') + ".volatile";
    private static string KeepPath(string worktree) => worktree.TrimEnd('/') + ".keep";

    private const string BuiltHeader = "flock-built 2";

    /// <summary>
    /// Directories whose content is a cache: never cleaned, whoever wrote it. Those with a dot (<c>.next</c>, <c>.vite</c>) belong
    /// to a frontend that a warm environment may still serve from here; the .NET build ignores them. In the build's output there is none.
    /// </summary>
    private static bool IsCache(string root, FileSystemInfo directory) => directory.Name is "obj" or "node_modules" or ".playwright" or ".local-browsers" ||
        directory.Name.StartsWith('.') && !$"/{Path.GetRelativePath(root, directory.FullName)}".Contains("/bin/", StringComparison.Ordinal);

    /// <summary>
    /// Notes which files and folders are in the worktree once everything is built and before the first test starts. The next
    /// <see cref="MaterializeAsync"/> deletes whatever has appeared since: tests that write next to their assembly would
    /// otherwise fill the disk (one suite left 5 GB of video per run in <c>bin/</c>), and a source file one leaves
    /// behind would be compiled into the next build. Until then it is there to look at.
    /// </summary>
    public static void RecordBuilt(string worktree)
    {
        var root = Path.GetFullPath(worktree);
        var tmp = BuiltPath(root) + ".tmp";
        using (var w = new StreamWriter(tmp))
        {
            w.Write(BuiltHeader + "\0\0");
            Walk(root, root, (file, relative) => w.Write($"{relative}\0{State(file)}\0"));
        }
        if (Directory.Exists(KeepPath(root)))
            Directory.Delete(KeepPath(root), recursive: true);
        if (File.Exists(VolatilePath(root)))
            foreach (var relative in File.ReadAllLines(VolatilePath(root)))
                CopyEntry(root, KeepPath(root), relative);
        File.Move(tmp, BuiltPath(root), overwrite: true);
    }

    /// <summary>A file, link or folder from one tree to its place in another, unless something is there or the way leads through a symlink.</summary>
    private static void CopyEntry(string from, string to, string relative)
    {
        var (source, target) = (new FileInfo(Path.Combine(from, relative)), Path.Combine(to, relative));
        try
        {
            for (var above = Path.GetDirectoryName(target)!; above.Length > to.Length; above = Path.GetDirectoryName(above)!)
                if (new DirectoryInfo(above).LinkTarget is not null)
                    return;
            if (Path.Exists(target) || !Path.Exists(source.FullName) && source.LinkTarget is null)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (source.LinkTarget is { } link)
                File.CreateSymbolicLink(target, link);
            else if (Directory.Exists(source.FullName))
                Directory.CreateDirectory(target);
            else
            {
                source.CopyTo(target); // with its time
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { try { File.Delete(target); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Tells a file from what it was; a copy may have brought an older time along.</summary>
    private static string State(FileSystemInfo entry) =>
        entry is FileInfo { LinkTarget: null } file ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : entry is FileInfo ? "link" : "folder";

    private static (int Files, long Bytes) DeleteLeftovers(string root, Dictionary<string, Recorded> written)
    {
        if (!File.Exists(BuiltPath(root)))
            return (0, 0);
        var list = File.ReadAllText(BuiltPath(root)).Split('\0');
        var known = list[0] == BuiltHeader; // an older flock's list has neither folders nor states
        var built = known ? list.Chunk(2).Where(c => c.Length == 2).ToDictionary(c => c[0], c => c[1], StringComparer.Ordinal) : list.Distinct().ToDictionary(f => f, _ => "", StringComparer.Ordinal);
        // What they changed goes as well, for a build copies it again only when it is not there; not under a warm environment that runs here.
        var inUse = EnvironmentRunsIn(root);
        var (files, bytes) = (0, 0L);
        var there = new HashSet<string>(StringComparer.Ordinal);
        var (changed, folders) = (new List<string>(), new List<string>());
        Walk(root, root, (entry, relative) =>
        {
            there.Add(relative);
            var was = built.GetValueOrDefault(relative);
            if (entry is not FileInfo file)
            {
                if (was is null && known && !inUse)
                    folders.Add(entry.FullName);
                return;
            }
            if (written.ContainsKey(relative) || was is not null && (inUse || !known || State(file) == was))
                return;
            try
            {
                if (was is not null)
                    changed.Add(relative);
                var size = file.LinkTarget is null ? file.Length : 0;
                file.Delete();
                if (!known)
                    RemoveEmptyParents(root, file.FullName);
                files++;
                bytes += size;
            }
            catch (UnauthorizedAccessException) when (MakeWritable(file.DirectoryName!)) { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a container's file, owned by root: stays */ }
        });
        // Folders of theirs, also empty ones, with the caches in them; the outermost first.
        foreach (var folder in folders.Where(Directory.Exists))
        {
            try
            {
                MakeAllWritable(folder);
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a container's: stays */ }
        }
        if (known && !inUse)
        {
            changed.AddRange(built.Keys.Where(f => f != BuiltHeader && !there.Contains(f) && !written.ContainsKey(f)));
            changed.RemoveAll(f => f.Contains('\n'));
            foreach (var file in changed)
                CopyEntry(KeepPath(root), root, file);
            File.AppendAllLines(ChangedPath(root), changed.Where(f => !Path.Exists(Path.Combine(root, f))).Select(f => "./" + f));
            var before = File.Exists(VolatilePath(root)) ? File.ReadAllLines(VolatilePath(root)) : [];
            File.WriteAllLines(VolatilePath(root), before.Union(changed, StringComparer.Ordinal).Order(StringComparer.Ordinal));
        }
        // Only now: an interrupted clean-up is finished by the next one. The build about to start makes its own list.
        File.Delete(BuiltPath(root));
        return (files, bytes);
    }

    private static bool EnvironmentRunsIn(string root)
    {
        var environments = Path.Combine(Path.GetDirectoryName(root)!, "env");
        var name = $"{Path.GetFileName(Path.GetDirectoryName(root))}/{Path.GetFileName(root)}";
        bool Runs(string env) => File.Exists(Path.Combine(env, "worktree")) && File.ReadAllText(Path.Combine(env, "worktree")).Trim() == name
            && File.Exists(Path.Combine(env, "apphost.pid")) && Directory.Exists("/proc/" + File.ReadAllText(Path.Combine(env, "apphost.pid")).Trim());
        try { return Directory.Exists(environments) && Directory.GetDirectories(environments).Any(Runs); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>A test may leave a folder nobody may write to.</summary>
    private static bool MakeWritable(string directory)
    {
        if (OperatingSystem.IsWindows())
            return false;
        try
        {
            File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void MakeAllWritable(string directory)
    {
        MakeWritable(directory);
        foreach (var below in new DirectoryInfo(directory).GetDirectories().Where(d => d.LinkTarget is null))
            MakeAllWritable(below.FullName);
    }

    /// <summary>Every file, symlink and folder below <paramref name="dir"/> except caches; never follows a symlink, skips what it may not read.</summary>
    private static void Walk(string root, string dir, Action<FileSystemInfo, string> visit)
    {
        FileSystemInfo[] entries;
        try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException) { return; }
        foreach (var e in entries)
        {
            if (e.Name.Contains('\uFFFD')) // no UTF-8: .NET cannot name it
                continue;
            if (e is DirectoryInfo && e.LinkTarget is null)
            {
                if (IsCache(root, e))
                    continue;
                visit(e, Path.GetRelativePath(root, e.FullName));
                Walk(root, e.FullName, visit);
            }
            else
            {
                try { visit(new FileInfo(e.FullName), Path.GetRelativePath(root, e.FullName)); }
                catch (FileNotFoundException) { } // gone meanwhile: somebody's temporary file
            }
        }
    }

    private static MaterializeResult Materialize(ContentStore store, Manifest manifest, string worktree, Dictionary<string, Recorded> old)
    {
        var root = Path.GetFullPath(worktree);
        var wanted = manifest.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var (written, kept, deleted) = (0, 0, 0);
        long bytes = 0;
        var stamp = DateTime.UtcNow; // later than any build here: Remote.StartWorktreeAsync saw to it

        // Paths that left the manifest go first, so a file that becomes a directory (or back) has room.
        foreach (var path in old.Keys.Where(p => !wanted.ContainsKey(p)).OrderByDescending(p => p.Length))
        {
            var full = Full(root, path);
            if (KindOf(full) is Kind.File or Kind.Link)
            {
                File.Delete(full);
                deleted++;
            }
            RemoveEmptyParents(root, full);
        }

        var state = new Dictionary<string, Recorded>(StringComparer.Ordinal);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var checkedDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in manifest.Entries)
        {
            var full = Full(root, e.Path);
            EnsureDirectory(root, Path.GetDirectoryName(full)!, checkedDirs);
            var kind = KindOf(full);
            if (e.IsSymlink)
            {
                var target = Encoding.UTF8.GetString(store.ReadAll(e.Id));
                if (kind == Kind.Link && new FileInfo(full).LinkTarget == target)
                    kept++;
                else
                {
                    Delete(full, kind);
                    File.CreateSymbolicLink(full, target);
                    File.SetLastWriteTimeUtc(full, stamp); // the link's own
                    written++;
                }
                links[e.Path] = target;
                state[e.Path] = new Recorded(e.Mode, e.Id, e.Size, 0);
                continue;
            }

            var was = old.GetValueOrDefault(e.Path);
            if (kind == Kind.File && Unchanged(full, e, was))
            {
                SetMode(full, e.Mode);
                if (was is { MtimeTicks: Doubtful })
                    File.SetLastWriteTimeUtc(full, stamp);
                kept++;
            }
            else
            {
                Delete(full, kind);
                var tmp = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.flock-tmp");
                File.Copy(store.PathOf(e.Id), tmp, overwrite: true);
                // Copied, too, is when the store got it. A change taken back would be older than the build that had the change,
                // and MSBuild would keep that build.
                File.SetLastWriteTimeUtc(tmp, stamp);
                SetMode(tmp, e.Mode);
                File.Move(tmp, full, overwrite: true);
                written++;
                bytes += e.Size;
            }
        }
        if (links.Count > 0)
            FreshenLinks(root, manifest, links, stamp);
        foreach (var e in manifest.Entries.Where(e => !e.IsSymlink))
        {
            var info = new FileInfo(Full(root, e.Path));
            state[e.Path] = new Recorded(e.Mode, e.Id, info.Length, info.LastWriteTimeUtc.Ticks);
        }

        Save(StatePath(root), state);
        return new MaterializeResult(written, kept, deleted, bytes);
    }

    /// <summary>
    /// MSBuild sees a linked file with the timestamp of the link. So a link becomes as new as the file it leads to, and what lies
    /// in a linked directory as new as the link: otherwise other content behind an old name would not be built.
    /// It goes by the timestamps alone, so an interrupted run is caught up on by the next.
    /// </summary>
    private static void FreshenLinks(string root, Manifest manifest, Dictionary<string, string> links, DateTime stamp)
    {
        var files = manifest.Entries.Where(e => !e.IsSymlink).Select(e => e.Path).Order(StringComparer.Ordinal).ToArray();
        DateTime Time(string path) => File.GetLastWriteTimeUtc(Path.Combine(root, path));
        var toFiles = new List<(string Link, string Target, List<string> Through)>();
        foreach (var link in links.Keys)
        {
            var through = new List<string>();
            if (Resolve(link, links, through) is not { } target)
                continue; // out of the worktree, dangling or a circle
            if (Array.BinarySearch(files, target, StringComparer.Ordinal) >= 0)
            {
                toFiles.Add((link, target, through));
                continue;
            }
            var newest = through.Max(Time);
            var inside = target.Length == 0 ? "" : target + "/";
            var from = Array.BinarySearch(files, inside, StringComparer.Ordinal);
            for (var i = from < 0 ? ~from : from; i < files.Length && files[i].StartsWith(inside, StringComparison.Ordinal); i++)
                if (Time(files[i]) < newest)
                    File.SetLastWriteTimeUtc(Path.Combine(root, files[i]), stamp);
        }
        foreach (var (link, target, through) in toFiles)
            if (Time(link) < through.Append(target).Max(Time))
                File.SetLastWriteTimeUtc(Path.Combine(root, link), stamp);
    }

    /// <summary>
    /// Where a path of the snapshot leads, following its symlinks, as a path of the snapshot; null when it leaves it.
    /// <paramref name="through"/> gets the links on the way.
    /// </summary>
    public static string? Resolve(string path, IReadOnlyDictionary<string, string> links, List<string> through)
    {
        var at = new List<string>();
        var rest = new Stack<string>(path.Split('/').Reverse());
        while (rest.TryPop(out var part))
        {
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                if (at.Count == 0)
                    return null;
                at.RemoveAt(at.Count - 1);
                continue;
            }
            at.Add(part);
            var here = string.Join('/', at);
            if (!links.TryGetValue(here, out var target))
                continue;
            if (target.StartsWith('/') || through.Count == 40)
                return null;
            through.Add(here);
            at.RemoveAt(at.Count - 1);
            foreach (var p in target.Split('/').Reverse())
                rest.Push(p);
        }
        return string.Join('/', at);
    }

    /// <summary>
    /// Unchanged since flock wrote it (same id, size and timestamp as recorded), or, without a record that matches, a
    /// file whose content has the right id anyway (a worktree git checked out before, or one a test touched but left
    /// as it was).
    /// </summary>
    private static bool Unchanged(string full, ManifestEntry e, Recorded? was)
    {
        var info = new FileInfo(full);
        if (info.Length != e.Size)
            return false;
        if (was is { Id: { } id } && id == e.Id && was.Size == info.Length && was.MtimeTicks == info.LastWriteTimeUtc.Ticks)
            return true;
        return ContentId.OfFile(full) == e.Id;
    }

    private static void SetMode(string path, string mode)
    {
        if (OperatingSystem.IsWindows())
            return;
        var want = mode == ManifestEntry.Executable ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100;
        if (File.GetUnixFileMode(path) != want)
            File.SetUnixFileMode(path, want);
    }

    private enum Kind { None, File, Directory, Link }

    private static Kind KindOf(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
            return Kind.Link;
        if (Directory.Exists(path))
            return Kind.Directory;
        return info.Exists ? Kind.File : Kind.None;
    }

    private static void Delete(string path, Kind kind)
    {
        if (kind is Kind.File or Kind.Link)
            File.Delete(path);
        else if (kind == Kind.Directory)
            Directory.Delete(path, recursive: true);
    }

    /// <summary>
    /// Creates <paramref name="dir"/> under <paramref name="root"/>, replacing a file or symlink that is in the way at any
    /// level (a symlinked directory could lead out of the worktree: never write through one).
    /// </summary>
    private static void EnsureDirectory(string root, string dir, HashSet<string> checkedDirs)
    {
        var current = root;
        foreach (var part in Path.GetRelativePath(root, dir).Split(Path.DirectorySeparatorChar))
        {
            if (part is "." or "")
                continue;
            current = Path.Combine(current, part);
            if (!checkedDirs.Add(current))
                continue;
            var kind = KindOf(current);
            if (kind == Kind.Directory)
                continue;
            Delete(current, kind);
            Directory.CreateDirectory(current);
        }
    }

    private static void RemoveEmptyParents(string root, string full)
    {
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > root.Length && dir.StartsWith(root, StringComparison.Ordinal);
             dir = Path.GetDirectoryName(dir))
        {
            if (KindOf(dir) != Kind.Directory || Directory.EnumerateFileSystemEntries(dir).Any())
                return;
            Directory.Delete(dir);
        }
    }

    private static string Full(string root, string path)
    {
        var full = Path.GetFullPath(Path.Combine(root, path));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ManifestException($"'{path}' is outside the worktree");
        return full;
    }

    /// <summary>
    /// What the worktree held last time. A worktree that git checked out (before fleet protocol 5) has no state: its
    /// tracked files (<c>git ls-files</c>) count as written by flock with unknown content, so files the new manifest
    /// drops are deleted and the rest are kept when their content matches; then it stops being a git worktree.
    /// </summary>
    private static async Task<Dictionary<string, Recorded>> LoadOrMigrateAsync(string worktree, CancellationToken ct)
    {
        var statePath = StatePath(Path.GetFullPath(worktree));
        if (File.Exists(statePath))
        {
            try { return Parse(File.ReadAllText(statePath)); }
            catch (ManifestException) { /* rewritten below from what is on disk */ }
        }
        var result = new Dictionary<string, Recorded>(StringComparer.Ordinal);
        var git = Path.Combine(worktree, ".git");
        if (!File.Exists(git) && !Directory.Exists(git))
            return result;
        try
        {
            var r = await Cli.Wrap("git").WithWorkingDirectory(worktree).WithArguments(["ls-files", "-z"])
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            if (r.ExitCode == 0)
                foreach (var path in r.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    result[path] = new Recorded(ManifestEntry.File, null, -1, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* no git: only the manifest's own paths are managed */ }
        if (File.Exists(git))
            File.Delete(git);
        else
            Directory.Delete(git, recursive: true);
        return result;
    }

    private static Dictionary<string, Recorded> Parse(string text)
    {
        var doubtful = text.StartsWith(OldHeader, StringComparison.Ordinal);
        if (!doubtful && !text.StartsWith(Header, StringComparison.Ordinal))
            throw new ManifestException("not a worktree state");
        var result = new Dictionary<string, Recorded>(StringComparer.Ordinal);
        foreach (var record in text[Header.Length..].Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t');
            var f = tab < 0 ? [] : record[..tab].Split(' ');
            if (f.Length != 4 || !long.TryParse(f[2], out var size) || !long.TryParse(f[3], out var mtime))
                throw new ManifestException("bad worktree state");
            result[record[(tab + 1)..]] = new Recorded(f[0], f[1] == "-" ? null : f[1], size, doubtful ? Doubtful : mtime);
        }
        return result;
    }

    private static void Save(string path, Dictionary<string, Recorded> state)
    {
        var sb = new StringBuilder(Header);
        foreach (var (p, r) in state)
            sb.Append(r.Mode).Append(' ').Append(r.Id ?? "-").Append(' ').Append(r.Size).Append(' ').Append(r.MtimeTicks).Append('\t').Append(p).Append('\0');
        AtomicFile.Write(path, sb.ToString());
    }

    /// <summary>Every content id some worktree under <paramref name="flockHome"/> holds: what a store collection keeps.</summary>
    public static HashSet<string> ReferencedIds(string flockHome)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(flockHome))
            return ids;
        foreach (var repo in Directory.EnumerateDirectories(flockHome))
            foreach (var file in Directory.EnumerateFiles(repo, "wt-*.state"))
            {
                try
                {
                    foreach (var r in Parse(File.ReadAllText(file)).Values)
                        if (r.Id is { } id)
                            ids.Add(id);
                }
                catch (Exception ex) when (ex is IOException or ManifestException) { }
            }
        return ids;
    }
}
