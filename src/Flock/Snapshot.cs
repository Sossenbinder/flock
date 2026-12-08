using CliWrap;
using CliWrap.Buffered;

namespace Flock;

public sealed class GitException(string message) : Exception(message);

public static class Git
{
    public static async Task<string> RunAsync(string workDir, IReadOnlyList<string> args, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var cmd = Cli.Wrap("git").WithWorkingDirectory(workDir).WithArguments(args).WithValidation(CommandResultValidation.None);
        if (env is not null)
            cmd = cmd.WithEnvironmentVariables(env);
        var r = await cmd.ExecuteBufferedAsync(ct);
        if (r.ExitCode != 0)
            throw new GitException($"git {string.Join(' ', args)} failed ({r.ExitCode}): {r.StandardError.Trim()}");
        return r.StandardOutput.Trim();
    }

    public static async Task<string> TopLevelAsync(string dir, CancellationToken ct) =>
        await RunAsync(dir, ["rev-parse", "--show-toplevel"], ct);
}

public sealed record SnapshotResult(string Commit, string Tree, string? Parent);

/// <summary>
/// Turns the working tree (tracked changes plus untracked, non-ignored files) into a commit without touching the
/// user's index, HEAD, refs or stash: <c>git add -A</c> runs against a temporary copy of the index
/// (<c>GIT_INDEX_FILE</c>), then <c>write-tree</c> and <c>commit-tree -p HEAD</c>. The commit is unreferenced.
/// </summary>
public static class Snapshot
{
    public static async Task<SnapshotResult> CreateAsync(string repoRoot, CancellationToken ct)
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
            };

            await Git.RunAsync(repoRoot, ["add", "-A", "--", ":/"], ct, env);
            var tree = await Git.RunAsync(repoRoot, ["write-tree"], ct, env);

            string? parent = null;
            try { parent = await Git.RunAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct); }
            catch (GitException) { /* unborn branch: no parent */ }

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

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
