using System.Diagnostics;
using System.Text.Json;

namespace Flock;

/// <summary>Where <c>flock test</c> runs: <see cref="Auto"/> picks the fleet when agents are online, else SSH hosts, else this machine.</summary>
public enum RunMode { Auto, Fleet, Ssh, Local }

public sealed record TestRunOptions(
    string? PlanPath,
    bool Json,
    IReadOnlyList<string>? Hosts,
    bool IncludeBusy,
    string? HostsConfigPath = null,
    string? LocalFlockHome = null,
    string? StateDir = null,
    RunMode Mode = RunMode.Auto,
    string? FleetFile = null,
    int AgentWaitSeconds = 120,
    IReadOnlyList<string>? Frameworks = null,
    bool NoRetry = false)
{
    /// <summary>How the run's shards are attempted; the repository's <c>"retry": false</c> counts like <see cref="NoRetry"/>.</summary>
    public SchedulerOptions Scheduling(RepoSettings settings)
    {
        var options = NoRetry || settings.Retry == false ? new SchedulerOptions { MaxAttempts = 1 } : new SchedulerOptions();
        return settings.ShardTimeoutMinutes is { } minutes ? options with { ShardTimeout = TimeSpan.FromMinutes(minutes) } : options;
    }
}

public static class ExitCodes
{
    public const int Passed = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int Cancelled = 130;
}

public static class TestCommand
{
    public static async Task<int> RunAsync(TestRunOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        var quiet = Stopwatch.StartNew();
        void Log(string m)
        {
            log.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
            quiet.Restart();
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

        var flockDir = Path.Combine(repoRoot, ".flock");
        // Only runs of everything compare with each other.
        var wholeSuite = o.PlanPath is null && o.Frameworks is not { Count: > 0 } && o.Hosts is not { Count: > 0 };
        RunMode mode;
        TestPlan? plan = null;
        IReadOnlyList<HostConfig> hosts = [];
        Fleet.FleetConfig? fleet = null;
        Fleet.FleetTls? fleetTls = null;
        int slots;
        try
        {
            if (o.PlanPath is not null)
                plan = PlanParser.Load(o.PlanPath);
            (mode, var machines) = await ModeSelection.ResolveAsync(o, Log, ct, wholeSuite ? TimingStore.Load(flockDir) : null);
            if (mode == RunMode.Fleet)
            {
                if (o.IncludeBusy)
                    Log("note: --include-busy is for SSH hosts; the fleet places shards by load itself");
                fleet = Fleet.FleetConfig.Load(o.FleetFile);
                fleetTls = Fleet.FleetTls.Load(fleet.TlsDir);
                slots = ModeSelection.FleetSlots(o.FleetFile, o.Hosts is { Count: > 0 } named ? named.ToList() : machines);
            }
            else
            {
                hosts = mode == RunMode.Local && !File.Exists(o.HostsConfigPath ?? Hosts.DefaultPath)
                    ? Hosts.Select([Hosts.ImplicitLocal()], o.Hosts)
                    : Hosts.Select(Hosts.Load(o.HostsConfigPath), o.Hosts);
                if (mode == RunMode.Local)
                    hosts = hosts.Where(h => h.IsLocal).DefaultIfEmpty(Hosts.ImplicitLocal()).ToList();
                slots = hosts.Sum(h => h.Slots);
            }
        }
        catch (Exception ex) when (ex is PlanException or HostsConfigException or Fleet.FleetConfigException or Fleet.FleetCertException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }

        var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var localRunDir = Path.Combine(flockDir, "runs", runId);
        Directory.CreateDirectory(localRunDir);
        _ = Task.Run(() => Fleet.Housekeeping.DropOldTrx(Path.Combine(flockDir, "runs"), DateTime.UtcNow), CancellationToken.None);
        // Keep results out of `git status` and out of the next snapshot, whatever the repo's .gitignore says.
        var selfIgnore = Path.Combine(flockDir, ".gitignore");
        if (!File.Exists(selfIgnore))
            await File.WriteAllTextAsync(selfIgnore, "*\n", ct);

        var repository = Git.RepositoryAsync(repoRoot, ct); // takes a moment with a long history, so next to the rest
        SnapshotResult snapshot;
        SchedulerOptions scheduling;
        string? baseRunsettings = null;
        try
        {
            scheduling = o.Scheduling(RepoSettingsFile.Load(repoRoot));
            snapshot = await Snapshot.CreateAsync(repoRoot, ct);
            Log($"snapshot {snapshot.Commit[..12]} (run {runId})");
            if (await Retry.StopsEarlyAsync(repoRoot, snapshot.Commit, ct))
                scheduling = scheduling with { RetryFailedTestsOnly = false };
            if (snapshot.LeftOut.Count > 0)
                Log($"  git repositories inside this one that are no submodules, and that no solution or project here names, stay out: {string.Join(", ", snapshot.LeftOut.Take(3))}" +
                    (snapshot.LeftOut.Count > 3 ? $" and {snapshot.LeftOut.Count - 3} more" : ""));
            if (plan is null)
            {
                var auto = await AutoPlan.CreateAsync(repoRoot, snapshot.Commit, Log, ct, o.Frameworks, slots);
                plan = auto.Plan;
                Log($"plan: {Scheduler.Plural(plan.Shards.Count, "shard")} from {Scheduler.Plural(plan.Shards.Select(x => x.Project).Distinct().Count(), "test project")}" +
                    (File.Exists(Path.Combine(repoRoot, RepoSettings.FileName)) ? $" ({RepoSettings.FileName})" : ""));
                foreach (var note in auto.Notes)
                    Log($"  {note}");
            }
            if (plan.Runsettings is not null)
            {
                try { baseRunsettings = await Git.RunAsync(repoRoot, ["cat-file", "blob", $"{snapshot.Commit}:{plan.Runsettings}"], ct); }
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

        // The plan the run used, next to its results; fleet agents read it from here too.
        var planPath = Path.Combine(localRunDir, "plan.json");
        if (o.PlanPath is not null)
            File.Copy(o.PlanPath, planPath, overwrite: true);
        else
            await File.WriteAllTextAsync(planPath, PlanParser.Serialize(plan), ct);

        string? envKey = null, envKeyError = null;
        if (plan.Environment is { } environment)
        {
            try
            {
                envKey = await EnvKey.ComputeAsync(repoRoot, snapshot.Commit, environment.AppHost, ct);
                Log($"environment {environment.AppHost}: envKey {envKey}");
            }
            catch (Exception ex) when (ex is GitException or PlanException)
            {
                envKeyError = ex.Message;
                Log($"warning: no warm environment for this run: {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                return ExitCodes.Cancelled;
            }
        }

        var run = new RunContext(runId, plan, repoRoot, snapshot.Commit, localRunDir, baseRunsettings, envKey, envKeyError, await repository);

        // The event log is written for every run, UI or not; nothing below depends on a UI process.
        using var events = RunEventLog.Create(o.StateDir ?? StateDir.Default, runId, repoRoot, plan.RepoName, Log);
        events.Append(new RunEvent
        {
            Type = EventTypes.RunStarted,
            RunId = runId,
            Repo = repoRoot,
            RepoName = plan.RepoName,
            Commit = snapshot.Commit,
            PlanFile = Path.GetFullPath(o.PlanPath ?? planPath),
            ResultsDir = localRunDir,
            Hosts = hosts.Select(h => new RunHostInfo(h.Name, h.Ssh, h.Slots)).ToList(),
            Shards = plan.Shards.Select(s => new RunShardInfo(s.Id, s.Project, s.EstimatedSeconds, s.Framework)).ToList(),
            EnvKey = envKey,
            Mode = fleet is null ? null : "fleet",
        });
        Log($"live view: {UiCommand.RunUrl(runId)} (while `flock ui` runs)");

        // After 60 s without a line: where the run stands, so a long shard does not look like a hang.
        var progress = new RunProgress(plan.Shards.Count);
        TimeSpan? firstShard = null;
        events.Observer = e =>
        {
            if (e.Type == EventTypes.ShardStarted)
                firstShard ??= started.Elapsed;
            progress.Observe(e);
        };
        using var progressStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, RunProgress.QuietFor.TotalSeconds)), progressStop.Token);
                    if (quiet.Elapsed > RunProgress.QuietFor)
                        Log(progress.Line(started.Elapsed));
                }
            }
            catch (Exception) { /* the progress line must never cost the run its bookkeeping */ }
        }, CancellationToken.None);

        var exitCode = ExitCodes.Failed;
        RunSummary? summary = null;
        try
        {
            exitCode = await RunScheduledAsync();
            return exitCode;
        }
        finally
        {
            await progressStop.CancelAsync();
            await progressLoop;
            var state = exitCode switch
            {
                ExitCodes.Passed => RunStates.Passed,
                ExitCodes.Cancelled => RunStates.Cancelled,
                _ => ct.IsCancellationRequested ? RunStates.Cancelled : RunStates.Failed,
            };
            events.Append(new RunEvent
            {
                Type = EventTypes.RunFinished,
                Outcome = state,
                ExitCode = exitCode,
                DurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
                Passed = summary?.Shards.Sum(x => x.Passed),
                Failed = summary?.Shards.Sum(x => x.Failed),
                Skipped = summary?.Shards.Sum(x => x.Skipped),
            });
            events.Finish(state);
        }

        async Task<int> RunScheduledAsync()
        {
            if (fleet is not null)
            {
                await Fleet.FleetUpdate.BeforeRunAsync(fleet, fleetTls!, o.FleetFile, Log, ct);
                var r = await Fleet.FleetRun.ExecuteAsync(run, File.ReadAllText(planPath), events, fleet, fleetTls!, o, scheduling, Log, ct);
                if (r.Schedule is null)
                    return r.ErrorExit ?? ExitCodes.Failed;
                return await SummarizeAsync(r.Schedule, r.Hosts);
            }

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
                if (hosts.Count > 1 || !p.remote.Host.IsLocal)
                    Log($"[{p.remote.Name}] {(p.joined ? "joins" : "skipped")}{(p.reason is null ? "" : $": {p.reason}")}");
                events.Append(p.joined
                    ? new RunEvent { Type = EventTypes.HostJoined, Host = p.remote.Name, Slots = p.remote.Host.Slots, Reason = p.reason }
                    : new RunEvent { Type = EventTypes.HostSkipped, Host = p.remote.Name, Reason = p.reason });
                if (!p.joined)
                    hostSummaries.Add(new HostSummary(p.remote.Name, "skipped", p.reason));
            }

            var executors = probes.Where(p => p.joined).Select(p => new RemoteHostExecutor(p.remote, run, Log, events)).ToList();
            if (executors.Count == 0)
            {
                log.WriteLine("flock: no machine can take part in this run");
                return ExitCodes.Failed;
            }

            ScheduleResult schedule;
            try
            {
                var scheduler = new Scheduler(executors, scheduling, Log, new RunRecorder(events));
                schedule = await scheduler.RunAsync(plan.Shards, ct);
            }
            finally
            {
                if (ct.IsCancellationRequested)
                    Log("cancelled; stopping the tests and cleaning up");
                await Task.WhenAll(executors.Select(e => e.DisposeAsync().AsTask()));
            }

            foreach (var h in schedule.Hosts)
                hostSummaries.Add(new HostSummary(h.Name, !h.Prepared ? "dropped" : h.Error is null ? "ran" : "lost", h.Error));
            return await SummarizeAsync(schedule, hostSummaries);
        }

        async Task<int> SummarizeAsync(ScheduleResult schedule, List<HostSummary> hostSummaries)
        {
            if (schedule.Hosts.All(h => !h.Prepared) && !schedule.Cancelled)
                Log(schedule.Hosts.Count == 1 ? "nothing ran" : "no machine could prepare the run, so nothing ran");

            string? hint = null;
            summary = Results.Summarize(runId, snapshot.Commit, plan.Shards, schedule, started.Elapsed, localRunDir, hostSummaries);
            var timings = Results.ClassTimingsFrom(plan.Shards, schedule);
            await File.WriteAllTextAsync(Path.Combine(localRunDir, "class-timings.json"),
                JsonSerializer.Serialize(timings, Results.Json), CancellationToken.None);
            try
            {
                // What the next plan is made from (flock test without --plan).
                var store = TimingStore.Load(flockDir);
                store.Record(plan.Shards, schedule, timings, wholeProjects: o.PlanPath is null, slots);
                if (wholeSuite && summary.Success && firstShard is { } prepared)
                {
                    var name = mode switch { RunMode.Fleet => "fleet", RunMode.Ssh => "ssh", _ => TimingStore.Local };
                    store.RecordRun(name, summary.DurationSeconds, prepared.TotalSeconds, [.. schedule.Attempts.Select(a => a.Host).Distinct(StringComparer.Ordinal)],
                        summary.Shards.Sum(s => s.Passed + s.Failed + s.Skipped), ModeSelection.Configured(name, o.HostsConfigPath, o.FleetFile));
                    if (o.Mode == RunMode.Auto && store.SecondsIn(TimingStore.Local) is null && store.SecondsIn(name) is { } there &&
                        store.EstimateHere(plan.Shards, Hosts.ImplicitLocal().Slots) is { } here && here <= 1.05 * there)
                        hint = $"hint: this machine alone may be as quick, about {here:0} s. flock test --local tries it; once it has, flock test picks the quicker one by itself";
                }
                store.Save(flockDir);
            }
            catch (IOException ex)
            {
                Log($"warning: could not update {Path.Combine(flockDir, TimingStore.FileName)}: {ex.Message}");
            }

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
            if (hint is not null)
                (o.Json ? log : stdout).WriteLine(hint);

            // Every shard as planned would be the same as flock test again (nothing built, say).
            if (!summary.Success && !schedule.Cancelled && Results.RerunPlan(plan, schedule, scheduling.RetryFailedTestsOnly) is { } rerun && !rerun.Shards.SequenceEqual(plan.Shards))
            {
                var rerunPath = Path.Combine(localRunDir, "rerun.json");
                await File.WriteAllTextAsync(rerunPath, PlanParser.Serialize(rerun), CancellationToken.None);
                var whole = rerun.Shards.Count(x => plan.Shards.Any(s => s.Id == x.Id)); // its failed tests alone get an id of their own
                var tests = summary.FailedTests.Select(t => t.FullName).Distinct().Count();
                (o.Json ? log : stdout).WriteLine(
                    $"next: flock test --plan {Path.GetRelativePath(Environment.CurrentDirectory, rerunPath)}   " +
                    $"(runs again only {string.Join(" and ", new[] { tests > 0 ? Scheduler.Plural(tests, "failed test") : null, whole > 0 ? Scheduler.Plural(whole, "unfinished shard") : null }.OfType<string>())})");
            }

            return schedule.Cancelled ? ExitCodes.Cancelled : summary.ExitCode;
        }
    }
}
