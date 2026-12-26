using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

public sealed class GitException(string message) : Exception(message);

public static class Git
{
    /// <summary>Runs git and returns what it printed, trimmed; with <c>-z</c> as it is, for a name may begin with a space.</summary>
    public static async Task<string> RunAsync(string workDir, IReadOnlyList<string> args, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? env = null, string? stdin = null)
    {
        var cmd = Cli.Wrap("git").WithWorkingDirectory(workDir).WithArguments(args).WithValidation(CommandResultValidation.None);
        if (env is not null)
            cmd = cmd.WithEnvironmentVariables(env);
        if (stdin is not null)
            cmd = cmd.WithStandardInputPipe(PipeSource.FromString(stdin));
        var r = await cmd.ExecuteBufferedAsync(ct);
        if (r.ExitCode != 0)
            throw new GitException($"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.StandardError.Trim()}");
        return args.Contains("-z") ? r.StandardOutput : r.StandardOutput.Trim();
    }

    public static async Task<string> TopLevelAsync(string dir, CancellationToken ct) =>
        await RunAsync(dir, ["rev-parse", "--show-toplevel"], ct);
}

public sealed record SnapshotResult(string Commit, string Tree, string? Parent);

/// <summary>
/// Turns the working tree (tracked changes plus untracked, non-ignored files) into a commit without touching the
/// user's index, HEAD, refs or stash: <c>git add -A</c> runs against a temporary copy of the index
/// (<c>GIT_INDEX_FILE</c>), then <c>write-tree</c> and <c>commit-tree -p HEAD</c>. The commit is unreferenced.
/// It holds what a build here would see: files in Git LFS with their content instead of the pointer, and the files of
/// checked-out submodules as ordinary files. The other machines have neither the LFS server nor the submodules' remotes.
/// </summary>
public static partial class Snapshot
{
    public static async Task<SnapshotResult> CreateAsync(string repoRoot, CancellationToken ct)
    {
        var lfs = LfsCache.Load(Path.Combine(repoRoot, ".flock", LfsCache.FileName));
        var result = await CreateAsync(repoRoot, lfs, ct);
        lfs.Save();
        return result;
    }

    private static async Task<SnapshotResult> CreateAsync(string repoRoot, LfsCache lfs, CancellationToken ct)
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

            await AddAllAsync(repoRoot, env, ct);
            await AddLfsContentAsync(repoRoot, env, lfs, ct);
            await AddSubmodulesAsync(repoRoot, env, lfs, ct);
            var tree = await Git.RunAsync(repoRoot, ["write-tree"], ct, env);

            string? parent = null;
            try { parent = await Git.RunAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct); }
            catch (GitException) { /* unborn branch: no parent */ }

            // The same files give the same commit, whenever: a build that takes its version from git (Nerdbank.GitVersioning,
            // say) would otherwise compile everything again for each run.
            env["GIT_AUTHOR_DATE"] = env["GIT_COMMITTER_DATE"] =
                parent is null ? "@946684800 +0000" : $"@{await Git.RunAsync(repoRoot, ["show", "-s", "--format=%ct", parent], ct)} +0000";
            List<string> args = ["commit-tree", "--no-gpg-sign", tree, "-m", "flock snapshot"];
            if (parent is not null)
                args.InsertRange(3, ["-p", parent]);
            var commit = await Git.RunAsync(repoRoot, args, ct, env);
            return new SnapshotResult(commit, tree, parent);
        }
        finally
        {
            TryDelete(tempIndex);
            TryDelete(tempIndex + ".lock");
        }
    }

    /// <summary>
    /// <c>git add -A</c>, which refuses the whole directory for one nested repository without a commit (somebody's
    /// <c>git init</c>). Such a one stays out, like every other nested repository that is no submodule.
    /// </summary>
    private static async Task AddAllAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, CancellationToken ct)
    {
        List<string> args = ["add", "-A", "--", ":/"];
        while (true)
        {
            try
            {
                await Git.RunAsync(repoRoot, args, ct, env);
                return;
            }
            catch (GitException ex) when (NoCommitCheckedOut().Match(ex.Message) is { Success: true } m
                                          && $":(top,exclude,literal){m.Groups[1].Value}" is var without && !args.Contains(without))
            {
                args.Add(without);
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("'([^'\n]+)/' does not have a commit checked out")]
    private static partial System.Text.RegularExpressions.Regex NoCommitCheckedOut();

    /// <summary>
    /// Stages files with <c>filter=lfs</c> again, without the filter that would turn them into pointers. The user's index knows
    /// them by their pointers, so git would read every one of them on every run; <paramref name="lfs"/> knows those that have not
    /// changed since.
    /// </summary>
    private static async Task AddLfsContentAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, LfsCache lfs, CancellationToken ct)
    {
        const string lfsFiles = ":(top,attr:filter=lfs)";
        var staged = Staged(await Git.RunAsync(repoRoot, ["ls-files", "-s", "-z", "--", lfsFiles], ct, env));
        if (staged.Count == 0)
            return;
        // Also of the ids it knows, only those git still has: a snapshot's objects belong to no branch, and gc drops them.
        var known = staged.Select(f => (f.Mode, f.Path, Id: lfs.IdOf(Path.Combine(repoRoot, f.Path)))).Where(f => f.Id is not null).ToList();
        if (known.Count > 0)
        {
            var there = (await Git.RunAsync(repoRoot, ["cat-file", "--batch-check=%(objectname)"], ct, stdin: string.Join('\n', known.Select(f => f.Id)) + "\n"))
                .Split('\n').Where(l => !l.EndsWith(" missing", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            known.RemoveAll(f => !there.Contains(f.Id!));
            await Git.RunAsync(repoRoot, ["update-index", "-z", "--index-info"], ct, env, string.Concat(known.Select(f => $"{f.Mode} {f.Id}\t{f.Path}\0")));
        }
        var toRead = staged.Select(f => f.Path).Except(known.Select(f => f.Path), StringComparer.Ordinal).ToList();
        if (toRead.Count == 0)
            return;
        var stamps = toRead.ToDictionary(f => f, f => LfsCache.StampOf(Path.Combine(repoRoot, f)), StringComparer.Ordinal);
        // An empty process filter that is not required: git takes the files as they are. By name, because `git add`
        // knows the attr pathspec only since git 2.43.
        await Git.RunAsync(repoRoot, ["--literal-pathspecs", "-c", "filter.lfs.process=", "-c", "filter.lfs.required=false",
            "add", "--renormalize", "--pathspec-from-file=-", "--pathspec-file-nul"], ct, env, string.Join('\0', toRead));
        foreach (var f in Staged(await Git.RunAsync(repoRoot, ["ls-files", "-s", "-z", "--", lfsFiles], ct, env)))
            if (stamps.TryGetValue(f.Path, out var stamp) && stamp is not null)
                lfs.Add(Path.Combine(repoRoot, f.Path), stamp, f.Id);

        // `<mode> <id> <stage>\t<path>`, relative to the repository's root, where git runs.
        static List<(string Mode, string Id, string Path)> Staged(string output) =>
            output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 2)).Select(l => (l[0].Split(' '), l[1]))
                .Where(l => l.Item1[0] is "100644" or "100755").Select(l => (l.Item1[0], l.Item1[1], l.Item2)).ToList();
    }

    /// <summary>The content ids of the LFS files earlier snapshots read, by path, for as long as size, modification time and inode stay the same.</summary>
    private sealed class LfsCache(string file, Dictionary<string, LfsCache.Entry> entries)
    {
        public const string FileName = "lfs.json";

        /// <param name="File">Inode and change time where there are such: a tool can set the modification time back, not these.</param>
        public sealed record Stamp(long Size, long Written, string File);
        public sealed record Entry(Stamp Stamp, string Id);

        private bool _changed;

        public static LfsCache Load(string file)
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
    /// ones too). An embedded repository that <c>.gitmodules</c> does not know stays out.
    /// </summary>
    private static async Task AddSubmodulesAsync(string repoRoot, IReadOnlyDictionary<string, string?> env, LfsCache lfs, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(repoRoot, ".gitmodules")))
            return;
        var known = (await Cli.Wrap("git").WithWorkingDirectory(repoRoot).WithValidation(CommandResultValidation.None)
                .WithArguments(["config", "-z", "--file", ".gitmodules", "--get-regexp", @"^submodule\..*\.path$"]).ExecuteBufferedAsync(ct))
            .StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(r => r[(r.IndexOf('\n') + 1)..]).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in (await Git.RunAsync(repoRoot, ["ls-files", "-s", "-z"], ct, env)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = entry[(entry.IndexOf('\t') + 1)..];
            var sub = Path.Combine(repoRoot, path);
            if (!entry.StartsWith("160000 ", StringComparison.Ordinal) || !known.Contains(path) || !Path.Exists(Path.Combine(sub, ".git")))
                continue;
            var tree = (await CreateAsync(sub, lfs, ct)).Tree;
            await CopyObjectsAsync(sub, repoRoot, tree, ct);
            await Git.RunAsync(repoRoot, ["update-index", "--force-remove", "--", path], ct, env);
            await Git.RunAsync(repoRoot, ["read-tree", $"--prefix={path}/", tree], ct, env);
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
