using System.Diagnostics;
using System.Text;

namespace Flock.Fleet;

/// <summary>How one machine got a run's content: files and raw bytes from this client and from each peer.</summary>
/// <param name="PeerErrors">Why copying from a peer stopped (the client then sent the rest itself).</param>
public sealed record SyncReport(string Machine, int Files, int AlreadyThere, long FromClient, IReadOnlyDictionary<string, long> FromPeers, TimeSpan Took,
    IReadOnlyList<string>? PeerErrors = null);

/// <summary>
/// The client's half of getting a run's snapshot onto the machines in it (docs/architecture.md, "Code and results"). For each
/// machine that joins, it asks the machine's <see cref="IContentGrain"/> what it lacks, then, round by round, has it
/// copy from a peer what a peer already has, waits for what this client is sending another machine right now, and
/// sends the rest itself. So each blob leaves the client once per run and travels on machine to machine. Every call
/// goes from the client out (Orleans' gateway connection); content comes from the snapshot commit's objects
/// (<c>git cat-file</c>), never from the working tree, which may change during the run.
/// </summary>
public sealed class ContentDistribution
{
    /// <summary>The most raw bytes per <see cref="IContentGrain.Put"/> call (<see cref="Pace"/>).</summary>
    public const int ChunkBytes = 1 << 20;

    /// <summary>Uploads to one machine run in this many lanes, each its own sequence of calls.</summary>
    public const int Lanes = 3;

    private readonly IGrainFactory _grains;
    private readonly string _repoRoot;
    private readonly byte[] _manifestBytes;
    private readonly Dictionary<string, long> _sizes;
    private readonly string _writer;
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<string>> _has = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _uploading = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gone = new(StringComparer.Ordinal);
    // Machines whose inventory (Missing) is still being read: they may hold what another machine needs.
    private int _counting;

    /// <summary>How long a machine waits, at most, for other machines' inventories before the client sends it anything.</summary>
    public static readonly TimeSpan InventoryWait = TimeSpan.FromSeconds(5);

    public ContentDistribution(IGrainFactory grains, string repoRoot, Manifest manifest, string runId)
    {
        _grains = grains;
        _repoRoot = repoRoot;
        Manifest = manifest;
        _manifestBytes = manifest.Serialize();
        ManifestId = ContentId.Of(_manifestBytes);
        _sizes = manifest.Entries.GroupBy(e => e.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Size, StringComparer.Ordinal);
        _sizes[ManifestId] = _manifestBytes.Length;
        _writer = "c-" + new string(runId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').TakeLast(40).ToArray());
    }

    public Manifest Manifest { get; }

    public string ManifestId { get; }

    /// <summary>
    /// Takes the inventory of machines that are online but may not have joined the run yet, so that a machine joining
    /// first copies from one that has it all instead of getting it from the client. Runs in the background; each
    /// joining machine waits up to <see cref="InventoryWait"/> for these.
    /// </summary>
    public void Survey(IEnumerable<string> machines)
    {
        foreach (var machine in machines)
        {
            lock (_gate)
                if (_has.ContainsKey(machine))
                    continue;
            Interlocked.Increment(ref _counting);
            _ = Task.Run(async () =>
            {
                try
                {
                    var all = _sizes.Keys.ToList();
                    var missing = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var batch in all.Chunk(2000))
                        missing.UnionWith(await _grains.GetGrain<IContentGrain>(machine).Missing(batch).WaitAsync(InventoryWait));
                    lock (_gate)
                        _has.TryAdd(machine, all.Where(id => !missing.Contains(id)).ToHashSet(StringComparer.Ordinal));
                }
                catch (Exception) { /* not reachable now: it serves nothing this run */ }
                finally
                {
                    Interlocked.Decrement(ref _counting);
                }
            });
        }
    }

    /// <summary>Sends it the manifest first (its agent waits for it), then everything else it lacks.</summary>
    public async Task<SyncReport> SyncAsync(string machine, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var grain = _grains.GetGrain<IContentGrain>(machine);
        var all = _sizes.Keys.Where(id => id != ManifestId).Prepend(ManifestId).ToList();
        var missing = new List<string>();
        Interlocked.Increment(ref _counting);
        HashSet<string> remaining;
        try
        {
            foreach (var batch in all.Chunk(2000))
                missing.AddRange(await grain.Missing(batch));
            remaining = missing.ToHashSet(StringComparer.Ordinal);
            lock (_gate)
            {
                _gone.Remove(machine);
                _has[machine] = all.Where(id => !remaining.Contains(id)).ToHashSet(StringComparer.Ordinal);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _counting);
        }
        // Machines that joined at the same moment may have it all: hear from them before sending from here.
        var waited = Stopwatch.StartNew();
        while (remaining.Count > 0 && Volatile.Read(ref _counting) > 0 && waited.Elapsed < InventoryWait)
            await Task.Delay(50, ct);
        long fromClient = 0;
        var fromPeers = new Dictionary<string, long>(StringComparer.Ordinal);
        var badPeers = new HashSet<string>(StringComparer.Ordinal);
        var peerErrors = new List<string>();
        try
        {
            // The manifest goes alone and first (with it the agent knows what to wait for), from a machine that has it
            // already when there is one: on a daily run it is most of what changes.
            var manifestFirst = remaining.Remove(ManifestId) ? new HashSet<string>(StringComparer.Ordinal) { ManifestId } : [];
            foreach (var set in new[] { manifestFirst, remaining })
            {
                while (set.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var (peers, upload) = Plan(machine, set, badPeers);
                    if (peers.Count == 0 && upload.Count == 0)
                    {
                        // All of it is on its way to another machine: copy it from there once it arrived.
                        await Task.Delay(300, ct);
                        continue;
                    }
                    var copies = peers.Select(async p =>
                    {
                        var (copied, bytes, error) = await CopyAsync(machine, p.Key, p.Value, ct);
                        lock (fromPeers)
                            fromPeers[p.Key] = fromPeers.GetValueOrDefault(p.Key) + bytes;
                        if (error is not null)
                            lock (badPeers)
                            {
                                badPeers.Add(p.Key);
                                peerErrors.Add($"{p.Key}: {error}");
                            }
                        return copied;
                    }).ToList();
                    var uploaded = UploadAsync(machine, upload, ct);
                    await Task.WhenAll([uploaded, .. copies]);
                    fromClient += await uploaded;
                    lock (_gate)
                        set.ExceptWith(_has[machine]);
                }
            }
        }
        catch
        {
            lock (_gate)
            {
                _gone.Add(machine);
                foreach (var id in _uploading.Where(u => u.Value == machine).Select(u => u.Key).ToList())
                    _uploading.Remove(id);
            }
            throw;
        }
        return new SyncReport(machine, missing.Count, all.Count - missing.Count, fromClient, fromPeers, sw.Elapsed, peerErrors);
    }

    /// <summary>What to copy from which peer, and what to send from here (marked as on its way to this machine).</summary>
    private (Dictionary<string, List<string>> Peers, List<string> Upload) Plan(string machine, HashSet<string> remaining, HashSet<string> badPeers)
    {
        var peers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var upload = new List<string>();
        lock (_gate)
        {
            foreach (var id in remaining)
            {
                var holder = _has.Where(h => h.Key != machine && !_gone.Contains(h.Key) && !badPeers.Contains(h.Key) && h.Value.Contains(id))
                    .Select(h => h.Key).Order(StringComparer.Ordinal).FirstOrDefault();
                if (holder is not null)
                    (peers.TryGetValue(holder, out var list) ? list : peers[holder] = []).Add(id);
                // On its way to another machine, or to this one from an earlier transfer (the machine joined again):
                // wait for it rather than send it twice.
                else if (_uploading.TryGetValue(id, out var other) && !_gone.Contains(other) && !badPeers.Contains(other))
                    continue;
                else
                {
                    _uploading[id] = machine;
                    upload.Add(id);
                }
            }
        }
        return (peers, upload);
    }

    private async Task<(int Copied, long Bytes, string? Error)> CopyAsync(string machine, string peer, List<string> ids, CancellationToken ct)
    {
        var grain = _grains.GetGrain<IContentGrain>(machine);
        var pending = ids;
        long bytes = 0;
        var copied = 0;
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            CopyResult r;
            try { r = await grain.CopyFrom(peer, [.. pending], TimeSpan.FromSeconds(20)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (copied, bytes, AgentCommand.FirstLine(ex)); }
            bytes += SizeOf(r.Copied.Intersect(pending, StringComparer.Ordinal));
            var done = r.Copied.ToHashSet(StringComparer.Ordinal);
            lock (_gate)
                _has[machine].UnionWith(done);
            copied += pending.Count(done.Contains);
            pending = pending.Where(id => !done.Contains(id)).ToList();
            if (r.Error is not null)
                return (copied, bytes, r.Error);
        }
        return (copied, bytes, null);
    }

    /// <summary>Reads blob <paramref name="id"/> from a machine's store into <paramref name="path"/>, checking its id.</summary>
    public static async Task FetchAsync(IContentGrain source, string id, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".part";
        await using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            long offset = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = (await source.Read([new ContentRead(id, offset)])).Single();
                if (chunk.Total < 0)
                    throw new IOException($"its store does not have {id}");
                var raw = chunk.Unpack();
                await file.WriteAsync(raw, ct);
                offset += raw.Length;
                if (offset >= chunk.Total)
                    break;
                if (raw.Length == 0)
                    throw new IOException($"{id} ended early");
            }
        }
        if (ContentId.OfFile(tmp) != id)
        {
            File.Delete(tmp);
            throw new IOException($"{id} arrived with other content");
        }
        File.Move(tmp, path, overwrite: true);
    }

    private long SizeOf(IEnumerable<string> ids) => ids.Sum(id => _sizes.GetValueOrDefault(id));

    /// <summary>Sends <paramref name="ids"/> from the snapshot's objects, in <see cref="Lanes"/> lanes. Returns raw bytes sent.</summary>
    private async Task<long> UploadAsync(string machine, List<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return 0;
        var grain = _grains.GetGrain<IContentGrain>(machine);
        var pace = new Pace(ChunkBytes);
        var lanes = ids.Select((id, i) => (id, i)).GroupBy(x => x.i % Lanes, x => x.id).Select(async lane =>
        {
            await using var reader = new BlobReader(_repoRoot);
            var batch = new List<ContentChunk>();
            var batchBytes = 0;
            var retried = new HashSet<string>(StringComparer.Ordinal);
            var restarted = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(lane);
            long sent = 0;
            async Task FlushAsync()
            {
                if (batch.Count == 0)
                    return;
                var started = Stopwatch.GetTimestamp();
                var r = await grain.Put(_writer, [.. batch]);
                pace.Observe(batch.Sum(c => (long)c.Data.Length), Stopwatch.GetElapsedTime(started));
                batch.Clear();
                batchBytes = 0;
                lock (_gate)
                    foreach (var id in r.Completed)
                    {
                        _has[machine].Add(id);
                        _uploading.Remove(id);
                    }
                foreach (var id in r.Restart)
                {
                    if (!retried.Add(id))
                        throw new IOException($"{machine} rejected {id} twice");
                    restarted.Add(id);
                    queue.Enqueue(id);
                }
            }
            while (queue.TryDequeue(out var id))
            {
                ct.ThrowIfCancellationRequested();
                restarted.Remove(id);
                await foreach (var (offset, total, data) in ReadAsync(reader, id, pace.Bytes, ct))
                {
                    // Told to start this blob again while sending it: the rest of it is read (git's stream stays in
                    // step) but not sent; it goes again from 0 once its turn comes.
                    if (restarted.Contains(id))
                        continue;
                    batch.Add(ContentChunk.Pack(id, offset, total, data.Span));
                    batchBytes += data.Length;
                    sent += data.Length;
                    if (batchBytes >= pace.Bytes)
                        await FlushAsync();
                }
                if (queue.Count == 0)
                    await FlushAsync();
            }
            await FlushAsync();
            return sent;
        }).ToList();
        return (await Task.WhenAll(lanes)).Sum();
    }

    private async IAsyncEnumerable<(long Offset, long Total, ReadOnlyMemory<byte> Data)> ReadAsync(BlobReader reader, string id, int pieceBytes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (id == ManifestId)
        {
            for (var o = 0; o < _manifestBytes.Length || o == 0; o += pieceBytes)
            {
                yield return (o, _manifestBytes.Length, _manifestBytes.AsMemory(o, Math.Min(pieceBytes, _manifestBytes.Length - o)));
                if (_manifestBytes.Length == 0)
                    break;
            }
            yield break;
        }
        await foreach (var piece in reader.ReadAsync(id, pieceBytes, ct))
            yield return piece;
    }
}

/// <summary>Reads blobs of a repository by id through one long-lived <c>git cat-file --batch</c>, in pieces.</summary>
public sealed class BlobReader : IAsyncDisposable
{
    private readonly Process _git;
    private readonly Stream _out;

    public BlobReader(string repoRoot)
    {
        var psi = new ProcessStartInfo("git", ["-C", repoRoot, "cat-file", "--batch"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        _git = Process.Start(psi) ?? throw new IOException("could not start git cat-file");
        _git.StandardInput.AutoFlush = true;
        _out = _git.StandardOutput.BaseStream;
        _git.ErrorDataReceived += (_, _) => { };
        _git.BeginErrorReadLine();
    }

    public async IAsyncEnumerable<(long Offset, long Total, ReadOnlyMemory<byte> Data)> ReadAsync(string id, int pieceBytes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await _git.StandardInput.WriteLineAsync(id.AsMemory(), ct);
        var header = await ReadLineAsync(ct);
        var parts = header.Split(' ');
        if (parts.Length != 3 || parts[1] != "blob" || !long.TryParse(parts[2], out var total))
            throw new IOException($"git cat-file: {header}");
        var buffer = new byte[(int)Math.Min(pieceBytes, Math.Max(total, 1))];
        long offset = 0;
        if (total == 0)
            yield return (0, 0, ReadOnlyMemory<byte>.Empty);
        while (offset < total)
        {
            var n = (int)Math.Min(buffer.Length, total - offset);
            await _out.ReadExactlyAsync(buffer.AsMemory(0, n), ct);
            yield return (offset, total, buffer.AsMemory(0, n));
            offset += n;
        }
        // The newline git writes after each object.
        await _out.ReadExactlyAsync(new byte[1], ct);
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            if (await _out.ReadAsync(one, ct) == 0)
                throw new IOException("git cat-file ended");
            if (one[0] == '\n')
                return Encoding.UTF8.GetString([.. line]);
            line.Add(one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _git.StandardInput.Close();
            await _git.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { try { _git.Kill(); } catch (InvalidOperationException) { } }
        _git.Dispose();
    }
}
