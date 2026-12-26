using System.Collections.Concurrent;
using System.Text.Json;

namespace Flock;

/// <summary>A code transfer to one machine in one run (<c>codeTransferred</c>).</summary>
/// <param name="PeerBytes">Of <paramref name="Bytes"/>, what the machine copied from other machines (fleet protocol 5).</param>
/// <param name="Sources">Bytes per source: the client and each peer.</param>
public sealed record TransferInfo(string RunId, string Host, long? Bytes, double? Seconds, DateTimeOffset At, long? PeerBytes = null,
    IReadOnlyList<TransferSource>? Sources = null);

/// <summary>A machine's NuGet packages in one run (<c>prepareStats</c>): downloaded by restore, and copied from a peer.</summary>
public sealed record NugetInfo(string RunId, long Downloaded, long PeerBytes, string? Peer, double? PeerSeconds, double? ContentSeconds, DateTimeOffset At);

/// <summary>What a machine exchanged over the cluster during one run (<c>networkStats</c>).</summary>
public sealed record TrafficInfo(string RunId, long Sent, long Received, long? Messages, DateTimeOffset At);

/// <summary>Playwright browsers a machine copied from peers in one run (<c>toolsInstalled</c>).</summary>
public sealed record BrowsersInfo(string RunId, IReadOnlyList<TransferSource> Sources, DateTimeOffset At);

/// <summary>Docker images a machine copied from peers in one run (<c>prepareStats</c>).</summary>
public sealed record ImagesInfo(string RunId, IReadOnlyList<TransferSource> Sources, DateTimeOffset At);

/// <summary>
/// One run of the history in <c>flock ui</c>: what its meta.json and events.jsonl say, read once per change of the
/// events file (a finished run is read once).
/// </summary>
public sealed record RunDigest(
    string RunId,
    string Repo,
    string RepoName,
    string? Commit,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    string State,
    string Mode,
    double? DurationSeconds,
    int Passed,
    int Failed,
    int Skipped,
    int Shards,
    int ShardsFailed,
    int Retries,
    IReadOnlyList<string> Machines,
    IReadOnlyList<string> FlakyTests,
    IReadOnlyList<string> FailedShards,
    string? ResultsDir)
{
    /// <summary>Not in the JSON the page gets: the transfers feed the fleet view's network figures.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TransferInfo> Transfers { get; init; } = [];

    /// <summary>Per machine: NuGet, cluster traffic and browsers from peers (fleet runs), for the fleet view.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, NugetInfo> Nuget { get; init; } = new Dictionary<string, NugetInfo>();

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, TrafficInfo> Traffic { get; init; } = new Dictionary<string, TrafficInfo>();

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, BrowsersInfo> Browsers { get; init; } = new Dictionary<string, BrowsersInfo>();

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, ImagesInfo> Images { get; init; } = new Dictionary<string, ImagesInfo>();

    public static RunDigest From(RunMeta meta, string state, IReadOnlyList<RunEvent> events)
    {
        var started = events.FirstOrDefault(e => e.Type == EventTypes.RunStarted);
        var finished = events.LastOrDefault(e => e.Type == EventTypes.RunFinished);
        var mode = started?.Mode == "fleet" ? "fleet"
            : started?.Hosts is { Count: > 0 } hosts && hosts.Any(h => h.Ssh is not null) ? "ssh"
            : "local";

        // The latest finished attempt of each shard decides it; its counts and flaky list cover all its attempts.
        var last = new Dictionary<string, RunEvent>(StringComparer.Ordinal);
        var machines = new SortedSet<string>(StringComparer.Ordinal);
        var transfers = new List<TransferInfo>();
        var nuget = new Dictionary<string, NugetInfo>(StringComparer.Ordinal);
        var traffic = new Dictionary<string, TrafficInfo>(StringComparer.Ordinal);
        var browsers = new Dictionary<string, BrowsersInfo>(StringComparer.Ordinal);
        var images = new Dictionary<string, ImagesInfo>(StringComparer.Ordinal);
        var retries = 0;
        foreach (var e in events)
        {
            switch (e.Type)
            {
                case EventTypes.ShardStarted when e.Host is not null:
                    machines.Add(e.Host);
                    break;
                case EventTypes.ShardFinished or EventTypes.ShardTimedOut when e.Shard is not null && e.Outcome != "hostLost":
                    if (!last.TryGetValue(e.Shard, out var prev) || (e.Attempt ?? 1) >= (prev.Attempt ?? 1))
                        last[e.Shard] = e;
                    break;
                case EventTypes.ShardRetried:
                    retries++;
                    break;
                case EventTypes.CodeTransferred when e.Host is not null:
                    transfers.Add(new TransferInfo(meta.RunId, e.Host, e.Bytes, e.DurationSeconds, e.Ts, e.PeerBytes, e.Sources));
                    break;
                case EventTypes.PrepareStats when e.Host is not null:
                    nuget[e.Host] = new NugetInfo(meta.RunId, e.NugetBytes ?? 0, e.NugetPeerBytes ?? 0, e.NugetPeer, e.NugetPeerSeconds, e.ContentSeconds, e.Ts);
                    if (e.Images is { Count: > 0 } copiedImages)
                        images[e.Host] = new ImagesInfo(meta.RunId,
                            [.. images.TryGetValue(e.Host, out var had) ? had.Sources : [], .. copiedImages], e.Ts);
                    break;
                case EventTypes.NetworkStats when e.Host is not null:
                    traffic[e.Host] = new TrafficInfo(meta.RunId, e.SentBytes ?? 0, e.ReceivedBytes ?? 0, e.Messages, e.Ts);
                    break;
                case EventTypes.ToolsInstalled when e.Host is not null && e.Sources is { Count: > 0 } copied:
                    // A machine that joins again and copies more: all of the run's copies (as the run page shows them).
                    browsers[e.Host] = new BrowsersInfo(meta.RunId,
                        [.. browsers.TryGetValue(e.Host, out var before) ? before.Sources : [], .. copied], e.Ts);
                    break;
            }
        }

        // Stopped with the run, not failed.
        static bool Failed(RunEvent e) => e.Outcome is not ("passed" or "cancelled");

        var duration = finished?.DurationSeconds
            ?? (meta.FinishedAt is { } f ? (f - meta.StartedAt).TotalSeconds : null);
        return new RunDigest(
            meta.RunId, meta.Repo, meta.RepoName, meta.Commit, meta.StartedAt, meta.FinishedAt, state, mode,
            duration is { } d ? Math.Round(d, 1, MidpointRounding.AwayFromZero) : null,
            finished?.Passed ?? last.Values.Sum(e => e.Passed ?? 0),
            finished?.Failed ?? last.Values.Sum(e => e.Failed ?? 0),
            finished?.Skipped ?? last.Values.Sum(e => e.Skipped ?? 0),
            started?.Shards?.Count ?? last.Count,
            last.Values.Count(Failed),
            retries,
            machines.ToList(),
            last.Values.SelectMany(e => e.Flaky ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            last.Values.Where(Failed).Select(e => e.Shard!).Order(StringComparer.Ordinal).ToList(),
            started?.ResultsDir)
        {
            Transfers = transfers,
            Nuget = nuget,
            Traffic = traffic,
            Browsers = browsers,
            Images = images,
        };
    }
}

/// <summary>A test class's time in the newest runs that ran it (class-timings.json), for the history's slowest classes.</summary>
public sealed record ClassTrend(string Project, string ClassName, double LastSeconds, double? PreviousSeconds, double MeanSeconds, int Runs);

/// <summary>A test that was flaky (failed, then passed on retry) in <see cref="Runs"/> of the runs looked at.</summary>
public sealed record FlakyTrend(string Name, int Runs, DateTimeOffset LastSeen, string LastRunId);

/// <summary>Digests of the state directory's runs, cached by events.jsonl size and time.</summary>
public sealed class RunHistory(RunStore store)
{
    private readonly ConcurrentDictionary<string, (long Length, DateTime Written, string State, RunDigest Digest)> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTime Written, ClassTimings? Timings)> _timings = new(StringComparer.Ordinal);

    /// <summary>The newest <paramref name="limit"/> runs (all states), newest first; only <paramref name="repo"/>'s when given.</summary>
    public IReadOnlyList<RunDigest> Runs(int limit = 200, string? repo = null)
    {
        var dir = Path.Combine(store.Root, "runs");
        if (!Directory.Exists(dir))
            return [];
        var metas = Directory.EnumerateDirectories(dir)
            .Select(d => store.ReadMeta(Path.GetFileName(d)))
            .OfType<RunMeta>()
            .Where(m => repo is null || m.Repo == repo)
            .OrderByDescending(m => m.StartedAt)
            .Take(limit)
            .ToList();
        return metas.Select(Digest).ToList();
    }

    private RunDigest Digest(RunMeta meta)
    {
        var state = RunStore.EffectiveState(meta);
        var path = store.EventsPath(meta.RunId);
        var info = new FileInfo(path);
        var (length, written) = info.Exists ? (info.Length, info.LastWriteTimeUtc) : (0L, DateTime.MinValue);
        if (_cache.TryGetValue(meta.RunId, out var hit) && hit.Length == length && hit.Written == written && hit.State == state)
            return hit.Digest;
        var digest = RunDigest.From(meta, state, EventFileReader.ReadAll(path));
        _cache[meta.RunId] = (length, written, state, digest);
        return digest;
    }

    /// <summary>Repositories seen in the state directory, by their newest run.</summary>
    public IReadOnlyList<object> Repos() =>
        Runs(500).GroupBy(r => r.Repo, StringComparer.Ordinal)
            .Select(g => (object)new { repo = g.Key, repoName = g.First().RepoName, runs = g.Count(), lastRun = g.First().StartedAt })
            .ToList();

    /// <summary>
    /// The slowest test classes of the newest runs: for each class, its time in the newest run that ran it, the run
    /// before that, and the mean over the runs looked at.
    /// </summary>
    public IReadOnlyList<ClassTrend> SlowestClasses(IReadOnlyList<RunDigest> runs, int take = 15, int lookAt = 30)
    {
        var seen = new Dictionary<(string Project, string Class), List<double>>();
        foreach (var r in runs.Where(r => r.ResultsDir is not null && r.State != RunStates.Running).Take(lookAt))
        {
            if (Timings(r.ResultsDir!) is not { } t)
                continue;
            foreach (var (project, classes) in t.Projects)
                foreach (var (cls, seconds) in classes)
                {
                    if (!seen.TryGetValue((project, cls), out var list))
                        seen[(project, cls)] = list = [];
                    list.Add(seconds); // newest first
                }
        }
        return seen
            .Select(kv => new ClassTrend(kv.Key.Project, kv.Key.Class, kv.Value[0], kv.Value.Count > 1 ? kv.Value[1] : null,
                Math.Round(kv.Value.Average(), 3), kv.Value.Count))
            .OrderByDescending(c => c.LastSeconds)
            .Take(take)
            .ToList();
    }

    public static IReadOnlyList<FlakyTrend> FlakiestTests(IReadOnlyList<RunDigest> runs, int take = 15) =>
        runs.SelectMany(r => r.FlakyTests.Select(t => (Test: t, Run: r)))
            .GroupBy(x => x.Test, StringComparer.Ordinal)
            .Select(g => new FlakyTrend(g.Key, g.Count(), g.Max(x => x.Run.StartedAt), g.MaxBy(x => x.Run.StartedAt).Run.RunId))
            .OrderByDescending(f => f.Runs).ThenByDescending(f => f.LastSeen)
            .Take(take)
            .ToList();

    private ClassTimings? Timings(string resultsDir)
    {
        var path = Path.Combine(resultsDir, "class-timings.json");
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            if (!File.Exists(path))
                return null;
            if (_timings.TryGetValue(path, out var hit) && hit.Written == written)
                return hit.Timings;
            var timings = JsonSerializer.Deserialize<ClassTimings>(File.ReadAllText(path), Results.Json);
            _timings[path] = (written, timings);
            return timings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
