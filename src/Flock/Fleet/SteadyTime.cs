using System.Diagnostics;

namespace Flock.Fleet;

/// <summary>
/// The time Orleans goes by: this machine's clock, except that it never runs backwards. Orleans waits until a time of day, so with
/// the clock set back by seven minutes a silo would neither look at the member list nor at the other silos for seven minutes, also
/// when the clock is put right after one, and would go on calling an agent that has long started anew.
/// </summary>
public sealed class SteadyTime(Func<DateTimeOffset>? clock = null, Func<long>? timestamp = null) : TimeProvider
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<long> _timestamp = timestamp ?? Stopwatch.GetTimestamp;
    private readonly Lock _gate = new();
    private DateTimeOffset _last;
    private long _at;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            var (now, at) = (_clock(), _timestamp());
            var passed = _last + Stopwatch.GetElapsedTime(_at, at);
            (_last, _at) = (_at == 0 || now > passed ? now : passed, at);
            return _last;
        }
    }
}
