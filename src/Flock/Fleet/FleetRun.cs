using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

public sealed record FleetRunResult(ScheduleResult? Schedule, List<HostSummary> Hosts, int? ErrorExit);

/// <summary>
/// The client half of <c>flock test --fleet</c>: connects to the fleet as an Orleans client, starts the run grain, sends
/// each machine that joins the code it lacks (<see cref="ContentDistribution"/>), reads results back from the machines'
/// content stores, and turns the run's event stream into the same events.jsonl lines and log lines as SSH mode.
/// Agents do the rest.
/// </summary>
public static class FleetRun
{
    /// <summary>How long a finished run waits for results on a machine that does not answer: an agent is back sooner after a restart.</summary>
    private static readonly TimeSpan ResultsWait = TimeSpan.FromSeconds(90);

    public static async Task<FleetRunResult> ExecuteAsync(RunContext run, string planJson, RunEventLog events, FleetConfig cfg,
        FleetTls tls, TestRunOptions o, SchedulerOptions scheduling, Action<string> log, CancellationToken ct)
    {
        // Code and results travel through the machines' content grains over the cluster's own connections: this
        // machine opens no port and needs no SSH for a run.
        Manifest manifest;
        try { manifest = await Manifest.FromGitAsync(run.RepoRoot, run.Commit, ct); }
        catch (Exception ex) when (ex is GitException or ManifestException)
        {
            log($"flock: cannot list the snapshot's files: {ex.Message}");
            return new FleetRunResult(null, [], ExitCodes.Usage);
        }

        using var host = await ConnectAsync(cfg, tls, log, ct);
        if (host is null)
            return new FleetRunResult(null, [], ct.IsCancellationRequested ? ExitCodes.Cancelled : ExitCodes.Failed);
        var grains = host.Services.GetRequiredService<IClusterClient>();
        var grain = grains.GetGrain<IRunGrain>(run.RunId);
        var fleetGrain = grains.GetGrain<IFleetGrain>(IFleetGrain.Key);
        var content = new ContentDistribution(grains, run.RepoRoot, manifest, run.RunId);
        log($"snapshot: {Scheduler.Plural(manifest.Entries.Count, "file")}, {FormatBytes(manifest.TotalBytes)}; each machine gets what it lacks, " +
            "from a machine that has it or from here");

        var spec = new RunSpec(run.RunId, run.Plan.RepoName, run.Commit, planJson, run.BaseRunsettings, run.EnvKey, run.EnvKeyError,
            "", "", FleetProtocol.FlockVersion, FleetProtocol.Version,
            scheduling.ShardTimeout.TotalSeconds, scheduling.MaxAttempts, scheduling.RetryFailedTestsOnly,
            o.Hosts is { Count: > 0 } only ? only.ToArray() : null, ManifestId: content.ManifestId, Repository: run.Repository);
        if (!await RetryAsync(() => grain.Start(spec), "start the run", log, ct))
            return new FleetRunResult(null, [], ct.IsCancellationRequested ? ExitCodes.Cancelled : ExitCodes.Failed);
        // Which online machines already have the code, before any of them joins: the first to join copies from them.
        try { content.Survey((await fleetGrain.GetMachines()).Where(m => m.Online).Select(m => m.Status.Name)); }
        catch (Exception) { /* the joins tell it as they come */ }

        var syncs = new List<Task>();
        var syncing = new Dictionary<string, Task>(StringComparer.Ordinal);
        // Each machine's cluster traffic from when it joined (its content grain reports its process's counters).
        var machineTraffic = new System.Collections.Concurrent.ConcurrentDictionary<string, Traffic>(StringComparer.Ordinal);
        var reports = new List<SyncReport>();
        // Transfers end with the run: a machine still waiting for content then has nothing to wait for.
        using var syncCt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task SyncAsync(string machine)
        {
            // A failed transfer (the machine's silo restarting, say) is tried again; its agent waits meanwhile.
            for (var attempt = 1; attempt <= 3 && !syncCt.IsCancellationRequested; attempt++)
            {
                try
                {
                    // From this (re)join: a restarted agent's counters start again from zero.
                    if (attempt == 1)
                        machineTraffic[machine] = await grains.GetGrain<IContentGrain>(machine).Traffic();
                    var r = await content.SyncAsync(machine, syncCt.Token);
                    lock (reports)
                        reports.Add(r);
                    log($"[{machine}] code: {DescribeSync(r)}");
                    foreach (var e in r.PeerErrors ?? [])
                        log($"[{machine}] copying from {e}; sent from here instead");
                    var fromPeers = r.FromPeers.Values.Sum();
                    events.Append(new RunEvent
                    {
                        Type = EventTypes.CodeTransferred, Host = machine, Bytes = r.FromClient + fromPeers, PeerBytes = fromPeers,
                        DurationSeconds = Math.Round(r.Took.TotalSeconds, 2),
                        Sources = TransferSources(r.FromClient, r.FromPeers),
                    });
                    return;
                }
                catch (OperationCanceledException) when (syncCt.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log($"[{machine}] code transfer failed{(attempt == 3 ? "" : ", trying again")}: {AgentCommand.FirstLine(ex)}");
                }
                try { await Task.Delay(TimeSpan.FromSeconds(3 * attempt), syncCt.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
        var owed = new Dictionary<string, (string Machine, string Id)>(StringComparer.Ordinal);
        async Task<string?> FetchResultAsync(string machine, string id, string name)
        {
            // Names come from agents: only plain file and machine names become paths.
            if (!PlanParser.SafeName().IsMatch(name) || !PlanParser.SafeName().IsMatch(machine) || !ContentId.IsValid(id))
                return null;
            var path = Path.Combine(run.LocalRunDir, machine, name);
            if (await TryFetchAsync(machine, id, path) is not { } error)
                return name;
            // Its agent restarts, or the machine went away: the results are in its store, so once more at the end. A pass without
            // them does not count (Results.Summarize).
            if (!ct.IsCancellationRequested)
            {
                log($"[{machine}] could not get {name} from it yet: {error}");
                owed[path] = (machine, id);
            }
            return name;
        }
        async Task<string?> TryFetchAsync(string machine, string id, string path)
        {
            try
            {
                await ContentDistribution.FetchAsync(grains.GetGrain<IContentGrain>(machine), id, path, ct);
                return null;
            }
            catch (Exception ex) { return AgentCommand.FirstLine(ex); }
        }
        async Task FetchOwedAsync()
        {
            var sw = Stopwatch.StartNew();
            while (owed.Count > 0 && !ct.IsCancellationRequested)
            {
                foreach (var (path, (machine, id)) in owed.ToList())
                {
                    var late = sw.Elapsed > ResultsWait;
                    if (late || await TryFetchAsync(machine, id, path) is null)
                        owed.Remove(path);
                    if (late)
                        log($"[{machine}] could not get {Path.GetFileName(path)} from it");
                }
                try { await Task.Delay(TimeSpan.FromSeconds(owed.Count > 0 ? 2 : 0), ct); } catch (OperationCanceledException) { }
            }
        }

        string? noAgentReason = null;
        try
        {
            var machines = await fleetGrain.GetMachines();
            if (cfg.WakeOnRun)
                await WakeOfflineAsync(machines, o.FleetFile, log, ct);
            log($"fleet {cfg.ClusterId}: {Scheduler.Plural(machines.Count(m => m.Online), "machine")} online"
                + (machines.Length > 0 ? ": " + string.Join(", ", machines.Where(m => m.Online).Select(Describe)) : ""));
            if (o.Hosts is { Count: > 0 } chosen)
            {
                // A typo would otherwise wait for a machine that never comes.
                var known = machines.Select(m => m.Status.Name).Concat(Registered(o.FleetFile)).ToHashSet(StringComparer.Ordinal);
                // One that another laptop set up and that is still booting: the store remembers it from its last time.
                if (!chosen.All(known.Contains))
                    known.UnionWith((await FleetDiagnostics.ReadAsync(cfg, tls, ct)).Members.Select(m => m.SiloName));
                var unknown = chosen.Where(h => !known.Contains(h)).ToList();
                if (unknown.Count > 0)
                {
                    var names = $"{string.Join(", ", unknown)} (known: {string.Join(", ", known.Order(StringComparer.Ordinal))})";
                    if (unknown.Count == chosen.Count)
                    {
                        log($"flock: no such machine in the fleet: {names}");
                        await RetryAsync(() => grain.Cancel("no such machine (--host)"), "cancel the run", log, ct);
                        return new FleetRunResult(null, [], ExitCodes.Usage);
                    }
                    log($"warning: no such machine in the fleet: {names}");
                }
            }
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
        var cancelledSince = (Stopwatch?)null;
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
            // Whatever a coordinator that keeps moving answers in between: a run that is cancelled ends.
            if (cancel.Reason is not null && (cancelledSince ??= Stopwatch.StartNew()).Elapsed > TimeSpan.FromMinutes(3))
            {
                log("flock: the run did not end within 3 minutes of its cancel; giving up");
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

            if (page.Unknown)
            {
                log(StoreLostRun);
                return new FleetRunResult(null, [], ExitCodes.Failed);
            }

            foreach (var pageEvent in page.Events)
            {
                var e = pageEvent;
                since = e.Seq;
                if (e is { Kind: FleetEventKind.Finished, Finished: { TrxId: { } trxId, TrxFile: { } trxName } f })
                    e = e with { Finished = f with { TrxFile = await FetchResultAsync(f.Machine, trxId, trxName) } };
                // A machine that joins (or joins again, with a new silo) gets the code it lacks, by one transfer at a
                // time: a transfer still running (and retrying) for it carries on.
                if (Apply(e, shards, recorder, events, inRun, lost, run.LocalRunDir, log) is { } joined)
                    lock (syncs)
                        if (!syncing.TryGetValue(joined, out var running) || running.IsCompleted)
                            syncs.Add(syncing[joined] = SyncAsync(joined));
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
                log($"warning: no machine in the run can take the {Scheduler.Plural(page.Pending, "queued shard")}; missing: {string.Join(", ", tools)} (flock fleet doctor prints how to get it)");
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

        await FetchOwedAsync();
        await syncCt.CancelAsync();
        Task[] pending;
        lock (syncs)
            pending = [.. syncs];
        // A transfer inside a long copy call notices the cancel only when the call returns: do not wait for that.
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
        catch (TimeoutException) { }

        RunOutcome? outcome = null;
        await RetryAsync(async () => outcome = await grain.Collect(), "collect the run's outcome", log, CancellationToken.None);
        if (outcome is null)
            return new FleetRunResult(null, [], ExitCodes.Failed);
        if (outcome is { Attempts.Length: 0, NotRun.Length: 0, Machines.Length: 0, Cancelled: false })
        {
            log(StoreLostRun);
            return new FleetRunResult(null, [], ExitCodes.Failed);
        }
        lock (reports)
            if (reports.Count > 0)
                log($"code transfer: {FormatBytes(reports.Sum(r => r.FromClient))} sent from here, " +
                    $"{FormatBytes(reports.Sum(r => r.FromPeers.Values.Sum()))} between machines");
        foreach (var (machine, start) in machineTraffic.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            try
            {
                var t = await grains.GetGrain<IContentGrain>(machine).Traffic().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None) - start;
                events.Append(new RunEvent
                {
                    Type = EventTypes.NetworkStats, Host = machine, SentBytes = t.SentBytes, ReceivedBytes = t.ReceivedBytes,
                    Messages = t.SentMessages + t.ReceivedMessages,
                });
            }
            catch (Exception) { /* the machine is gone; its numbers with it */ }
        }

        var attempts = outcome.Attempts.Select(a => ToShardAttempt(a, shards, run.LocalRunDir)).ToList();
        var statuses = outcome.Machines.Select(m => new HostRunStatus(m.Name, m.Prepared, m.Error)).ToList();
        var notRun = outcome.NotRun.Where(shards.ContainsKey).Select(id => shards[id]).ToList();
        var schedule = new ScheduleResult(attempts, statuses, notRun, outcome.Cancelled && ct.IsCancellationRequested);
        var hostSummaries = statuses.Select(h => new HostSummary(h.Name, !h.Prepared ? "dropped" : h.Error is null ? "ran" : "lost", h.Error)).ToList();
        if (outcome.Cancelled && !ct.IsCancellationRequested && notRun.Count == 0 && attempts.Count == 0)
            return new FleetRunResult(schedule, hostSummaries, ExitCodes.Failed);
        return new FleetRunResult(schedule, hostSummaries, null);
    }

    /// <summary>
    /// Where a machine's code came from, for <c>codeTransferred</c>: the client (also when nothing was sent at all) and
    /// each peer that sent something, largest first.
    /// </summary>
    public static IReadOnlyList<TransferSource> TransferSources(long fromClient, IReadOnlyDictionary<string, long> fromPeers)
    {
        var peers = fromPeers.Where(p => p.Value > 0).OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new TransferSource(p.Key, p.Value)).ToList();
        return fromClient > 0 || peers.Count == 0 ? [new TransferSource(TransferSource.Client, fromClient), .. peers] : peers;
    }

    /// <summary>
    /// <c>"wakeOnRun": true</c>: a Wake-on-LAN packet to each registered machine with a MAC that is not online. It joins
    /// the run once it is up, like any machine that comes late.
    /// </summary>
    private static IEnumerable<string> Registered(string? fleetFile)
    {
        try { return MachineRegistry.Load(fleetFile).Select(m => m.Name); }
        catch (FleetConfigException) { return []; }
    }

    private static async Task WakeOfflineAsync(MachineView[] machines, string? fleetFile, Action<string> log, CancellationToken ct)
    {
        IReadOnlyList<RegisteredMachine> registry;
        try { registry = MachineRegistry.Load(fleetFile); }
        catch (FleetConfigException) { return; }
        foreach (var m in registry.Where(r => r.Mac is not null && !machines.Any(v => v.Online && v.Status.Name == r.Name)))
        {
            try
            {
                if (await WakeOnLan.SendAsync(m.Mac!, [m.Broadcast], WakeOnLan.DefaultPort, ct) > 0)
                    log($"[{m.Name}] offline: Wake-on-LAN packet sent to {m.Mac}; it joins the run once it is up");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log($"[{m.Name}] could not send a wake packet: {ex.Message}"); }
        }
    }

    private const string StoreLostRun = "flock: the fleet's store has lost this run (was its Redis started anew without its data?); giving up. Start it again";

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
            log($"flock: cannot connect to fleet {cfg.ClusterId}: {first.Text}");
            return null;
        }
        var why = first?.Text;
        if (why is not null)
            log($"waiting for fleet {cfg.ClusterId}: {why}");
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
                log($"connected to fleet {cfg.ClusterId} (store {cfg.Redis})");
                return host;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                host.Dispose();
                var d = await FleetDiagnostics.DiagnoseAsync(cfg, tls, ct);
                why = d?.Text ?? AgentCommand.FirstLine(ex);
                if (sw.Elapsed > TimeSpan.FromSeconds(60) || d is { Permanent: true })
                {
                    log($"flock: cannot connect to fleet {cfg.ClusterId}: {why}");
                    return null;
                }
                log($"waiting for fleet {cfg.ClusterId}: {why}");
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException)
            {
                host.Dispose();
                return null;
            }
        }
    }

    /// <summary>Records one event; returns the machine it says joined the run, if it does.</summary>
    private static string? Apply(FleetEvent e, Dictionary<string, Shard> shards, RunRecorder recorder, RunEventLog events,
        HashSet<string> inRun, HashSet<string> lost, string localRunDir, Action<string> log)
    {
        string? joined = null;
        switch (e.Kind)
        {
            case FleetEventKind.Raw when e.Json is not null:
                RunEvent? raw;
                try { raw = JsonSerializer.Deserialize<RunEvent>(e.Json, EventJson.Options); }
                catch (JsonException) { return null; }
                if (raw is null)
                    return null;
                events.Append(raw);
                if (raw.Type == EventTypes.HostDropped && raw.Host is not null && raw.Outcome == "lost")
                    lost.Add(raw.Host);
                if (raw.Type == EventTypes.HostJoined && raw.Host is not null)
                {
                    inRun.Add(raw.Host);
                    joined = raw.Host;
                    lost.Remove(raw.Host);
                    log($"[{raw.Host}] joins ({Scheduler.Plural(raw.Slots ?? 0, "slot")}; {raw.Reason})");
                }
                else if (raw.Type == EventTypes.ToolsInstalled)
                    log($"[{raw.Host}] {raw.Reason}");
                else if (raw.Type == EventTypes.PrepareStats)
                    log($"[{raw.Host}] prepared: code complete after {raw.ContentSeconds:0.0} s, {Scheduler.Plural(raw.FilesWritten ?? 0, "file")} written " +
                        $"({FormatBytes(raw.Bytes ?? 0)}) in {raw.WorktreeSeconds:0.0} s, NuGet downloaded {FormatBytes(raw.NugetBytes ?? 0)}" +
                        (raw.NugetPeer is { } peer ? $", {FormatBytes(raw.NugetPeerBytes ?? 0)} from {peer} in {raw.NugetPeerSeconds:0.0} s" : "") +
                        (raw.Images is { Count: > 0 } im ? $", {Scheduler.Plural(im.Count, "Docker image")} ({FormatBytes(im.Sum(i => i.Bytes))}) from {string.Join(", ", im.Select(i => i.From).Distinct())} in {im.Max(i => i.Seconds):0.0} s" : ""));
                else if (raw.Type is EventTypes.HostDropped or EventTypes.HostSkipped)
                    log($"[{raw.Host}] {(raw.Type == EventTypes.HostDropped ? "dropped" : "skipped")}: {raw.Reason}");
                else if (raw.Type is EventTypes.HostWaiting)
                    log($"[{raw.Host}] {raw.Reason}");
                else if (raw.Type is EventTypes.BuildStarted)
                    log($"[{raw.Host}] building {raw.Project}");
                else if (raw.Type is EventTypes.BuildFinished)
                    log($"[{raw.Host}] built {raw.Project} ({raw.DurationSeconds:0} s)");
                else if (raw.Type is EventTypes.BuildFailed)
                    log($"[{raw.Host}] build of {raw.Project} failed" + (raw.Error is null ? "" : $": {RemoteHostExecutor.Summary(raw.Error)}"));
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
        return joined;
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
        // Names come from agents: only plain file and machine names are used as paths.
        var file = a.TrxFile;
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
        $"{m.Status.Name} ({Scheduler.Plural(m.Status.Slots, "slot")}, {m.Status.Cpus:0.#} CPUs at {m.Status.CpuLoad:P0}, {m.Status.MemoryAvailableMb} MB free{(m.Status.Draining ? ", draining" : "")})";

    /// <summary>"12 files (3.4 MiB) from here, 4973 files (331.0 MiB) from server, 0 already there, in 9.1 s".</summary>
    public static string DescribeSync(SyncReport r)
    {
        if (r.Files == 0)
            return $"up to date ({Scheduler.Plural(r.AlreadyThere, "file")} already there)";
        var parts = new List<string>();
        if (r.FromClient > 0)
            parts.Add($"{FormatBytes(r.FromClient)} from here");
        parts.AddRange(r.FromPeers.Where(p => p.Value > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{FormatBytes(p.Value)} from {p.Key}"));
        return $"{Scheduler.Plural(r.Files, "file")} missing, {(parts.Count > 0 ? string.Join(", ", parts) : "nothing to send")}; " +
               $"{r.AlreadyThere} already there; {r.Took.TotalSeconds:0.0} s";
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KiB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.0} GiB",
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
