namespace Flock.Fleet;

/// <summary>
/// How much each lane of a bulk transfer asks for, or sends, at once. Orleans has one connection between two machines, and
/// whatever queues there holds up everything behind it, membership probes included: on Wi-Fi, a few megabytes in flight
/// delayed them long enough for a healthy machine to be declared dead (docs/architecture.md, "Networking"). So a piece shrinks
/// when its round trip takes longer than <see cref="Slow"/>, and doubles while that would still be quick.
/// </summary>
public sealed class Pace(int max)
{
    public const int Min = 32 << 10;
    public const int Start = 128 << 10;

    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(250);

    private int _bytes = Math.Min(Start, max);

    public int Bytes => Volatile.Read(ref _bytes);

    /// <summary>One round trip that carried <paramref name="bytes"/> (as sent, so after compression) took <paramref name="took"/>.</summary>
    public void Observe(long bytes, TimeSpan took)
    {
        var now = Bytes;
        if (took > Slow)
            Volatile.Write(ref _bytes, (int)Math.Clamp(now * (Slow / took), Math.Max(Min, now / 4), now));
        else if (bytes > 0 && took * (2.0 * now / bytes) < Slow) // even if the next piece does not compress
            Volatile.Write(ref _bytes, Math.Min(max, now * 2));
    }
}
