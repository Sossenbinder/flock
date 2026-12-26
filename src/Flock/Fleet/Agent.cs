using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Statistics;

namespace Flock.Fleet;

public sealed record AgentCliOptions(
    string? FleetFile,
    string? Name,
    int? Slots,
    string? Advertise,
    int? SiloPort,
    int? GatewayPort);

/// <summary>What the agent knows about itself; shared by every silo generation of one <c>flock agent</c> process.</summary>
/// <param name="Transient">The machine comes and goes (fleet.json <c>transient</c>): coordinators are not placed on it while others are there.</param>
public sealed record AgentOptions(string Name, int Slots, string FlockHome, string? Dotnet, string ResultsDir, bool Transient = false)
{
    /// <summary>When the coordinator cannot be reached for this long, the agent gives up an attempt or a run.</summary>
    public TimeSpan OrphanTimeout { get; init; } = DefaultOrphanTimeout;

    public static readonly TimeSpan DefaultOrphanTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// <c>FLOCK_AGENT_ORPHAN_SECONDS</c>: how long the coordinator may stay unreachable before the agent leaves the run.
    /// Only for testing the leave-and-rejoin path (the sandbox sets it low); anything not a positive number is the default.
    /// </summary>
    public static TimeSpan OrphanTimeoutFrom(string? seconds) =>
        int.TryParse(seconds, out var s) && s > 0 ? TimeSpan.FromSeconds(s) : DefaultOrphanTimeout;

    /// <summary>Below this much free memory the agent does not take shards.</summary>
    public long MinFreeMemoryMb { get; init; } = 768;
}

/// <summary>
/// <c>flock agent</c>: one Orleans silo per machine plus <see cref="AgentWorker"/>. Orleans ends a silo it declared
/// dead (a paused or partitioned machine that comes back) with <c>Environment.FailFast</c>; the agent replaces that
/// handler with one that stops the host, and then starts a new silo (a new generation) in the same process, so a
/// machine rejoins by itself.
/// </summary>
public static class AgentCommand
{
    public static async Task<int> RunAsync(AgentCliOptions cli, TextWriter log, CancellationToken ct)
    {
        FleetConfig cfg;
        FleetTls tls;
        System.Net.IPAddress advertise;
        try
        {
            cfg = FleetConfig.Load(cli.FleetFile);
            cfg = cfg with
            {
                Slots = cli.Slots ?? cfg.Slots,
                Advertise = cli.Advertise ?? cfg.Advertise,
                SiloPort = cli.SiloPort ?? cfg.SiloPort,
                GatewayPort = cli.GatewayPort ?? cfg.GatewayPort,
            };
            if (cfg.Slots < 1)
                throw new FleetConfigException("--slots must be at least 1");
            advertise = FleetConfig.ResolveAdvertise(cfg.Advertise);
            Environment.SetEnvironmentVariable("FLOCK_ADVERTISE", advertise.ToString()); // WarmEnv: where the dashboard listens
            tls = FleetTls.Load(cfg.TlsDir);
        }
        catch (Exception ex) when (ex is FleetConfigException or FleetCertException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }

        var name = cli.Name ?? cfg.Name ?? tls.Name;
        if (!PlanParser.SafeName().IsMatch(name))
        {
            log.WriteLine($"flock: agent name '{name}' may only contain letters, digits, '.', '_' and '-'");
            return ExitCodes.Usage;
        }
        var flockHome = cfg.FlockHome ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".flock");
        var options = new AgentOptions(name, cfg.Slots, flockHome, cfg.Dotnet, Path.Combine(flockHome, "fleet-results"), cfg.Transient)
        {
            OrphanTimeout = AgentOptions.OrphanTimeoutFrom(Environment.GetEnvironmentVariable("FLOCK_AGENT_ORPHAN_SECONDS")),
        };
        var monitor = new ResourceMonitor();
        monitor.Sample();
        // One store for the agent's life: it outlives a silo that rejoins, and its "last received" with it.
        var store = new ContentStore(Path.Combine(flockHome, "store"));
        var images = new ImageShare(Path.Combine(flockHome, "store", "images"));

        var backoff = TimeSpan.FromSeconds(5);
        var generation = 0;
        while (!ct.IsCancellationRequested)
        {
            generation++;
            // Not disposed when the process ends: without the store that waits another minute for it.
            var host = BuildHost(cfg, tls, options, monitor, store, images, advertise);
            var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Flock.Agent");
            try
            {
                logger.LogInformation("agent {Name}: starting silo (generation {Generation}) at {Address}:{SiloPort}, gateway {GatewayPort}, cluster {Cluster}, store {Redis}",
                    name, generation, advertise, cfg.SiloPort, cfg.GatewayPort, cfg.OrleansClusterId, cfg.Redis);
                await host.StartAsync(ct);
                backoff = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError("agent {Name}: could not join the fleet: {Error}; trying again in {Seconds} s", name,
                    FirstLine(ex), backoff.TotalSeconds);
                try { await host.StopAsync(TimeSpan.FromSeconds(10)); } catch { /* it never started */ }
                if (ct.IsCancellationRequested)
                    break;
                host.Dispose();
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                continue;
            }

            var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using (var either = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping))
            {
                try { await Task.Delay(Timeout.Infinite, either.Token); }
                catch (OperationCanceledException) { }
            }
            var stopping = host.StopAsync(CancellationToken.None);
            var work = host.Services.GetServices<IHostedService>().OfType<AgentWorker>().Single().ExecuteTask ?? Task.CompletedTask;
            var stopped = await LeaveAsync(stopping, work, c => FleetDiagnostics.StoreAnswersAsync(cfg, c), TimeSpan.FromSeconds(45), ct);
            if (!stopped)
                logger.LogWarning("agent {Name}: the store does not answer; stopped without telling the fleet, which notices by itself", name);
            if (ct.IsCancellationRequested)
                break;
            host.Dispose();
            logger.LogWarning("agent {Name}: the silo stopped (declared dead or a fatal error); rejoining as a new silo in 5 s", name);
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
        return ExitCodes.Passed;
    }

    /// <summary>
    /// Waits for the silo to stop. Orleans tries for two minutes to tell the store, so a laptop away from its fleet would hold up
    /// every shutdown: when the process is ending (<paramref name="ending"/>) and the store does not answer, this waits only for
    /// the agent's own <paramref name="work"/> (its jobs killed, its worktrees released), at most <paramref name="workLimit"/>. False then.
    /// </summary>
    public static async Task<bool> LeaveAsync(Task stopping, Task work, Func<CancellationToken, Task<bool>> storeAnswers, TimeSpan workLimit, CancellationToken ending)
    {
        var silent = 0;
        while (!stopping.IsCompleted)
        {
            await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
            if (stopping.IsCompleted || !ending.IsCancellationRequested)
                continue;
            silent = await storeAnswers(CancellationToken.None) ? 0 : silent + 1;
            if (silent < 2)
                continue;
            await Task.WhenAny(stopping, work, Task.Delay(workLimit, CancellationToken.None));
            if (!stopping.IsCompleted)
                return false;
        }
        await stopping;
        return true;
    }

    private static IHost BuildHost(FleetConfig cfg, FleetTls tls, AgentOptions options, ResourceMonitor monitor, ContentStore store, ImageShare images,
        System.Net.IPAddress advertise)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        FleetLogging.Configure(builder.Logging);
        builder.Services.AddSingleton(monitor);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(images);
        builder.Services.AddSingleton(tls);
        builder.Services.AddSingleton(options);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(60));
        builder.UseOrleans(silo => cfg.ConfigureSilo(silo, tls, options.Name, advertise));
        // After UseOrleans, so these win over Orleans' own registrations.
        builder.Services.AddSingleton<IEnvironmentStatisticsProvider, MachineStatisticsProvider>();
        builder.Services.AddSingleton<IFatalErrorHandler, AgentFatalErrorHandler>();
        builder.Services.AddHostedService<AgentWorker>();
        return builder.Build();
    }

    internal static string FirstLine(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null && inner is AggregateException or OrleansException)
            inner = inner.InnerException;
        return inner.Message.Split('\n')[0].Trim();
    }
}

/// <summary>Stops the host instead of <c>Environment.FailFast</c>, so <see cref="AgentCommand"/> can start a new silo.</summary>
public sealed class AgentFatalErrorHandler(IHostApplicationLifetime lifetime, ILogger<AgentFatalErrorHandler> logger) : IFatalErrorHandler
{
    public bool IsUnexpected(Exception exception) => exception is not ThreadInterruptedException;

    public void OnFatalException(object? sender, string? context, Exception? exception)
    {
        logger.LogError(exception, "fatal error from {Sender}: {Context}; stopping this silo", sender, context);
        lifetime.StopApplication();
    }
}

public static class FleetLogging
{
    public static void Configure(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
            o.IncludeScopes = false;
        });
        var orleans = Environment.GetEnvironmentVariable("FLOCK_ORLEANS_LOG") is { Length: > 0 } l && Enum.TryParse<LogLevel>(l, true, out var lvl)
            ? lvl
            : LogLevel.Warning;
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Orleans", orleans);
        logging.AddFilter("Microsoft", LogLevel.Warning);
        // Connection churn while machines come and go is expected; Orleans logs it at Warning.
        logging.AddFilter("Orleans.Runtime.Messaging", LogLevel.Error);
        logging.AddFilter("Orleans.Networking", LogLevel.Error);
        logging.AddFilter("Orleans.Runtime.Silo", LogLevel.Error); // the ServerGC notes
        // Every retry of every call, several a second while another machine is unreachable: the agent says it once itself.
        logging.AddFilter("Polly", LogLevel.None);
        logging.AddFilter("Orleans.Messaging", LogLevel.None);
    }
}

/// <summary>
/// The agent's work: publish the machine's status to its <see cref="IMachineGrain"/> every 2 s, find runs in the
/// <see cref="IFleetGrain"/>, join them, prepare (the run's files from the content store, worktree, build, warm environment, all
/// through the same host-side code as SSH mode), and pull shards while it has free slots.
/// </summary>
public sealed class AgentWorker(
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
    private readonly ToolCheck _tools = new();
    private int _busy;
    private readonly Queue<DateTimeOffset> _ended = new();

    /// <summary>Attempts that ended in the last 4 s: their CPU is still in the smoothed load.</summary>
    private int RecentlyEnded()
    {
        lock (_ended)
        {
            while (_ended.Count > 0 && DateTimeOffset.UtcNow - _ended.Peek() > TimeSpan.FromSeconds(4))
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
                    if (_runs.ContainsKey(run.RunId) || (_skipUntil.TryGetValue(run.RunId, out var until) && until > DateTimeOffset.UtcNow))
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
                if (SkipAfterRun(_orphaned.TryRemove(id, out _), DateTimeOffset.UtcNow) is { } until)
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
        _skipUntil[runId] = @for is { } t ? DateTimeOffset.UtcNow + t : DateTimeOffset.MaxValue;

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
            spec.BaseRunsettings, spec.EnvKey, spec.EnvKeyError);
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
                logger.LogInformation("run {RunId}: over before its Docker images were here; they are still being copied, for the next run", spec.RunId);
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
                        [.. fromPeers.Select(f => $"{f.Requirement} copied from {f.Peer} ({FleetRun.FormatBytes(f.Bytes)} in {f.Seconds:0.0} s)"), .. installed.Notes]);
                if (installed.Installed.Count > 0 || installed.Notes.Count > 0)
                    sink.Append(new RunEvent
                    {
                        Type = EventTypes.ToolsInstalled, Host = Name,
                        Sources = fromPeers.Count == 0 ? null
                            : [.. fromPeers.Select(f => new TransferSource(f.Peer, f.Bytes, Math.Round(f.Seconds, 2), f.Requirement))],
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

    /// <summary>Copies the Docker images this repository uses and this machine lacks from its peers (<see cref="ImageShare"/>). Never throws.</summary>
    private async Task<List<TransferSource>> FetchImagesAsync(string repo, ImageCopy copying, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, copying.Limit);
        try
        {
            var machines = await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines().WaitAsync(TimeSpan.FromSeconds(5), budget.Token);
            var copied = await images.FetchAsync(grains, [.. machines.Where(m => m.Online && m.Status.Docker && m.Status.Name != Name).Select(m => m.Status.Name)], repo,
                m => logger.LogInformation("[{Name}] {Message}", Name, m), budget.Token);
            if (copying.Limit.IsCancellationRequested && !ct.IsCancellationRequested)
                logger.LogWarning("[{Name}] Docker images: not all copied in time, the tests pull the rest", Name);
            return copied;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning("[{Name}] Docker images: not copied from peers, the tests pull them: {Error}", Name,
                    budget.IsCancellationRequested ? "not done in time" : AgentCommand.FirstLine(ex));
            return [];
        }
    }

    /// <summary>Notes which images this repository's containers use while the agent is in the run. Never throws.</summary>
    private async Task WatchImagesAsync(string repo, CancellationToken ct)
    {
        try
        {
            await images.RecordContainersAsync(repo, Path.Combine(options.FlockHome, repo, "env", "containers"), ct);
            await images.WatchAsync(repo, DateTimeOffset.UtcNow, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning("[{Name}] Docker images: could not note what {Repo} uses: {Error}", Name, repo, AgentCommand.FirstLine(ex));
        }
    }

    /// <summary>How long an agent waits without receiving anything before it gives up on a run's content.</summary>
    public static readonly TimeSpan ContentWait = TimeSpan.FromMinutes(5);

    private long _lastCollectTicks;

    /// <summary>
    /// Waits until the run's manifest and every blob it names are in this machine's store (the client and peers send
    /// them, <see cref="ContentDistribution"/>), then builds the worktree from them. Gives up after
    /// <see cref="ContentWait"/> without a byte arriving, so a slow first transfer of a big repository is not cut off.
    /// </summary>
    /// <summary>Where a machine's preparation spent its time before the build (for <see cref="EventTypes.PrepareStats"/>).</summary>
    private sealed class PrepareTimes
    {
        public double ContentSeconds;
        public double WorktreeSeconds;
        public int FilesWritten;
        public long BytesWritten;
        public long NugetPeerBytes;
        public double NugetPeerSeconds;
        public string? NugetPeer;
    }

    /// <summary>One at a time on this machine: recording and installing shared folders, and collecting the store.</summary>
    private static readonly SemaphoreSlim PackagesGate = new(1, 1);

    /// <summary>After a build: what NuGet packages this repository uses, offered to peers (<see cref="PackageShare"/>).</summary>
    private async Task RecordPackages(string repo, string worktree, string packagesDir, IReadOnlySet<string> before)
    {
        await PackagesGate.WaitAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var m = PackageShare.Record(store, packagesDir, repo, worktree, before, Path.Combine(options.FlockHome, repo, "env"));
            logger.LogInformation("[{Name}] NuGet: offering {Folders} package folder(s) of {Repo} to peers ({Bytes}, {Seconds:0.0} s)",
                Name, m.Entries.Select(e => PackageShare.FolderOf(e.Path)).Distinct().Count(), repo, FleetRun.FormatBytes(m.TotalBytes), sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ManifestException)
        {
            logger.LogWarning("[{Name}] NuGet: could not record {Repo}'s packages: {Error}", Name, repo, ex.Message);
        }
        finally
        {
            PackagesGate.Release();
        }
    }

    /// <summary>
    /// Before a build: copies the package folders this machine lacks for <paramref name="repo"/> from the first online peer
    /// that offers them, so restore downloads only the rest. Best effort: any failure leaves it to restore.
    /// </summary>
    private async Task FetchPackagesAsync(string repo, PrepareTimes prep, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var packagesDir = DirectorySize.NugetPackages();
        MachineView[] machines;
        try { machines = await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines().WaitAsync(TimeSpan.FromSeconds(5), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return; }
        var self = grains.GetGrain<IContentGrain>(Name);
        foreach (var peer in machines.Where(m => m.Online && m.Status.Name != Name).Select(m => m.Status.Name))
        {
            try
            {
                if (await grains.GetGrain<IContentGrain>(peer).PackageManifest(repo).WaitAsync(TimeSpan.FromSeconds(5), ct) is not { } id)
                    continue;
                if (!await ContentGrain.CopyAllAsync(self, peer, [id], TimeSpan.FromSeconds(20), ct))
                    continue;
                var manifest = Manifest.Parse(store.ReadAll(id));
                var missing = PackageShare.Missing(manifest, packagesDir);
                if (missing.Count == 0)
                    return;
                var folders = missing.ToHashSet(StringComparer.Ordinal);
                var ids = manifest.Entries.Where(e => folders.Contains(PackageShare.FolderOf(e.Path))).Select(e => e.Id)
                    .Distinct(StringComparer.Ordinal).Where(i => !store.Has(i)).ToList();
                await ContentGrain.CopyAllAsync(self, peer, ids, TimeSpan.FromSeconds(20), ct);
                await PackagesGate.WaitAsync(ct);
                try { prep.NugetPeerBytes = await Task.Run(() => PackageShare.Install(store, packagesDir, manifest, missing), ct); }
                finally { PackagesGate.Release(); }
                (prep.NugetPeer, prep.NugetPeerSeconds) = (peer, sw.Elapsed.TotalSeconds);
                logger.LogInformation("[{Name}] NuGet: {Folders} package folder(s) ({Bytes}) from {Peer} in {Seconds:0.0} s",
                    Name, missing.Count, FleetRun.FormatBytes(prep.NugetPeerBytes), peer, sw.Elapsed.TotalSeconds);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("[{Name}] NuGet: copying packages from {Peer} failed, restore downloads them: {Error}", Name, peer, AgentCommand.FirstLine(ex));
            }
        }
    }

    /// <summary>
    /// Copies required Playwright browsers this machine lacks from an online peer that has them (<see cref="ToolShare"/>).
    /// Returns what it installed.
    /// </summary>
    private async Task<List<(string Requirement, string Peer, long Bytes, double Seconds)>> FetchToolsAsync(string[] missing, CancellationToken ct)
    {
        var result = new List<(string, string, long, double)>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var wanted = missing.Where(r => ToolShare.Folder(r, home) is not null).ToList();
        if (wanted.Count == 0)
            return result;
        MachineView[] machines;
        try { machines = await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines().WaitAsync(TimeSpan.FromSeconds(5), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return result; }
        var self = grains.GetGrain<IContentGrain>(Name);
        foreach (var requirement in wanted)
        {
            // Every online peer is asked (its grain answers null when it lacks the folder): a machine reports a tool only
            // for a while after a run checked it. Those that report it go first.
            foreach (var peer in machines.Where(m => m.Online && m.Status.Name != Name)
                         .OrderByDescending(m => (m.Status.Tools ?? []).Contains(requirement)).Select(m => m.Status.Name))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    if (await grains.GetGrain<IContentGrain>(peer).ToolFolder(requirement) is not { } id || !await ContentGrain.CopyAllAsync(self, peer, [id], TimeSpan.FromSeconds(20), ct))
                        continue;
                    var manifest = Manifest.Parse(store.ReadAll(id));
                    if (!await ContentGrain.CopyAllAsync(self, peer, [.. manifest.Ids.Where(i => !store.Has(i))], TimeSpan.FromSeconds(20), ct))
                        continue;
                    await PackagesGate.WaitAsync(ct);
                    long bytes;
                    try { bytes = await Task.Run(() => ToolShare.Install(store, home, requirement, manifest), ct); }
                    finally { PackagesGate.Release(); }
                    if (bytes == 0)
                        continue;
                    _tools.Forget([requirement]);
                    logger.LogInformation("[{Name}] {Requirement}: copied from {Peer} ({Bytes}) in {Seconds:0.0} s", Name, requirement, peer,
                        FleetRun.FormatBytes(bytes), sw.Elapsed.TotalSeconds);
                    result.Add((requirement, peer, bytes, sw.Elapsed.TotalSeconds));
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("[{Name}] {Requirement}: copying from {Peer} failed: {Error}", Name, requirement, peer, AgentCommand.FirstLine(ex));
                }
            }
        }
        return result;
    }

    private async Task<ScriptResult> PrepareWorktreeAsync(RunSpec spec, string repo, int wt, PrepareTimes prep, CancellationToken ct)
    {
        if (spec.ManifestId is not { } manifestId || !ContentId.IsValid(manifestId))
            return new ScriptResult(1, "", "the run names no manifest (its client is older than fleet protocol 5)");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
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
            if (DateTimeOffset.UtcNow - lastSign > ContentWait)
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

    private async Task SlotLoopAsync(IRunGrain run, RunSpec spec, DateTimeOffset runStarted, RemoteHostExecutor executor, int slot, CancellationToken ct)
    {
        var unreachableSince = (DateTimeOffset?)null;
        var deferredSince = (DateTimeOffset?)null;
        var deferSaid = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try { await _slots.WaitAsync(ct); }
            catch (OperationCanceledException) { return; }
            var released = false;
            void Release()
            {
                if (released)
                    return;
                released = true;
                _slots.Release();
            }
            try
            {
                // Draining: this slot is done with the run; when all are, the agent leaves it.
                if (_drain)
                    return;
                var defer = await DeferReasonAsync(spec.RunId, runStarted, ct);
                if (defer is null)
                    deferredSince = null;
                else
                {
                    // A load around the limit comes and goes every few seconds: worth a line now and then, not each time.
                    if (deferredSince is null && DateTimeOffset.UtcNow - deferSaid > TimeSpan.FromMinutes(5))
                    {
                        logger.LogInformation("[{Name}] slot {Slot}: leaving shards of run {RunId} to others: {Reason}", Name, slot, spec.RunId, defer);
                        deferSaid = DateTimeOffset.UtcNow;
                    }
                    deferredSince ??= DateTimeOffset.UtcNow;
                    // Resource-aware, but never starving: after 30 s a deferring machine takes work anyway.
                    if (DateTimeOffset.UtcNow - deferredSince < TimeSpan.FromSeconds(30))
                    {
                        Release();
                        await Task.Delay(TimeSpan.FromSeconds(1), ct);
                        continue;
                    }
                }

                TakeResult take;
                var calledAt = DateTimeOffset.UtcNow;
                try
                {
                    take = await run.Take(Name, SiloId, slot);
                    unreachableSince = null;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The outage began when the first failing call was made: a dead silo makes a call fail only after
                    // Orleans' response timeout (10 s), which would otherwise go uncounted.
                    unreachableSince ??= calledAt;
                    if (OrphanedSince(unreachableSince.Value, DateTimeOffset.UtcNow, options.OrphanTimeout))
                    {
                        logger.LogWarning("run {RunId}: coordinator unreachable for {Seconds:0} s; leaving the run: {Error}",
                            spec.RunId, options.OrphanTimeout.TotalSeconds, AgentCommand.FirstLine(ex));
                        _orphaned[spec.RunId] = 1;
                        return;
                    }
                    Release();
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }
                if (take.Done)
                    return;
                if (take.Lease is null)
                {
                    Release();
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }
                if (deferredSince is { } since && defer is not null)
                    logger.LogInformation("[{Name}] took {Shard} after deferring {Seconds:0} s ({Reason})", Name, take.Lease.Shard.Id,
                        (DateTimeOffset.UtcNow - since).TotalSeconds, defer);
                deferredSince = null;
                Interlocked.Increment(ref _busy);
                try { await RunLeaseAsync(run, spec, executor, take.Lease, ct); }
                finally
                {
                    Interlocked.Decrement(ref _busy);
                    lock (_ended)
                        _ended.Enqueue(DateTimeOffset.UtcNow);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A bug must not silently end a slot for the rest of the run.
                logger.LogError(ex, "[{Name}] slot {Slot} of run {RunId}: unexpected error; going on", Name, slot, spec.RunId);
                Release();
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
            }
            finally
            {
                Release();
            }
        }
    }

    /// <summary>
    /// Why this machine should leave the next shard to another one, or null. Memory below the floor always defers.
    /// Otherwise a machine defers when the CPU left for one more shard is below half of one slot's share
    /// (share = CPUs ÷ slots) and another online machine in the same run has clearly more free CPU: that machine
    /// takes the shard when its slot frees up. What is left counts this machine's own running shards at their share,
    /// so only CPU used by something else (another workload, a stuck process) makes it step aside. The load is smoothed
    /// (one dip in a busy machine's reading must not look like free capacity), so the CPU of an attempt that ended in
    /// the last few seconds still lingers in it: that much is not counted as someone else's.
    /// <see cref="SlotLoopAsync"/> caps the deferral, so a busy machine still helps on long runs; a machine alone in a
    /// run never defers.
    /// </summary>
    public static double CpuLeftForAShard(double cpus, double load, int busySlots, int recentlyEnded, int slots)
    {
        var share = cpus / slots;
        // Running shards hold their share. Load above what running and just-ended shards explain is someone else's.
        var external = Math.Max(0, load * cpus - (busySlots + recentlyEnded) * share);
        return cpus - busySlots * share - external;
    }

    private async Task<string?> DeferReasonAsync(string runId, DateTimeOffset runStarted, CancellationToken ct)
    {
        var me = monitor.Latest;
        if (me.MemoryAvailableMb > 0 && me.MemoryAvailableMb < options.MinFreeMemoryMb)
            return $"low memory: {me.MemoryAvailableMb} MB free";
        var share = me.Cpus / options.Slots;
        var free = CpuLeftForAShard(me.Cpus, me.CpuLoad, Volatile.Read(ref _busy), RecentlyEnded(), options.Slots);
        if (free >= share / 2)
            return null;
        if (DateTimeOffset.UtcNow - _fleetViewAt > TimeSpan.FromSeconds(2))
        {
            try
            {
                _fleetView = await grains.GetGrain<IFleetGrain>(IFleetGrain.Key).GetMachines().WaitAsync(TimeSpan.FromSeconds(5), ct);
                _fleetViewAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* keep deciding on the last view */ }
        }
        var better = _fleetView
            .Where(v => v.Online && v.Status.Name != Name && v.Status.Runs.Contains(runId) && v.Status.BusySlots < v.Status.Slots)
            .Select(v => (v.Status.Name, Free: v.Status.Cpus * (1 - v.Status.CpuLoad)))
            .Where(v => v.Free >= free + 0.5)
            .OrderByDescending(v => v.Free)
            .FirstOrDefault();
        if (better.Name is not null)
            return $"CPU {me.CpuLoad:P0} busy, {free:0.0} of {me.Cpus:0.#} CPUs left for a shard; {better.Name} has {better.Free:0.0} free";
        // At the start of a run the other machines may not have said yet that they joined it: a busy machine waits a
        // few seconds to see them before it takes anything.
        return DateTimeOffset.UtcNow - runStarted < TimeSpan.FromSeconds(10)
            ? $"CPU {me.CpuLoad:P0} busy; waiting to see which machines join the run"
            : null;
    }

    private async Task RunLeaseAsync(IRunGrain run, RunSpec spec, RemoteHostExecutor executor, ShardLease lease, CancellationToken ct)
    {
        var shard = lease.Shard.ToShard();
        var tests = lease.Tests;
        var toRun = tests is null ? shard : shard with { Filter = Retry.Filter(tests) };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.ShardTimeoutSeconds));
        using var attemptCt = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timeout.Token);
        // Renewals go on until the coordinator has the result (through the upload and Complete), so a slow upload
        // cannot let the lease expire. Only an explicit "no" from the coordinator stops the attempt.
        using var renewing = new CancellationTokenSource();
        var revoked = false;
        var renew = Task.Run(async () =>
        {
            var lastOk = DateTimeOffset.UtcNow;
            while (!renewing.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), renewing.Token); }
                catch (OperationCanceledException) { return; }
                try
                {
                    if (await run.Renew(lease.LeaseId))
                    {
                        lastOk = DateTimeOffset.UtcNow;
                        continue;
                    }
                    if (renewing.IsCancellationRequested)
                        return;
                    logger.LogWarning("[{Name}] {Shard} attempt {Attempt}: the coordinator withdrew it (run cancelled or attempt given to another machine); killing it",
                        Name, shard.Id, lease.Attempt);
                }
                catch (Exception ex)
                {
                    // A failed call is not a "no": the coordinator may be moving to another silo.
                    if (renewing.IsCancellationRequested)
                        return;
                    if (DateTimeOffset.UtcNow - lastOk < options.OrphanTimeout)
                        continue;
                    logger.LogWarning("[{Name}] {Shard}: coordinator unreachable for {Seconds:0} s; killing the attempt: {Error}",
                        Name, shard.Id, options.OrphanTimeout.TotalSeconds, AgentCommand.FirstLine(ex));
                }
                revoked = true;
                try { await stop.CancelAsync(); } catch (ObjectDisposedException) { }
                return;
            }
        }, CancellationToken.None);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var oomBefore = monitor.OomKills();
        string outcome;
        int? exitCode = null;
        string? trx = null, output = null;
        var cannotRunHere = false;
        try
        {
            var r = await executor.RunShardAsync(toRun, lease.Attempt, attemptCt.Token);
            outcome = r.Succeeded ? Outcomes.Passed : Outcomes.Failed;
            (exitCode, trx, output, cannotRunHere) = (r.ExitCode, r.TrxPath, r.Output, r.CannotRunHere);
            if (outcome == Outcomes.Passed && tests is not null && Retry.CheckCoverage(r.TrxPath, tests) is { } gap)
                (outcome, output) = (Outcomes.Failed, gap);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stop.IsCancellationRequested)
        {
            outcome = Outcomes.TimedOut;
            output = $"timed out after {spec.ShardTimeoutSeconds:0} s";
        }
        catch (OperationCanceledException)
        {
            // Not a verdict on the tests: the run grain requeues it unless the run itself was cancelled.
            outcome = Outcomes.Cancelled;
            output = revoked ? "withdrawn by the coordinator" : "the agent is stopping";
        }
        catch (Exception ex)
        {
            outcome = Outcomes.Failed;
            output = ex.Message;
        }

        // A test process killed for memory looks like a crash; say what happened.
        if (outcome != Outcomes.Passed && oomBefore is { } before && monitor.OomKills() is { } after && after > before)
            output = $"the kernel's out-of-memory killer killed {after - before} process(es) on {Name} during this attempt "
                + $"(memory limit {monitor.Latest.MemoryTotalMb} MB)\n{output}";

        bool? accepted;
        try
        {
            var attempt = new ShardAttempt(shard, Name, lease.Attempt, Outcomes.ToAttemptOutcome(outcome), sw.Elapsed, exitCode, trx, output, tests);
            var failedTests = Retry.FailedTests(attempt)?.ToArray();
            // The result goes into this machine's content store; the client reads it from there.
            string? trxName = null, trxId = null;
            if (!revoked && trx is not null && File.Exists(trx))
            {
                try { (trxId, trxName) = (store.Add(trx), Path.GetFileName(trx)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("[{Name}] could not keep {File} for the client: {Error}", Name, Path.GetFileName(trx), ex.Message);
                }
            }
            if (output is { Length: > 4000 })
                output = "…" + output[^4000..];
            var report = new AttemptReport(outcome, sw.Elapsed.TotalSeconds, exitCode, trxName, output, failedTests, trxId, cannotRunHere);
            // While the agent stops (its silo is going away) one quick try; the coordinator requeues it otherwise.
            accepted = ct.IsCancellationRequested
                ? await OnceAsync(() => run.Complete(lease.LeaseId, report), TimeSpan.FromSeconds(5))
                : await CallAsync(() => run.Complete(lease.LeaseId, report), CancellationToken.None);
        }
        finally
        {
            await renewing.CancelAsync();
            try { await renew; } catch (Exception) { /* the renew loop only logs */ }
        }
        logger.LogInformation("[{Name}] {Shard} attempt {Attempt} {Outcome} ({Seconds:0} s){Note}", Name, shard.Id, lease.Attempt, outcome,
            sw.Elapsed.TotalSeconds, accepted == false ? "; the coordinator had already given it to another machine" : "");
    }

    private async Task<bool?> OnceAsync(Func<Task<bool>> call, TimeSpan timeout)
    {
        try { return await call().WaitAsync(timeout); }
        catch (Exception ex)
        {
            logger.LogDebug("coordinator call failed while stopping: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>Calls the coordinator until it answers or the orphan timeout passes. Returns null when it gave up.</summary>
    private async Task<T?> CallAsync<T>(Func<Task<T>> call, CancellationToken ct) where T : struct
    {
        var started = DateTimeOffset.UtcNow;
        for (var delay = 1; ; delay = Math.Min(delay * 2, 10))
        {
            try { return await call(); }
            catch (Exception ex) when (!ct.IsCancellationRequested && DateTimeOffset.UtcNow - started < options.OrphanTimeout)
            {
                logger.LogDebug("coordinator call failed, retrying: {Error}", ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogWarning("coordinator call failed, giving up: {Error}", AgentCommand.FirstLine(ex));
                return null;
            }
            await Task.Delay(TimeSpan.FromSeconds(delay), CancellationToken.None);
        }
    }

    private Task CallAsync(Func<Task> call, CancellationToken ct) => CallAsync(async () => { await call(); return true; }, ct);

}

/// <summary>Buffers the events host-side code records and sends them to the run grain in batches.</summary>
public sealed class GrainEventSink : IRunEventSink, IAsyncDisposable
{
    private readonly IRunGrain _run;
    private readonly ILogger _logger;
    private readonly List<string> _buffer = [];
    private readonly SemaphoreSlim _flush = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public GrainEventSink(IRunGrain run, ILogger logger)
    {
        _run = run;
        _logger = logger;
        _loop = Task.Run(LoopAsync);
    }

    public void Append(RunEvent e)
    {
        lock (_buffer)
            _buffer.Add(JsonSerializer.Serialize(e, EventJson.Options));
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), _stop.Token); }
            catch (OperationCanceledException) { break; }
            await FlushAsync();
        }
    }

    public async Task FlushAsync()
    {
        await _flush.WaitAsync();
        try
        {
            string[] batch;
            lock (_buffer)
            {
                if (_buffer.Count == 0)
                    return;
                batch = _buffer.ToArray();
            }
            try
            {
                await _run.AppendEvents(batch);
                lock (_buffer)
                    _buffer.RemoveRange(0, batch.Length);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("could not send {Count} events yet: {Error}", batch.Length, ex.Message);
            }
        }
        finally
        {
            _flush.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        await FlushAsync();
        _stop.Dispose();
    }
}

/// <summary>The warm environments under a flock home, as the agent reports them.</summary>
public static class WarmEnvScan
{
    public static WarmEnvInfo[] Scan(string flockHome)
    {
        var result = new List<WarmEnvInfo>();
        if (!Directory.Exists(flockHome))
            return [];
        try
        {
            foreach (var envRoot in Directory.EnumerateDirectories(flockHome).Select(r => Path.Combine(r, "env")).Where(Directory.Exists))
            {
                var repo = Path.GetFileName(Path.GetDirectoryName(envRoot)!);
                foreach (var dir in Directory.EnumerateDirectories(envRoot))
                {
                    var pidFile = Path.Combine(dir, "apphost.pid");
                    if (!File.Exists(pidFile))
                        continue;
                    var alive = int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid) && Directory.Exists($"/proc/{pid}");
                    var ready = false;
                    var envJson = Path.Combine(dir, "env.json");
                    if (alive && File.Exists(envJson))
                    {
                        try { ready = EnvFile.Parse(File.ReadAllText(envJson)).Ready; }
                        catch (EnvFileException) { }
                    }
                    var ports = File.Exists(Path.Combine(dir, "ports.json")) ? EnvPorts.TryParse(File.ReadAllText(Path.Combine(dir, "ports.json"))) : null;
                    result.Add(new WarmEnvInfo(repo, Path.GetFileName(dir), alive, ready, ports is null ? null : $":{ports.Dashboard}"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result.ToArray();
    }
}
