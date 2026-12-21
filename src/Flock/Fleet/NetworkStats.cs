using System.Diagnostics.Metrics;

namespace Flock.Fleet;

/// <summary>Bytes and messages a process exchanged with the cluster so far (Orleans' own messaging meters).</summary>
[GenerateSerializer, Immutable]
public sealed record Traffic(long SentBytes, long ReceivedBytes, long SentMessages, long ReceivedMessages)
{
    public static Traffic operator -(Traffic a, Traffic b) =>
        new(a.SentBytes - b.SentBytes, a.ReceivedBytes - b.ReceivedBytes, a.SentMessages - b.SentMessages, a.ReceivedMessages - b.ReceivedMessages);
}

/// <summary>
/// Counts what Orleans sends and receives in this process (silo or client), from its <c>orleans-messaging-*-size</c>
/// instruments: one measurement per message, its header and body sizes. Covers everything on the cluster's
/// connections: grain calls, content chunks, membership probes, gateway traffic. Started once per process.
/// </summary>
public sealed class OrleansTraffic : IDisposable
{
    public static OrleansTraffic Instance { get; } = new();

    private readonly MeterListener _listener = new();
    private long _sentBytes, _receivedBytes, _sentMessages, _receivedMessages;

    private OrleansTraffic()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name is "orleans-messaging-sent-messages-size" or "orleans-messaging-sent-header-size"
                or "orleans-messaging-received-messages-size" or "orleans-messaging-received-header-size")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((i, v, _, _) => Add(i.Name, v));
        _listener.SetMeasurementEventCallback<int>((i, v, _, _) => Add(i.Name, v));
        _listener.SetMeasurementEventCallback<double>((i, v, _, _) => Add(i.Name, (long)v));
        _listener.Start();
    }

    private void Add(string name, long value)
    {
        switch (name)
        {
            case "orleans-messaging-sent-messages-size":
                Interlocked.Add(ref _sentBytes, value);
                Interlocked.Increment(ref _sentMessages);
                break;
            case "orleans-messaging-sent-header-size":
                Interlocked.Add(ref _sentBytes, value);
                break;
            case "orleans-messaging-received-messages-size":
                Interlocked.Add(ref _receivedBytes, value);
                Interlocked.Increment(ref _receivedMessages);
                break;
            case "orleans-messaging-received-header-size":
                Interlocked.Add(ref _receivedBytes, value);
                break;
        }
    }

    /// <summary>Picks up instruments created since the last call (Orleans creates its meters as the host starts).</summary>
    public Traffic Snapshot()
    {
        _listener.RecordObservableInstruments();
        return new Traffic(Interlocked.Read(ref _sentBytes), Interlocked.Read(ref _receivedBytes),
            Interlocked.Read(ref _sentMessages), Interlocked.Read(ref _receivedMessages));
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>Size on disk of a directory tree (the NuGet packages folder before and after a build: what restore downloaded).</summary>
public static class DirectorySize
{
    public static long Of(string? path)
    {
        if (path is null || !Directory.Exists(path))
            return 0;
        try
        {
            return new DirectoryInfo(path)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The NuGet global packages folder this process's builds use.</summary>
    public static string NugetPackages() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } p
            ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
}
