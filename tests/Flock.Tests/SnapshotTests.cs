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
        var known = Assert.Single(Directory.GetFiles(repo.Path, "raw-files.json", SearchOption.AllDirectories));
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

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Every_file_goes_along_byte_for_byte_whatever_git_would_make_of_it()
    {
        using var repo = await NewRepoAsync();
        using var home = new TempDir();
        await Git(repo.Path, "config", "filter.secret.clean", "tr a-z A-Z");
        await Git(repo.Path, "config", "filter.secret.smudge", "tr A-Z a-z");
        await File.WriteAllTextAsync(repo.Combine(".gitattributes"), "* text=auto\n*.cmd text eol=crlf\n*.key filter=secret\n*.id ident\n*.bin -text\n", Ct);
        var files = new Dictionary<string, string>
        {
            ["crlf.txt"] = "a\r\nb\r\n", ["lf.txt"] = "a\nb\n", ["lf.cmd"] = "a\nb\n", ["crlf.cmd"] = "a\r\nb\r\n",
            ["odd\nname.txt"] = "x\r\n", ["Icon\r"] = "i\r\n", ["a.key"] = "secret\n", ["a.id"] = "$Id: mine $\n", ["a.bin"] = "a\r\n",
        };
        foreach (var (name, text) in files)
        {
            await File.WriteAllTextAsync(repo.Combine(name), text, Ct);
            File.SetLastWriteTimeUtc(repo.Combine(name), DateTime.UtcNow.AddMinutes(-1));
        }
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        Assert.Equal("SECRET", await Git(repo.Path, "show", "HEAD:a.key"));

        var remote = new Remote(new HostConfig("local", null, 1, null), home.Path);
        Assert.True((await remote.EnsureMirrorAsync("Repo", Ct)).Ok);
        for (var run = 0; run < 3; run++) // the second time from what the first one knew, the third with a change
        {
            if (run == 2)
                await File.WriteAllTextAsync(repo.Combine("crlf.txt"), files["crlf.txt"] = "a\r\nc\n", Ct);
            var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
            Assert.True((await remote.PushAsync(repo.Path, "Repo", commit, $"run{run}", Ct)).Ok);
            Assert.True((await remote.CheckoutAsync("Repo", 0, commit, Ct)).Ok);
            foreach (var (name, text) in files)
                Assert.Equal(text, await File.ReadAllTextAsync(home.Combine("Repo", "wt-0", name), Ct));
        }
        Assert.Equal("M crlf.txt", await Git(repo.Path, "status", "--short"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Changes_git_was_told_to_look_past_go_along_and_what_a_sparse_checkout_left_out_stays()
    {
        using var repo = await NewRepoAsync();
        Directory.CreateDirectory(repo.Combine("in"));
        Directory.CreateDirectory(repo.Combine("out"));
        foreach (var name in new[] { "in/assumed.txt", "in/skipped.txt", "out/there.txt", "out/gone.txt" })
            await File.WriteAllTextAsync(repo.Combine(name), "old", Ct);
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        await Git(repo.Path, "sparse-checkout", "set", "--cone", "--sparse-index", "in");
        Assert.False(File.Exists(repo.Combine("out/gone.txt")));
        await Git(repo.Path, "update-index", "--assume-unchanged", "in/assumed.txt");
        await Git(repo.Path, "update-index", "--skip-worktree", "in/skipped.txt");
        Directory.CreateDirectory(repo.Combine("out"));
        foreach (var name in new[] { "in/assumed.txt", "in/skipped.txt", "out/there.txt" })
            await File.WriteAllTextAsync(repo.Combine(name), "new", Ct);

        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;

        foreach (var (name, text) in new[] { ("in/assumed.txt", "new"), ("in/skipped.txt", "new"), ("out/there.txt", "new"), ("out/gone.txt", "old") })
            Assert.Equal((name, text), (name, await Git(repo.Path, "show", $"{commit}:{name}")));
        Assert.StartsWith("h ", await Git(repo.Path, "ls-files", "-v", "in/assumed.txt"));
    }

    [Theory(Timeout = TestTimeout.Ms)]
    [InlineData("ext/B", """<Solution><Project Path="ext/B/B.csproj" /></Solution>""", true)]
    [InlineData("ext/B", """Project("{9A19103F}") = "B", ".\ext\B\B.csproj", "{1}" """, true)]
    [InlineData("ext/B", """<Import Project="$(MSBuildThisFileDirectory)../ext/B/B/x.props" />""", true, "src/App.props")]
    [InlineData("src/ext/B", """<Solution><Project Path="ext/B/B.csproj" /></Solution>""", true, "src/App.slnx")]
    [InlineData("ext/B", """<Solution><Project Path="../ext/B/B.csproj" /></Solution>""", true, "src/App.slnx")]
    [InlineData("nested", """<Solution><Project Path="nested/N/N.csproj" /></Solution>""", true)]
    [InlineData("nested", """Project("{9A19103F}") = "N", "nested\N\N.csproj", "{1}" """, true, "a.sln")]
    [InlineData("nested", """<Project><ItemGroup><ProjectReference Include="nested/L.csproj" /></ItemGroup></Project>""", true, "a.csproj")]
    [InlineData("shared", """<Compile Include="$(MSBuildThisFileDirectory)shared\**\*.cs" />""", true, "Directory.Build.targets")]
    [InlineData("shared", """<Compile Include=" shared/B.cs" />""", true, "a.csproj")]
    [InlineData("shared", """<Compile Include="$([System.IO.Path]::Combine($(MSBuildThisFileDirectory), `shared`, `B.cs`))" />""", true, "a.csproj")]
    [InlineData("a.b", """<Solution><Project Path="aXb/B.csproj" /></Solution>""", false)]
    [InlineData("tree", """<Solution><Project Path="src/tree/B.csproj" /></Solution>""", false)]
    public async Task A_repository_inside_goes_along_when_the_solution_names_it(string path, string solution, bool along, string file = "App.slnx")
    {
        using var repo = await NewRepoAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(repo.Combine(file))!);
        await File.WriteAllTextAsync(repo.Combine(file), solution, Ct);
        foreach (var (name, value) in new[] { ("grep.lineNumber", "true"), ("grep.column", "true"), ("color.ui", "always") })
            await Git(repo.Path, "config", name, value);
        foreach (var (dir, commit) in new[] { (path, true), (path + "2", false) })
        {
            Directory.CreateDirectory(repo.Combine(dir));
            await Git(repo.Combine(dir), "init", "-q");
            await File.WriteAllTextAsync(repo.Combine(dir, "B.csproj"), "<Project />", Ct);
            if (!commit)
                continue;
            await Git(repo.Combine(dir), "add", "-A");
            await Git(repo.Combine(dir), "-c", "user.name=T", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "o");
        }

        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);

        var files = (await Git(repo.Path, "ls-tree", "-r", "--name-only", snapshot.Commit)).Split('\n');
        Assert.Equal(along, files.Contains($"{path}/B.csproj"));
        Assert.Equal(along ? [path + "2"] : [path, path + "2"], snapshot.LeftOut.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_run_pushes_no_submodule_to_where_it_comes_from_and_names_what_lies_inside_one()
    {
        using var origin = new TempDir();
        using var home = new TempDir();
        using var repo = await NewRepoAsync();
        await Git(origin.Path, "init", "-q", "--bare", "-b", "main");
        await Git(repo.Path, "-c", "protocol.file.allow=always", "clone", "-q", origin.Path, "sub");
        var sub = repo.Combine("sub");
        foreach (var (name, value) in new[] { ("user.name", "T"), ("user.email", "t@example.com"), ("commit.gpgsign", "false") })
            await Git(sub, "config", name, value);
        await File.WriteAllTextAsync(Path.Combine(sub, "a.txt"), "1", Ct);
        await Git(sub, "add", "-A");
        await Git(sub, "commit", "-q", "-m", "first");
        await Git(sub, "push", "-q", "origin", "HEAD:main");
        await Git(repo.Path, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", origin.Path, "sub");
        await Git(repo.Path, "commit", "-q", "-m", "with it");
        await File.WriteAllTextAsync(Path.Combine(sub, "a.txt"), "2", Ct);
        await Git(sub, "commit", "-q", "-a", "-m", "not pushed");
        await Git(repo.Path, "commit", "-q", "-a", "-m", "bump");
        await Git(repo.Path, "config", "submodule.recurse", "true");
        await Git(repo.Path, "config", "push.recurseSubmodules", "on-demand");
        await Git(repo.Path, "init", "-q", "sub/deep");
        var before = await Git(origin.Path, "rev-parse", "main");

        var remote = new Remote(new HostConfig("local", null, 1, null), home.Path);
        Assert.True((await remote.EnsureMirrorAsync("Repo", Ct)).Ok);
        var snapshot = await Snapshot.CreateAsync(repo.Path, Ct);
        var pushed = await remote.PushAsync(repo.Path, "Repo", snapshot.Commit, "run", Ct);

        Assert.True(pushed.Ok, pushed.ErrorText);
        Assert.Equal(before, await Git(origin.Path, "rev-parse", "main"));
        Assert.Equal("2", await Git(repo.Path, "show", $"{snapshot.Commit}:sub/a.txt"));
        Assert.Equal(["sub/deep"], snapshot.LeftOut);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_file_goes_along_as_it_is_when_only_what_git_makes_of_it_has_changed()
    {
        using var repo = await NewRepoAsync();
        await Git(repo.Path, "config", "filter.f.clean", "sed 's/.*/p/'");
        await Git(repo.Path, "config", "core.autocrlf", "true");
        async Task WriteAsync(string name, string text)
        {
            await File.WriteAllTextAsync(repo.Combine(name), text, Ct);
            File.SetLastWriteTimeUtc(repo.Combine(name), DateTime.UtcNow.AddMinutes(-1));
        }
        await WriteAsync(".gitattributes", "*.was filter=f\n");
        await WriteAsync("a.was", "content\n");
        await WriteAsync("b.txt", "x\r\ny\r\n");
        await WriteAsync("c.will", "content\n");
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        await Snapshot.CreateAsync(repo.Path, Ct);

        await Git(repo.Path, "config", "core.autocrlf", "false");
        await Git(repo.Path, "config", "core.safecrlf", "true");
        await WriteAsync(".gitattributes", "*.will text=auto filter=f\n");
        await WriteAsync("mixed.txt", "x\r\ny\n");
        await WriteAsync("q", "without\r\n");
        await WriteAsync("\"q\"", "with\r\n");

        foreach (var name in new[] { "a.was", "b.txt", "c.will", "mixed.txt", "q", "\"q\"" })
        {
            var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
            var blob = (await Git(repo.Path, "ls-tree", "-z", commit, "--", name)).Split(' ', '\t')[2];
            Assert.Equal((name, new FileInfo(repo.Combine(name)).Length.ToString()), (name, await Git(repo.Path, "cat-file", "-s", blob)));
            Assert.Equal(blob, await Git(repo.Path, "hash-object", "--no-filters", "--", repo.Combine(name)));
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_deleted_file_git_was_told_to_look_past_is_gone()
    {
        using var repo = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("a.cs"), "a", Ct);
        await File.WriteAllTextAsync(repo.Combine("b.cs"), "b", Ct);
        await Git(repo.Path, "add", "-A");
        await Git(repo.Path, "commit", "-q", "-m", "init");
        await Git(repo.Path, "update-index", "--skip-worktree", "a.cs");
        File.Delete(repo.Combine("a.cs"));
        Assert.Equal("b.cs", await Git(repo.Path, "ls-tree", "--name-only", (await Snapshot.CreateAsync(repo.Path, Ct)).Commit));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_checkout_from_before_files_went_as_they_are_is_written_anew()
    {
        using var repo = await NewRepoAsync();
        using var home = new TempDir();
        await File.WriteAllTextAsync(repo.Combine(".gitattributes"), "*.txt text eol=crlf\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("x.txt"), "a\nb\n", Ct);
        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        var remote = new Remote(new HostConfig("local", null, 1, null), home.Path);
        async Task<string> CheckoutAsync()
        {
            Assert.True((await remote.PushAsync(repo.Path, "Repo", commit, "run", Ct)).Ok);
            Assert.True((await remote.CheckoutAsync("Repo", 0, commit, Ct)).Ok);
            return await File.ReadAllTextAsync(home.Combine("Repo", "wt-0", "x.txt"), Ct);
        }
        Assert.True((await remote.EnsureMirrorAsync("Repo", Ct)).Ok);
        var attributes = home.Combine("Repo", "mirror.git", "info", "attributes");
        File.Delete(attributes);
        Assert.Equal("a\r\nb\r\n", await CheckoutAsync());
        await Task.Delay(TimeSpan.FromSeconds(1.1), Ct); // git compares the content of a file as new as its index
        await CheckoutAsync();
        Assert.True((await remote.EnsureMirrorAsync("Repo", Ct)).Ok);
        Assert.Equal("a\nb\n", await CheckoutAsync());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_git_tells_a_hook_about_its_repository_is_forgotten()
    {
        using var repo = await NewRepoAsync();
        using var other = await NewRepoAsync();
        await File.WriteAllTextAsync(repo.Combine("T.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>""", Ct);
        // A process of its own, for these are its environment.
        var r = await CliWrap.Buffered.BufferedCommandExtensions.ExecuteBufferedAsync(CliWrap.Cli.Wrap("dotnet")
            .WithArguments([typeof(Snapshot).Assembly.Location, "plan"]).WithWorkingDirectory(repo.Path).WithValidation(CliWrap.CommandResultValidation.None)
            .WithEnvironmentVariables(e => e.Set("GIT_DIR", other.Combine(".git")).Set("GIT_WORK_TREE", other.Path).Set("GIT_INDEX_FILE", other.Combine(".git", "index"))
                .Set("FLOCK_HOSTS", null)), Ct);
        Assert.True(r.ExitCode == 0 && r.StandardOutput.Contains("\"T.csproj\"", StringComparison.Ordinal), r.StandardError);
        Assert.False(Directory.Exists(other.Combine(".flock")));
    }
}
