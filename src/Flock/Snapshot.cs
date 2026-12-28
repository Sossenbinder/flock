using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

public sealed class GitException(string message) : Exception(message);

public static class Git
{
    /// <summary>
    /// What git tells a hook, and <c>git rebase --exec</c> its command, about the repository at work. Every git flock starts would
    /// obey it: a commit from a linked worktree, tested by its own hook, had its HEAD moved to the snapshot.
    /// </summary>
    private static readonly string[] OfOneRepository =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_PREFIX",
        "GIT_IMPLICIT_WORK_TREE", "GIT_GRAFT_FILE", "GIT_SHALLOW_FILE", "GIT_NO_REPLACE_OBJECTS", "GIT_REPLACE_REF_BASE", "GIT_NAMESPACE",
    ];

    /// <summary>Forgets them for this process and all it starts; the repository is the one around the current directory.</summary>
    public static void ForgetHook()
    {
        foreach (var name in OfOneRepository)
            Environment.SetEnvironmentVariable(name, null);
    }

    /// <summary>Runs git and returns what it printed, trimmed; with <c>-z</c> as it is, for a name may begin with a space.</summary>
    public static async Task<string> RunAsync(string workDir, IReadOnlyList<string> args, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? env = null, string? stdin = null)
    {
        // With submodule.recurse in the user's configuration, git would do in the submodules, too, what flock asks of this repository.
        var cmd = Cli.Wrap("git").WithWorkingDirectory(workDir).WithArguments(["-c", "submodule.recurse=false", .. args]).WithValidation(CommandResultValidation.None);
        if (env is not null)
            cmd = cmd.WithEnvironmentVariables(env);
        if (stdin is not null)
            cmd = cmd.WithStandardInputPipe(PipeSource.FromString(stdin));
        var r = await cmd.ExecuteBufferedAsync(ct);
        if (r.ExitCode != 0)
            throw new GitException($"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.StandardError.Trim()}");
        return args.Contains("-z") ? r.StandardOutput : r.StandardOutput.Trim();
    }

    /// <summary>
    /// Pathspecs for a search with <c>-a</c> through everything: without it git leaves out what the repository's attributes call binary, a
    /// settings file marked <c>-diff</c> too. These are left out because they only cost time.
    /// </summary>
    public static readonly IReadOnlyList<string> NotMedia = [.. "7z avi bak bin bmp bz2 dat db dll dylib eot exe gif gz ico jar jpeg jpg mdf mov mp3 mp4 nupkg ogg onnx otf parquet pdb pdf png psd rar so snupkg sqlite tar tgz tif tiff ttf wav webm webp woff woff2 xls xlsx xz zip"
        .Split(' ').Select(e => $":(top,exclude,icase)*.{e}")];

    /// <summary>
    /// What <c>git grep -E</c> prints, whatever the user's configuration would add to it (line numbers, colours). Nothing found is
    /// nothing printed.
    /// </summary>
    public static async Task<string> GrepAsync(string workDir, IReadOnlyList<string> args, CancellationToken ct, IReadOnlyDictionary<string, string?>? env = null)
    {
        var cmd = Cli.Wrap("git").WithWorkingDirectory(workDir).WithValidation(CommandResultValidation.None)
            .WithArguments(["-c", "submodule.recurse=false", "-c", "grep.lineNumber=false", "-c", "grep.column=false", "-c", "color.ui=false", "-c", "color.grep=false", "grep", "-E", .. args]);
        var r = await (env is null ? cmd : cmd.WithEnvironmentVariables(env)).ExecuteBufferedAsync(ct);
        if (r.ExitCode > 1) // 1: nothing found
            throw new GitException($"git grep failed ({r.ExitCode}): {r.StandardError.Trim()}");
        return r.StandardOutput;
    }

    /// <summary>
    /// The repository's first commit, the same in every clone: it tells apart two whose folders have the same name, which then share a
    /// place on every machine. Null when nobody can tell (a shallow clone, no commit yet).
    /// </summary>
    public static async Task<string> RepositoryAsync(string repoRoot, CancellationToken ct)
    {
        try
        {
            if (await RunAsync(repoRoot, ["rev-parse", "--is-shallow-repository"], ct) == "false")
                return (await RunAsync(repoRoot, ["rev-list", "--max-parents=0", "HEAD"], ct)).Split('\n').Min(StringComparer.Ordinal)!;
        }
        catch (GitException) { }
        string place;
        try { place = await RunAsync(repoRoot, ["config", "remote.origin.url"], ct); }
        catch (GitException) { place = $"{Environment.MachineName}:{Path.GetFullPath(repoRoot)}"; }
        return "from " + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(place)));
    }

    public static async Task<string> TopLevelAsync(string dir, CancellationToken ct) =>
        await RunAsync(dir, ["rev-parse", "--show-toplevel"], ct);
}

/// <param name="LeftOut">Repositories inside this one that are no submodules of it and that no solution or project here names: their files are not in it.</param>
public sealed record SnapshotResult(string Commit, string Tree, string? Parent, IReadOnlyList<string> LeftOut);

/// <summary>
/// Turns the working tree (tracked changes plus untracked, non-ignored files) into a commit without touching the
/// user's index, HEAD, refs or stash: <c>git add -A</c> runs against a temporary copy of the index
/// (<c>GIT_INDEX_FILE</c>), then <c>write-tree</c> and <c>commit-tree -p HEAD</c>. The commit is unreferenced.
/// It holds what a build here would see, byte for byte: line endings as they are on disk, files in Git LFS with their content
/// instead of the pointer, changes git was told to look past, and the files of checked-out submodules as ordinary files.
/// The other machines have neither the LFS server nor the submodules' remotes.
/// </summary>
public static partial class Snapshot
{
    public static async Task<SnapshotResult> CreateAsync(string repoRoot, CancellationToken ct)
    {
        var known = RawCache.Load(Path.Combine(repoRoot, ".flock", RawCache.FileName));
        var result = await CreateAsync(repoRoot, known, ct);
        known.Save();
        return result;
    }

    private static async Task<SnapshotResult> CreateAsync(string repoRoot, RawCache cache, CancellationToken ct)
    {
        var indexPath = await Git.RunAsync(repoRoot, ["rev-parse", "--path-format=absolute", "--git-path", "index"], ct);
        var tempIndex = Path.Combine(Path.GetTempPath(), $"flock-index-{Guid.NewGuid():N}");
        try
        {
            // Starting from a copy keeps the stat cache, so `git add -A` only rehashes changed files.
            if (File.Exists(indexPath))
                File.Copy(indexPath, tempIndex);

            var env = new Dictionary<string, string?>
            {
                ["GIT_INDEX_FILE"] = tempIndex,
                // commit-tree needs an identity; don't depend on the user's config.
                ["GIT_AUTHOR_NAME"] = "flock",
                ["GIT_AUTHOR_EMAIL"] = "flock@localhost",
                ["GIT_COMMITTER_NAME"] = "flock",
                ["GIT_COMMITTER_EMAIL"] = "flock@localhost",
                ["LC_ALL"] = "C", // AddAllAsync reads an error message
            };

            await LookAtEverythingAsync(repoRoot, env, ct);
            var refused = await AddAllAsync(repoRoot, env, ct);
            await AddRawAsync(repoRoot, env, cache, ct);
            var leftOut = await AddRepositoriesAsync(repoRoot, env, refused, cache, ct);
            var tree = await Git.RunAsync(repoRoot, ["write-tree"], ct, env);

            string? parent = null;
            try { parent = await Git.RunAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct); }
            catch (GitException) { /* unborn branch: no parent */ }

            // The same files give the same commit, whenever: a build that takes its version from git (Nerdbank.GitVersioning,
            // say) would otherwise compile everything again for each run.
            env["GIT_AUTHOR_DATE"] = env["GIT_COMMITTER_DATE"] =
                parent is null ? "@946684800 +0000" : $"@{await Git.RunAsync(repoRoot, ["show", "-s", "--no-show-signature", "--format=%ct", parent], ct)} +0000";
            List<string> args = ["commit-tree", "--no-gpg-sign", tree, "-m", "flock snapshot"];
            if (parent is not null)
                args.InsertRange(3, ["-p", parent]);
            var commit = await Git.RunAsync(repoRoot, args, ct, env);
            return new SnapshotResult(commit, tree, parent, leftOut);
        }
        finally
        {
            TryDelete(tempIndex);
            TryDelete(tempIndex + ".lock");
        }
    }

    /// <summary>
    /// <c>git add -A</c>, which refuses the whole directory for one nested repository without a commit (somebody's
    /// <c>git init</c>). Returns those.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AddAllAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, CancellationToken ct)
    {
        // Of a sparse checkout, git would pass over what lies outside its patterns, also when it is there.
        List<string> args = ["-c", "core.sparseCheckout=false", "-c", "core.safecrlf=false", "add", "-A", "--", ":/"];
        var refused = new List<string>();
        while (true)
        {
            try
            {
                await Git.RunAsync(repoRoot, args, ct, env);
                return refused;
            }
            catch (GitException ex) when (NoCommitCheckedOut().Match(ex.Message) is { Success: true } m
                                          && $":(top,exclude,literal){m.Groups[1].Value}" is var without && !args.Contains(without))
            {
                args.Add(without);
                refused.Add(m.Groups[1].Value);
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("'([^\n]+)/' does not have a commit checked out")]
    private static partial System.Text.RegularExpressions.Regex NoCommitCheckedOut();

    /// <summary>
    /// Takes the marks off the index that make git pass over a changed file: <c>git update-index --assume-unchanged</c> and
    /// <c>--skip-worktree</c>. A file that a sparse checkout left out is not there, and keeps its mark and its place; without a
    /// sparse checkout, one that is not there was deleted.
    /// </summary>
    private static async Task LookAtEverythingAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, CancellationToken ct)
    {
        // `<tag> <path>`: S for skip-worktree, a small letter for assume-unchanged.
        var marked = (await Git.RunAsync(repoRoot, ["ls-files", "-v", "-z"], ct, env)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l[0] is 'S' || char.IsAsciiLetterLower(l[0])).Select(l => (Tag: l[0], Path: l[2..])).ToList();
        async Task TakeOffAsync(string mark, IEnumerable<string> paths)
        {
            var list = string.Concat(paths.Select(p => p + "\0"));
            if (list.Length > 0)
                await Git.RunAsync(repoRoot, ["update-index", mark, "-z", "--stdin"], ct, env, list);
        }
        await TakeOffAsync("--no-assume-unchanged", marked.Where(m => m.Tag != 'S').Select(m => m.Path));
        if (marked.Count > 0)
        {
            var sparse = "true".Equals(await ConfiguredAsync(repoRoot, "core.sparseCheckout", ct), StringComparison.OrdinalIgnoreCase);
            await TakeOffAsync("--no-skip-worktree", marked.Where(m => m.Tag is 'S' or 's' && (!sparse || Path.Exists(Path.Combine(repoRoot, m.Path)))).Select(m => m.Path));
        }
    }

    /// <summary>
    /// Stages the files again that git changes on their way into the index, as they are on disk: line endings (<c>text</c>,
    /// <c>eol</c>, <c>core.autocrlf</c>), filters (Git LFS makes pointers of them, git-crypt encrypts them), <c>ident</c> and
    /// <c>working-tree-encoding</c>. The other end takes them as they come (<see cref="Remote.EnsureMirrorAsync"/>). The user's index
    /// says nothing about them, so <paramref name="cache"/> knows those that have not changed since. Where the attributes themselves
    /// changed after the checkout, git goes by a file's time and keeps what it had: such a file has another size than its blob.
    /// </summary>
    private static async Task AddRawAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, RawCache cache, CancellationToken ct)
    {
        var staged = (await Git.RunAsync(repoRoot, ["ls-files", "-s", "-z"], ct, env)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t', 2)).Select(l => (Head: l[0].Split(' '), Path: l[1])) // `<mode> <id> <stage>\t<path>`
            .Where(l => l.Head[0] is "100644" or "100755").Select(l => (Mode: l.Head[0], Id: l.Head[1], l.Path)).ToList();
        var autocrlf = await ConfiguredAsync(repoRoot, "core.autocrlf", ct) is { } a && !a.Equals("false", StringComparison.OrdinalIgnoreCase);
        var changes = await ChangesAsync(repoRoot, staged.Select(f => f.Path), autocrlf, env, ct);
        // What the file's raw content is called; "" when git takes it as it is.
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        var toRead = new List<(string Path, RawCache.Stamp? Stamp)>();
        foreach (var (path, onlyLineEndings) in changes)
        {
            var full = Path.Combine(repoRoot, path);
            if (cache.IdOf(full) is { } id && (id.Length > 0 || onlyLineEndings))
                raw[path] = id;
            else if (File.Exists(full))
            {
                var stamp = RawCache.StampOf(full);
                if (onlyLineEndings && !await HasCarriageReturnAsync(full, ct))
                {
                    raw[path] = "";
                    if (stamp is not null)
                        cache.Add(full, stamp, "");
                }
                else
                    toRead.Add((path, stamp));
            }
        }
        toRead.AddRange(await OfAnotherSizeAsync(repoRoot, staged.Where(f => raw.GetValueOrDefault(f.Path) is null or "" && !toRead.Any(r => r.Path == f.Path)).Select(f => (f.Path, f.Id)), ct));
        // Also of the ids it knows, only those git still has: a snapshot's objects belong to no branch, and gc drops them.
        var known = raw.Where(f => f.Value.Length > 0).ToList();
        if (known.Count > 0)
        {
            var there = (await Git.RunAsync(repoRoot, ["cat-file", "--batch-check=%(objectname)"], ct, stdin: string.Join('\n', known.Select(f => f.Value)) + "\n"))
                .Split('\n').Where(l => !l.EndsWith(" missing", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            foreach (var (path, _) in known.Where(f => !there.Contains(f.Value)))
                toRead.Add((path, RawCache.StampOf(Path.Combine(repoRoot, path))));
        }
        if (toRead.Count > 0)
        {
            // One name per line; one with a line break, or that begins as a quoted one would, goes alone.
            static bool Odd(string path) => path.Contains('\n') || path.EndsWith('\r') || path[0] == '"';
            var plain = toRead.Where(f => !Odd(f.Path)).ToList();
            var ids = plain.Count == 0 ? [] : (await Git.RunAsync(repoRoot, ["hash-object", "-w", "--no-filters", "--stdin-paths"], ct,
                stdin: string.Concat(plain.Select(f => f.Path + "\n")))).Split('\n').ToList();
            var read = plain.Zip(ids).ToList();
            foreach (var odd in toRead.Where(f => Odd(f.Path)))
                read.Add((odd, await Git.RunAsync(repoRoot, ["hash-object", "-w", "--no-filters", "--", odd.Path], ct)));
            foreach (var (file, id) in read)
            {
                raw[file.Path] = id;
                if (file.Stamp is not null)
                    cache.Add(Path.Combine(repoRoot, file.Path), file.Stamp, id);
            }
        }
        var other = staged.Where(f => raw.GetValueOrDefault(f.Path) is { Length: > 0 } id && id != f.Id).ToList();
        if (other.Count > 0)
            await Git.RunAsync(repoRoot, ["update-index", "-z", "--index-info"], ct, env, string.Concat(other.Select(f => $"{f.Mode} {raw[f.Path]}\t{f.Path}\0")));
    }

    private static async Task<string?> ConfiguredAsync(string repoRoot, string name, CancellationToken ct)
    {
        try { return await Git.RunAsync(repoRoot, ["config", "--get", name], ct); }
        catch (GitException) { return null; }
    }

    private static async Task<bool> HasCarriageReturnAsync(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
        var buffer = new byte[1 << 16];
        for (int n; (n = await stream.ReadAsync(buffer, ct)) > 0;)
            if (buffer.AsSpan(0, n).Contains((byte)'\r'))
                return true;
        return false;
    }

    /// <summary>Those of the staged files that are longer or shorter on disk than what is staged.</summary>
    private static async Task<List<(string Path, RawCache.Stamp? Stamp)>> OfAnotherSizeAsync(string repoRoot, IEnumerable<(string Path, string Id)> staged, CancellationToken ct)
    {
        var there = staged.Select(f => (f.Path, f.Id, File: new FileInfo(Path.Combine(repoRoot, f.Path)))).Where(f => f.File is { Exists: true, LinkTarget: null }).ToList();
        if (there.Count == 0)
            return [];
        var sizes = (await Git.RunAsync(repoRoot, ["cat-file", "--batch-check=%(objectsize)"], ct, stdin: string.Concat(there.Select(f => f.Id + "\n")))).Split('\n');
        return [.. there.Zip(sizes).Where(f => long.TryParse(f.Second, out var size) && size != f.First.File.Length)
            .Select(f => (f.First.Path, RawCache.StampOf(f.First.File.FullName)))];
    }

    /// <summary>The files whose attributes let git change them, and whether that is about line endings only.</summary>
    private static async Task<List<(string Path, bool OnlyLineEndings)>> ChangesAsync(string repoRoot, IEnumerable<string> paths, bool autocrlf,
        IReadOnlyDictionary<string, string?> env, CancellationToken ct)
    {
        string[] asked = ["text", "crlf", "eol", "filter", "ident", "working-tree-encoding"];
        var answer = (await Git.RunAsync(repoRoot, ["check-attr", "-z", "--stdin", .. asked], ct, env, string.Concat(paths.Select(p => p + "\0")))).Split('\0');
        var changes = new List<(string, bool)>();
        for (var i = 0; i + 3 * asked.Length <= answer.Length; i += 3 * asked.Length) // path, attribute, value
        {
            string Value(int attribute) => answer[i + 3 * attribute + 2];
            bool Has(int attribute) => Value(attribute) is not ("unspecified" or "unset");
            if (Has(3) || Has(4) || Has(5))
                changes.Add((answer[i], false));
            else if (Value(0) != "unset" && (Has(0) || Has(2) || Value(1) != "unset" && (Has(1) || autocrlf)))
                changes.Add((answer[i], true));
        }
        return changes;
    }

    /// <summary>What <see cref="AddRawAsync"/> found out about files, by path, for as long as size, modification time and inode stay the same.</summary>
    private sealed class RawCache(string file, Dictionary<string, RawCache.Entry> entries)
    {
        public const string FileName = "raw-files.json";

        /// <param name="File">Inode and change time where there are such: a tool can set the modification time back, not these.</param>
        public sealed record Stamp(long Size, long Written, string File);
        public sealed record Entry(Stamp Stamp, string Id);

        private bool _changed;

        public static RawCache Load(string file)
        {
            try { return new(file, JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(file)) ?? []); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(file, []); }
        }

        /// <summary>Null for a file changed within the last seconds: it could change again without its time moving on.</summary>
        public static Stamp? StampOf(string path)
        {
            var f = new FileInfo(path);
            return f.Exists && f.LinkTarget is null && DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromSeconds(3) ? new Stamp(f.Length, f.LastWriteTimeUtc.Ticks, Identity(path) ?? $"{f.CreationTimeUtc.Ticks}") : null;
        }

        /// <summary>Inode and change time from Linux's <c>statx</c>, whose layout is the same on every processor; null elsewhere.</summary>
        private static string? Identity(string path)
        {
            const int currentDirectory = -100, noFollow = 0x100, changeTimeAndInode = 0x180;
            var s = new byte[256];
            try
            {
                return OperatingSystem.IsLinux() && Statx(currentDirectory, path, noFollow, changeTimeAndInode, s) == 0
                    ? $"{BitConverter.ToUInt64(s, 32)}:{BitConverter.ToInt64(s, 96)}.{BitConverter.ToUInt32(s, 104)}"
                    : null;
            }
            catch (EntryPointNotFoundException) { return null; }
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "statx")]
        private static extern int Statx(int directory, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] result);

        public string? IdOf(string path) =>
            entries.TryGetValue(path, out var e) && StampOf(path) == e.Stamp ? e.Id : null;

        public void Add(string path, Stamp stamp, string id)
        {
            entries[path] = new Entry(stamp, id);
            _changed = true;
        }

        public void Save()
        {
            if (!_changed)
                return;
            try
            {
                FlockDir.Ensure(Path.GetDirectoryName(file)!);
                AtomicFile.Write(file, JsonSerializer.Serialize(entries.Where(e => File.Exists(e.Key)).ToDictionary()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* read again next time */ }
        }
    }

    /// <summary>
    /// Replaces each submodule that is checked out by the files of its own snapshot (its uncommitted changes included, nested
    /// ones too), and so every other repository in here that a solution or project names: <c>dotnet test</c> builds it, too.
    /// Returns the rest.
    /// </summary>
    private static async Task<IReadOnlyList<string>> AddRepositoriesAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, IReadOnlyList<string> refused,
        RawCache cache, CancellationToken ct)
    {
        var inside = (await Git.RunAsync(repoRoot, ["ls-files", "-s", "-z"], ct, env)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(e => e.StartsWith("160000 ", StringComparison.Ordinal)).Select(e => e[(e.IndexOf('\t') + 1)..]).Concat(refused)
            .Where(p => Path.Exists(Path.Combine(repoRoot, p, ".git"))).ToList();
        var leftOut = new List<string>();
        if (inside.Count == 0)
            return leftOut;
        var submodules = !File.Exists(Path.Combine(repoRoot, ".gitmodules")) ? [] : (await Cli.Wrap("git").WithWorkingDirectory(repoRoot).WithValidation(CommandResultValidation.None)
                .WithArguments(["config", "-z", "--file", ".gitmodules", "--get-regexp", @"^submodule\..*\.path$"]).ExecuteBufferedAsync(ct))
            .StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(r => r[(r.IndexOf('\n') + 1)..]).ToHashSet(StringComparer.Ordinal);
        foreach (var path in inside)
        {
            if (!submodules.Contains(path) && !await NamedAsync(path))
            {
                leftOut.Add(path);
                continue;
            }
            var sub = Path.Combine(repoRoot, path);
            var (_, tree, _, inThere) = await CreateAsync(sub, cache, ct);
            leftOut.AddRange(inThere.Select(p => $"{path}/{p}"));
            await CopyObjectsAsync(sub, repoRoot, tree, ct);
            await Git.RunAsync(repoRoot, ["update-index", "--force-remove", "--", path], ct, env);
            await Git.RunAsync(repoRoot, ["read-tree", $"--prefix={path}/", tree], ct, env);
        }
        return leftOut;

        async Task<bool> NamedAsync(string path)
        {
            // Whatever goes through a folder of that name, from where the file lies; what a property says is taken for either.
            var folder = System.Text.RegularExpressions.Regex.Replace(path.Split('/')[^1], @"[][\\.^$*+?(){}|]", @"\$0");
            var found = await Git.GrepAsync(repoRoot, ["--cached", "-a", "-o", "-z", "[^\"'`<>;]*[]\"'`<>;,|=)[:space:]/\\]" + folder + @"[/\\]|Combine\(.*[""'`]" + folder + "[\"'`]", "--", "*.sln", "*.slnx", "*.csproj", "*.fsproj", "*.vbproj", "*.props", "*.targets"], ct, env);
            return found.Split('\n').Select(l => l.Split('\0', 2)).Where(l => l.Length == 2).Any(l =>
            {
                if (l[1].StartsWith("Combine(", StringComparison.Ordinal))
                    return true;
                var named = l[1][(l[1].LastIndexOfAny(['"', '\'', '`', '<', '>', ';', ',', '|', '=']) + 1)..].Replace('\\', '/').Trim().TrimEnd('/');
                if (named.LastIndexOf(')') is var property and >= 0)
                    named = named[(property + 1)..].TrimStart('/');
                return Path.GetFullPath(Path.Combine("/", Path.GetDirectoryName(l[0])!, named) + "/").StartsWith($"/{path}/", StringComparison.Ordinal)
                       || Path.GetFullPath(Path.Combine("/", named) + "/").StartsWith($"/{path}/", StringComparison.Ordinal);
            });
        }
    }

    /// <summary>Copies the tree and everything below it into another repository's object store, as far as it lacks them.</summary>
    private static async Task CopyObjectsAsync(string from, string to, string tree, CancellationToken ct)
    {
        // Lines of `<mode> <type> <id>\t<path>`; a gitlink's commit is not here.
        var ids = (await Git.RunAsync(from, ["ls-tree", "-r", "-t", tree], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t')[0].Split(' ')).Where(f => f[1] != "commit").Select(f => f[2])
            .Append(tree).Distinct();
        var known = await Git.RunAsync(to, ["cat-file", "--batch-check"], ct, stdin: string.Join('\n', ids) + "\n");
        var missing = known.Split('\n').Where(l => l.EndsWith(" missing", StringComparison.Ordinal)).Select(l => l[..^" missing".Length]).ToList();
        if (missing.Count == 0)
            return;
        var pack = Cli.Wrap("git").WithWorkingDirectory(from).WithArguments(["pack-objects", "-q", "--stdout"])
            .WithStandardInputPipe(PipeSource.FromString(string.Join('\n', missing) + "\n"));
        // A few objects loose, as git itself does (fetch.unpackLimit); many as one pack.
        string[] receive = missing.Count < 100 ? ["unpack-objects", "-q"] : ["index-pack", "--stdin"];
        try
        {
            await (pack | Cli.Wrap("git").WithWorkingDirectory(to).WithArguments(receive)).ExecuteBufferedAsync(ct);
        }
        catch (CliWrap.Exceptions.CommandExecutionException ex)
        {
            throw new GitException($"could not copy the submodule at {from}: {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
