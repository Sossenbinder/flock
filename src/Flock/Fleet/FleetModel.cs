namespace Flock.Fleet;

/// <summary>
/// Wire and storage types of fleet mode (docs/architecture.md). Records with <c>[GenerateSerializer]</c> get Orleans' version
/// tolerant serializer: their primary-constructor members carry implicit field ids in declaration order, so new
/// members may only be appended. Bump <see cref="FleetProtocol.Version"/> for anything incompatible.
/// </summary>
public static class FleetProtocol
{
    /// <summary>Agents refuse runs whose client speaks another protocol version (shown as <c>hostSkipped</c>).</summary>
#if FLEET_PROTOCOL_NEXT
    // Only for the sandbox's version-skew scenario: dotnet publish -p:FleetProtocolNext=true.
    public const int Version = 7;
#else
    // 2: shards carry required tools; Join reports what a machine lacks.
    // 3: run and fleet grains carry a placement filter on silo metadata (transient machines); an older silo has neither.
    // 4: a run may push its code over SSH (RunSpec.Push): the agent then waits for the pushed ref instead of fetching.
    // 5: code travels through the machines' content grains (RunSpec.ManifestId), not git.
    // 6: NUnit is asked for classes by exact name (FleetShard.ByClass). An older agent would select others, so that together they leave tests out.
    public const int Version = 6;
#endif

    /// <summary>
    /// The first 12 hex digits of the running Flock.dll's SHA-256: two builds of one version differ here, so a client
    /// can tell an agent that runs another build (and bring it up to date, <see cref="FleetUpdate"/>).
    /// </summary>
    public static string FlockBuild => _build.Value;

    private static readonly Lazy<string> _build = new(() =>
    {
        try
        {
            using var f = File.OpenRead(typeof(FleetProtocol).Assembly.Location is { Length: > 0 } l ? l : Path.Combine(AppContext.BaseDirectory, "Flock.dll"));
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(f))[..12];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "?"; }
    });

    /// <summary>The flock build, as reported by agents and clients.</summary>
    public static string FlockVersion { get; } =
        typeof(FleetProtocol).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? "?";
}

/// <summary>One warm environment on a machine, as its agent last saw it.</summary>
[GenerateSerializer, Immutable]
public sealed record WarmEnvInfo(string Repo, string EnvKey, bool Alive, bool Ready, string? DashboardUrl);

/// <summary>What an agent publishes about its machine every few seconds.</summary>
/// <param name="CpuLoad">CPU in use over the last seconds, 0..1 of the machine's (or container's) CPU quota.</param>
/// <param name="Draining"><c>flock fleet drain</c> is on (no new shards): from the agent what it remembers, from the machine's grain what counts.</param>
[GenerateSerializer, Immutable]
public sealed record MachineStatus(
    string Name,
    string Silo,
    string Version,
    int Protocol,
    double Cpus,
    double CpuLoad,
    long MemoryTotalMb,
    long MemoryAvailableMb,
    int Slots,
    int BusySlots,
    bool Docker,
    string? Dotnet,
    WarmEnvInfo[] Environments,
    string[] Runs,
    DateTimeOffset At,
    string[]? Tools = null,
    string[]? MissingTools = null,
    bool Transient = false,
    string? Build = null,
    string? FlockHome = null,
    bool Draining = false);

/// <summary>A machine as the fleet sees it: its last status and whether its silo is still a cluster member.</summary>
[GenerateSerializer, Immutable]
public sealed record MachineView(MachineStatus Status, bool Online);

/// <summary>One shard of the plan, as the run grain keeps it.</summary>
[GenerateSerializer, Immutable]
public sealed record FleetShard(string Id, string Project, string? Filter, double? EstimatedSeconds, string[]? Requires = null, string? Framework = null, bool ByClass = false)
{
    public Shard ToShard() => new(Id, Project, Filter, EstimatedSeconds, Requires, Framework, ByClass: ByClass);

    public static FleetShard From(Shard s) => new(s.Id, s.Project, s.Filter, s.EstimatedSeconds, s.Requires?.ToArray(), s.Framework, s.ByClass);
}

/// <summary>Everything an agent needs to take part in a run. Sent once by the client to <see cref="IRunGrain.Start"/>.</summary>
/// <param name="PlanJson">The plan file as the client read it; agents parse it with <see cref="PlanParser"/>.</param>
/// <param name="GitUrl">Unused since protocol 5 (was where agents fetched the snapshot); kept for the field layout.</param>
/// <param name="ResultsUrl">Unused since protocol 5 (was where agents sent results); kept for the field layout.</param>
/// <param name="Machines">Only these machines may join (<c>--host</c>); null: any.</param>
/// <param name="Push">Unused since protocol 5; kept for the field layout.</param>
/// <param name="ManifestId">The snapshot's <see cref="Manifest"/>, as a blob the client sends each machine's
/// <see cref="IContentGrain"/> (protocol 5).</param>
/// <param name="Repository">See <see cref="Git.RepositoryAsync"/>.</param>
[GenerateSerializer, Immutable]
public sealed record RunSpec(
    string RunId,
    string RepoName,
    string Commit,
    string PlanJson,
    string? BaseRunsettings,
    string? EnvKey,
    string? EnvKeyError,
    string GitUrl,
    string ResultsUrl,
    string ClientVersion,
    int Protocol,
    double ShardTimeoutSeconds,
    int MaxAttempts,
    bool RetryFailedTestsOnly,
    string[]? Machines,
    bool Push = false,
    string? ManifestId = null,
    string? Repository = null);

/// <summary>A shard attempt handed to an agent. <see cref="Tests"/>: a partial retry's tests; null runs the whole shard.</summary>
[GenerateSerializer, Immutable]
public sealed record ShardLease(string LeaseId, FleetShard Shard, int Attempt, string[]? Tests, int Slot);

/// <summary>What an agent reports when an attempt ends.</summary>
/// <param name="Outcome"><c>passed</c>, <c>failed</c>, <c>timedOut</c> or <c>cancelled</c>.</param>
/// <param name="TrxFile">The TRX file's name; null when there is none.</param>
/// <param name="FailedTests">The failed tests' fully qualified names when a partial retry is possible (<see cref="Retry.FailedTests"/>).</param>
/// <param name="TrxId">The TRX file's id in the agent's content store, where the client reads it from (protocol 5).</param>
/// <param name="CannotRunHere">Nothing ran: this machine lacks what the shard needs (<see cref="ShardExecution.CannotRunHere"/>).</param>
[GenerateSerializer, Immutable]
public sealed record AttemptReport(string Outcome, double DurationSeconds, int? ExitCode, string? TrxFile, string? Output, string[]? FailedTests,
    string? TrxId = null, bool CannotRunHere = false);

/// <summary>One finished attempt, as recorded by the run.</summary>
[GenerateSerializer, Immutable]
public sealed record AttemptRecord(
    string ShardId,
    string Machine,
    int Attempt,
    string Outcome,
    double DurationSeconds,
    int? ExitCode,
    string? TrxFile,
    string? Output,
    string[]? RetriedTests,
    int Slot,
    string? TrxId = null);

public static class Outcomes
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string TimedOut = "timedOut";
    public const string HostLost = "hostLost";
    public const string Cancelled = "cancelled";

    public static AttemptOutcome ToAttemptOutcome(string outcome) => outcome switch
    {
        Passed => AttemptOutcome.Passed,
        Failed => AttemptOutcome.Failed,
        TimedOut => AttemptOutcome.TimedOut,
        HostLost => AttemptOutcome.HostLost,
        _ => AttemptOutcome.Cancelled,
    };
}

public enum FleetEventKind
{
    /// <summary>A <see cref="RunEvent"/> as JSON (host, build and environment events from agents, and the run's own).</summary>
    Raw,
    Queued,
    Started,
    Finished,
}

/// <summary>
/// One entry of a run's event stream. The client turns <see cref="FleetEventKind.Queued"/>, <c>Started</c> and
/// <c>Finished</c> into the same <see cref="RunRecorder"/> calls the SSH scheduler makes, so events.jsonl looks the
/// same in both modes; <c>Raw</c> entries are written as they are.
/// </summary>
[GenerateSerializer, Immutable]
public sealed record FleetEvent(
    long Seq,
    FleetEventKind Kind,
    string? Json = null,
    string? ShardId = null,
    int Attempt = 0,
    string? Machine = null,
    int Slot = 0,
    AttemptRecord? Finished = null,
    int? RetryAttempt = null,
    string[]? RetryTests = null);

/// <summary>A page of a run's events plus where the run stands.</summary>
[GenerateSerializer, Immutable]
/// <param name="Unplaceable">Queued shards that no machine now in the run can take (it lacks a required tool).</param>
/// <param name="Unknown">The store has no such run (any more): it will never be done.</param>
public sealed record EventPage(FleetEvent[] Events, bool Done, int Pending, int Running, int MachinesInRun, int Unplaceable = 0,
    string[]? MissingTools = null, bool Unknown = false);

[GenerateSerializer, Immutable]
public sealed record JoinResult(bool Accepted, string? Reason);

/// <summary>Answer to <see cref="IRunGrain.Take"/>: a lease, or nothing now (<see cref="Done"/> false: ask again later).</summary>
[GenerateSerializer, Immutable]
public sealed record TakeResult(ShardLease? Lease, bool Done);

[GenerateSerializer, Immutable]
public sealed record MachineRunStatus(string Name, bool Prepared, string? Error);

/// <summary>The end state of a run, for the client's summary.</summary>
[GenerateSerializer, Immutable]
public sealed record RunOutcome(AttemptRecord[] Attempts, MachineRunStatus[] Machines, string[] NotRun, bool Cancelled, string? CancelReason);

[GenerateSerializer, Immutable]
public sealed record ActiveRun(string RunId, string RepoName, DateTimeOffset StartedAt);
