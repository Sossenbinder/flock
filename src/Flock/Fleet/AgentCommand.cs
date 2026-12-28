using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
/// handler with one that stops the host, and then starts anew (<see cref="ProcessImage"/>), so a machine rejoins by itself.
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
            var host = BuildHost(cfg, tls, options, monitor, store, images, advertise, await NewestSiloAsync(cfg, tls, advertise, ct));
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
                try
                {
                    var membership = host.Services.GetRequiredService<Orleans.Runtime.IClusterMembershipService>();
                    var worker = host.Services.GetServices<IHostedService>().OfType<AgentWorker>().Single();
                    var ahead = false;
                    await StoreForgotAsync(async c =>
                    {
                        if (ahead = worker.Idle && host.Services.GetRequiredService<TimeProvider>() is SteadyTime { TooFarAhead: true })
                            return true;
                        // First what this silo believes: it learns of a new one from the store.
                        var here = membership.CurrentSnapshot.Members.Values.Where(m => m.Status == Orleans.Runtime.SiloStatus.Active).Select(m => m.SiloAddress.ToParsableString()).ToList();
                        return await FleetDiagnostics.ReadAsync(cfg, tls, c) is { StoreProblem: null } r
                            && ListLost(here, r.Members.Where(m => m.Protocol == FleetProtocol.Version).Select(m => m.Address));
                    }, TimeSpan.FromSeconds(30), either.Token);
                    logger.LogWarning("agent {Name}: {Why}", name, ahead ? "this machine's clock was set back by minutes, and by its old time others could not join"
                        : "the store has lost the fleet's member list (was its data deleted?)");
                }
                catch (OperationCanceledException) { }
            }
            var stopping = host.StopAsync(CancellationToken.None);
            var work = host.Services.GetServices<IHostedService>().OfType<AgentWorker>().Single().ExecuteTask ?? Task.CompletedTask;
            var stopped = await LeaveAsync(stopping, work, c => FleetDiagnostics.StoreAnswersAsync(cfg, c), TimeSpan.FromSeconds(45), ct);
            if (!stopped)
                logger.LogWarning("agent {Name}: the store does not answer; stopped without telling the fleet, which notices by itself", name);
            if (ct.IsCancellationRequested)
                break;
            logger.LogWarning("agent {Name}: the silo stopped (declared dead or a fatal error); rejoining as a new silo in 5 s", name);
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
            ProcessImage.StartAgain();
            host.Dispose(); // not in a process of its own (a test): a new silo in this one
        }
        return ExitCodes.Passed;
    }

    /// <summary>
    /// Whether the store's member list is not the one this silo joined: it is empty, or a member is missing that counts as active
    /// here (Orleans marks the dead, it does not delete them). A silo that died just when the list was lost would stay alive for
    /// the others for ever, with all the grains it held: they cannot mark as dead what is not on the list.
    /// </summary>
    public static bool ListLost(IReadOnlyCollection<string> activeHere, IEnumerable<string> list)
    {
        var listed = list.ToHashSet(StringComparer.Ordinal);
        return listed.Count == 0 || activeHere.Any(a => !listed.Contains(a));
    }

    /// <summary>
    /// Returns once the store has twice in a row answered without the members of the fleet. Orleans does not join again by itself
    /// when its member list is gone; it would write to nothing for ever, and no client would find the agent.
    /// </summary>
    public static async Task StoreForgotAsync(Func<CancellationToken, Task<bool>> noMembers, TimeSpan every, CancellationToken ct)
    {
        for (var times = 0; times < 2;)
        {
            await Task.Delay(every, ct);
            try { times = await noMembers(ct) ? times + 1 : 0; }
            catch (Exception) when (!ct.IsCancellationRequested) { times = 0; }
        }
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

    /// <summary>
    /// The highest generation the store knows of a silo at this machine's address; 0 when it knows none or does not answer. A
    /// generation is the time of the start, and of two silos at one address the older one counts as dead: an agent started while
    /// the clock was ahead would keep every later one out of the fleet until that time has come.
    /// </summary>
    private static async Task<int> NewestSiloAsync(FleetConfig cfg, FleetTls tls, System.Net.IPAddress advertise, CancellationToken ct)
    {
        try
        {
            var report = await FleetDiagnostics.ReadAsync(cfg, tls, ct);
            return NewestGeneration(report.Members.Where(m => m.Protocol == FleetProtocol.Version).Select(m => m.Address), $"{advertise}:{cfg.SiloPort}");
        }
        catch (Exception) { return 0; } // starting the silo says what is wrong
    }

    public static int NewestGeneration(IEnumerable<string> addresses, string endpoint) =>
        addresses.Select(a => a.Split('@')).Where(p => p.Length == 2 && p[0] == endpoint).Select(p => int.TryParse(p[1], out var g) ? g : 0).DefaultIfEmpty().Max();

    private sealed record SiloDetails(string Name, string ClusterId, SiloAddress SiloAddress, SiloAddress GatewayAddress) : ILocalSiloDetails
    {
        public string DnsHostName => System.Net.Dns.GetHostName();
    }

    private static IHost BuildHost(FleetConfig cfg, FleetTls tls, AgentOptions options, ResourceMonitor monitor, ContentStore store, ImageShare images,
        System.Net.IPAddress advertise, int newest)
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
        if (newest >= SiloAddress.AllocateNewGeneration())
            builder.Services.AddSingleton<ILocalSiloDetails>(new SiloDetails(options.Name, cfg.OrleansClusterId, SiloAddress.New(advertise, cfg.SiloPort, newest + 1),
                SiloAddress.New(advertise, cfg.GatewayPort, newest + 1)));
        return builder.Build();
    }

    public static string FirstLine(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null && inner is AggregateException or OrleansException)
            inner = inner.InnerException;
        // Orleans quotes the whole request it turned down.
        return inner.Message.Split('\n')[0].Split(" The rejected message is ")[0].Trim();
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
