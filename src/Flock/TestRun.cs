using System.Diagnostics;
using System.Text.Json;

namespace Flock;

public sealed record TestRunOptions(
    string PlanPath,
    bool Json,
    IReadOnlyList<string>? Hosts,
    bool IncludeBusy,
    string? HostsConfigPath = null,
    string? LocalFlockHome = null);

/// <summary>Everything a host needs to know about the current run.</summary>
public sealed record RunContext(
    string RunId,
    TestPlan Plan,
    string RepoRoot,
    string Commit,
    string LocalRunDir,
    string? BaseRunsettings);

public static class ExitCodes
{
    public const int Passed = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int Cancelled = 130;
}

/// <summary>Host-side work for one run: worktree lock, push, checkout, build, and shard attempts.</summary>
public sealed class RemoteHostExecutor(Remote remote, RunContext run, Action<string> log) : IHostExecutor, IAsyncDisposable
{
    public const int WorktreePoolSize = 2;

    private WorktreeLease? _lease;
    private bool _refPushed;

    public string Name => remote.Name;
    public int Slots => remote.Host.Slots;

    private string Repo => run.Plan.RepoName;
    private string WorkDir => $"{Repo}/wt-{_lease!.Index}";

    public async Task<bool> PrepareAsync(CancellationToken ct)
    {
        var mirror = await remote.EnsureMirrorAsync(Repo, ct);
        if (!mirror.Ok)
            throw new InvalidOperationException($"could not create the mirror: {mirror.ErrorText}");

        _lease = await remote.AcquireWorktreeAsync(Repo, WorktreePoolSize, ct);
        if (_lease is null)
        {
            log($"[{Name}] no free worktree (all {WorktreePoolSize} locked by other runs); sitting this run out");
            return false;
        }
        log($"[{Name}] locked wt-{_lease.Index}");

        _refPushed = true; // set first: a push that dies halfway may still have created the ref
        var push = await remote.PushAsync(run.RepoRoot, Repo, run.Commit, run.RunId, ct);
        if (!push.Ok)
            throw new InvalidOperationException($"git push failed: {push.ErrorText}");

        var checkout = await remote.CheckoutAsync(Repo, _lease.Index, run.Commit, ct);
        if (!checkout.Ok)
            throw new InvalidOperationException($"checkout failed: {checkout.ErrorText}");

        var projects = run.Plan.Shards.Select(s => s.Project).Distinct(StringComparer.Ordinal).ToList();
        for (var i = 0; i < projects.Count; i++)
        {
            var sw = Stopwatch.StartNew();
            log($"[{Name}] building {projects[i]}");
            var build = await remote.RunJobAsync(run.RunId, $"{Name}.build-{i}", WorkDir,
                ["dotnet", "build", projects[i], "-c", "Release"], files: null, ct);
            if (build.ExitCode != 0)
                throw new InvalidOperationException($"build of {projects[i]} failed (exit {build.ExitCode}):\n{Tail(build.OutputTail, 25)}");
            log($"[{Name}] built {projects[i]} ({sw.Elapsed.TotalSeconds:0} s)");
        }
        return true;
    }

    public async Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct)
    {
        if (_lease is null)
            throw new InvalidOperationException("host is not prepared");

        var job = $"{Name}.{shard.Id}.a{attempt}";
        var trx = attempt == 1 ? $"{shard.Id}.trx" : $"{shard.Id}.attempt{attempt}.trx";
        var (command, files) = ShardCommand(shard, job, trx, run.Plan.Runsettings, run.BaseRunsettings);

        var result = await remote.RunJobAsync(run.RunId, job, WorkDir, command, files, ct);

        var localTrx = Path.Combine(run.LocalRunDir, Name, trx);
        var fetched = await remote.FetchAsync(run.RunId, trx, localTrx, ct);
        return new ShardExecution(result.ExitCode, fetched ? localTrx : null, result.ExitCode == 0 ? null : result.OutputTail);
    }

    /// <summary>
    /// The <c>dotnet test</c> invocation for one attempt. The filter travels in a generated runsettings file
    /// (<c>RunConfiguration/TestCaseFilter</c>), never on the command line, because it can exceed the kernel's
    /// per-argument limit.
    /// </summary>
    public static (IReadOnlyList<string> Command, IReadOnlyDictionary<string, string>? Files) ShardCommand(
        Shard shard, string job, string trxFileName, string? planRunsettings, string? baseRunsettings)
    {
        List<string> cmd = ["dotnet", "test", shard.Project, "--no-build", "-c", "Release"];
        Dictionary<string, string>? files = null;
        if (shard.Filter is not null)
        {
            var name = $"{job}.runsettings";
            files = new Dictionary<string, string> { [name] = RunSettings.WithFilter(baseRunsettings, shard.Filter) };
            cmd.AddRange(["-s", $"{Remote.RunDirToken}/{name}"]);
        }
        else if (planRunsettings is not null)
        {
            cmd.AddRange(["-s", planRunsettings]);
        }

        cmd.AddRange(["--logger", $"trx;LogFileName={trxFileName}", "--results-directory", Remote.RunDirToken]);
        return (cmd, files);
    }

    /// <summary>Deletes the hidden ref and releases the worktree lock. Safe to call on cancel and more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_refPushed)
            {
                _refPushed = false;
                if (!await remote.DeleteRefAsync(Repo, run.RunId))
                    log($"[{Name}] warning: could not delete refs/flock/{run.RunId}");
            }
        }
        finally
        {
            if (_lease is not null)
            {
                await _lease.DisposeAsync();
                _lease = null;
            }
        }
    }

    private static string Tail(string text, int lines) => string.Join('\n', text.Split('\n').TakeLast(lines));
}

public static class TestCommand
{
    public static async Task<int> RunAsync(TestRunOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        void Log(string m) => log.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");

        TestPlan plan;
        IReadOnlyList<HostConfig> hosts;
        try
        {
            plan = PlanParser.Load(o.PlanPath);
            hosts = Hosts.Select(Hosts.Load(o.HostsConfigPath), o.Hosts);
        }
        catch (Exception ex) when (ex is PlanException or HostsConfigException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }

        var started = Stopwatch.StartNew();
        string repoRoot;
        try
        {
            repoRoot = await Git.TopLevelAsync(Environment.CurrentDirectory, ct);
        }
        catch (GitException)
        {
            log.WriteLine("flock: not inside a git repository");
            return ExitCodes.Usage;
        }

        var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var flockDir = Path.Combine(repoRoot, ".flock");
        var localRunDir = Path.Combine(flockDir, "runs", runId);
        Directory.CreateDirectory(localRunDir);
        // Keep results out of `git status` and out of the next snapshot, whatever the repo's .gitignore says.
        var selfIgnore = Path.Combine(flockDir, ".gitignore");
        if (!File.Exists(selfIgnore))
            await File.WriteAllTextAsync(selfIgnore, "*\n", ct);

        SnapshotResult snapshot;
        string? baseRunsettings = null;
        try
        {
            snapshot = await Snapshot.CreateAsync(repoRoot, ct);
            Log($"snapshot {snapshot.Commit[..12]} (run {runId})");
            if (plan.Runsettings is not null)
            {
                try { baseRunsettings = await Git.RunAsync(repoRoot, ["show", $"{snapshot.Commit}:{plan.Runsettings}"], ct); }
                catch (GitException) { throw new PlanException($"runsettings '{plan.Runsettings}' is not in the working tree"); }
            }
        }
        catch (Exception ex) when (ex is GitException or PlanException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }

        var run = new RunContext(runId, plan, repoRoot, snapshot.Commit, localRunDir, baseRunsettings);

        // Probe: reachable and not busy. The local host always joins.
        var hostSummaries = new List<HostSummary>();
        var probes = await Task.WhenAll(hosts.Select(async h =>
        {
            var remote = new Remote(h, h.IsLocal ? o.LocalFlockHome : null);
            if (h.IsLocal)
                return (remote, joined: true, reason: (string?)null);
            var load = await remote.ProbeAsync(ct);
            if (load is null)
                return (remote, joined: false, reason: "unreachable");
            var busy = load.LoadAvg1 >= 0.75 * load.Cpus;
            var desc = $"load {load.LoadAvg1:0.00} on {load.Cpus} cpus";
            if (busy && !o.IncludeBusy)
                return (remote, joined: false, reason: $"busy ({desc})");
            return (remote, joined: true, reason: desc);
        }));
        if (ct.IsCancellationRequested)
            return ExitCodes.Cancelled;

        foreach (var p in probes)
        {
            Log($"[{p.remote.Name}] {(p.joined ? "joins" : "skipped")}{(p.reason is null ? "" : $": {p.reason}")}");
            if (!p.joined)
                hostSummaries.Add(new HostSummary(p.remote.Name, "skipped", p.reason));
        }

        var executors = probes.Where(p => p.joined).Select(p => new RemoteHostExecutor(p.remote, run, Log)).ToList();
        if (executors.Count == 0)
        {
            log.WriteLine("flock: no host can take part in this run");
            return ExitCodes.Failed;
        }

        ScheduleResult schedule;
        try
        {
            var scheduler = new Scheduler(executors, new SchedulerOptions(), Log);
            schedule = await scheduler.RunAsync(plan.Shards, ct);
        }
        finally
        {
            if (ct.IsCancellationRequested)
                Log("cancelled; killing remote work, deleting refs and releasing worktree locks");
            await Task.WhenAll(executors.Select(e => e.DisposeAsync().AsTask()));
        }

        foreach (var h in schedule.Hosts)
            hostSummaries.Add(new HostSummary(h.Name, h.Prepared ? "ran" : "dropped", h.Error));
        if (schedule.Hosts.All(h => !h.Prepared) && !schedule.Cancelled)
            Log("every host failed to prepare");

        var summary = Results.Summarize(runId, snapshot.Commit, plan.Shards, schedule, started.Elapsed, localRunDir, hostSummaries);
        var timings = Results.ClassTimingsFrom(plan.Shards, schedule);
        await File.WriteAllTextAsync(Path.Combine(localRunDir, "class-timings.json"),
            JsonSerializer.Serialize(timings, Results.Json), CancellationToken.None);

        if (o.Json)
        {
            var json = JsonSerializer.Serialize(summary, Results.Json);
            await File.WriteAllTextAsync(Path.Combine(localRunDir, "summary.json"), json, CancellationToken.None);
            await stdout.WriteLineAsync(json);
        }
        else
        {
            Results.PrintTable(summary, stdout);
        }

        return schedule.Cancelled ? ExitCodes.Cancelled : summary.ExitCode;
    }
}
