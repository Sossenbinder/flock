using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>Event <c>type</c> values in events.jsonl (docs/events.md).</summary>
public static class EventTypes
{
    public const string RunStarted = "runStarted";
    public const string HostJoined = "hostJoined";
    public const string HostSkipped = "hostSkipped";
    /// <summary>A machine installed required tools by itself (<c>Reason</c>: what, and what it could not).</summary>
    public const string ToolsInstalled = "toolsInstalled";
    public const string HostDropped = "hostDropped";
    /// <summary>All of a machine's checkouts of the repository are in use by other runs; it waits for one.</summary>
    public const string HostWaiting = "hostWaiting";
    public const string BuildStarted = "buildStarted";
    public const string BuildFinished = "buildFinished";
    public const string BuildFailed = "buildFailed";
    public const string ShardQueued = "shardQueued";
    public const string ShardStarted = "shardStarted";
    public const string ShardFinished = "shardFinished";
    public const string ShardTimedOut = "shardTimedOut";
    public const string ShardRetried = "shardRetried";
    public const string RunFinished = "runFinished";

    // Warm environment (docs/warm-env.md).
    public const string EnvReused = "envReused";
    public const string EnvStarting = "envStarting";
    public const string EnvPurged = "envPurged";
    public const string EnvReady = "envReady";
    public const string EnvFailed = "envFailed";

    // Fleet mode (docs/fleet.md).
    /// <summary>A machine's live resources, as its agent reported them to the fleet.</summary>
    public const string MachineStatus = "machineStatus";
    /// <summary>An agent fetched the run's snapshot from the client: <c>bytes</c> is what git sent.</summary>
    public const string CodeTransferred = "codeTransferred";
    /// <summary>A fleet machine is prepared: how long it waited for the code, wrote its worktree, and what restore downloaded.</summary>
    public const string PrepareStats = "prepareStats";
    /// <summary>What a fleet machine exchanged over the cluster's connections while it was in the run.</summary>
    public const string NetworkStats = "networkStats";
    public const string RunCancelled = "runCancelled";
    /// <summary>The run grain became active on a silo (<c>host</c>): at the start, and again after its silo died.</summary>
    public const string CoordinatorActivated = "coordinatorActivated";
}

public sealed record RunHostInfo(string Name, string? Ssh, int Slots);

public sealed record RunShardInfo(string Id, string Project, double? EstimatedSeconds, string? Framework = null);

/// <summary>
/// Where a machine got something during a run (<c>codeTransferred</c>, <c>toolsInstalled</c>): <see cref="From"/> is
/// <c>client</c> or the peer machine's name; <see cref="What"/> names the browser or the Docker image.
/// </summary>
public sealed record TransferSource(string From, long Bytes, double? Seconds = null, string? What = null)
{
    public const string Client = "client";
}

/// <summary>
/// One line of events.jsonl. A flat record: each event type sets the fields it needs and the rest are left out of
/// the JSON.
/// </summary>
public sealed record RunEvent
{
    public required string Type { get; init; }
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.Now;

    // runStarted
    public string? RunId { get; init; }
    public string? Repo { get; init; }
    public string? RepoName { get; init; }
    public string? Commit { get; init; }
    public string? PlanFile { get; init; }
    public string? ResultsDir { get; init; }
    public IReadOnlyList<RunHostInfo>? Hosts { get; init; }
    public IReadOnlyList<RunShardInfo>? Shards { get; init; }

    // host / build / shard
    public string? Host { get; init; }
    public int? Slots { get; init; }
    public string? Reason { get; init; }
    public string? Project { get; init; }
    public string? Shard { get; init; }
    public int? Attempt { get; init; }
    public int? Slot { get; init; }
    public string? Outcome { get; init; }
    public int? Passed { get; init; }
    public int? Failed { get; init; }
    public int? Skipped { get; init; }

    /// <summary>shardFinished: tests that failed in one attempt and passed in another (display names).</summary>
    public IReadOnlyList<string>? Flaky { get; init; }

    /// <summary>
    /// shardFinished / shardRetried: the fully qualified names a partial retry runs. Absent when the attempt runs the
    /// whole shard.
    /// </summary>
    public IReadOnlyList<string>? RetriedTests { get; init; }

    public double? DurationSeconds { get; init; }
    public int? ExitCode { get; init; }
    public string? Trx { get; init; }
    public string? Error { get; init; }

    // env*
    public string? EnvKey { get; init; }
    public string? DashboardUrl { get; init; }
    public double? UptimeSeconds { get; init; }
    public IReadOnlyList<string>? PreviousEnvKeys { get; init; }
    public IReadOnlyList<string>? Containers { get; init; }
    public IReadOnlyList<string>? Volumes { get; init; }

    // fleet: machineStatus, codeTransferred, runStarted
    public string? Mode { get; init; }
    public double? Cpus { get; init; }
    public double? CpuLoad { get; init; }
    public long? MemoryTotalMb { get; init; }
    public long? MemoryAvailableMb { get; init; }
    public int? BusySlots { get; init; }
    public string? Version { get; init; }
    public bool? Online { get; init; }
    public long? Bytes { get; init; }

    // machineStatus: required tools this machine was checked for (docs/plan-schema.md, requires)
    public IReadOnlyList<string>? Tools { get; init; }
    public IReadOnlyList<string>? MissingTools { get; init; }

    // prepareStats / networkStats (fleet)
    public double? ContentSeconds { get; init; }
    public double? WorktreeSeconds { get; init; }
    public int? FilesWritten { get; init; }
    public long? NugetBytes { get; init; }
    public long? NugetPeerBytes { get; init; }
    /// <summary>codeTransferred (fleet): of <see cref="Bytes"/>, what the machine copied from other machines rather than from the client.</summary>
    public long? PeerBytes { get; init; }
    public double? NugetPeerSeconds { get; init; }
    public string? NugetPeer { get; init; }
    /// <summary>codeTransferred: bytes per source (the client and each peer); toolsInstalled: browsers copied from peers.</summary>
    public IReadOnlyList<TransferSource>? Sources { get; init; }
    /// <summary>prepareStats: Docker images copied from peers (bytes as they travelled; <c>what</c> is the image).</summary>
    public IReadOnlyList<TransferSource>? Images { get; init; }
    public long? SentBytes { get; init; }
    public long? ReceivedBytes { get; init; }
    public long? Messages { get; init; }
}

/// <summary>meta.json next to events.jsonl: what the run list needs without reading every event.</summary>
public sealed record RunMeta(
    string RunId,
    string Repo,
    string RepoName,
    string? Commit,
    DateTimeOffset StartedAt,
    string State,
    int Pid,
    DateTimeOffset? FinishedAt = null);

public static class RunStates
{
    public const string Running = "running";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>Reported for a run whose meta says running but whose flock process is gone (killed, crashed).</summary>
    public const string Interrupted = "interrupted";
}

public static class StateDir
{
    public const string EventsFile = "events.jsonl";
    public const string MetaFile = "meta.json";

    private static readonly Regex RunIdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant);

    /// <summary><c>$XDG_STATE_HOME/flock</c>, defaulting to <c>~/.local/state/flock</c>.</summary>
    public static string Default
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            var root = string.IsNullOrEmpty(xdg) || !Path.IsPathRooted(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state")
                : xdg;
            return Path.Combine(root, "flock");
        }
    }

    public static bool IsValidRunId(string runId) => runId.Length <= 128 && RunIdPattern.IsMatch(runId);

    public static string RunDir(string stateDir, string runId) =>
        IsValidRunId(runId) ? Path.Combine(stateDir, "runs", runId) : throw new ArgumentException($"invalid run id '{runId}'");
}

public static class EventJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}

/// <summary>
/// Appends events to <c>runs/&lt;runId&gt;/events.jsonl</c> and keeps <c>meta.json</c> current. Each event is one
/// <c>write</c> of a complete line, flushed at once, so readers only ever see whole lines plus at most one partial
/// last line. Writing never throws: the run must not fail because the state directory is unwritable.
/// </summary>
/// <summary>Where run events go: events.jsonl (<see cref="RunEventLog"/>) or, on a fleet agent, the run grain.</summary>
public interface IRunEventSink
{
    void Append(RunEvent e);
}

public sealed class RunEventLog : IRunEventSink, IDisposable
{
    private readonly object _gate = new();
    private readonly FileStream? _events;
    private readonly Action<string>? _warn;
    private RunMeta _meta;
    private bool _warned;

    private RunEventLog(string dir, RunMeta meta, Action<string>? warn)
    {
        RunDir = dir;
        _meta = meta;
        _warn = warn;
        try
        {
            Directory.CreateDirectory(dir);
            _events = new FileStream(Path.Combine(dir, StateDir.EventsFile), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(ex);
        }
        WriteMeta();
    }

    public string RunDir { get; }

    public string EventsPath => Path.Combine(RunDir, StateDir.EventsFile);

    public static RunEventLog Create(string stateDir, string runId, string repo, string repoName, Action<string>? warn = null) =>
        new(StateDir.RunDir(stateDir, runId), new RunMeta(runId, repo, repoName, null, DateTimeOffset.Now, RunStates.Running, Environment.ProcessId), warn);

    /// <summary>Called with every event after it is written (the terminal's progress line reads them).</summary>
    public Action<RunEvent>? Observer { get; set; }

    public void Append(RunEvent e)
    {
        try { AppendCore(e); }
        finally { Observer?.Invoke(e); }
    }

    private void AppendCore(RunEvent e)
    {
        lock (_gate)
        {
            if (e.Type == EventTypes.RunStarted && e.Commit is not null)
            {
                _meta = _meta with { Commit = e.Commit };
                WriteMeta();
            }

            if (_events is null)
                return;
            try
            {
                _events.Seek(0, SeekOrigin.End);
                _events.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(e, EventJson.Options) + "\n"));
                _events.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Warn(ex);
            }
        }
    }

    /// <summary>Records the final state in meta.json (passed, failed or cancelled).</summary>
    public void Finish(string state)
    {
        lock (_gate)
        {
            _meta = _meta with { State = state, FinishedAt = DateTimeOffset.Now };
            WriteMeta();
        }
    }

    private void WriteMeta()
    {
        try
        {
            AtomicFile.Write(Path.Combine(RunDir, StateDir.MetaFile), JsonSerializer.Serialize(_meta, EventJson.Indented));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warn(ex);
        }
    }

    private void Warn(Exception ex)
    {
        if (_warned)
            return;
        _warned = true;
        _warn?.Invoke($"warning: cannot write run events to {RunDir}: {ex.Message}");
    }

    public void Dispose()
    {
        lock (_gate)
            _events?.Dispose();
    }
}

/// <summary>
/// Reads events.jsonl incrementally. Only complete lines (ending in <c>\n</c>) are returned; a partly written last
/// line stays pending until its newline arrives. Malformed complete lines are skipped.
/// </summary>
public sealed class EventFileReader(string path)
{
    private long _offset;
    private readonly List<byte> _partial = [];

    public string Path { get; } = path;

    /// <summary>Number of complete lines consumed so far (including skipped malformed ones).</summary>
    public int LinesRead { get; private set; }

    /// <summary>Returns the events whose lines were completed since the last call, with their 1-based line numbers.</summary>
    public IReadOnlyList<(int Line, RunEvent Event, string Json)> ReadNew()
    {
        var result = new List<(int, RunEvent, string)>();
        if (!File.Exists(Path))
            return result;

        byte[] chunk;
        using (var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < _offset)
            {
                // Truncated or replaced: start over.
                _offset = 0;
                _partial.Clear();
                LinesRead = 0;
            }
            fs.Seek(_offset, SeekOrigin.Begin);
            chunk = new byte[fs.Length - _offset];
            fs.ReadExactly(chunk);
            _offset += chunk.Length;
        }

        var start = 0;
        for (var i = 0; i < chunk.Length; i++)
        {
            if (chunk[i] != (byte)'\n')
                continue;
            _partial.AddRange(new ArraySegment<byte>(chunk, start, i - start));
            start = i + 1;
            var line = Encoding.UTF8.GetString([.. _partial]).Trim();
            _partial.Clear();
            LinesRead++;
            if (line.Length == 0)
                continue;
            if (TryParse(line) is { } e)
                result.Add((LinesRead, e, line));
        }
        _partial.AddRange(new ArraySegment<byte>(chunk, start, chunk.Length - start));
        return result;
    }

    public static IReadOnlyList<RunEvent> ReadAll(string path) =>
        new EventFileReader(path).ReadNew().Select(x => x.Event).ToList();

    private static RunEvent? TryParse(string line)
    {
        try
        {
            var e = JsonSerializer.Deserialize<RunEvent>(line, EventJson.Options);
            return e is { Type.Length: > 0 } ? e : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Lists runs in the state directory and tells live runs from dead ones.</summary>
public sealed class RunStore(string stateDir)
{
    public string Root { get; } = stateDir;

    public sealed record RunInfo(
        string RunId,
        string Repo,
        string RepoName,
        string? Commit,
        DateTimeOffset StartedAt,
        DateTimeOffset? FinishedAt,
        string State,
        int ShardsTotal,
        int ShardsPassed,
        int ShardsFailed,
        int ShardsRunning);

    public RunMeta? ReadMeta(string runId)
    {
        if (!StateDir.IsValidRunId(runId))
            return null;
        var path = Path.Combine(StateDir.RunDir(Root, runId), StateDir.MetaFile);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<RunMeta>(File.ReadAllText(path), EventJson.Options) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    public string EventsPath(string runId) => Path.Combine(StateDir.RunDir(Root, runId), StateDir.EventsFile);

    /// <summary>The meta state, with <c>running</c> turned into <c>interrupted</c> when the flock process is gone.</summary>
    public static string EffectiveState(RunMeta meta) =>
        meta.State == RunStates.Running && !IsAlive(meta.Pid, meta.StartedAt) ? RunStates.Interrupted : meta.State;

    /// <summary>Active runs (newest first) and the <paramref name="recent"/> newest of the rest.</summary>
    public (IReadOnlyList<RunInfo> Active, IReadOnlyList<RunInfo> Recent) List(int recent = 20)
    {
        var dir = Path.Combine(Root, "runs");
        if (!Directory.Exists(dir))
            return ([], []);

        var metas = Directory.EnumerateDirectories(dir)
            .Select(d => ReadMeta(Path.GetFileName(d)))
            .OfType<RunMeta>()
            .OrderByDescending(m => m.StartedAt)
            .ToList();

        var active = new List<RunInfo>();
        var rest = new List<RunInfo>();
        foreach (var m in metas)
        {
            var state = EffectiveState(m);
            if (state == RunStates.Running)
                active.Add(Info(m, state));
            else if (rest.Count < recent)
                rest.Add(Info(m, state));
        }
        return (active, rest);
    }

    // flock ui asks for the list every few seconds: a run whose events.jsonl did not change is not read again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, RunMeta Meta, string State, RunInfo Info)> _infos =
        new(StringComparer.Ordinal);

    private RunInfo Info(RunMeta m, string state)
    {
        var file = new FileInfo(EventsPath(m.RunId));
        var (length, written) = file.Exists ? (file.Length, file.LastWriteTimeUtc) : (0L, DateTime.MinValue);
        if (_infos.TryGetValue(m.RunId, out var hit) && hit.Length == length && hit.Written == written && hit.Meta == m && hit.State == state)
            return hit.Info;
        var info = ReadInfo(m, state);
        _infos[m.RunId] = (length, written, m, state, info);
        return info;
    }

    private RunInfo ReadInfo(RunMeta m, string state)
    {
        var events = EventFileReader.ReadAll(EventsPath(m.RunId));
        var total = events.FirstOrDefault(e => e.Type == EventTypes.RunStarted)?.Shards?.Count ?? 0;
        var final = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            if (e.Shard is null)
                continue;
            if (e.Type == EventTypes.ShardStarted)
                final[e.Shard] = "running";
            else if (e.Type is EventTypes.ShardFinished or EventTypes.ShardTimedOut)
                final[e.Shard] = e.Outcome is "passed" or "cancelled" ? e.Outcome : "failed";
            else if (e.Type == EventTypes.ShardRetried)
                final[e.Shard] = "queued";
        }
        return new RunInfo(m.RunId, m.Repo, m.RepoName, m.Commit, m.StartedAt, m.FinishedAt, state, total,
            final.Values.Count(v => v == "passed"), final.Values.Count(v => v == "failed"), final.Values.Count(v => v == "running"));
    }

    private static bool IsAlive(int pid, DateTimeOffset startedAt)
    {
        if (pid == Environment.ProcessId)
            return true;
        try
        {
            using var p = Process.GetProcessById(pid);
            // Guard against pid reuse: the flock process must have started before it wrote meta.json.
            return !p.HasExited && p.StartTime <= startedAt.LocalDateTime.AddSeconds(5);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
