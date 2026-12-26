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
    public async Task Files_in_git_lfs_go_along_with_their_content_and_not_as_pointers()
    {
        using var repo = await NewRepoAsync();
        // As git-lfs sets it up, with a stand-in that makes a pointer of everything; the machine may have the real one.
        var noLfs = new Dictionary<string, string?> { ["GIT_CONFIG_GLOBAL"] = "/dev/null", ["GIT_CONFIG_NOSYSTEM"] = "1" };
        await Git(repo.Path, "config", "filter.lfs.clean", "sed 's/.*/pointer/'");
        await Git(repo.Path, "config", "filter.lfs.required", "true");
        await File.WriteAllTextAsync(repo.Combine(".gitattributes"), "*.png filter=lfs diff=lfs merge=lfs -text\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("a.png"), "picture", Ct);
        await File.WriteAllTextAsync(repo.Combine(" space.png"), "space", Ct);
        await Flock.Git.RunAsync(repo.Path, ["add", "-A"], Ct, noLfs);
        await Flock.Git.RunAsync(repo.Path, ["commit", "-q", "-m", "init"], Ct, noLfs);
        Assert.Equal("pointer", await Git(repo.Path, "show", "HEAD:a.png"));
        await File.WriteAllTextAsync(repo.Combine("new.png"), "new picture", Ct);

        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);

        Assert.Equal("picture", await Git(repo.Path, "show", $"{snapshot.Commit}:a.png"));
        Assert.Equal("new picture", await Git(repo.Path, "show", $"{snapshot.Commit}:new.png"));
        Assert.Equal("space", await Git(repo.Path, "show", $"{snapshot.Commit}: space.png"));
        Assert.Equal("?? new.png", await Flock.Git.RunAsync(repo.Path, ["status", "--short"], Ct, noLfs));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_same_files_give_the_same_commit_at_any_time()
    {
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("new.txt"), "one", Ct);
        var first = await Snapshot.CreateAsync(repo.Path, Ct);
        await Task.Delay(1100, Ct); // git's clock ticks in seconds
        Assert.Equal(first.Commit, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit);
        await File.WriteAllTextAsync(repo.Combine("new.txt"), "two", Ct);
        Assert.NotEqual(first.Commit, (await Snapshot.CreateAsync(repo.Path, Ct)).Commit);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_file_in_git_lfs_is_read_again_only_when_it_changed_or_git_dropped_its_content()
    {
        using var repo = await NewRepoAsync();
        await Git(repo.Path, "config", "filter.lfs.clean", "sed 's/.*/pointer/'");
        await File.WriteAllTextAsync(repo.Combine(".gitattributes"), "*.png filter=lfs -text\n", Ct);
        Directory.CreateDirectory(repo.Combine("d ü"));
        foreach (var (name, minutes) in new[] { ("a.png", 2), ("d ü/b.png", 1) })
        {
            await File.WriteAllTextAsync(repo.Combine(name), "one", Ct);
            File.SetLastWriteTimeUtc(repo.Combine(name), DateTime.UtcNow.AddMinutes(-minutes));
        }
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        var first = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.Equal("one", await Git(repo.Path, "show", $"{first.Commit}:d ü/b.png"));

        // Nothing changed: what is known goes, and nobody looks into the file.
        var known = Assert.Single(Directory.GetFiles(repo.Path, "lfs.json", SearchOption.AllDirectories));
        var one = await Git(repo.Path, "hash-object", "--no-filters", "a.png");
        await File.WriteAllTextAsync(repo.Combine("other"), "other", Ct);
        var other = await Git(repo.Path, "hash-object", "-w", "other");
        File.Delete(repo.Combine("other"));
        var kept = await File.ReadAllTextAsync(known, Ct);
        await File.WriteAllTextAsync(known, kept.Replace(one, other), Ct);
        Assert.Equal("other", await Git(repo.Path, "show", $"{(await Snapshot.CreateAsync(repo.Path, Ct)).Commit}:a.png"));
        await File.WriteAllTextAsync(known, kept, Ct);

        // Changed, and then its size and time set back, as some tools do.
        if (OperatingSystem.IsLinux())
        {
            var time = File.GetLastWriteTimeUtc(repo.Combine("a.png"));
            await File.WriteAllTextAsync(repo.Combine("a.png"), "own", Ct);
            File.SetLastWriteTimeUtc(repo.Combine("a.png"), time);
            Assert.Equal("own", await Git(repo.Path, "show", $"{(await Snapshot.CreateAsync(repo.Path, Ct)).Commit}:a.png"));
        }

        // Just changed: read now, and again next time, for its time may not move with the next change.
        await File.WriteAllTextAsync(repo.Combine("a.png"), "two", Ct);
        Assert.Equal("two", await Git(repo.Path, "show", $"{(await Snapshot.CreateAsync(repo.Path, Ct)).Commit}:a.png"));
        await File.WriteAllTextAsync(repo.Combine("a.png"), "six", Ct);
        Assert.Equal("six", await Git(repo.Path, "show", $"{(await Snapshot.CreateAsync(repo.Path, Ct)).Commit}:a.png"));

        // git gc threw the unreferenced content away.
        await Git(repo.Path, "prune", "--expire=now");
        var after = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.Equal("one", await Git(repo.Path, "show", $"{after.Commit}:d ü/b.png"));
        Assert.Equal("six", await Git(repo.Path, "show", $"{after.Commit}:a.png"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Submodules_go_along_as_files_with_their_changes_and_an_unknown_nested_repository_does_not()
    {
        using var shared = await NewRepoAsync();
        await File.WriteAllTextAsync(shared.Combine("Shared.props"), "v1", Ct);
        for (var i = 0; i < 120; i++) // enough for a pack
            await File.WriteAllTextAsync(shared.Combine($"f{i}.txt"), $"file {i}", Ct);
        await Git(shared.Path, "add", "-A");
        await Git(shared.Path, "commit", "-q", "-m", "init");
        using var middle = await NewRepoAsync();
        await File.WriteAllTextAsync(middle.Combine("m.txt"), "m", Ct);
        await Git(middle.Path, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", shared.Path, "inner");
        await Git(middle.Path, "add", "-A");
        await Git(middle.Path, "commit", "-q", "-m", "init");
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("a.cs"), "a", Ct);
        await Git(repo.Path, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", middle.Path, "ext/with space");
        await Git(repo.Path, "-c", "protocol.file.allow=always", "submodule", "--quiet", "update", "--init", "--recursive");
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        await File.WriteAllTextAsync(repo.Combine("ext", "with space", "inner", "Shared.props"), "v2, not committed", Ct);
        Directory.CreateDirectory(repo.Combine("other"));
        await Git(repo.Combine("other"), "init", "-q");
        await File.WriteAllTextAsync(repo.Combine("other", "o.txt"), "o", Ct);
        await Git(repo.Combine("other"), "add", "-A");
        await Git(repo.Combine("other"), "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "o");
        var before = await Git(repo.Path, "status", "--porcelain=v2");

        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);

        var files = (await Git(repo.Path, "ls-tree", "-r", "--name-only", snapshot.Commit)).Split('\n');
        Assert.Contains("ext/with space/m.txt", files);
        Assert.Contains("ext/with space/inner/f119.txt", files);
        Assert.DoesNotContain("other/o.txt", files);
        Assert.Equal("v2, not committed", await Git(repo.Path, "show", $"{snapshot.Commit}:ext/with space/inner/Shared.props"));
        Assert.Equal(before, await Git(repo.Path, "status", "--porcelain=v2"));
        // Nothing new to copy the second time, and one changed file the third.
        Assert.Equal(snapshot.Tree, (await Snapshot.CreateAsync(repo.Path, Ct)).Tree);
        await File.WriteAllTextAsync(repo.Combine("ext", "with space", "m.txt"), "m2", Ct);
        Assert.Equal("m2", await Git(repo.Path, "show", $"{(await Snapshot.CreateAsync(repo.Path, Ct)).Commit}:ext/with space/m.txt"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_nested_repository_without_a_commit_stays_out_and_stops_nothing()
    {
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "a", Ct);
        foreach (var dir in (string[])["try out", "deep/try [2]"])
        {
            Directory.CreateDirectory(repo.Combine(dir));
            await Git(repo.Combine(dir), "init", "-q");
            await File.WriteAllTextAsync(repo.Combine(dir, "x.txt"), "x", Ct);
        }
        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.Equal("a.txt", await Git(repo.Path, "ls-tree", "-r", "--name-only", snapshot.Commit));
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
