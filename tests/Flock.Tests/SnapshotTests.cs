using System.Security.Cryptography;

namespace Flock.Tests;

public sealed class SnapshotTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<string> Git(string dir, params string[] args) => Flock.Git.RunAsync(dir, args, Ct);

    private static async Task<TempDir> NewRepoAsync()
    {
        var tmp = new TempDir();
        await Git(tmp.Path, "init", "-q", "-b", "main");
        await Git(tmp.Path, "config", "user.name", "Test");
        await Git(tmp.Path, "config", "user.email", "test@example.com");
        await Git(tmp.Path, "config", "commit.gpgsign", "false");
        return tmp;
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Snapshot_contains_tracked_changes_and_untracked_files_but_not_ignored_ones()
    {
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "bin/\n*.log\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("tracked.txt"), "v1\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("deleted.txt"), "gone soon\n", Ct);
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        var head = await Git(repo.Path, "rev-parse", "HEAD");

        await File.WriteAllTextAsync(repo.Combine("tracked.txt"), "v2 (unstaged)\n", Ct);
        File.Delete(repo.Combine("deleted.txt"));
        await File.WriteAllTextAsync(repo.Combine("staged.txt"), "staged\n", Ct);
        await Git(repo.Path, "add", "staged.txt");
        Directory.CreateDirectory(repo.Combine("sub"));
        await File.WriteAllTextAsync(repo.Combine("sub", "untracked.cs"), "class X {}\n", Ct);
        Directory.CreateDirectory(repo.Combine("bin"));
        await File.WriteAllTextAsync(repo.Combine("bin", "out.dll"), "binary", Ct);
        await File.WriteAllTextAsync(repo.Combine("debug.log"), "noise", Ct);

        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);

        Assert.Equal(head, snapshot.Parent);
        Assert.Equal(head, await Git(repo.Path, "rev-parse", $"{snapshot.Commit}^"));
        var files = (await Git(repo.Path, "ls-tree", "-r", "--name-only", snapshot.Commit)).Split('\n');
        Assert.Equal([".gitignore", "staged.txt", "sub/untracked.cs", "tracked.txt"], files.Order());
        Assert.Equal("v2 (unstaged)", await Git(repo.Path, "show", $"{snapshot.Commit}:tracked.txt"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Snapshot_does_not_touch_the_users_index_head_refs_or_stash()
    {
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "a\n", Ct);
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "a changed\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("partially.txt"), "staged part\n", Ct);
        await Git(repo.Path, "add", "partially.txt");
        await File.WriteAllTextAsync(repo.Combine("partially.txt"), "staged part\nunstaged part\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("new.txt"), "new\n", Ct);

        // `git status` may refresh the index itself, so take it before fingerprinting the index file.
        var status = await Git(repo.Path, "status", "--porcelain=v1");
        var refs = await Git(repo.Path, "for-each-ref");
        var head = await Git(repo.Path, "rev-parse", "HEAD");
        var indexPath = repo.Combine(".git", "index");
        var indexHash = SHA256.HashData(await File.ReadAllBytesAsync(indexPath, Ct));
        var indexMtime = File.GetLastWriteTimeUtc(indexPath);

        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);

        Assert.Equal(indexHash, SHA256.HashData(await File.ReadAllBytesAsync(indexPath, Ct)));
        Assert.Equal(indexMtime, File.GetLastWriteTimeUtc(indexPath));
        Assert.Equal(status, await Git(repo.Path, "status", "--porcelain=v1"));
        Assert.Equal(refs, await Git(repo.Path, "for-each-ref"));
        Assert.Equal(head, await Git(repo.Path, "rev-parse", "HEAD"));
        Assert.Equal("", await Git(repo.Path, "stash", "list"));
        Assert.False(File.Exists(repo.Combine(".git", "index.lock")));
        // The working-tree content wins over the staged content.
        Assert.Equal("staged part\nunstaged part", await Git(repo.Path, "show", $"{snapshot.Commit}:partially.txt"));
        Assert.Equal("new", await Git(repo.Path, "show", $"{snapshot.Commit}:new.txt"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Snapshot_works_from_a_linked_worktree_and_in_a_repo_without_commits()
    {
        using var empty = await NewRepoAsync();
        await File.WriteAllTextAsync(empty.Combine("x.txt"), "x\n", Ct);
        var first = await Snapshot.CreateAsync(empty.Path, Ct);
        Assert.Null(first.Parent);
        Assert.Equal("x", await Git(empty.Path, "show", $"{first.Commit}:x.txt"));

        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "a\n", Ct);
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        using var wtParent = new TempDir();
        var wt = Path.Combine(wtParent.Path, "wt");
        await Git(repo.Path, "worktree", "add", "-q", "-b", "feature", wt);
        await File.WriteAllTextAsync(Path.Combine(wt, "a.txt"), "changed in worktree\n", Ct);
        var wtIndex = await Git(wt, "rev-parse", "--path-format=absolute", "--git-path", "index");
        var before = SHA256.HashData(await File.ReadAllBytesAsync(wtIndex, Ct));

        var snap = await Snapshot.CreateAsync(wt, Ct);

        Assert.Equal("changed in worktree", await Git(repo.Path, "show", $"{snap.Commit}:a.txt"));
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(wtIndex, Ct)));
    }
}
