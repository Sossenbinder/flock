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
        var advertise = FleetConfig.ResolveAdvertise(cfg.Advertise);
        var monitor = new ResourceMonitor();
        monitor.Sample();
        // One store for the agent's life: it outlives a silo that rejoins, and its "last received" with it.
        var store = new ContentStore(Path.Combine(flockHome, "store"));

        var backoff = TimeSpan.FromSeconds(5);
        var generation = 0;
        while (!ct.IsCancellationRequested)
        {
            generation++;
            using var host = BuildHost(cfg, tls, options, monitor, store, advertise);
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
            await host.StopAsync(CancellationToken.None);
            if (ct.IsCancellationRequested)
                break;
            logger.LogWarning("agent {Name}: the silo stopped (declared dead or a fatal error); rejoining as a new silo in 5 s", name);
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
        return ExitCodes.Passed;
    }

    private static IHost BuildHost(FleetConfig cfg, FleetTls tls, AgentOptions options, ResourceMonitor monitor, ContentStore store,
        System.Net.IPAddress advertise)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        FleetLogging.Configure(builder.Logging);
        builder.Services.AddSingleton(monitor);
        builder.Services.AddSingleton(store);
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
        logging.AddFilter("Polly", LogLevel.Warning);
    }
}

/// <summary>
/// The agent's work: publish the machine's status to its <see cref="IMachineGrain"/> every 2 s, find runs in the
/// <see cref="IFleetGrain"/>, join them, prepare (git fetch from the client, worktree, build, warm environment, all
/// through the same host-side code as SSH mode), and pull shards while it has free slots.
/// </summary>
public sealed class AgentWorker(
    IGrainFactory grains,
    ILocalSiloDetails silo,
    AgentOptions options,
    FleetTls tls,
    ResourceMonitor monitor,
    ILogger<AgentWorker> logger) : BackgroundService
{
    private readonly SemaphoreSlim _slots = new(options.Slots, options.Slots);
    private readonly ConcurrentDictionary<string, Task> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _skipUntil = new(StringComparer.Ordinal);
    // Runs this agent left because their coordinator stayed unreachable: it joins them again once they answer.
    private readonly ConcurrentDictionary<string, byte> _orphaned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _joined = new(StringComparer.Ordinal);
    private readonly HttpClient _http = CreateHttpClient(tls);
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

    public static HttpClient CreateHttpClient(FleetTls tls) => new(new SocketsHttpHandler
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            ClientCertificates = new X509CertificateCollection { tls.Node },
            RemoteCertificateValidationCallback = (_, cert, _, errors) => tls.ValidateRemote(cert, errors),
        },
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    { Timeout = TimeSpan.FromMinutes(5) };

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
        while (!ct.IsCancellationRequested)
        {
            sample = monitor.Sample();
            if (tick++ % 15 == 14)
                await ProbeToolsAsync(ct);
            try
            {
                var drain = await machine.Report(Status(sample));
                if (drain != _drain)
                    logger.LogInformation("agent {Name}: {State}", Name, drain ? "draining: no new shards" : "taking shards again");
                _drain = drain;

                // A draining machine finishes what it runs and joins nothing new.
                foreach (var run in _drain ? [] : await fleet.GetActiveRuns())
                {
                    if (_runs.ContainsKey(run.RunId) || (_skipUntil.TryGetValue(run.RunId, out var until) && until > DateTimeOffset.UtcNow))
                        continue;
                    _runs[run.RunId] = Task.Run(() => RunAsync(run, ct), CancellationToken.None);
                }
                lastError = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var error = AgentCommand.FirstLine(ex);
                if (error != lastError)
                    logger.LogWarning("agent {Name}: cannot reach the fleet: {Error}", Name, error);
                lastError = error;
            }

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

    private MachineStatus Status(ResourceSample s) => new(
        Name, SiloId, FleetProtocol.FlockVersion, FleetProtocol.Version, s.Cpus, s.CpuLoad, s.MemoryTotalMb, s.MemoryAvailableMb,
        options.Slots, Volatile.Read(ref _busy), _docker, _dotnet, _envs, _joined.Keys.ToArray(), DateTimeOffset.UtcNow,
        _tools.Known.Where(t => t.Value).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray(),
        _tools.Known.Where(t => !t.Value).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray(),
        options.Transient, FleetProtocol.FlockBuild, options.FlockHome);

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
        var executor = new RemoteHostExecutor(remote, context, m => logger.LogInformation("{Message}", m), sink,
            c => FetchAsync(spec, plan.RepoName, c), extra);
        _joined[spec.RunId] = 1;
        try
        {
            try
            {
                await executor.PrepareAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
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
                ToolInstaller.Result installed;
                try { installed = await ToolInstaller.InstallAsync(Path.Combine(options.FlockHome, plan.RepoName, $"wt-{wt}"), joinedMissing, _tools, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    installed = new ToolInstaller.Result([], joinedMissing, [$"installing failed: {AgentCommand.FirstLine(ex)}"]);
                }
                if (installed.Installed.Count > 0 || installed.Notes.Count > 0)
                    sink.Append(new RunEvent
                    {
                        Type = EventTypes.ToolsInstalled, Host = Name,
                        Reason = (installed.Installed.Count > 0 ? $"installed without root: {string.Join(", ", installed.Installed)}" : "installed nothing") +
                                 (installed.Notes.Count > 0 ? "; " + string.Join("; ", installed.Notes) : ""),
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
            await executor.DisposeAsync();
            await sink.FlushAsync();
        }
    }

    private static (long Files, long Bytes) ObjectsSize(string mirror)
    {
        try
        {
            var files = new DirectoryInfo(Path.Combine(mirror, "objects"))
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
            return (files.Count, files.Sum(f => f.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (0, 0); }
    }

    /// <summary>How long an agent in a push run waits without any sign of the client's push before it gives up preparing.</summary>
    public static readonly TimeSpan PushWait = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Fetches the run's snapshot from the client's smart-HTTP endpoint into the mirror (only missing objects travel), or,
    /// in a push run, waits for the client to push it there over SSH.
    /// </summary>
    private async Task<ScriptResult> FetchAsync(RunSpec spec, string repo, CancellationToken ct)
    {
        var mirror = Path.Combine(options.FlockHome, repo, "mirror.git");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (spec.Push)
        {
            // Waits PushWait from the last sign of a push arriving (git writes new objects first), so a long first push of
            // a big repository over a slow link is not cut off.
            var progress = (Files: -1L, Bytes: -1L);
            var quiet = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var have = await Cli.Wrap("git").WithArguments(["-C", mirror, "rev-parse", "-q", "--verify", $"refs/flock/{spec.RunId}^{{commit}}"])
                    .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
                if (have.ExitCode == 0 && have.StandardOutput.Trim() == spec.Commit)
                    break;
                var now = ObjectsSize(mirror);
                if (now != progress)
                {
                    progress = now;
                    quiet.Restart();
                }
                if (quiet.Elapsed > PushWait)
                    return new ScriptResult(1, "", $"the client did not push the snapshot within {PushWait.TotalMinutes:0} minutes " +
                        $"(a push run needs this machine in the client's machines.json and SSH access to it)");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
            await Cli.Wrap("git").WithArguments(["-C", mirror, "update-ref", "refs/flock/last", spec.Commit])
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            logger.LogInformation("[{Name}] the client pushed {Commit} after {Seconds:0.0} s", Name, spec.Commit[..12], sw.Elapsed.TotalSeconds);
            return new ScriptResult(0, "", "");
        }
        var r = await Cli.Wrap("git")
            .WithArguments([
                "-C", mirror,
                "-c", $"http.sslCAInfo={tls.CaPath}", "-c", $"http.sslCert={tls.CertPath}", "-c", $"http.sslKey={tls.KeyPath}",
                "-c", "http.sslVerify=true", "-c", "protocol.version=2",
                "fetch", "--no-tags", "--no-write-fetch-head", "--quiet", spec.GitUrl, $"+{spec.Commit}:refs/flock/{spec.RunId}",
            ])
            .WithEnvironmentVariables(e => e.Set("GIT_TERMINAL_PROMPT", "0"))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        if (r.ExitCode == 0)
        {
            // The next fetch negotiates from here, so it only brings the objects that changed.
            await Cli.Wrap("git").WithArguments(["-C", mirror, "update-ref", "refs/flock/last", spec.Commit])
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            logger.LogInformation("[{Name}] fetched {Commit} from the client in {Seconds:0.0} s", Name, spec.Commit[..12], sw.Elapsed.TotalSeconds);
        }
        return new ScriptResult(r.ExitCode, r.StandardOutput, r.StandardError);
    }

    // ------------------------------------------------------------------ slots

    private async Task SlotLoopAsync(IRunGrain run, RunSpec spec, DateTimeOffset runStarted, RemoteHostExecutor executor, int slot, CancellationToken ct)
    {
        var unreachableSince = (DateTimeOffset?)null;
        var deferredSince = (DateTimeOffset?)null;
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
                    if (deferredSince is null)
                        logger.LogInformation("[{Name}] slot {Slot}: leaving shards of run {RunId} to others: {Reason}", Name, slot, spec.RunId, defer);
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
        try
        {
            var r = await executor.RunShardAsync(toRun, lease.Attempt, attemptCt.Token);
            outcome = r.Succeeded ? Outcomes.Passed : Outcomes.Failed;
            (exitCode, trx, output) = (r.ExitCode, r.TrxPath, r.Output);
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
            string? trxName = null;
            if (!revoked && trx is not null && File.Exists(trx) && spec.Push)
                trxName = Path.GetFullPath(trx); // the client copies it from here
            else if (!revoked && trx is not null && File.Exists(trx) && await UploadAsync(spec, trx, ct.IsCancellationRequested ? 1 : 3))
                trxName = Path.GetFileName(trx);
            if (output is { Length: > 4000 })
                output = "…" + output[^4000..];
            var report = new AttemptReport(outcome, sw.Elapsed.TotalSeconds, exitCode, trxName, output, failedTests);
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

    private async Task<bool> UploadAsync(RunSpec spec, string path, int tries)
    {
        var ct = CancellationToken.None;
        var url = $"{spec.ResultsUrl}/{Uri.EscapeDataString(Name)}/{Uri.EscapeDataString(Path.GetFileName(path))}";
        for (var i = 1; i <= tries; i++)
        {
            try
            {
                await using var file = File.OpenRead(path);
                using var r = await _http.PutAsync(url, new StreamContent(file), ct);
                if (r.IsSuccessStatusCode)
                    return true;
                logger.LogWarning("[{Name}] upload of {File} failed: HTTP {Status}", Name, Path.GetFileName(path), (int)r.StatusCode);
            }
            catch (Exception ex)
            {
                logger.LogWarning("[{Name}] upload of {File} failed: {Error}", Name, Path.GetFileName(path), ex.Message);
            }
            if (i < tries)
                await Task.Delay(TimeSpan.FromSeconds(i), ct);
        }
        return false;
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

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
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
