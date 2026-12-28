using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

public sealed partial class AgentWorker
{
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
        var limit = SchedulerOptions.LimitFor(shard, TimeSpan.FromSeconds(spec.ShardTimeoutSeconds));
        using var timeout = new CancellationTokenSource(limit);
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
            output = SchedulerOptions.TimedOut(limit);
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
                    if (outcome == Outcomes.Passed) // without its results it is no pass; it runs again, on another machine if there is one
                        (outcome, output) = (Outcomes.Failed, $"the tests passed, but {Name} could not store their results: {ex.Message}");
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
