using System.Collections.Concurrent;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

/// <summary>
/// The agent's work: publish the machine's status to its <see cref="IMachineGrain"/> every 2 s, find runs in the
/// <see cref="IFleetGrain"/>, join them, prepare (the run's files from the content store, worktree, build, warm environment, all
/// through the same host-side code as SSH mode), and pull shards while it has free slots.
/// </summary>
public sealed partial class AgentWorker(
    IGrainFactory grains,
    ILocalSiloDetails silo,
    AgentOptions options,
    ResourceMonitor monitor,
    ContentStore store,
    ImageShare images,
    ILogger<AgentWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _slots = new(options.Slots, options.Slots);
    private readonly ConcurrentDictionary<string, Task> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _skipUntil = new(StringComparer.Ordinal);
    // Runs this agent left because their coordinator stayed unreachable: it joins them again once they answer.
    private readonly ConcurrentDictionary<string, byte> _orphaned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _joined = new(StringComparer.Ordinal);

    /// <summary>It takes part in no run.</summary>
    public bool Idle => _joined.IsEmpty;
    private readonly ToolCheck _tools = new();
    private int _busy;
    private readonly Queue<DateTimeOffset> _ended = new();

    /// <summary>Attempts that ended in the last 4 s: their CPU is still in the smoothed load.</summary>
    private int RecentlyEnded()
    {
        lock (_ended)
        {
            while (_ended.Count > 0 && SteadyTime.Passed - _ended.Peek() > TimeSpan.FromSeconds(4))
                _ended.Dequeue();
            return _ended.Count;
        }
    }
    private volatile bool _drain;
    private bool _docker;
    private string? _dotnet;
    private WarmEnvInfo[] _envs = [];
    private MachineView[] _fleetView = [];
    private DateTimeOffset _fleetViewAt;

    private string Name => options.Name;
    private string SiloId => silo.SiloAddress.ToParsableString();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await ProbeToolsAsync(ct);
        var sample = monitor.Sample();
        logger.LogInformation("agent {Name} is in the fleet as {Silo}: {Slots} slot(s), {Cpus} CPUs, {Mem} MB, docker {Docker}, dotnet {Dotnet} (resources from {Source})",
            Name, SiloId, options.Slots, sample.Cpus, sample.MemoryTotalMb, _docker ? "yes" : "no", _dotnet ?? "missing", sample.Source);

        var machine = grains.GetGrain<IMachineGrain>(Name);
        var fleet = grains.GetGrain<IFleetGrain>(IFleetGrain.Key);
        var tick = 0;
        string? lastError = null;
        // The drain itself lives in the machine's grain, which goes with this silo: the agent remembers it and says so in every
        // report, so a restart (an update, a reboot) does not put a drained machine back to work.
        var drainFile = Path.Combine(options.FlockHome, "drained");
        _drain = File.Exists(drainFile);
        if (_drain)
            logger.LogInformation("agent {Name}: still drained: no new shards until flock fleet drain {Name} --off", Name, Name);
        while (!ct.IsCancellationRequested)
        {
            sample = monitor.Sample();
            if (tick++ % 15 == 14)
                await ProbeToolsAsync(ct);
            try
            {
                var drain = await machine.Report(Status(sample));
                if (drain != _drain)
                {
                    logger.LogInformation("agent {Name}: {State}", Name, drain ? "draining: no new shards" : "taking shards again");
                    RememberDrain(drainFile, drain);
                }
                _drain = drain;

                // A draining machine finishes what it runs and joins nothing new.
                foreach (var run in _drain ? [] : await fleet.GetActiveRuns())
                {
                    if (_runs.ContainsKey(run.RunId) || (_skipUntil.TryGetValue(run.RunId, out var until) && until > SteadyTime.Passed))
                        continue;
                    _runs[run.RunId] = Task.Run(() => RunAsync(run, ct), CancellationToken.None);
                }
                if (lastError is not null)
                    logger.LogInformation("agent {Name}: reaches the fleet again", Name);
                lastError = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Orleans' messages end in the call's id: the beginning tells one failure from another.
                var error = AgentCommand.FirstLine(ex);
                if (lastError is null || !error.AsSpan().StartsWith(lastError.AsSpan(0, Math.Min(40, lastError.Length)), StringComparison.Ordinal))
                    logger.LogWarning("agent {Name}: cannot reach the fleet: {Error}", Name, error);
                lastError = error;
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; } // the runs below still have to be handed back

            foreach (var (id, task) in _runs)
            {
                if (!task.IsCompleted || !_runs.TryRemove(id, out _))
                    continue;
                if (task.Exception is { } failure)
                    logger.LogError(failure.GetBaseException(), "run {RunId}: the agent's work on it failed", id);
                if (SkipAfterRun(_orphaned.TryRemove(id, out _), SteadyTime.Passed) is { } until)
                    _skipUntil[id] = until;
                else
                    _skipUntil.TryAdd(id, DateTimeOffset.MaxValue);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }
        }

        try { await Task.WhenAll(_runs.Values); }
        catch { /* each run logs its own failure */ }
    }

    private void RememberDrain(string file, bool drain)
    {
        try
        {
            if (drain)
                File.WriteAllText(file, "");
            else
                File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("agent {Name}: a restart will forget that it is {State}: {Error}", Name, drain ? "draining" : "taking shards again", ex.Message);
        }
    }

    private MachineStatus Status(ResourceSample s) => new(
        Name, SiloId, FleetProtocol.FlockVersion, FleetProtocol.Version, s.Cpus, s.CpuLoad, s.MemoryTotalMb, s.MemoryAvailableMb,
        options.Slots, Volatile.Read(ref _busy), _docker, _dotnet, _envs, _joined.Keys.ToArray(), DateTimeOffset.UtcNow,
        _tools.Known.Where(t => t.Value).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray(),
        _tools.Known.Where(t => !t.Value).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray(),
        options.Transient, FleetProtocol.FlockBuild, options.FlockHome, _drain);

    private async Task ProbeToolsAsync(CancellationToken ct)
    {
        try
        {
            var docker = await Cli.Wrap("docker").WithArguments(["version", "--format", "{{.Server.Version}}"])
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            _docker = docker.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _docker = false; }
        try
        {
            var dotnet = options.Dotnet is { } d ? FleetConfig.ExpandHome(d) : "dotnet";
            var r = await Cli.Wrap(dotnet).WithArguments(["--version"]).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            _dotnet = r.ExitCode == 0 ? r.StandardOutput.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _dotnet = null; }
        _envs = WarmEnvScan.Scan(options.FlockHome);
    }

    // ------------------------------------------------------------------ one run

    /// <summary>
    /// When to look at a run again after this agent's work on it ended. Done, drained or failed: never (null: skip
    /// for good). Left because the coordinator was unreachable: soon, so that a run which outlived the outage gets
    /// its machines back instead of waiting on agents that had given it up.
    /// </summary>
    /// <summary>The coordinator has been unreachable for longer than the orphan timeout: leave the run.</summary>
    public static bool OrphanedSince(DateTimeOffset firstFailedCallAt, DateTimeOffset now, TimeSpan orphanTimeout) =>
        now - firstFailedCallAt > orphanTimeout;

    public static DateTimeOffset? SkipAfterRun(bool orphaned, DateTimeOffset now) => orphaned ? now + TimeSpan.FromSeconds(10) : null;

    private void Skip(string runId, TimeSpan? @for) =>
        _skipUntil[runId] = @for is { } t ? SteadyTime.Passed + t : DateTimeOffset.MaxValue;

    private async Task RunAsync(ActiveRun active, CancellationToken ct)
    {
        var run = grains.GetGrain<IRunGrain>(active.RunId);
        RunSpec? spec;
        JoinResult join;
        string[] joinedMissing = [];
        try
        {
            spec = await run.GetSpec();
            if (spec is null)
            {
                Skip(active.RunId, TimeSpan.FromSeconds(5));
                return;
            }
            // Which of the plan's required tools this machine lacks: the run never gives it a shard that needs one.
            string[] missing = [];
            try { missing = joinedMissing = _tools.Missing(PlanParser.Parse(spec.PlanJson).Shards.SelectMany(s => s.Requires ?? [])); }
            catch (PlanException) { /* the grain parsed it; a plan it accepted parses here too */ }
            join = await run.Join(Name, SiloId, options.Slots, FleetProtocol.FlockVersion, FleetProtocol.Version, missing);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("run {RunId}: cannot reach its coordinator: {Error}", active.RunId, AgentCommand.FirstLine(ex));
            Skip(active.RunId, TimeSpan.FromSeconds(5));
            return;
        }
        if (!join.Accepted)
        {
            var retryLater = join.Reason == "no shard left to run";
            if (!retryLater)
                logger.LogInformation("run {RunId}: not joining: {Reason}", active.RunId, join.Reason);
            Skip(active.RunId, retryLater ? TimeSpan.FromSeconds(10) : null);
            return;
        }

        var plan = PlanParser.Parse(spec.PlanJson);
        logger.LogInformation("run {RunId}: joined ({Repo}, commit {Commit}, {Shards} shards)", spec.RunId, plan.RepoName, spec.Commit[..12], plan.Shards.Count);
        var remote = new Remote(new HostConfig(Name, null, options.Slots, options.Dotnet), options.FlockHome);
        var context = new RunContext(spec.RunId, plan, RepoRoot: "", spec.Commit, Path.Combine(options.ResultsDir, spec.RunId),
            spec.BaseRunsettings, spec.EnvKey, spec.EnvKeyError, spec.Repository);
        await using var sink = new GrainEventSink(run, logger);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal) { ["FLOCK_AGENT"] = Name };
        var prep = new PrepareTimes();
        // Docker images from peers, alongside the code and the build; the warm environment and the shards wait for them.
        using var imagesCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // When the run ends before they are here (cancelled, or done by the others), the copy goes on without it: this machine
        // lets go of the worktree, and the next run finds the images. Otherwise a slow link would start over with every run.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var copying = new ImageCopy();
        var ended = WatchForEndAsync(spec.RunId, copying, watchCts.Token);
        var docker = _docker;
        var fetching = copying.UntilRunOverAsync(docker ? Task.Run(() => FetchImagesAsync(plan.RepoName, copying, ct), CancellationToken.None) : Task.FromResult(new List<TransferSource>()));
        var watching = docker ? Task.Run(() => WatchImagesAsync(plan.RepoName, imagesCts.Token), CancellationToken.None) : Task.CompletedTask;
        var executor = new RemoteHostExecutor(remote, context, m => logger.LogInformation("{Message}", m), sink,
            (wt, c) => PrepareWorktreeAsync(spec, plan.RepoName, wt, prep, c), extra, fetching);
        _ = copying.Over.ContinueWith(_ => executor.RunOver(), TaskScheduler.Default);
        _joined[spec.RunId] = 1;
        try
        {
            var nuget = DirectorySize.NugetPackages();
            var nuget0 = DirectorySize.Of(nuget);
            var packagesBefore = PackageShare.Installed(nuget);
            void OfferPackages()
            {
                if (executor.WorktreeIndex is { } built)
                    _ = Task.Run(() => RecordPackages(plan.RepoName, Path.Combine(options.FlockHome, plan.RepoName, $"wt-{built}"), nuget, packagesBefore),
                        CancellationToken.None);
            }
            try
            {
                await executor.PrepareAsync(ct);
                var copiedImages = await fetching;
                await watchCts.CancelAsync();
                sink.Append(new RunEvent
                {
                    Type = EventTypes.PrepareStats, Host = Name, ContentSeconds = Math.Round(prep.ContentSeconds, 2),
                    WorktreeSeconds = Math.Round(prep.WorktreeSeconds, 2), FilesWritten = prep.FilesWritten, Bytes = prep.BytesWritten,
                    NugetBytes = Math.Max(0, DirectorySize.Of(nuget) - nuget0 - prep.NugetPeerBytes),
                    NugetPeerBytes = prep.NugetPeerBytes, NugetPeerSeconds = Math.Round(prep.NugetPeerSeconds, 2), NugetPeer = prep.NugetPeer,
                    Images = copiedImages.Count > 0 ? copiedImages : null,
                });
                OfferPackages();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (copying.RunOver)
            {
                logger.LogInformation("run {RunId}: over before this machine was ready (Docker images still being copied go on, for the next run)", spec.RunId);
                OfferPackages();
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning("run {RunId}: preparation failed: {Error}", spec.RunId, ex.Message);
                await sink.FlushAsync();
                await CallAsync(() => run.PrepareFailed(Name, SiloId, ex.Message), ct);
                return;
            }
            // Required tools it lacks: install what it can without root (Playwright's browsers, with the CLI the build just
            // produced), and tell the run what is still missing, before it counts this machine as ready.
            if (joinedMissing.Length > 0 && executor.WorktreeIndex is { } wt)
            {
                // A peer's copy first (LAN), then Playwright's own installer for what no peer has.
                var fromPeers = await FetchToolsAsync(joinedMissing, ct);
                var usable = fromPeers.Select(f => f.Requirement).Where(_tools.Has).ToArray();
                var toInstall = joinedMissing.Except(usable, StringComparer.Ordinal).ToArray();
                ToolInstaller.Result installed;
                try
                {
                    installed = toInstall.Length == 0
                        ? new ToolInstaller.Result([], [], [])
                        : await ToolInstaller.InstallAsync(Path.Combine(options.FlockHome, plan.RepoName, $"wt-{wt}"), toInstall, _tools, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    installed = new ToolInstaller.Result([], toInstall, [$"installing failed: {AgentCommand.FirstLine(ex)}"]);
                }
                if (fromPeers.Count > 0)
                    installed = new ToolInstaller.Result([.. usable, .. installed.Installed], installed.StillMissing,
                        [.. fromPeers.Select(f => f.Bytes == 0 ? $"{f.Requirement} was still in this machine's store"
                            : $"{f.Requirement} copied from {f.Peer} ({FleetRun.FormatBytes(f.Bytes)} in {f.Seconds:0.0} s)"), .. installed.Notes]);
                if (installed.Installed.Count > 0 || installed.Notes.Count > 0)
                    sink.Append(new RunEvent
                    {
                        Type = EventTypes.ToolsInstalled, Host = Name,
                        Sources = fromPeers.All(f => f.Bytes == 0) ? null
                            : [.. fromPeers.Where(f => f.Bytes > 0).Select(f => new TransferSource(f.Peer, f.Bytes, Math.Round(f.Seconds, 2), f.Requirement))],
                        Reason = string.Join("; ", installed.Installed.Count > 0
                            ? [$"installed without root: {string.Join(", ", installed.Installed)}", .. installed.Notes] : installed.Notes),
                    });
                if (installed.Installed.Count > 0 &&
                    await CallAsync(async () => { await run.ToolsChanged(Name, SiloId, [.. installed.StillMissing]); return true; }, ct) is null && !ct.IsCancellationRequested)
                {
                    // As for a lost Prepared: leave, and join again once the coordinator answers.
                    logger.LogWarning("run {RunId}: could not report the installed tools; leaving the run", spec.RunId);
                    _orphaned[spec.RunId] = 1;
                    return;
                }
            }
            // Built, environment up, tools installed: whatever appears in the worktree from here on is the tests'.
            if (executor.WorktreeIndex is { } ready)
            {
                try { Worktree.RecordBuilt(Path.Combine(options.FlockHome, plan.RepoName, $"wt-{ready}")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("[{Name}] what the tests leave in wt-{Wt} will not be cleaned up: {Error}", Name, ready, ex.Message);
                }
            }
            await sink.FlushAsync();
            if (await CallAsync(async () => { await run.Prepared(Name, SiloId); return true; }, ct) is null && !ct.IsCancellationRequested)
            {
                // The run would keep this machine as preparing; leave it and join again once the coordinator answers.
                logger.LogWarning("run {RunId}: could not report the preparation; leaving the run", spec.RunId);
                _orphaned[spec.RunId] = 1;
                return;
            }
            await Task.WhenAll(Enumerable.Range(0, options.Slots).Select(slot => SlotLoopAsync(run, spec, active.StartedAt, executor, slot, ct)));
            logger.LogInformation("run {RunId}: done here", spec.RunId);
        }
        finally
        {
            _joined.TryRemove(spec.RunId, out _);
            // Tell the run we are out (drained, done, or gave up), so it stops counting this machine.
            await OnceAsync(async () => { await run.Leave(Name, SiloId); return true; }, TimeSpan.FromSeconds(5));
            await imagesCts.CancelAsync();
            await watchCts.CancelAsync();
            await Task.WhenAll(watching, ended);
            copying.EndRun();
            await fetching.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); // done, or left to itself
            await executor.DisposeAsync();
            await sink.FlushAsync();
        }
    }

    /// <summary>A machine waits at most this long for images from peers; the tests pull what is still missing.</summary>
    public static readonly TimeSpan ImagesWait = TimeSpan.FromMinutes(5);

    /// <summary>With no run waiting for them, images may take this long: 2 GB at 10 Mbit/s.</summary>
    public static readonly TimeSpan ImagesBackground = TimeSpan.FromMinutes(30);

    /// <summary>One run's wait for images, and what happens to the copy when the run is over first.</summary>
    public sealed class ImageCopy
    {
        private readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _limit = new(ImagesWait);

        /// <summary>Ends the copy.</summary>
        public CancellationToken Limit => _limit.Token;
        public bool RunOver => _over.Task.IsCompleted;
        public Task Over => _over.Task;

        public void EndRun()
        {
            if (_over.TrySetResult() && !_limit.IsCancellationRequested)
                _limit.CancelAfter(ImagesBackground);
        }

        /// <summary>What <paramref name="copy"/> brought, or an <see cref="OperationCanceledException"/> when the run was over first.</summary>
        public async Task<List<TransferSource>> UntilRunOverAsync(Task<List<TransferSource>> copy)
        {
            if (await Task.WhenAny(copy, _over.Task) != copy && !copy.IsCompleted)
                throw new OperationCanceledException("the run is over");
            return await copy;
        }
    }

    /// <summary>Tells <paramref name="copying"/> once the fleet no longer lists the run. Never throws.</summary>
    private async Task WatchForEndAsync(string runId, ImageCopy copying, CancellationToken ct)
    {
        try
        {
            // Twice in a row: the list moves with its grain when a machine dies.
            for (var gone = 0; gone < 2;)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                try { gone = (await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetActiveRuns().WaitAsync(TimeSpan.FromSeconds(5), ct)).Any(r => r.RunId == runId) ? 0 : gone + 1; }
                catch (Exception) when (!ct.IsCancellationRequested) { gone = 0; }
            }
            copying.EndRun();
        }
        catch (OperationCanceledException) { }
    }

    private async Task<ScriptResult> PrepareWorktreeAsync(RunSpec spec, string repo, int wt, PrepareTimes prep, CancellationToken ct)
    {
        if (spec.ManifestId is not { } manifestId || !ContentId.IsValid(manifestId))
            return new ScriptResult(1, "", "the run names no manifest (its client is older than fleet protocol 5)");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var started = SteadyTime.Passed;
        Manifest? manifest = null;
        List<string> waiting = [manifestId];
        var total = 0;
        while (true)
        {
            waiting = waiting.Where(id => !store.Has(id)).ToList();
            if (manifest is null && waiting.Count == 0)
            {
                try { manifest = Manifest.Parse(store.ReadAll(manifestId)); }
                catch (ManifestException ex) { return new ScriptResult(1, "", $"the run's manifest is unusable: {ex.Message}"); }
                waiting = [.. store.Missing(manifest.Ids)];
                total = manifest.Entries.Count;
                continue;
            }
            if (manifest is not null && waiting.Count == 0)
                break;
            var lastSign = store.LastWrite > started ? store.LastWrite : started;
            if (SteadyTime.Passed - lastSign > ContentWait)
                return new ScriptResult(1, "", $"nothing arrived from the client for {ContentWait.TotalMinutes:0} minutes " +
                    (manifest is null ? "(not even the run's manifest)" : $"({waiting.Count} of {total} files still missing)"));
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        var received = sw.Elapsed;
        prep.ContentSeconds = received.TotalSeconds;
        // Packages from a peer before the build, so restore needs nothing from nuget.org that a peer already has.
        await FetchPackagesAsync(repo, prep, ct);
        received = sw.Elapsed;
        var dir = Path.Combine(options.FlockHome, repo, $"wt-{wt}");
        MaterializeResult r;
        try { r = await Worktree.MaterializeAsync(store, manifest, dir, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManifestException)
        {
            return new ScriptResult(1, "", $"could not write wt-{wt}: {ex.Message}");
        }
        (prep.WorktreeSeconds, prep.FilesWritten, prep.BytesWritten) = ((sw.Elapsed - received).TotalSeconds, r.Written, r.BytesWritten);
        logger.LogInformation("[{Name}] wt-{Wt}: {Written} file(s) written ({Bytes}), {Kept} unchanged, {Deleted} deleted; content complete after {Wait:0.0} s",
            Name, wt, r.Written, FleetRun.FormatBytes(r.BytesWritten), r.Kept, r.Deleted, received.TotalSeconds);
        if (r.Leftovers > 0)
            logger.LogInformation("[{Name}] wt-{Wt}: {Files} file(s) the last run's tests had left deleted ({Bytes})", Name, wt, r.Leftovers, FleetRun.FormatBytes(r.LeftoverBytes));

        // At most hourly: drop what no worktree holds and nobody used for a day, and runs and environments nobody needs any more.
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var last = Interlocked.Read(ref _lastCollectTicks);
        if (now - last > TimeSpan.FromHours(1).Ticks && Interlocked.CompareExchange(ref _lastCollectTicks, now, last) == last)
        {
            var (runs, environments) = Housekeeping.Collect(options.FlockHome, options.ResultsDir, DateTime.UtcNow);
            if (runs + environments > 0)
                logger.LogInformation("[{Name}] {Runs} old run(s) and {Environments} old environment build(s) deleted", Name, runs, environments);
            await PackagesGate.WaitAsync(ct);
            try
            {
                var keep = Worktree.ReferencedIds(options.FlockHome);
                keep.UnionWith(PackageShare.Referenced(store));
                var deleted = store.Collect(keep, TimeSpan.FromDays(1));
                if (deleted > 0)
                    logger.LogInformation("[{Name}] content store: {Deleted} unused blob(s) deleted", Name, deleted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("[{Name}] content store collection failed: {Error}", Name, ex.Message);
            }
            finally
            {
                PackagesGate.Release();
            }
        }
        return new ScriptResult(0, "", "");
    }

    // ------------------------------------------------------------------ slots
}
