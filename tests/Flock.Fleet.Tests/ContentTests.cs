using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class ContentTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await Cli.Wrap("git").WithWorkingDirectory(dir).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_AUTHOR_NAME", "t").Set("GIT_AUTHOR_EMAIL", "t@t").Set("GIT_COMMITTER_NAME", "t").Set("GIT_COMMITTER_EMAIL", "t@t"))
            .ExecuteBufferedAsync();
        return r.StandardOutput.Trim();
    }

    private async Task<string> Repo()
    {
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, "src", "deep"));
        await Git(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, "src", "a.cs"), "class A {}\n");
        File.WriteAllText(Path.Combine(repo, "src", "deep", "with space.txt"), "x");
        File.WriteAllText(Path.Combine(repo, "run.sh"), "#!/bin/sh\necho hi\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.Combine(repo, "run.sh"), (UnixFileMode)0b111_101_101);
        File.CreateSymbolicLink(Path.Combine(repo, "link"), "src/a.cs");
        await Git(repo, "add", "-A");
        await Git(repo, "commit", "-q", "-m", "init");
        return repo;
    }

    [Fact]
    public void What_was_copied_counts_each_content_once_and_nothing_that_was_there()
    {
        var (a, b) = (ContentId.Of("a"u8), ContentId.Of("bb"u8));
        var manifest = new Manifest([new("x/1", ManifestEntry.File, a, 1), new("x/2", ManifestEntry.File, a, 1), new("y", ManifestEntry.File, b, 2)]);
        Assert.Equal(3, manifest.SizeOf([a, b]));
        Assert.Equal(1, manifest.SizeOf([a, a]));
        Assert.Equal(0, manifest.SizeOf([])); // packages deleted here come back from this machine's own store
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Content_ids_are_git_blob_ids_for_files_and_symlinks()
    {
        var repo = await Repo();
        Assert.Equal(await Git(repo, "hash-object", "src/a.cs"), ContentId.OfFile(Path.Combine(repo, "src", "a.cs")));
        Assert.Equal(await Git(repo, "rev-parse", "HEAD:link"), ContentId.OfFile(Path.Combine(repo, "link")));
        Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", ContentId.Of([]));
        Assert.True(ContentId.IsValid("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391"));
        Assert.False(ContentId.IsValid("E69DE29BB2D1D6434B8B29AE775AD8C2E48C5391"));
        Assert.False(ContentId.IsValid("../../etc/passwd"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_manifest_lists_the_snapshot_with_modes_and_survives_a_round_trip()
    {
        var repo = await Repo();
        var manifest = await Manifest.FromGitAsync(repo, "HEAD", CancellationToken.None);
        Assert.Equal(["link", "run.sh", "src/a.cs", "src/deep/with space.txt"], manifest.Entries.Select(e => e.Path));
        Assert.Equal([ManifestEntry.Symlink, ManifestEntry.Executable, ManifestEntry.File, ManifestEntry.File], manifest.Entries.Select(e => e.Mode));
        Assert.Equal(11, manifest.Entries[2].Size);

        var again = Manifest.Parse(manifest.Serialize());
        Assert.Equal(manifest.Entries, again.Entries);
        Assert.Equal(manifest.Id, again.Id);
    }

    [Fact]
    public void Submodules_are_left_out_and_paths_that_leave_the_worktree_are_refused()
    {
        var id = new string('a', 40);
        var entries = Manifest.ParseLsTree($"160000 commit {id}       -\tsub\0100644 blob {id}      12\ta b.txt\0").ToList();
        Assert.Equal("a b.txt", Assert.Single(entries).Path);
        foreach (var bad in new[] { "../x", "/etc/passwd", "a//b", "a/./b", ".git/config", "sub/.GIT/hooks/x", "" })
            Assert.Throws<ManifestException>(() => new Manifest([new ManifestEntry(bad, ManifestEntry.File, id, 1)]));
        Assert.Throws<ManifestException>(() => new Manifest([new ManifestEntry("x", "040000", id, 1)]));
        Assert.Throws<ManifestException>(() => Manifest.Parse(Encoding.UTF8.GetBytes("not a manifest")));
    }

    private static List<ContentChunk> Chunks(byte[] data, int size)
    {
        var id = ContentId.Of(data);
        var list = new List<ContentChunk>();
        for (var o = 0; o < data.Length || o == 0; o += size)
        {
            list.Add(ContentChunk.Pack(id, o, data.Length, data.AsSpan(o, Math.Min(size, data.Length - o))));
            if (data.Length == 0)
                break;
        }
        return list;
    }

    [Fact]
    public void A_blob_sent_in_chunks_enters_the_store_once_complete_and_correct()
    {
        var store = new ContentStore(_dir.Combine("store"));
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("some text that compresses well. ", 2000)));
        var id = ContentId.Of(data);
        var chunks = Chunks(data, 10_000);
        Assert.True(chunks[0].Brotli);
        Assert.Equal([id], store.Missing([id]));

        var first = store.Put("client", chunks[..3]);
        Assert.Empty(first.Completed);
        Assert.False(store.Has(id));
        var rest = store.Put("client", chunks[3..]);
        Assert.Equal([id], rest.Completed);
        Assert.Equal(data, store.ReadAll(id));
        Assert.Empty(store.Missing([id]));
        Assert.Equal(data.Length, store.Received);

        // Empty blobs too.
        Assert.Equal([ContentId.Of([])], store.Put("client", Chunks([], 10)).Completed);
    }

    [Fact]
    public void A_gap_or_wrong_content_makes_the_sender_start_that_blob_again()
    {
        var store = new ContentStore(_dir.Combine("store"));
        var data = new byte[30_000];
        Random.Shared.NextBytes(data);
        var chunks = Chunks(data, 10_000);
        Assert.False(chunks[0].Brotli);

        var gap = store.Put("client", [chunks[0], chunks[2]]);
        Assert.Equal([chunks[0].Id], gap.Restart);
        Assert.Equal([chunks[0].Id], store.Put("client", chunks).Completed);

        var other = new byte[100];
        var lie = new ContentChunk(new string('b', 40), 0, other.Length, other, false);
        Assert.Equal([lie.Id], store.Put("client", [lie]).Restart);
        Assert.False(store.Has(lie.Id));
        Assert.Empty(Directory.GetFiles(_dir.Combine("store", "tmp")));
        Assert.Throws<ArgumentException>(() => store.Put("../x", chunks));
    }

    [Fact]
    public void Two_writers_of_one_blob_do_not_mix_their_bytes()
    {
        var store = new ContentStore(_dir.Combine("store"));
        var data = new byte[20_000];
        Random.Shared.NextBytes(data);
        var chunks = Chunks(data, 10_000);
        store.Put("client", [chunks[0]]);
        store.Put("peer-server", [chunks[0]]);
        Assert.Equal([chunks[0].Id], store.Put("peer-server", [chunks[1]]).Completed);
        // The other writer's last chunk finds the blob already there.
        Assert.Equal([chunks[0].Id], store.Put("client", [chunks[1]]).Completed);
        Assert.Equal(data, store.ReadAll(chunks[0].Id));
    }

    [Fact]
    public void Reads_stop_at_the_budget_and_say_what_the_store_lacks()
    {
        var store = new ContentStore(_dir.Combine("store"));
        var big = new byte[ContentStore.MaxReadBytes + 1000];
        Random.Shared.NextBytes(big);
        var bigId = ContentId.Of(big);
        store.Put("c", Chunks(big, 1 << 20));
        var small = Encoding.UTF8.GetBytes("small");
        store.Put("c", Chunks(small, 100));
        var unknown = new string('c', 40);

        var first = store.Read([new ContentRead(unknown, 0), new ContentRead(bigId, 0), new ContentRead(ContentId.Of(small), 0)]);
        Assert.Equal(-1, first[0].Total);
        Assert.Equal(ContentStore.MaxReadBytes, first[1].Unpack().Length);
        Assert.Equal(2, first.Length);
        var second = store.Read([new ContentRead(bigId, ContentStore.MaxReadBytes), new ContentRead(ContentId.Of(small), 0)]);
        Assert.Equal(big[ContentStore.MaxReadBytes..], second[0].Unpack());
        Assert.Equal(small, second[1].Unpack());
    }

    [Fact]
    public void Collection_keeps_what_worktrees_use_and_what_was_used_lately()
    {
        var store = new ContentStore(_dir.Combine("store"));
        string Add(string text) => store.Put("c", Chunks(Encoding.UTF8.GetBytes(text), 100)).Completed.Single();
        var (kept, recent, old) = (Add("kept"), Add("recent"), Add("old"));
        // What a store added or was asked for counts as used for its process's lifetime; a new process (an agent that
        // restarted) goes by the files' timestamps.
        store = new ContentStore(_dir.Combine("store"));
        foreach (var id in new[] { kept, old })
            File.SetLastWriteTimeUtc(store.PathOf(id), DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(_dir.Combine("store", "tmp", "stale.c"), "x");
        File.SetLastWriteTimeUtc(_dir.Combine("store", "tmp", "stale.c"), DateTime.UtcNow.AddHours(-2));

        Assert.Equal(1, store.Collect(new HashSet<string> { kept }, TimeSpan.FromDays(1)));
        Assert.True(store.Has(kept));
        Assert.True(store.Has(recent));
        Assert.False(store.Has(old));
        Assert.Empty(Directory.GetFiles(_dir.Combine("store", "tmp")));

        // Asking for a blob counts as using it.
        File.SetLastWriteTimeUtc(store.PathOf(recent), DateTime.UtcNow.AddDays(-2));
        Assert.Empty(store.Missing([recent]));
        store.Collect(new HashSet<string>(), TimeSpan.FromDays(1));
        Assert.True(store.Has(recent));
        Assert.False(store.Has(kept));
    }

    [Fact]
    public void A_chunk_that_would_inflate_beyond_the_limit_is_refused()
    {
        var huge = new byte[ContentChunk.MaxRawBytes + 10];
        var packed = new byte[System.IO.Compression.BrotliEncoder.GetMaxCompressedLength(huge.Length)];
        Assert.True(System.IO.Compression.BrotliEncoder.TryCompress(huge, packed, out var n, 1, 22));
        var bomb = new ContentChunk(new string('a', 40), 0, huge.Length, packed[..n], true);
        Assert.Throws<InvalidDataException>(() => bomb.Unpack());
    }

    [Fact]
    public void A_result_file_is_added_under_its_content_id()
    {
        var store = new ContentStore(_dir.Combine("store"));
        File.WriteAllText(_dir.Combine("r.trx"), "<TestRun/>");
        var id = store.Add(_dir.Combine("r.trx"));
        Assert.Equal(ContentId.OfFile(_dir.Combine("r.trx")), id);
        Assert.Equal("<TestRun/>", Encoding.UTF8.GetString(store.ReadAll(id)));
    }
}
