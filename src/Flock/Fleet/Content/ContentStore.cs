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
    /// <summary>Wraps raw bytes, compressing them when that saves at least an eighth.</summary>
    public static ContentChunk Pack(string id, long offset, long total, ReadOnlySpan<byte> raw)
    {
        if (raw.Length >= 512)
        {
            var packed = new byte[BrotliEncoder.GetMaxCompressedLength(raw.Length)];
            // Quality 1: a few hundred MB/s; already-compressed content (.so, .mp4, .onnx) is sent as it is.
            if (BrotliEncoder.TryCompress(raw, packed, out var written, quality: 1, window: 22) && written < raw.Length - raw.Length / 8)
                return new ContentChunk(id, offset, total, packed[..written], true);
        }
        return new ContentChunk(id, offset, total, raw.ToArray(), false);
    }

    public byte[] Unpack()
    {
        if (!Brotli)
            return Data;
        using var input = new MemoryStream(Data);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        brotli.CopyTo(output);
        return output.ToArray();
    }
}

/// <summary>A request for bytes <see cref="Offset"/>.. of a blob.</summary>
[GenerateSerializer, Immutable]
public sealed record ContentRead(string Id, long Offset);

/// <summary>What a <see cref="ContentStore.Put"/> did: blobs now complete in the store, and blobs to send again from offset 0.</summary>
[GenerateSerializer, Immutable]
public sealed record PutResult(string[] Completed, string[] Restart);

/// <summary>
/// A machine's content-addressed store (docs/fleet.md, "Code and results"): <c>&lt;flock home&gt;/store/objects/ab/cdef…</c>,
/// one file per blob, named by its <see cref="ContentId"/>. Shared by every repository and worktree of the machine.
/// A blob arrives in order, chunk by chunk, into <c>tmp/&lt;id&gt;.&lt;writer&gt;</c>; it enters the store only once
/// its id checks out, so whatever is in <c>objects/</c> is complete and correct. Thread-safe.
/// </summary>
public sealed class ContentStore
{
    /// <summary>The most a <see cref="Read"/> answer carries (before compression).</summary>
    public const int MaxReadBytes = 1 << 20;

    private readonly ConcurrentDictionary<string, object> _writing = new(StringComparer.Ordinal);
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

    /// <summary>When the store last received bytes: an agent waiting for content gives up only after a quiet spell.</summary>
    public DateTimeOffset LastWrite => new(Interlocked.Read(ref _lastWriteTicks), TimeSpan.Zero);

    /// <summary>Bytes received since this store was opened (raw, after decompression).</summary>
    public long Received => Interlocked.Read(ref _received);

    public string PathOf(string id) =>
        ContentId.IsValid(id) ? Path.Combine(ObjectsDir, id[..2], id[2..]) : throw new ArgumentException($"bad content id '{id}'", nameof(id));

    public bool Has(string id) => ContentId.IsValid(id) && File.Exists(PathOf(id));

    /// <summary>
    /// The ids of <paramref name="ids"/> the store lacks. The ones it has are touched, so a collection in the next day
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
            var path = PathOf(id);
            try { File.SetLastWriteTimeUtc(path, now); }
            catch (FileNotFoundException) { missing.Add(id); }
            catch (DirectoryNotFoundException) { missing.Add(id); }
        }
        return missing.ToArray();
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
        var tmp = Path.Combine(TmpDir, $"{chunk.Id}.{writer}");
        lock (_writing.GetOrAdd(tmp, _ => new object()))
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
        if (ContentId.OfFile(tmp) != id)
            return false;
        var target = PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try { File.Move(tmp, target, overwrite: false); }
        catch (IOException) when (File.Exists(target)) { File.Delete(tmp); }
        return true;
    }

    /// <summary>
    /// Answers reads, in order, until about <see cref="MaxReadBytes"/> of raw bytes are packed: a blob's next piece, or a
    /// chunk with <see cref="ContentChunk.Total"/> -1 when the store lacks it.
    /// </summary>
    public ContentChunk[] Read(IReadOnlyList<ContentRead> reads)
    {
        var result = new List<ContentChunk>();
        var budget = MaxReadBytes;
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
        var tmp = Path.Combine(TmpDir, $"{id}.{writer}");
        return IsWriter(writer) && ContentId.IsValid(id) && File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
    }

    /// <summary>Adds a local file (a TRX result) to the store and returns its id.</summary>
    public string Add(string path)
    {
        var tmp = Path.Combine(TmpDir, $"{Guid.NewGuid():N}.add");
        File.Copy(path, tmp);
        var id = ContentId.OfFile(tmp);
        if (!Commit(tmp, id))
            throw new IOException($"'{path}' changed while it was added to the store");
        return id;
    }

    public byte[] ReadAll(string id) => File.ReadAllBytes(PathOf(id));

    /// <summary>
    /// Deletes blobs that are neither in <paramref name="keep"/> nor used (written or asked for) within
    /// <paramref name="maxAge"/>, and temporary files older than an hour. Returns the number of blobs deleted.
    /// </summary>
    public int Collect(IReadOnlySet<string> keep, TimeSpan maxAge)
    {
        var now = DateTime.UtcNow;
        var deleted = 0;
        foreach (var file in new DirectoryInfo(ObjectsDir).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var id = file.Directory!.Name + file.Name;
            if (keep.Contains(id) || now - file.LastWriteTimeUtc < maxAge)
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
