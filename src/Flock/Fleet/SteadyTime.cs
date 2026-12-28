using System.Diagnostics;

namespace Flock.Fleet;

/// <summary>
/// The time Orleans goes by: this machine's clock, except that it never runs backwards. While it is ahead of the clock it goes at half
/// the speed, until the clock has caught up. Orleans waits until a time of day, so with
/// the clock set back by seven minutes a silo would neither look at the member list nor at the other silos for seven minutes, also
/// when the clock is put right after one, and would go on calling an agent that has long started anew.
/// </summary>
public sealed class SteadyTime(Func<DateTimeOffset>? clock = null, Func<long>? timestamp = null) : TimeProvider
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private readonly Lock _gate = new();
    private static readonly (DateTimeOffset Clock, long Timestamp) Start = (DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
    private DateTimeOffset _last;
    private long _at;

    /// <summary>
    /// For flock's own waits, leases and "last seen": as far apart as time has passed in this process, whatever is done to the clock.
    /// Not to be shown, nor compared with another machine's.
    /// </summary>
    public static DateTimeOffset Passed => Start.Clock + Stopwatch.GetElapsedTime(Start.Timestamp);

    /// <summary>
    /// So far ahead, a silo takes one that joins for one that has tried in vain for minutes, and marks it as dead. It happens when the
    /// agent started before the machine's clock was put right, and lasts twice as long as the clock was wrong.
    /// </summary>
    public bool TooFarAhead => GetUtcNow() - _clock() > TimeSpan.FromMinutes(3);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            var (now, at) = (_clock(), _timestamp());
            var passed = _last + Stopwatch.GetElapsedTime(_at, at) / 2;
            (_last, _at) = (_at == 0 || now > passed ? now : passed, at);
            return _last;
        }
    }
}
