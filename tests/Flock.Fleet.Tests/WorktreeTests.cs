using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class WorktreeTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ContentStore _store;

    public WorktreeTests() => _store = new ContentStore(_dir.Combine("store"));

    public void Dispose() => _dir.Dispose();

    private string Wt => _dir.Combine("repo", "wt-0");

    private ManifestEntry Entry(string path, string content, string mode = ManifestEntry.File)
    {
        var data = Encoding.UTF8.GetBytes(content);
        var id = ContentId.Of(data);
        _store.Put("t", [ContentChunk.Pack(id, 0, data.Length, data)]);
        return new ManifestEntry(path, mode, id, data.Length);
    }

    private Task<MaterializeResult> Apply(params ManifestEntry[] entries) =>
        Worktree.MaterializeAsync(_store, new Manifest(entries), Wt, CancellationToken.None);

    private string Read(string path) => File.ReadAllText(Path.Combine(Wt, path));

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_worktree_is_a_git_repository_with_a_commit_for_tests_and_version_tools_that_look_for_one()
    {
        await Apply(Entry("src/a.cs", "A"));
        var head = await GitAsync("rev-parse", "HEAD");
        Assert.Equal(40, head.Length);
        Assert.Equal(Path.GetFileName(Wt), Path.GetFileName(await GitAsync("rev-parse", "--show-toplevel")));

        // The next run keeps it: a new commit id would end up in assemblies and rebuild everything.
        await Apply(Entry("src/a.cs", "B"));
        Assert.Equal(head, await GitAsync("rev-parse", "HEAD"));
        Assert.Equal("B", Read("src/a.cs"));

        async Task<string> GitAsync(params string[] args) =>
            (await CliWrap.Buffered.BufferedCommandExtensions.ExecuteBufferedAsync(CliWrap.Cli.Wrap("git").WithWorkingDirectory(Wt).WithArguments(args))).StandardOutput.Trim();
    }

    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_fresh_worktree_gets_every_file_with_its_mode_and_symlinks()
    {
        var r = await Apply(Entry("src/a.cs", "A"), Entry("run.sh", "#!/bin/sh", ManifestEntry.Executable), Entry("link", "src/a.cs", ManifestEntry.Symlink));
        Assert.Equal((3, 0, 0), (r.Written, r.Kept, r.Deleted));
        Assert.Equal("A", Read("src/a.cs"));
        Assert.Equal("src/a.cs", new FileInfo(Path.Combine(Wt, "link")).LinkTarget);
        Assert.Equal("A", Read("link"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)0b111_101_101, File.GetUnixFileMode(Path.Combine(Wt, "run.sh")));
            Assert.Equal((UnixFileMode)0b110_100_100, File.GetUnixFileMode(Path.Combine(Wt, "src", "a.cs")));
        }
        Assert.True(File.Exists(Worktree.StatePath(Wt)));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_next_snapshot_rewrites_only_what_changed_and_leaves_build_output_alone()
    {
        await Apply(Entry("src/a.cs", "A"), Entry("src/b.cs", "B"), Entry("gone/old.cs", "O"));
        File.SetLastWriteTimeUtc(Path.Combine(Wt, "src", "b.cs"), Old);
        Directory.CreateDirectory(Path.Combine(Wt, "src", "bin"));
        File.WriteAllText(Path.Combine(Wt, "src", "bin", "a.dll"), "built");
        // The state still records b.cs at its old timestamp: a file flock did not write is looked at by content.
        var r = await Apply(Entry("src/a.cs", "A2"), Entry("src/b.cs", "B"));
        Assert.Equal((1, 1, 1), (r.Written, r.Kept, r.Deleted));
        Assert.Equal("A2", Read("src/a.cs"));
        Assert.Equal(Old, File.GetLastWriteTimeUtc(Path.Combine(Wt, "src", "b.cs")));
        Assert.False(Directory.Exists(Path.Combine(Wt, "gone")));
        Assert.Equal("built", Read("src/bin/a.dll"));

        // Unchanged since flock wrote it: not even read again.
        r = await Apply(Entry("src/a.cs", "A2"), Entry("src/b.cs", "B"));
        Assert.Equal((0, 2, 0), (r.Written, r.Kept, r.Deleted));
    }

    private void Write(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Wt, path))!);
        File.WriteAllText(Path.Combine(Wt, path), content);
    }

    private bool Has(string path) => File.Exists(Path.Combine(Wt, path));

    private string InWt(string path) => Path.Combine(Wt, path);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_change_taken_back_is_newer_than_the_build_that_had_it()
    {
        // MSBuild compiles again only when a source is newer than its output. The store has had "A" since the first run.
        var (a, b) = (Entry("a.cs", "A"), Entry("a.cs", "B"));
        File.SetLastWriteTimeUtc(_store.PathOf(a.Id), Old);
        await Apply(a);
        await Apply(b);
        File.WriteAllText(InWt("a.dll"), "built from B");
        File.SetLastWriteTimeUtc(InWt("a.dll"), DateTime.UtcNow.AddSeconds(-1));

        await Apply(a);
        Assert.Equal("A", Read("a.cs"));
        Assert.True(File.GetLastWriteTimeUtc(InWt("a.cs")) > File.GetLastWriteTimeUtc(InWt("a.dll")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_worktree_of_a_flock_that_kept_the_stores_timestamps_is_built_anew_once()
    {
        var a = Entry("a.cs", "A");
        await Apply(a);
        File.SetLastWriteTimeUtc(InWt("a.cs"), Old);
        File.WriteAllText(Worktree.StatePath(Wt), $"flock-worktree 1\n{a.Mode} {a.Id} {a.Size} {Old.Ticks}\ta.cs\0");

        var r = await Apply(a);
        Assert.Equal((0, 1), (r.Written, r.Kept));
        var touched = File.GetLastWriteTimeUtc(InWt("a.cs"));
        Assert.True(touched > Old);
        await Apply(a);
        Assert.Equal(touched, File.GetLastWriteTimeUtc(InWt("a.cs")));
    }

    private ManifestEntry Link(string path, string target) => Entry(path, target, ManifestEntry.Symlink);

    /// <summary>As if a build had just ended here: everything is older than its output.</summary>
    private DateTime Built()
    {
        foreach (var f in Directory.EnumerateFileSystemEntries(Wt, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(f, Old);
        return DateTime.UtcNow.AddMilliseconds(-1);
    }

    private DateTime Time(string path) => File.GetLastWriteTimeUtc(InWt(path)); // of a link: its own, as MSBuild sees it

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_link_is_as_new_as_the_file_it_leads_to()
    {
        ManifestEntry[] links = [Link("p/one", "../shared/a.txt"), Link("p/two", "one"), Link("p/three", "../dir/a.txt"), Link("dir", "shared"), Link("p/other", "../shared/b.txt"),
            Link("out", "/etc/hostname"), Link("up", "../../elsewhere"), Link("dangling", "nothing"), Link("round", "round")];
        await Apply([Entry("shared/a.txt", "A"), Entry("shared/b.txt", "B"), .. links]);
        var built = Built();
        await Apply([Entry("shared/a.txt", "A2"), Entry("shared/b.txt", "B"), .. links]);
        Assert.All(["shared/a.txt", "p/one", "p/two", "p/three"], f => Assert.True(Time(f) > built, f));
        Assert.All(["shared/b.txt", "p/other"], f => Assert.True(Time(f) < built, f));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_lies_in_a_linked_directory_is_as_new_as_the_link()
    {
        ManifestEntry[] files = [Entry("one/a.txt", "1"), Entry("one/sub/b.txt", "1"), Entry("one-more/a.txt", "1"), Entry("two/a.txt", "2"), Link("file", "dir/a.txt")];
        await Apply([.. files, Link("dir", "two")]);
        var built = Built();
        await Apply([.. files, Link("dir", "one")]);
        Assert.Equal("1", Read("dir/a.txt"));
        Assert.All(["one/a.txt", "one/sub/b.txt", "file"], f => Assert.True(Time(f) > built, f));
        Assert.All(["one-more/a.txt", "two/a.txt"], f => Assert.True(Time(f) < built, f));

        var before = Time("one/a.txt");
        Assert.Equal(0, (await Apply([.. files, Link("dir", "one")])).Written);
        Assert.Equal(before, Time("one/a.txt"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_tests_left_behind_is_deleted_before_the_next_build_and_build_output_is_not()
    {
        ManifestEntry[] snapshot = [Entry("src/a.cs", "A"), Entry("web/package.json", "{}")];
        await Apply(snapshot);
        Write("src/bin/a.dll");
        Write("src/bin/keep/data.json");
        Directory.CreateDirectory(Path.Combine(Wt, "src", "bin", "empty"));
        Worktree.RecordBuilt(Wt);

        // The tests run: output next to the assembly, a stray source file, caches of the build and of npm, a symlink out.
        Write("src/bin/videos/1/part.ts", "12345");
        Write("src/bin/keep/new.json", "123");
        Write("src/Stray.cs");
        Write("src/bin/keep/.marker");
        Directory.CreateDirectory(Path.Combine(Wt, "src", "bin", "queue"));
        Write("src/bin/.app/node_modules/deep/config");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(Wt, "src", "bin", ".app", "node_modules", "deep"), UnixFileMode.None);
        Write("src/obj/later.cache");
        Write("web/node_modules/pkg/index.js");
        Write("web/.next/server/page.js"); // a frontend that a warm environment still serves
        Directory.CreateDirectory(_dir.Combine("outside"));
        File.WriteAllText(_dir.Combine("outside", "precious"), "p");
        Directory.CreateSymbolicLink(Path.Combine(Wt, "src", "bin", "out"), _dir.Combine("outside"));
        Assert.True(Has("src/bin/videos/1/part.ts")); // still there to look at until the next run

        var r = await Apply(snapshot);

        Assert.Equal((5, 10L), (r.Leftovers, r.LeftoverBytes)); // 5 + 3 + 1 + 1 bytes and the link
        Assert.Equal(["a.dll", "empty", "keep"], Directory.EnumerateFileSystemEntries(Path.Combine(Wt, "src", "bin")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Has("src/bin/keep/.marker"));
        Assert.False(Directory.Exists(Path.Combine(Wt, "src", "bin", "videos")));
        Assert.False(Has("src/bin/keep/new.json"));
        Assert.False(Has("src/Stray.cs"));
        Assert.False(Path.Exists(Path.Combine(Wt, "src", "bin", "out")));
        Assert.True(File.Exists(_dir.Combine("outside", "precious")));
        Assert.True(Has("src/a.cs") && Has("src/bin/a.dll") && Has("src/bin/keep/data.json") && Has("src/obj/later.cache") && Has("web/node_modules/pkg/index.js") && Has("web/.next/server/page.js"));

        // What they changed goes as well, for the build copies it anew; unless a warm environment runs here.
        Worktree.RecordBuilt(Wt);
        Write("src/bin/keep/data.json", "changed");
        File.SetLastWriteTimeUtc(Path.Combine(Wt, "src/bin/keep/data.json"), DateTime.UtcNow.AddDays(-1)); // File.Copy brings the time along
        File.Delete(Path.Combine(Wt, "src/bin/a.dll"));
        Assert.Equal(1, (await Apply(snapshot)).Leftovers);
        Assert.False(Has("src/bin/keep/data.json"));
        Assert.Equal(["./src/bin/a.dll", "./src/bin/keep/data.json"], File.ReadLines(Wt + ".changed").Order(StringComparer.Ordinal));
        Write("src/bin/a.dll");
        Write("src/bin/keep/data.json");
        File.SetLastWriteTimeUtc(Path.Combine(Wt, "src/bin/keep/data.json"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.Delete(Wt + ".changed");
        // From now on there is a copy to put back, also where a folder has become a link that leads elsewhere.
        Worktree.RecordBuilt(Wt);
        Directory.Delete(Path.Combine(Wt, "src/bin/keep"), recursive: true);
        Directory.CreateSymbolicLink(Path.Combine(Wt, "src/bin/keep"), _dir.Combine("outside"));
        File.Delete(Path.Combine(Wt, "src/bin/a.dll"));
        await Apply(snapshot);
        Assert.True(Has("src/bin/a.dll") && Has("src/bin/keep/data.json"));
        Assert.Equal(2020, File.GetLastWriteTimeUtc(Path.Combine(Wt, "src/bin/keep/data.json")).Year);
        Assert.Equal(["precious"], Directory.EnumerateFileSystemEntries(_dir.Combine("outside")).Select(Path.GetFileName));
        Assert.Empty(File.ReadAllText(Wt + ".changed"));
        Worktree.RecordBuilt(Wt);
        await Task.Delay(20);
        Write("src/bin/keep/data.json", "changed");
        var environment = Path.Combine(Path.GetDirectoryName(Wt)!, "env", "key");
        Directory.CreateDirectory(environment);
        File.WriteAllText(Path.Combine(environment, "worktree"), $"{Path.GetFileName(Path.GetDirectoryName(Wt))}/{Path.GetFileName(Wt)}\n");
        File.WriteAllText(Path.Combine(environment, "apphost.pid"), $"{Environment.ProcessId}\n");
        Assert.Equal(0, (await Apply(snapshot)).Leftovers);
        Worktree.RecordBuilt(Wt);
        Write("src/bin/keep/data.json", "changed again");
        File.WriteAllText(Path.Combine(environment, "apphost.pid"), "999999999\n"); // it has stopped
        Assert.Equal(1, (await Apply(snapshot)).Leftovers);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Nothing_is_cleaned_after_a_build_that_did_not_get_as_far_as_the_tests()
    {
        await Apply(Entry("a.cs", "A"));
        Worktree.RecordBuilt(Wt);
        await Apply(Entry("a.cs", "A2"));
        Write("bin/half-built.dll"); // this build failed: no RecordBuilt
        var r = await Apply(Entry("a.cs", "A3"));
        Assert.Equal(0, r.Leftovers);
        Assert.True(Has("bin/half-built.dll"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_worktree_whose_files_were_only_half_written_is_not_built_on()
    {
        var remote = new Remote(new HostConfig("local", null, 1), _dir.Path);
        async Task<string?> DeletedAsync() => (await remote.StartWorktreeAsync("repo/wt-0", anew: false, CancellationToken.None)).Deleted;
        await Apply(Entry("a.cs", "A"));
        Assert.Null(await DeletedAsync());

        // The agent ends after new.cs: it is on no list, and the next build would compile it.
        var missing = new ManifestEntry("z.cs", ManifestEntry.File, ContentId.Of("not here"u8), 8);
        await Assert.ThrowsAnyAsync<IOException>(() => Apply(Entry("a.cs", "A"), Entry("new.cs", "N"), missing));
        Assert.True(Has("new.cs"));
        Assert.Contains("cut off", await DeletedAsync());
        await Apply(Entry("a.cs", "A"));
        Assert.False(Has("new.cs"));
        Assert.Null(await DeletedAsync());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_file_a_test_changed_is_put_back()
    {
        await Apply(Entry("data.json", "{}"));
        File.WriteAllText(Path.Combine(Wt, "data.json"), "{\"x\":1}");
        var r = await Apply(Entry("data.json", "{}"));
        Assert.Equal(1, r.Written);
        Assert.Equal("{}", Read("data.json"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Files_directories_and_symlinks_can_take_each_others_place()
    {
        Directory.CreateDirectory(_dir.Combine("outside"));
        await Apply(Entry("a", "file"), Entry("b/inner.txt", "x"), Entry("c", _dir.Combine("outside"), ManifestEntry.Symlink));
        await Apply(Entry("a/now-a-dir.txt", "y"), Entry("b", "now a file"), Entry("c/through-link.txt", "z"));
        Assert.Equal("y", Read("a/now-a-dir.txt"));
        Assert.Equal("now a file", Read("b"));
        // The symlink was replaced by a directory, not written through.
        Assert.Null(new FileInfo(Path.Combine(Wt, "c")).LinkTarget);
        Assert.Empty(Directory.GetFileSystemEntries(_dir.Combine("outside")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_worktree_git_checked_out_keeps_its_files_drops_what_left_and_stops_being_git()
    {
        var repo = _dir.Combine("src-repo");
        Directory.CreateDirectory(repo);
        async Task Git(string dir, params string[] args) => await Cli.Wrap("git").WithWorkingDirectory(dir).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_AUTHOR_NAME", "t").Set("GIT_AUTHOR_EMAIL", "t@t").Set("GIT_COMMITTER_NAME", "t").Set("GIT_COMMITTER_EMAIL", "t@t"))
            .ExecuteBufferedAsync();
        await Git(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, "keep.cs"), "K");
        File.WriteAllText(Path.Combine(repo, "deleted.cs"), "D");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "x");
        Directory.CreateDirectory(_dir.Combine("repo"));
        await Git(repo, "worktree", "add", "-q", "--detach", Wt, "HEAD");
        File.SetLastWriteTimeUtc(Path.Combine(Wt, "keep.cs"), Old);
        File.WriteAllText(Path.Combine(Wt, "untracked.txt"), "u");

        var r = await Apply(Entry("keep.cs", "K"), Entry("new.cs", "N"));
        Assert.Equal((1, 1, 1), (r.Written, r.Kept, r.Deleted));
        Assert.Equal(Old, File.GetLastWriteTimeUtc(Path.Combine(Wt, "keep.cs")));
        Assert.False(File.Exists(Path.Combine(Wt, "deleted.cs")));
        Assert.True(File.Exists(Path.Combine(Wt, "untracked.txt")));
        Assert.False(File.Exists(Path.Combine(Wt, ".git")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_store_collection_keeps_what_worktrees_hold()
    {
        var a = Entry("a", "in a worktree");
        await Apply(a);
        var loose = Entry("x", "not in any worktree");
        foreach (var id in new[] { a.Id, loose.Id })
            File.SetLastWriteTimeUtc(_store.PathOf(id), Old);
        var keep = Worktree.ReferencedIds(_dir.Path);
        Assert.Contains(a.Id, keep);
        // A store opened anew (an agent that restarted): only what worktrees hold, or recent files, stay.
        var reopened = new ContentStore(_store.Root);
        reopened.Collect(keep, TimeSpan.FromDays(1));
        Assert.True(reopened.Has(a.Id));
        Assert.False(reopened.Has(loose.Id));
    }
}
