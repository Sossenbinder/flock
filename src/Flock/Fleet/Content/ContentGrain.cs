using System.Diagnostics;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace Flock.Fleet;

/// <summary>What <see cref="IContentGrain.CopyFrom"/> got: blobs now in this store, raw bytes moved, and why it stopped early.</summary>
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
}

[Reentrant]
[OnMachine]
public sealed class ContentGrain(ContentStore store, IGrainFactory grains) : Grain, IContentGrain
{
    public Task<string[]> Missing(string[] ids) => Task.Run(() => store.Missing(ids));

    public Task<PutResult> Put(string writer, ContentChunk[] chunks) => Task.Run(() => store.Put(writer, chunks));

    public Task<ContentChunk[]> Read(ContentRead[] reads) => Task.Run(() => store.Read(reads));

    public Task<Traffic> Traffic() => Task.FromResult(OrleansTraffic.Instance.Snapshot());

    public async Task<CopyResult> CopyFrom(string peer, string[] ids, TimeSpan budget)
    {
        var source = grains.GetGrain<IContentGrain>(peer);
        var writer = Writer(peer);
        var sw = Stopwatch.StartNew();
        var pending = new Queue<string>(ids.Where(id => !store.Has(id)));
        var copied = ids.Where(store.Has).ToList();
        long bytes = 0;
        // At least one read per call, however short the budget.
        for (var first = true; pending.Count > 0 && (first || sw.Elapsed < budget); first = false)
        {
            // Ask for the next blobs from where each one stands; the peer answers with up to ContentStore.MaxReadBytes.
            var reads = pending.Take(256).Select(id => new ContentRead(id, store.Partial(writer, id))).ToArray();
            ContentChunk[] chunks;
            try { chunks = await source.Read(reads); }
            catch (Exception ex) { return new CopyResult([.. copied], bytes, $"cannot read from {peer}: {AgentCommand.FirstLine(ex)}"); }
            if (chunks.FirstOrDefault(c => c.Total < 0) is { } lacking)
                return new CopyResult([.. copied], bytes, $"{peer} does not have {lacking.Id}");
            var put = await Task.Run(() => store.Put(writer, chunks));
            bytes += chunks.Sum(c => (long)c.Data.Length);
            copied.AddRange(put.Completed);
            if (put.Restart.Length > 0)
                return new CopyResult([.. copied], bytes, $"{peer} sent {put.Restart[0]} with other content");
            var done = put.Completed.ToHashSet(StringComparer.Ordinal);
            pending = new Queue<string>(pending.Where(id => !done.Contains(id)));
        }
        return new CopyResult([.. copied.Distinct(StringComparer.Ordinal)], bytes, null);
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
