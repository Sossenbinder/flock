using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

public sealed record FleetRunResult(ScheduleResult? Schedule, List<HostSummary> Hosts, int? ErrorExit);

/// <summary>
/// The client half of <c>flock test --fleet</c>: serves the snapshot and receives results on its HTTPS endpoint,
/// connects to the fleet as an Orleans client, starts the run grain and turns its event stream into the same
/// events.jsonl lines and log lines as SSH mode. Agents do the rest.
/// </summary>
public static class FleetRun
{
    /// <summary>What flock says when the port agents fetch from and send results to is taken.</summary>
    public static string ClientPortInUse(int port) =>
        $"flock: port {port} (agents fetch the snapshot and send results there) is in use, by another flock test perhaps; " +
        $"wait for it, or pass --client-port <free port> (and open it in the firewall)";

    /// <summary>How many ports from the client port on a run tries when <c>--client-port</c> is not given.</summary>
    public const int ClientPorts = 4;

    public static string ClientPortsInUse(int port, int count) =>
        $"flock: ports {port} to {port + count - 1} (agents fetch the snapshot and send results there) are in use, by other flock tests perhaps; " +
        $"wait for one, or pass --client-port <free port> (and open it in the firewall)";

    /// <summary>True for Kestrel's "address already in use" failure.</summary>
    public static bool IsAddressInUse(Exception ex) =>
        ex is IOException && (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException
                              || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase));

    public static async Task<FleetRunResult> ExecuteAsync(RunContext run, string planJson, RunEventLog events, FleetConfig cfg,
        FleetTls tls, TestRunOptions o, Action<string> log, CancellationToken ct)
    {
        // Per run, without editing fleet.json: which address and port agents fetch from and send results to.
        cfg = cfg with { Advertise = o.ClientAdvertise ?? cfg.Advertise, ClientPort = o.ClientPort ?? cfg.ClientPort };
        var gitDir = await Git.RunAsync(run.RepoRoot, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        // A push run (fleet.json "transfer": "push", or --push) opens no port: code and results go over SSH, out from here.
        var push = o.Push || string.Equals(cfg.Transfer, "push", StringComparison.OrdinalIgnoreCase);
        // Without --client-port, the next ports are tried, so concurrent runs from one machine each get one; add-machine's
        // firewall step opens all of them.
        FleetServer? started = null;
        var tries = o.ClientPort is null ? ClientPorts : 1;
        for (var i = 0; !push && started is null; i++)
        {
            try { started = await FleetServer.StartAsync(tls, cfg.ClientPort + i, log, ct); }
            catch (IOException ex) when (IsAddressInUse(ex))
            {
                if (i + 1 >= tries)
                {
                    log(tries == 1 ? ClientPortInUse(cfg.ClientPort) : ClientPortsInUse(cfg.ClientPort, tries));
                    return new FleetRunResult(null, [], ExitCodes.Usage);
                }
                continue;
            }
            if (i > 0)
            {
                log($"port {cfg.ClientPort} is in use (another flock test?); this run uses {cfg.ClientPort + i} " +
                    "(agents behind this machine's firewall need it open: add-machine prints the step for 7480 to 7483)");
                cfg = cfg with { ClientPort = cfg.ClientPort + i };
            }
        }
        await using var server = started;
        var transfers = new Dictionary<string, (long Bytes, double Seconds)>(StringComparer.Ordinal);
        server?.Serve(new ServedRun(run.RunId, gitDir, run.LocalRunDir, (machine, bytes, seconds) =>
        {
            if (machine.EndsWith(":error", StringComparison.Ordinal))
                return;
            lock (transfers)
                transfers[machine] = (bytes, seconds);
            log($"[{machine}] git fetch: sent {FormatBytes(bytes)} in {seconds:0.0} s");
            events.Append(new RunEvent { Type = EventTypes.CodeTransferred, Host = machine, Bytes = bytes, DurationSeconds = Math.Round(seconds, 2) });
        }));
        var baseUrl = push ? "" : $"https://{cfg.Advertise}:{cfg.ClientPort}";
        IReadOnlyDictionary<string, RegisteredMachine> registry = new Dictionary<string, RegisteredMachine>();
        if (push)
        {
            try { registry = MachineRegistry.Load(o.FleetFile).ToDictionary(m => m.Name, StringComparer.Ordinal); }
            catch (FleetConfigException ex) { log($"warning: {ex.Message}"); }
            var registered = registry.Count;
            // An agent on this machine (flock fleet install-agent) is reached without SSH.
            if (cfg.Name is { } self && !registry.ContainsKey(self))
                registry = new Dictionary<string, RegisteredMachine>(registry, StringComparer.Ordinal) { [self] = new RegisteredMachine(self, "") };
            if (registry.Count == 0)
            {
                log($"flock: a push run needs the machines in {MachineRegistry.PathFor(o.FleetFile)} (flock fleet add-machine records them), and it is empty; " +
                    "pass --client-port for a pull run, or set \"transfer\": \"pull\" in fleet.json");
                return new FleetRunResult(null, [], ExitCodes.Usage);
            }
            log($"push run: no inbound port here; the snapshot goes to each agent with git push over SSH and results come back " +
                $"with scp ({Scheduler.Plural(registered, "machine")} in {MachineRegistry.PathFor(o.FleetFile)}" +
                (registry.Count > registered ? ", and this machine's own agent)" : ")"));
        }
        else
            log($"serving the snapshot and receiving results at {baseUrl} (mutual TLS)");

        using var host = await ConnectAsync(cfg, tls, log, ct);
        if (host is null)
            return new FleetRunResult(null, [], ct.IsCancellationRequested ? ExitCodes.Cancelled : ExitCodes.Failed);
        var grains = host.Services.GetRequiredService<IClusterClient>();
        var grain = grains.GetGrain<IRunGrain>(run.RunId);
        var fleetGrain = grains.GetGrain<IFleetGrain>(IFleetGrain.Key);

        var timeout = new SchedulerOptions();
        var spec = new RunSpec(run.RunId, run.Plan.RepoName, run.Commit, planJson, run.BaseRunsettings, run.EnvKey, run.EnvKeyError,
            push ? "" : $"{baseUrl}/git/{run.RunId}", push ? "" : $"{baseUrl}/runs/{run.RunId}/results", FleetProtocol.FlockVersion, FleetProtocol.Version,
            timeout.ShardTimeout.TotalSeconds, timeout.MaxAttempts, timeout.RetryFailedTestsOnly,
            // A push run can only reach the machines it can push to: the others are not let in, so they do not sit in the
            // run waiting for a push that never comes.
            push ? [.. registry.Keys.Where(k => o.Hosts is not { Count: > 0 } only || only.Contains(k))]
                 : o.Hosts is { Count: > 0 } only2 ? only2.ToArray() : null, push);
        if (!await RetryAsync(() => grain.Start(spec), "start the run", log, ct))
            return new FleetRunResult(null, [], ct.IsCancellationRequested ? ExitCodes.Cancelled : ExitCodes.Failed);

        var pushed = new HashSet<string>(StringComparer.Ordinal);
        var pushes = new List<Task>();
        var homes = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        async Task PushToAsync(string machine)
        {
            // A push that fails (SSH hiccup, a status not published yet) is tried again; the agent waits meanwhile.
            for (var attempt = 1; attempt <= 3 && !ct.IsCancellationRequested; attempt++)
            {
                if (await PushOnceAsync(machine, last: attempt == 3))
                    return;
                try { await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
        async Task<bool> PushOnceAsync(string machine, bool last)
        {
            if (!registry.TryGetValue(machine, out var reg))
            {
                log($"[{machine}] cannot push the snapshot to it: not in {MachineRegistry.PathFor(o.FleetFile)} (flock fleet add-machine " +
                    $"records machines there)");
                return true;
            }
            try
            {
                var home = (await fleetGrain.GetMachines()).FirstOrDefault(x => x.Status.Name == machine)?.Status.FlockHome;
                if (home is null)
                {
                    if (last)
                        log($"[{machine}] cannot push the snapshot to it: its agent does not say where its flock home is (update it: flock fleet update)");
                    return false;
                }
                homes[machine] = home;
                var sw = Stopwatch.StartNew();
                var r = await PushTransfer.PushAsync(reg, home, run.Plan.RepoName, run.RepoRoot, run.Commit, run.RunId, ct);
                if (r.Ok)
                {
                    var size = PushTransfer.PushedSize(r.StdErr);
                    log($"[{machine}] git push over SSH: " +
                        (size is { } z ? $"{Scheduler.Plural(z.Objects, "object")}{(z.Size.Length > 0 ? $", {z.Size}" : "")}" : "nothing new to send") +
                        $" in {sw.Elapsed.TotalSeconds:0.0} s");
                    events.Append(new RunEvent { Type = EventTypes.CodeTransferred, Host = machine, DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2) });
                    return true;
                }
                log($"[{machine}] git push over SSH failed{(last ? "" : ", trying again")}: {r.ErrorText.Split('\n')[0]}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log($"[{machine}] git push over SSH failed{(last ? "" : ", trying again")}: {ex.Message}"); }
            catch (OperationCanceledException) { return true; }
            return false;
        }
        async Task<string?> CopyResultAsync(string machine, string remotePath)
        {
            var name = Path.GetFileName(remotePath);
            try
            {
                // Only a TRX file of this run under the agent's own flock home: the path comes from the agent.
                var home = homes.GetValueOrDefault(machine);
                var allowed = home is not null && PushTransfer.IsResultPath(remotePath, home, run.RunId);
                if (allowed && registry.TryGetValue(machine, out var reg) && PlanParser.SafeName().IsMatch(name) && PlanParser.SafeName().IsMatch(machine)
                    && await PushTransfer.FetchFileAsync(reg.Ssh, remotePath, Path.Combine(run.LocalRunDir, machine, name), ct))
                    return name;
                log($"[{machine}] could not copy {name} from it{(allowed ? " over SSH" : ": not a TRX file of this run under its flock home")}");
            }
            catch (Exception ex)
            {
                // Ctrl+C (the loop's cancel path takes over), no scp, a full disk: the attempt counts without its TRX.
                if (!ct.IsCancellationRequested)
                    log($"[{machine}] could not copy {name} from it: {ex.Message}");
            }
            return null;
        }

        string? noAgentReason = null;
        try
        {
            var machines = await fleetGrain.GetMachines();
            log($"fleet {cfg.OrleansClusterId}: {machines.Count(m => m.Online)} agent(s) online"
                + (machines.Length > 0 ? ": " + string.Join(", ", machines.Where(m => m.Online).Select(Describe)) : ""));
            if (!machines.Any(m => m.Online))
            {
                noAgentReason = await FleetDiagnostics.ExplainNoAgentsAsync(cfg, tls, ct);
                if (noAgentReason is not null)
                    log($"warning: {noAgentReason}; waiting up to {o.AgentWaitSeconds} s for one");
            }
        }
        catch (Exception ex) { log($"warning: cannot list the fleet's machines: {ex.Message}"); }

        var shards = run.Plan.Shards.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var recorder = new RunRecorder(events);
        var inRun = new HashSet<string>(StringComparer.Ordinal);
        var lost = new HashSet<string>(StringComparer.Ordinal);
        long since = 0;
        var noAgentSince = Stopwatch.StartNew();
        var lastMachines = Stopwatch.StartNew();
        // A cancel stays owed until the run grain took it: a coordinator that is moving would otherwise lose Ctrl+C,
        // or the give-up below, for good.
        var cancel = new PendingCancel(TimeSpan.FromMinutes(2));
        string? lastError = null;
        string[]? lastMissing = null;
        var errorSince = (Stopwatch?)null;
        while (true)
        {
            if (ct.IsCancellationRequested && cancel.Reason is null)
            {
                cancel.Request("cancelled by the client");
                log("cancelling the run; agents kill their attempts");
            }
            if (!await cancel.TrySendAsync(grain.Cancel, log))
            {
                log("flock: the run coordinator did not take the cancel for 2 minutes; giving up");
                return new FleetRunResult(null, [], ExitCodes.Failed);
            }

            EventPage page;
            try
            {
                page = await grain.GetEvents(since, TimeSpan.FromSeconds(5));
                lastError = null;
                errorSince = null;
            }
            catch (Exception ex)
            {
                // The coordinator may be moving to another silo after its machine died; keep asking.
                var error = AgentCommand.FirstLine(ex);
                if (error != lastError)
                    log($"warning: run coordinator unreachable, retrying: {error}");
                lastError = error;
                errorSince ??= Stopwatch.StartNew();
                if (errorSince.Elapsed > TimeSpan.FromMinutes(5))
                {
                    log("flock: lost the fleet for 5 minutes; giving up");
                    return new FleetRunResult(null, [], ExitCodes.Failed);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
                continue;
            }

            foreach (var pageEvent in page.Events)
            {
                var e = pageEvent;
                since = e.Seq;
                if (push && e is { Kind: FleetEventKind.Finished, Finished: { TrxFile: { } remoteTrx } f } && remoteTrx.StartsWith('/'))
                    e = e with { Finished = f with { TrxFile = await CopyResultAsync(f.Machine, remoteTrx) } };
                Apply(e, shards, recorder, events, inRun, lost, run.LocalRunDir, log);
                if (push)
                    foreach (var m in inRun.Where(pushed.Add).ToList())
                        pushes.Add(PushToAsync(m));
            }

            if (lastMachines.Elapsed > TimeSpan.FromSeconds(5) || page.Events.Any(e => e.Kind == FleetEventKind.Raw))
            {
                lastMachines.Restart();
                await RecordMachinesAsync(fleetGrain, inRun, events);
            }

            if (page.Done)
                break;
            // Machines are in the run but none can take what is left (a required tool is missing everywhere): that
            // counts as no agent, so the run ends after the agent wait unless a machine that has the tool joins.
            var stuck = page.Running == 0 && page.Pending > 0 && page.Unplaceable == page.Pending;
            if (stuck && page.MissingTools is { Length: > 0 } tools && !(lastMissing ?? []).SequenceEqual(tools))
            {
                log($"warning: no machine in the run can take the {page.Pending} queued shard(s); missing: {string.Join(", ", tools)}");
                lastMissing = tools;
            }
            if (!stuck)
                lastMissing = null;
            if ((page.MachinesInRun > 0 || page.Running > 0) && !stuck)
                noAgentSince.Restart();
            else if (cancel.Reason is null)
            {
                // Wait for agents, but not for long when every agent online has already been in the run and left
                // it (all failed to prepare): nobody else is coming.
                var wait = TimeSpan.FromSeconds(o.AgentWaitSeconds);
                // A lost machine may be restarting its silo; only failed preparations end the wait early.
                if (inRun.Count > 0 && lost.Count == 0 && noAgentSince.Elapsed > TimeSpan.FromSeconds(15) && await AllOnlineAlreadyLeftAsync(fleetGrain, inRun))
                    wait = TimeSpan.FromSeconds(15);
                if (noAgentSince.Elapsed > wait)
                {
                    var reason = inRun.Count == 0 ? await FleetDiagnostics.ExplainNoAgentsAsync(cfg, tls, CancellationToken.None) ?? noAgentReason : null;
                    var why = inRun.Count == 0
                        ? $"no agent joined within {wait.TotalSeconds:0} s" + (reason is null ? "" : $" ({reason})")
                        : lastMissing is { Length: > 0 } ? $"no machine in the run can take the queued shards (missing: {string.Join(", ", lastMissing)})"
                        : $"no agent left in the run for {wait.TotalSeconds:0} s";
                    log($"flock: {why}; giving up");
                    cancel.Request(why);
                    if (!await cancel.TrySendAsync(grain.Cancel, log))
                        return new FleetRunResult(null, [], ExitCodes.Failed);
                }
            }
        }

        RunOutcome? outcome = null;
        await RetryAsync(async () => outcome = await grain.Collect(), "collect the run's outcome", log, CancellationToken.None);
        if (outcome is null)
            return new FleetRunResult(null, [], ExitCodes.Failed);
        server?.Stop(run.RunId);
        lock (transfers)
            if (transfers.Count > 0)
                log("code transfer: " + string.Join(", ", transfers.Select(t => $"{t.Key} {FormatBytes(t.Value.Bytes)}")));

        var attempts = outcome.Attempts.Select(a => ToShardAttempt(a, shards, run.LocalRunDir)).ToList();
        var statuses = outcome.Machines.Select(m => new HostRunStatus(m.Name, m.Prepared, m.Error)).ToList();
        var notRun = outcome.NotRun.Where(shards.ContainsKey).Select(id => shards[id]).ToList();
        var schedule = new ScheduleResult(attempts, statuses, notRun, outcome.Cancelled && ct.IsCancellationRequested);
        var hostSummaries = statuses.Select(h => new HostSummary(h.Name, !h.Prepared ? "dropped" : h.Error is null ? "ran" : "lost", h.Error)).ToList();
        if (outcome.Cancelled && !ct.IsCancellationRequested && notRun.Count == 0 && attempts.Count == 0)
            return new FleetRunResult(schedule, hostSummaries, ExitCodes.Failed);
        return new FleetRunResult(schedule, hostSummaries, null);
    }

    /// <summary>Retries a call for up to 2 minutes: the coordinator may be moving after its silo died.</summary>
    private static async Task<bool> RetryAsync(Func<Task> call, string what, Action<string> log, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        for (var delay = 1; ; delay = Math.Min(delay * 2, 10))
        {
            try
            {
                await call();
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && sw.Elapsed < TimeSpan.FromMinutes(2))
            {
                log($"warning: could not {what} yet, retrying: {AgentCommand.FirstLine(ex)}");
            }
            catch (Exception ex)
            {
                log($"flock: could not {what}: {AgentCommand.FirstLine(ex)}");
                return false;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); }
            catch (OperationCanceledException) { return false; }
        }
    }

    private static async Task<bool> AllOnlineAlreadyLeftAsync(IFleetGrain fleet, HashSet<string> inRun)
    {
        try
        {
            var online = (await fleet.GetMachines()).Where(m => m.Online).ToList();
            return online.Count > 0 && online.All(m => inRun.Contains(m.Status.Name));
        }
        catch (Exception) { return false; }
    }

    private static async Task<IHost?> ConnectAsync(FleetConfig cfg, FleetTls tls, Action<string> log, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        // Look first: a store problem ends it now; missing compatible agents are worth saying before waiting.
        // A rejected certificate does not fix itself; an unreachable store may be restarting, so that one gets the 60 s.
        var first = await FleetDiagnostics.DiagnoseAsync(cfg, tls, ct);
        if (first is { Permanent: true })
        {
            log($"flock: cannot connect to fleet {cfg.OrleansClusterId}: {first.Text}");
            return null;
        }
        var why = first?.Text;
        if (why is not null)
            log($"waiting for fleet {cfg.OrleansClusterId}: {why}");
        while (true)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            FleetLogging.Configure(builder.Logging);
            builder.Logging.AddFilter("Orleans", Microsoft.Extensions.Logging.LogLevel.Error);
            builder.Logging.AddFilter("Microsoft.Extensions.Hosting", Microsoft.Extensions.Logging.LogLevel.None);
            builder.UseOrleansClient(c => cfg.ConfigureClient(c, tls));
            var host = builder.Build();
            try
            {
                // Orleans keeps looking for a gateway for minutes; ask again (and re-diagnose) every 20 s instead.
                using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    attempt.CancelAfter(TimeSpan.FromSeconds(20));
                    try { await host.StartAsync(attempt.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("no gateway answered within 20 s"); }
                }
                log($"connected to fleet {cfg.OrleansClusterId} (store {cfg.Redis})");
                return host;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                host.Dispose();
                var d = await FleetDiagnostics.DiagnoseAsync(cfg, tls, ct);
                why = d?.Text ?? AgentCommand.FirstLine(ex);
                if (sw.Elapsed > TimeSpan.FromSeconds(60) || d is { Permanent: true })
                {
                    log($"flock: cannot connect to fleet {cfg.OrleansClusterId}: {why}");
                    return null;
                }
                log($"waiting for fleet {cfg.OrleansClusterId}: {why}");
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException)
            {
                host.Dispose();
                return null;
            }
        }
    }

    private static void Apply(FleetEvent e, Dictionary<string, Shard> shards, RunRecorder recorder, RunEventLog events,
        HashSet<string> inRun, HashSet<string> lost, string localRunDir, Action<string> log)
    {
        switch (e.Kind)
        {
            case FleetEventKind.Raw when e.Json is not null:
                RunEvent? raw;
                try { raw = JsonSerializer.Deserialize<RunEvent>(e.Json, EventJson.Options); }
                catch (JsonException) { return; }
                if (raw is null)
                    return;
                events.Append(raw);
                if (raw.Type == EventTypes.HostDropped && raw.Host is not null && raw.Outcome == "lost")
                    lost.Add(raw.Host);
                if (raw.Type == EventTypes.HostJoined && raw.Host is not null)
                {
                    inRun.Add(raw.Host);
                    lost.Remove(raw.Host);
                    log($"[{raw.Host}] joins ({raw.Slots} slot(s); {raw.Reason})");
                }
                else if (raw.Type == EventTypes.ToolsInstalled)
                    log($"[{raw.Host}] {raw.Reason}");
                else if (raw.Type is EventTypes.HostDropped or EventTypes.HostSkipped)
                    log($"[{raw.Host}] {(raw.Type == EventTypes.HostDropped ? "dropped" : "skipped")}: {raw.Reason}");
                else if (raw.Type is EventTypes.BuildFinished)
                    log($"[{raw.Host}] built {raw.Project} ({raw.DurationSeconds:0} s)");
                else if (raw.Type is EventTypes.BuildFailed)
                    log($"[{raw.Host}] build of {raw.Project} failed");
                else if (raw.Type is EventTypes.EnvReused or EventTypes.EnvReady or EventTypes.EnvFailed or EventTypes.EnvStarting)
                    log($"[{raw.Host}] environment {raw.EnvKey}: {raw.Type switch { EventTypes.EnvReused => $"warm, reused (AppHost up {WarmEnvironment.FormatUptime(raw.UptimeSeconds)})", EventTypes.EnvReady => $"started ({raw.DurationSeconds:0} s)", EventTypes.EnvStarting => "starting", _ => $"failed: {raw.Error?.Split('\n')[0]}" }}");
                else if (raw.Type == EventTypes.RunCancelled)
                    log($"run cancelled: {raw.Reason}");
                else if (raw.Type == EventTypes.CoordinatorActivated)
                    log($"run coordinator on {raw.Host} ({raw.Reason})");
                break;
            case FleetEventKind.Queued when e.ShardId is not null && shards.TryGetValue(e.ShardId, out var q):
                recorder.ShardQueued(q, e.Attempt);
                break;
            case FleetEventKind.Started when e.ShardId is not null && shards.TryGetValue(e.ShardId, out var s):
                recorder.ShardStarted(s, e.Attempt, e.Machine ?? "?", e.Slot);
                log($"[{e.Machine}] {s.Id} started{(e.Attempt > 1 ? $" (attempt {e.Attempt})" : "")}");
                break;
            case FleetEventKind.Finished when e.Finished is { } f && shards.ContainsKey(f.ShardId):
                var attempt = ToShardAttempt(f, shards, localRunDir);
                var retry = e.RetryAttempt is { } n ? new RetryPlan(n, e.RetryTests) : null;
                recorder.ShardFinished(attempt, f.Slot, retry);
                log($"[{f.Machine}] {f.ShardId} {Describe(attempt)}"
                    + (retry is null ? "" : f.Outcome == Outcomes.HostLost ? "; queued again" : retry.Tests is null ? "; retrying the whole shard" : $"; retrying {Scheduler.Plural(retry.Tests.Count, "failed test")}"));
                break;
        }
    }

    private static async Task RecordMachinesAsync(IFleetGrain fleet, HashSet<string> inRun, RunEventLog events)
    {
        if (inRun.Count == 0)
            return;
        try
        {
            foreach (var m in await fleet.GetMachines())
            {
                if (!inRun.Contains(m.Status.Name))
                    continue;
                var s = m.Status;
                events.Append(new RunEvent
                {
                    Type = EventTypes.MachineStatus, Host = s.Name, Cpus = s.Cpus, CpuLoad = s.CpuLoad, MemoryTotalMb = s.MemoryTotalMb,
                    MemoryAvailableMb = s.MemoryAvailableMb, Slots = s.Slots, BusySlots = s.BusySlots, Version = s.Version, Online = m.Online,
                    Tools = s.Tools is { Length: > 0 } t ? t : null, MissingTools = s.MissingTools is { Length: > 0 } mt ? mt : null,
                });
            }
        }
        catch (Exception) { /* status is best effort */ }
    }

    public static ShardAttempt ToShardAttempt(AttemptRecord a, IReadOnlyDictionary<string, Shard> shards, string localRunDir)
    {
        // Names come from agents: only plain file and machine names are used as paths. A push run's record holds the path
        // on the agent; the client copied the file under its name.
        var file = a.TrxFile is { } t && t.StartsWith('/') ? Path.GetFileName(t) : a.TrxFile;
        var trx = file is null || !PlanParser.SafeName().IsMatch(file) || !PlanParser.SafeName().IsMatch(a.Machine)
            ? null
            : Path.Combine(localRunDir, a.Machine, file);
        return new ShardAttempt(shards[a.ShardId], a.Machine, a.Attempt, Outcomes.ToAttemptOutcome(a.Outcome), TimeSpan.FromSeconds(a.DurationSeconds),
            a.ExitCode, trx is not null && File.Exists(trx) ? trx : null, a.Output, a.RetriedTests);
    }

    private static string Describe(ShardAttempt a) => a.Outcome switch
    {
        AttemptOutcome.Passed => $"passed ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.Failed => $"failed ({a.Duration.TotalSeconds:0} s{(a.ExitCode is { } c ? $", exit {c}" : "")})",
        AttemptOutcome.TimedOut => $"timed out ({a.Duration.TotalSeconds:0} s)",
        AttemptOutcome.HostLost => $"lost its machine after {a.Duration.TotalSeconds:0} s ({a.Output?.Split('\n')[0]})",
        _ => "cancelled",
    };

    internal static string Describe(MachineView m) =>
        $"{m.Status.Name} ({m.Status.Slots} slot(s), {m.Status.Cpus:0.#} CPUs at {m.Status.CpuLoad:P0}, {m.Status.MemoryAvailableMb} MB free)";

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        _ => $"{bytes / (1024.0 * 1024):0.0} MiB",
    };
}

/// <summary>
/// A cancel the client owes the run grain: sent again on every turn of the event loop until the grain takes it, and
/// given up (the caller fails the run) once it has failed for <paramref name="giveUpAfter"/>.
/// </summary>
public sealed class PendingCancel(TimeSpan giveUpAfter)
{
    private Stopwatch? _failingSince;

    public string? Reason { get; private set; }
    public bool Sent { get; private set; }

    /// <summary>The first reason counts; a later one (Ctrl+C after a give-up) changes nothing.</summary>
    public void Request(string reason) => Reason ??= reason;

    /// <summary>False when sending has failed for longer than the give-up time; true otherwise (sent, nothing to send, or retry later).</summary>
    public async Task<bool> TrySendAsync(Func<string, Task> cancel, Action<string> log)
    {
        if (Reason is null || Sent)
            return true;
        try
        {
            await cancel(Reason);
            Sent = true;
            return true;
        }
        catch (Exception ex)
        {
            if (_failingSince is null)
                log($"warning: could not cancel the run yet, retrying: {AgentCommand.FirstLine(ex)}");
            _failingSince ??= Stopwatch.StartNew();
            return _failingSince.Elapsed <= giveUpAfter;
        }
    }
}
