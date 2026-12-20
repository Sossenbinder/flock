using Flock.Fleet;

namespace Flock.Fleet.Tests;

[Collection(nameof(FleetCluster))]
public sealed class ContentGrainTests(FleetClusterFixture fixture)
{
    private IGrainFactory Grains => fixture.Cluster.Client;

    private string[] Machines() => fixture.Cluster.GetActiveSilos().Select(s => s.Name).Order(StringComparer.Ordinal).ToArray();

    private static ContentStore StoreOf(string machine) => new(Path.Combine(FleetClusterFixture.StoreRoot, machine));

    private static (string Id, ContentChunk[] Chunks, byte[] Data) Blob(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        var id = ContentId.Of(data);
        var chunks = new List<ContentChunk>();
        for (var o = 0; o < size; o += 256 * 1024)
            chunks.Add(ContentChunk.Pack(id, o, size, data.AsSpan(o, Math.Min(256 * 1024, size - o))));
        return (id, chunks.ToArray(), data);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_machines_content_grain_writes_into_that_machines_store_only()
    {
        var machines = Machines();
        var (id, chunks, data) = Blob(10_000);
        var target = machines[^1];
        Assert.Equal([id], await Grains.GetGrain<IContentGrain>(target).Missing([id]));
        Assert.Equal([id], (await Grains.GetGrain<IContentGrain>(target).Put("client", chunks)).Completed);
        Assert.Equal(data, StoreOf(target).ReadAll(id));
        foreach (var other in machines[..^1])
            Assert.False(StoreOf(other).Has(id));
        Assert.Empty(await Grains.GetGrain<IContentGrain>(target).Missing([id]));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_machine_copies_blobs_from_a_peer_and_goes_on_where_a_short_budget_stopped()
    {
        var machines = Machines();
        var (peer, me) = (machines[0], machines[1]);
        var small = Blob(1000);
        var big = Blob(3 * 1024 * 1024 + 17);
        await Grains.GetGrain<IContentGrain>(peer).Put("client", [.. small.Chunks, .. big.Chunks]);

        var grain = Grains.GetGrain<IContentGrain>(me);
        // A budget this short allows one read (about 1 MiB): the small blob and the start of the big one.
        var first = await grain.CopyFrom(peer, [small.Id, big.Id], TimeSpan.FromTicks(1));
        Assert.Null(first.Error);
        Assert.Equal([small.Id], first.Copied);
        Assert.InRange(StoreOf(me).Partial(ContentGrain.Writer(peer), big.Id), 1, big.Data.Length - 1);

        var rest = await grain.CopyFrom(peer, [small.Id, big.Id], TimeSpan.FromSeconds(30));
        Assert.Null(rest.Error);
        // Already-copied blobs count as copied, so the caller can tell what the machine has.
        Assert.Equal(new[] { small.Id, big.Id }.Order(StringComparer.Ordinal), rest.Copied.Order(StringComparer.Ordinal));
        Assert.Equal(big.Data, StoreOf(me).ReadAll(big.Id));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_copy_from_a_peer_that_lacks_a_blob_says_so_and_a_machine_that_is_not_there_fails()
    {
        var machines = Machines();
        var unknown = new string('d', 40);
        var r = await Grains.GetGrain<IContentGrain>(machines[1]).CopyFrom(machines[0], [unknown], TimeSpan.FromSeconds(10));
        Assert.Empty(r.Copied);
        Assert.Contains("does not have", r.Error);

        await Assert.ThrowsAnyAsync<Exception>(() => Grains.GetGrain<IContentGrain>("no-such-machine").Missing([unknown]));
    }
}
