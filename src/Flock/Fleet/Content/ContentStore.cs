using System.Collections.Concurrent;
using System.IO.Compression;

namespace Flock.Fleet;

/// <summary>
/// A piece of one blob on the wire: <see cref="Data"/> holds bytes <see cref="Offset"/>.. of the blob, Brotli-compressed
/// when <see cref="Brotli"/> (only when that made them smaller). <see cref="Total"/> is the blob's full length; -1 in an
/// answer to <see cref="ContentStore.Read"/> when the store does not have it.
/// </summary>
[GenerateSerializer, Immutable]
public sealed record ContentChunk(string Id, long Offset, long Total, byte[] Data, bool Brotli)
{
    /// <summary>
    /// Wraps raw bytes, compressing them when that saves at least an eighth. Whether to try is decided on the first
    /// 8 KiB: already-compressed content (a .nupkg is a zip, so are images and models) skips Brotli entirely.
    /// </summary>
    public static ContentChunk Pack(string id, long offset, long total, ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 512 && Compressible(raw[..Math.Min(raw.Length, 8192)]))
        {
            var packed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
            // Quality 1: a few hundred MB/s; already-compressed content (.so, .mp4, .onnx) is sent as it is.
            if (BrotliEncoder.TryCompress(raw, packed, out var written, quality: 1, window: 22) && written < raw.Length - raw.Length / 8)
                return new ContentChunk(id, offset, total, packed[..written], true);
        }
        return new ContentChunk(id, offset, total, raw.ToArray(), false);
    }

    private static bool Compressible(ReadOnlySpan<byte> sample)
    {
        var packed = new byte[BrotliEncoder.GetMaxCompressedLength(sample.Length)];
        return BrotliEncoder.TryCompress(sample, packed, out var written, quality: 1, window: 22) && written < sample.Length - sample.Length / 8;
    }

    /// <summary>The most raw bytes one chunk may hold: a peer cannot make a store inflate more than this.</summary>
    public const int MaxRawBytes = 4 << 20;

    public byte[] Unpack()
    {
        if (!Brotli)
            return Data.Length <= MaxRawBytes ? Data : throw new InvalidDataException($"a chunk of {Id} holds more than {MaxRawBytes} bytes");
        using var input = new MemoryStream(Data);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        var buffer = new byte[MaxRawBytes + 1];
        var n = 0;
        int read;
        while (n < buffer.Length && (read = brotli.Read(buffer, n, buffer.Length - n)) > 0)
            n += read;
        if (n > MaxRawBytes)
            throw new InvalidDataException($"a chunk of {Id} unpacks to more than {MaxRawBytes} bytes");
        return buffer[..n];
    }
}

/// <summary>A request for bytes <see cref="Offset"/>.. of a blob.</summary>
/// <param name="Max">On the first request of a call: the most raw bytes the whole answer may carry (0: <see cref="ContentStore.MaxReadBytes"/>).</param>
[GenerateSerializer, Immutable]
public sealed record ContentRead(string Id, long Offset, int Max = 0);

/// <summary>What a <see cref="ContentStore.Put"/> did: blobs now complete in the store, and blobs to send again from offset 0.</summary>
[GenerateSerializer, Immutable]
public sealed record PutResult(string[] Completed, string[] Restart);

/// <summary>
/// A machine's content-addressed store (docs/fleet-design.md, "Code and results"): <c>&lt;flock home&gt;/store/objects/ab/cdef…</c>,
/// one file per blob, named by its <see cref="ContentId"/>. Shared by every repository and worktree of the machine.
/// A blob arrives in order, chunk by chunk, into <c>tmp/&lt;id&gt;.&lt;writer&gt;</c>; it enters the store only once
/// its id checks out, so whatever is in <c>objects/</c> is complete and correct. Thread-safe.
/// </summary>
public sealed class ContentStore
{
    /// <summary>The most a <see cref="Read"/> answer carries (before compression).</summary>
    public const int MaxReadBytes = 1 << 20;

    private readonly ConcurrentDictionary<string, object> _writing = new(StringComparer.Ordinal);
    // When each blob was last asked for or added. Kept here, not as the file's timestamp: a blob may be a hard link to an
    // installed package's file, whose timestamp a build reads.
    private readonly ConcurrentDictionary<string, DateTime> _used = new(StringComparer.Ordinal);
    private long _lastWriteTicks = DateTimeOffset.UtcNow.UtcTicks;
    private long _received;

    public ContentStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(ObjectsDir);
        Directory.CreateDirectory(TmpDir);
    }

    public string Root { get; }
    private string ObjectsDir => Path.Combine(Root, "objects");
    private string TmpDir => Path.Combine(Root, "tmp");

    /// <summary>The store may be deleted to free the disk while its agent runs; it is a cache, and fills again.</summary>
    private string TmpFile(string name)
    {
        Directory.CreateDirectory(TmpDir);
        return Path.Combine(TmpDir, name);
    }

    /// <summary>When the store last received bytes: an agent waiting for content gives up only after a quiet spell.</summary>
    public DateTimeOffset LastWrite => new(Interlocked.Read(ref _lastWriteTicks), TimeSpan.Zero);

    /// <summary>Bytes received since this store was opened (raw, after decompression).</summary>
    public long Received => Interlocked.Read(ref _received);

    public string PathOf(string id) =>
        ContentId.IsValid(id) ? Path.Combine(ObjectsDir, id[..2], id[2..]) : throw new ArgumentException($"bad content id '{id}'", nameof(id));

    public bool Has(string id) => ContentId.IsValid(id) && File.Exists(PathOf(id));

    /// <summary>
    /// The ids of <paramref name="ids"/> the store lacks. The ones it has count as used, so a collection in the next day
    /// does not take content a run is about to use.
    /// </summary>
    public string[] Missing(IEnumerable<string> ids)
    {
        var missing = new List<string>();
        var now = DateTime.UtcNow;
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!ContentId.IsValid(id))
                throw new ArgumentException($"bad content id '{id}'", nameof(ids));
            if (File.Exists(PathOf(id)))
                _used[id] = now;
            else
                missing.Add(id);
        }
        return missing.ToArray();
    }

    private readonly ConcurrentDictionary<string, byte> _copying = new(StringComparer.Ordinal);

    /// <summary>
    /// Claims <paramref name="id"/> for one copy from a peer at a time (two runs on this machine may want the same blob):
    /// false while another copy holds it. <see cref="Release"/> when done.
    /// </summary>
    public bool TryClaim(string id) => _copying.TryAdd(id, 0);

    public void Release(string id) => _copying.TryRemove(id, out _);

    /// <summary>Marks blobs as used now (a collection within the next day keeps them).</summary>
    public void Use(IEnumerable<string> ids)
    {
        var now = DateTime.UtcNow;
        foreach (var id in ids)
            _used[id] = now;
    }

    /// <summary>
    /// Appends each chunk to its blob's temporary file. A chunk at offset 0 starts the blob (again); one that does not
    /// continue where the file ends, or a blob whose content does not match its id, is answered with
    /// <see cref="PutResult.Restart"/>: the sender sends that blob again from 0.
    /// </summary>
    public PutResult Put(string writer, IReadOnlyList<ContentChunk> chunks)
    {
        if (!IsWriter(writer))
            throw new ArgumentException($"bad writer '{writer}'", nameof(writer));
        var completed = new List<string>();
        var restart = new List<string>();
        foreach (var chunk in chunks)
        {
            if (!ContentId.IsValid(chunk.Id) || chunk.Offset < 0 || chunk.Total < 0)
                throw new ArgumentException($"bad chunk of '{chunk.Id}'", nameof(chunks));
            if (restart.Contains(chunk.Id))
                continue;
            switch (Append(writer, chunk))
            {
                case true:
                    completed.Add(chunk.Id);
                    break;
                case false:
                    restart.Add(chunk.Id);
                    break;
            }
        }
        return new PutResult(completed.Distinct(StringComparer.Ordinal).ToArray(), restart.ToArray());
    }

    /// <summary>True: the blob is complete in the store. False: send it again from 0. Null: more to come.</summary>
    private bool? Append(string writer, ContentChunk chunk)
    {
        if (Has(chunk.Id))
            return true;
        var tmp = TmpFile($"{chunk.Id}.{writer}");
        lock (_writing.GetOrAdd(tmp, _ => new object()))
        {
            var result = AppendLocked(tmp, chunk);
            // Done with this blob (in the store, or to be sent again): its lock entry goes, so the map does not grow.
            if (result is not null)
                _writing.TryRemove(tmp, out _);
            return result;
        }
    }

    private bool? AppendLocked(string tmp, ContentChunk chunk)
    {
        {
            var raw = chunk.Unpack();
            if (chunk.Offset + raw.Length > chunk.Total)
                return Discard(tmp);
            Interlocked.Add(ref _received, raw.Length);
            Interlocked.Exchange(ref _lastWriteTicks, DateTimeOffset.UtcNow.UtcTicks);
            if (chunk.Offset == 0)
                File.Delete(tmp);
            else if (!File.Exists(tmp) || new FileInfo(tmp).Length != chunk.Offset)
                return Discard(tmp);
            using (var f = new FileStream(tmp, FileMode.Append, FileAccess.Write, FileShare.None))
                f.Write(raw);
            if (chunk.Offset + raw.Length < chunk.Total)
                return null;
            return Commit(tmp, chunk.Id) ? true : Discard(tmp);
        }
    }

    private static bool Discard(string tmp)
    {
        try { File.Delete(tmp); } catch (IOException) { }
        return false;
    }

    /// <summary>Moves a finished temporary file into the store if its content matches <paramref name="id"/>.</summary>
    private bool Commit(string tmp, string id)
    {
        _used[id] = DateTime.UtcNow;
        if (ContentId.OfFile(tmp) != id)
            return false;
        var target = PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try { File.Move(tmp, target, overwrite: false); }
        catch (IOException) when (File.Exists(target)) { File.Delete(tmp); }
        return true;
    }

    /// <summary>
    /// Answers reads, in order, until about <see cref="MaxReadBytes"/> (or what the caller asked for) of raw bytes are packed: a blob's next piece, or a
    /// chunk with <see cref="ContentChunk.Total"/> -1 when the store lacks it.
    /// </summary>
    public ContentChunk[] Read(IReadOnlyList<ContentRead> reads)
    {
        var result = new List<ContentChunk>();
        var budget = reads is [{ Max: > 0 } first, ..] ? Math.Min(first.Max, MaxReadBytes) : MaxReadBytes;
        foreach (var r in reads)
        {
            if (budget <= 0)
                break;
            if (!Has(r.Id))
            {
                result.Add(new ContentChunk(r.Id, r.Offset, -1, [], false));
                continue;
            }
            using var f = new FileStream(PathOf(r.Id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (r.Offset < 0 || r.Offset > f.Length)
                throw new ArgumentException($"offset {r.Offset} is outside '{r.Id}' ({f.Length} bytes)", nameof(reads));
            f.Position = r.Offset;
            var buffer = new byte[(int)Math.Min(budget, f.Length - r.Offset)];
            f.ReadExactly(buffer);
            result.Add(ContentChunk.Pack(r.Id, r.Offset, f.Length, buffer));
            budget -= buffer.Length;
        }
        return result.ToArray();
    }

    /// <summary>How many bytes of <paramref name="id"/> the writer has sent so far (0 when none): where it goes on.</summary>
    public long Partial(string writer, string id)
    {
        var tmp = TmpFile($"{id}.{writer}");
        return IsWriter(writer) && ContentId.IsValid(id) && File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
    }

    /// <summary>Adds a local file (a TRX result) to the store and returns its id.</summary>
    public string Add(string path)
    {
        var tmp = TmpFile($"{Guid.NewGuid():N}.add");
        File.Copy(path, tmp);
        var id = ContentId.OfFile(tmp);
        if (!Commit(tmp, id))
            throw new IOException($"'{path}' changed while it was added to the store");
        return id;
    }

    /// <summary>
    /// Adds a local file that never changes (an installed NuGet package's file) by hard link, so it takes no second copy
    /// on disk; copies it where links are not possible (another file system). Returns its id.
    /// </summary>
    public string AddLinked(string path)
    {
        var id = ContentId.OfFile(path);
        _used[id] = DateTime.UtcNow;
        if (Has(id))
            return id;
        var target = PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (OperatingSystem.IsWindows() || Link(path, target) != 0)
        {
            var tmp = TmpFile($"{Guid.NewGuid():N}.add");
            File.Copy(path, tmp);
            if (!Commit(tmp, id))
                throw new IOException($"'{path}' changed while it was added to the store");
        }
        return id;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string existing,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string target);

    public byte[] ReadAll(string id) => File.ReadAllBytes(PathOf(id));

    /// <summary>
    /// Puts blob <paramref name="id"/> at <paramref name="path"/> as a hard link (no second copy; for files that are never
    /// written to, such as an installed package's), or as a copy where links are not possible.
    /// </summary>
    public void LinkOut(string id, string path)
    {
        if (OperatingSystem.IsWindows() || Link(PathOf(id), path) != 0)
            File.Copy(PathOf(id), path);
    }

    /// <summary>Adds bytes (a manifest this machine made) and returns their id.</summary>
    public string AddBytes(byte[] data)
    {
        var id = ContentId.Of(data);
        if (Has(id))
            return id;
        var tmp = TmpFile($"{Guid.NewGuid():N}.add");
        File.WriteAllBytes(tmp, data);
        Commit(tmp, id);
        return id;
    }

    /// <summary>
    /// Deletes blobs that are neither in <paramref name="keep"/> nor used (written or asked for) within
    /// <paramref name="maxAge"/>, and temporary files older than an hour. Returns the number of blobs deleted.
    /// </summary>
    public int Collect(IReadOnlySet<string> keep, TimeSpan maxAge)
    {
        var now = DateTime.UtcNow;
        var deleted = 0;
        Directory.CreateDirectory(ObjectsDir);
        Directory.CreateDirectory(TmpDir);
        foreach (var file in new DirectoryInfo(ObjectsDir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var id = file.Directory!.Name + file.Name;
            if (keep.Contains(id) || now - file.LastWriteTimeUtc < maxAge || (_used.TryGetValue(id, out var used) && now - used < maxAge))
                continue;
            try
            {
                file.Delete();
                deleted++;
            }
            catch (IOException) { }
        }
        foreach (var file in new DirectoryInfo(TmpDir).EnumerateFiles())
            if (now - file.LastWriteTimeUtc > TimeSpan.FromHours(1))
                try { file.Delete(); } catch (IOException) { }
        return deleted;
    }

    private static bool IsWriter(string writer) =>
        writer.Length is > 0 and <= 64 && writer.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
