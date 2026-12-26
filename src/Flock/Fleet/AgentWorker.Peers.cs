using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

public sealed partial class AgentWorker
{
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
                var copied = manifest.SizeOf(ids.Where(store.Has));
                await PackagesGate.WaitAsync(ct);
                try { await Task.Run(() => PackageShare.Install(store, packagesDir, manifest, missing), ct); }
                finally { PackagesGate.Release(); }
                // Nothing copied: they were deleted here, but this machine's store still had them.
                if (copied > 0)
                    (prep.NugetPeer, prep.NugetPeerBytes, prep.NugetPeerSeconds) = (peer, copied, sw.Elapsed.TotalSeconds);
                logger.LogInformation("[{Name}] NuGet: {Folders} package folder(s) ({Bytes}) from {Peer} in {Seconds:0.0} s",
                    Name, missing.Count, FleetRun.FormatBytes(copied), peer, sw.Elapsed.TotalSeconds);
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
    /// Returns what it installed, with the bytes that came from the peer (none when this machine's store still had them all).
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
                    var lacking = manifest.Ids.Where(i => !store.Has(i)).ToList();
                    if (!await ContentGrain.CopyAllAsync(self, peer, lacking, TimeSpan.FromSeconds(20), ct))
                        continue;
                    await PackagesGate.WaitAsync(ct);
                    try
                    {
                        if (await Task.Run(() => ToolShare.Install(store, home, requirement, manifest), ct) == 0)
                            continue;
                    }
                    finally { PackagesGate.Release(); }
                    var bytes = manifest.SizeOf(lacking);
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
}
