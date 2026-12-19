using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService.SiloMetadata;
using Orleans.Runtime.Placement;

namespace Flock.Fleet;

/// <summary>
/// Keeps grains such as the run coordinator off machines that come and go (an evening desktop): when any candidate silo
/// is not transient, only those are offered to the placement director (resource-optimized for the run and fleet
/// grains); with nothing else left, transient silos are used. A silo's flag comes from its machine's
/// <c>fleet.json</c> (<c>"transient": true</c>) as Orleans silo metadata.
/// </summary>
public static class StablePlacement
{
    public const string TransientKey = "flock.transient";

    public static IEnumerable<SiloAddress> Prefer(IEnumerable<SiloAddress> silos, Func<SiloAddress, bool> isTransient)
    {
        var all = silos.ToList();
        var stable = all.Where(s => !isTransient(s)).ToList();
        return stable.Count > 0 ? stable : all;
    }
}

public sealed class PreferStableSilosStrategy() : PlacementFilterStrategy(0);

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class PreferStableSilosAttribute() : PlacementFilterAttribute(new PreferStableSilosStrategy());

public sealed class PreferStableSilosDirector(ISiloMetadataCache metadata) : IPlacementFilterDirector
{
    public IEnumerable<SiloAddress> Filter(PlacementFilterStrategy filterStrategy, PlacementTarget target, IEnumerable<SiloAddress> silos) =>
        StablePlacement.Prefer(silos, s =>
            metadata.GetSiloMetadata(s).Metadata.TryGetValue(StablePlacement.TransientKey, out var v) && v == "true");
}
