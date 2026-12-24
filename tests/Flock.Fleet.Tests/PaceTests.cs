using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class PaceTests
{
    private const int Lanes = 4;

    /// <summary>What <see cref="Lanes"/> lanes settle at when each waits for the others' pieces, and the longest round trip after the first few.</summary>
    private static (int Bytes, TimeSpan Longest) Settle(double megabits, double roundTripMs, double compressedTo = 1)
    {
        var pace = new Pace(1 << 20);
        var longest = TimeSpan.Zero;
        for (var i = 0; i < 200; i++)
        {
            var sent = (long)(pace.Bytes * compressedTo);
            var took = TimeSpan.FromMilliseconds(roundTripMs + Lanes * sent * 8 / (megabits * 1000));
            if (i > 5 && took > longest)
                longest = took;
            pace.Observe(sent, took);
        }
        return (pace.Bytes, longest);
    }

    [Theory]
    [InlineData(1000, 1, 1)]
    [InlineData(1000, 1, 0.2)]
    [InlineData(300, 5, 1)]
    public void A_fast_link_gets_the_largest_pieces(double megabits, double roundTripMs, double compressedTo) =>
        Assert.Equal(1 << 20, Settle(megabits, roundTripMs, compressedTo).Bytes);

    [Theory]
    [InlineData(100, 5)]
    [InlineData(20, 10)]
    [InlineData(5, 20)]
    public void On_a_slow_link_nothing_waits_long_behind_a_transfer(double megabits, double roundTripMs)
    {
        var (bytes, longest) = Settle(megabits, roundTripMs);
        Assert.InRange(bytes, Pace.Min, 1 << 20);
        // Orleans gives a membership probe 1.5 s at the least.
        Assert.True(longest < TimeSpan.FromMilliseconds(500), $"{longest.TotalMilliseconds:0} ms");
    }

    [Fact]
    public void A_stall_shrinks_the_pieces_and_they_recover()
    {
        var pace = new Pace(1 << 20);
        for (var i = 0; i < 10; i++)
            pace.Observe(pace.Bytes, TimeSpan.FromMilliseconds(5));
        pace.Observe(pace.Bytes, TimeSpan.FromSeconds(10));
        Assert.Equal(1 << 18, pace.Bytes);
        for (var i = 0; i < 10; i++)
            pace.Observe(pace.Bytes, TimeSpan.FromSeconds(10));
        Assert.Equal(Pace.Min, pace.Bytes);
        for (var i = 0; i < 10; i++)
            pace.Observe(pace.Bytes, TimeSpan.FromMilliseconds(5));
        Assert.Equal(1 << 20, pace.Bytes);
    }
}
