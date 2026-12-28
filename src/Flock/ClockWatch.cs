using System.Diagnostics;

namespace Flock;

/// <summary>Notices when this machine's clock is set back, also for a few seconds only (<see cref="Remote.StartWorktreeAsync"/>).</summary>
internal static class ClockWatch
{
    private static long _setBack;
    private static double _offset = Offset();
    private static readonly Timer Timer = new(_ => Look(), null, 250, 250);

    /// <summary>How often so far, by more than half a second.</summary>
    public static long SetBack
    {
        get
        {
            GC.KeepAlive(Timer);
            return Look();
        }
    }

    private static double Offset() => DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond - Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private static long Look()
    {
        var now = Offset();
        return Interlocked.Exchange(ref _offset, now) - now > 0.5 ? Interlocked.Increment(ref _setBack) : Interlocked.Read(ref _setBack);
    }
}
