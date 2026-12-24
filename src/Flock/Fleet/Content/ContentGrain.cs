using System.Diagnostics;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace Flock.Fleet;

/// <summary>What <see cref="IContentGrain.CopyFrom"/> got: blobs now in this store, bytes moved on the wire (compressed), and why it stopped early.</summary>
[GenerateSerializer, Immutable]
public sealed record CopyResult(string[] Copied, long Bytes, string? Error);

/// <summary>
/// One machine's <see cref="ContentStore"/> (key: the machine's name), on that machine's own silo
/// (<see cref="OnMachineAttribute"/>). The client sends it what no machine has; it copies the rest from a peer, so each
/// blob leaves the client once per run and travels on between machines.
/// </summary>
public interface IContentGrain : IGrainWithStringKey
{
    /// <summary>The ids it lacks; the ones it has count as used (<see cref="ContentStore.Missing"/>).</summary>
    Task<string[]> Missing(string[] ids);

    Task<PutResult> Put(string writer, ContentChunk[] chunks);

    Task<ContentChunk[]> Read(ContentRead[] reads);

    /// <summary>
    /// Copies <paramref name="ids"/> from <paramref name="peer"/>'s store into this one for about
    /// <paramref name="budget"/>, then returns what it got. A blob cut off by the budget goes on where it stopped on the
    /// next call.
    /// </summary>
    [ResponseTimeout("00:02:00")]
    Task<CopyResult> CopyFrom(string peer, string[] ids, TimeSpan budget);

    /// <summary>What this machine's agent process has exchanged over the cluster so far (<see cref="OrleansTraffic"/>).</summary>
    Task<Traffic> Traffic();

    /// <summary>The NuGet package manifest this machine offers for a repository it built (<see cref="PackageShare"/>), or null.</summary>
    Task<string?> PackageManifest(string repo);

    /// <summary>The manifest of a Playwright browser folder this machine has (<see cref="ToolShare"/>), or null.</summary>
    [ResponseTimeout("00:02:00")]
    Task<string?> ToolFolder(string requirement);

    /// <summary>The Docker images this machine offers for a repository it ran (<see cref="ImageShare"/>).</summary>
    Task<ImageOffer[]> Images(string repo);

    /// <summary>One of those images as <c>docker save</c> writes it, in pieces (id empty, total -1).</summary>
    IAsyncEnumerable<ContentChunk> Image(string repo, string image, CancellationToken ct = default);
}

[Reentrant]
[OnMachine]
public sealed class ContentGrain(ContentStore store, ImageShare images, IGrainFactory grains) : Grain, IContentGrain
{
    public Task<string[]> Missing(string[] ids) => Task.Run(() => store.Missing(ids));

    public Task<PutResult> Put(string writer, ContentChunk[] chunks) => Task.Run(() => store.Put(writer, chunks));

    public Task<ContentChunk[]> Read(ContentRead[] reads) => Task.Run(() => store.Read(reads));

    public Task<Traffic> Traffic() => Task.FromResult(OrleansTraffic.Instance.Snapshot());

    public Task<string?> PackageManifest(string repo) => Task.Run(() => PackageShare.Offered(store, repo));

    public Task<string?> ToolFolder(string requirement) =>
        Task.Run(() => ToolShare.Offer(store, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), requirement));

    public Task<ImageOffer[]> Images(string repo) => Task.Run(async () =>
    {
        // The caller waits 10 s. A Docker daemon that hangs must not collect a process per run here.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { return await images.OfferedAsync(repo, limit.Token); }
        catch (OperationCanceledException) { return []; }
    });

    public IAsyncEnumerable<ContentChunk> Image(string repo, string image, CancellationToken ct = default) => images.SaveAsync(repo, image, ct);

    /// <summary>Reads from the peer run in this many lanes at once, each over its own share of the blobs.</summary>
    public const int CopyLanes = 4;

    public async Task<CopyResult> CopyFrom(string peer, string[] ids, TimeSpan budget)
    {
        var source = grains.GetGrain<IContentGrain>(peer);
        var writer = Writer(peer);
        var sw = Stopwatch.StartNew();
        var copied = new System.Collections.Concurrent.ConcurrentBag<string>(ids.Where(store.Has));
        long bytes = 0;
        string? error = null;
        var pace = new Pace(ContentStore.MaxReadBytes);
        // Each lane copies its blobs in order (a blob's chunks must arrive in order); lanes overlap the round trips and
        // the compression on both sides.
        var lanes = ids.Where(id => !store.Has(id)).Distinct(StringComparer.Ordinal).Select((id, i) => (id, i))
            .GroupBy(x => x.i % CopyLanes, x => x.id).Select(lane => Task.Run(async () =>
            {
                var pending = new Queue<string>(lane);
                // One copy of a blob at a time on this machine: blobs another call is copying are left to it.
                var claimed = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    // At least one read per call, however short the budget.
                    for (var first = true; pending.Count > 0 && Volatile.Read(ref error) is null && (first || sw.Elapsed < budget); first = false)
                    {
                        var batch = pending.Where(id => claimed.Contains(id) || (store.TryClaim(id) && claimed.Add(id))).Take(256).ToList();
                        if (batch.Count == 0)
                            return;
                        // The next blobs from where each one stands; the peer answers with as much as the link takes at a time.
                        var max = pace.Bytes;
                        var reads = batch.Select((id, i) => new ContentRead(id, store.Partial(writer, id), i == 0 ? max : 0)).ToArray();
                        ContentChunk[] chunks;
                        var asked = Stopwatch.GetTimestamp();
                        try { chunks = await source.Read(reads); }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref error, $"cannot read from {peer}: {AgentCommand.FirstLine(ex)}", null);
                            return;
                        }
                        if (chunks.FirstOrDefault(c => c.Total < 0) is { } lacking)
                        {
                            Interlocked.CompareExchange(ref error, $"{peer} does not have {lacking.Id}", null);
                            return;
                        }
                        pace.Observe(chunks.Sum(c => (long)c.Data.Length), Stopwatch.GetElapsedTime(asked));
                        var put = store.Put(writer, chunks);
                        Interlocked.Add(ref bytes, chunks.Sum(c => (long)c.Data.Length));
                        foreach (var id in put.Completed)
                            copied.Add(id);
                        if (put.Restart.Length > 0)
                        {
                            Interlocked.CompareExchange(ref error, $"{peer} sent {put.Restart[0]} with other content", null);
                            return;
                        }
                        var done = put.Completed.ToHashSet(StringComparer.Ordinal);
                        pending = new Queue<string>(pending.Where(id => !done.Contains(id)));
                    }
                }
                finally
                {
                    foreach (var id in claimed)
                        store.Release(id);
                }
            })).ToList();
        await Task.WhenAll(lanes);
        return new CopyResult([.. copied.Distinct(StringComparer.Ordinal)], bytes, error);
    }

    /// <summary>
    /// Has <paramref name="self"/> copy <paramref name="ids"/> from <paramref name="peer"/> call after call until all are
    /// there. A call that moves nothing (another copy on that machine holds the blobs) waits a moment; false after an
    /// error, or two minutes without progress.
    /// </summary>
    public static async Task<bool> CopyAllAsync(IContentGrain self, string peer, IReadOnlyList<string> ids, TimeSpan budget, CancellationToken ct)
    {
        var pending = ids.ToList();
        var progress = Stopwatch.StartNew();
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var r = await self.CopyFrom(peer, [.. pending.Take(5000)], budget);
            if (r.Error is not null)
                return false;
            var done = r.Copied.ToHashSet(StringComparer.Ordinal);
            var left = pending.Where(id => !done.Contains(id)).ToList();
            if (r.Bytes > 0 || left.Count < pending.Count)
                progress.Restart();
            else if (progress.Elapsed > TimeSpan.FromMinutes(2))
                return false;
            else
                await Task.Delay(500, ct);
            pending = left;
        }
        return true;
    }

    /// <summary>The temporary-file tag of blobs copied from <paramref name="peer"/>.</summary>
    public static string Writer(string peer) =>
        "peer-" + new string(peer.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').Take(50).ToArray());
}

/// <summary>
/// Places a grain keyed by a machine's name only on that machine's silo (the silo name is the machine name,
/// <see cref="FleetConfig.ConfigureSilo"/>). With the machine gone there is no candidate and the call fails, rather than
/// landing in another machine's store.
/// </summary>
public sealed class OnMachineStrategy() : PlacementFilterStrategy(0);

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class OnMachineAttribute() : PlacementFilterAttribute(new OnMachineStrategy());

public sealed class OnMachineDirector(IClusterMembershipService membership) : IPlacementFilterDirector
{
    public IEnumerable<SiloAddress> Filter(PlacementFilterStrategy filterStrategy, PlacementTarget target, IEnumerable<SiloAddress> silos)
    {
        var machine = target.GrainIdentity.Key.ToString();
        var members = membership.CurrentSnapshot.Members;
        return silos.Where(s => members.TryGetValue(s, out var m) && m.Status == SiloStatus.Active && m.Name == machine);
    }
}
