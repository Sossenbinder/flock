using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CliWrap;
using CliWrap.Buffered;

namespace Flock.Fleet;

/// <summary>A Docker image a machine offers: the reference tests use, and what <c>docker image inspect</c> says about it.</summary>
/// <param name="Digest">The registry's digest, where the machine knows it; <paramref name="Id"/> depends on how its Docker stores images.</param>
/// <param name="Used">When a container last used it, on whichever machine that was: passing an offer on does not make it younger.</param>
[GenerateSerializer, Immutable]
public sealed record ImageOffer(string Ref, string Id, long Size, string Platform, DateTimeOffset Used = default, string? Digest = null);

/// <summary>
/// Docker images from a peer instead of the registry (docs/architecture.md, "Networking"). While an agent works on a run it
/// notes the images of the containers the repository's tests and warm environment create (Testcontainers' and Aspire's
/// labels tell them from anything else on that Docker daemon). A machine that lacks one of them gets it from a peer: that
/// peer's <c>docker save</c> streamed over the cluster into its own <c>docker load</c>, nothing on disk in between. Best
/// effort: what is not copied, the tests pull themselves.
/// </summary>
/// <param name="root">Where the lists are kept: one <c>&lt;repo&gt;.json</c> per repository.</param>
public sealed partial class ImageShare(string root, string docker = "docker")
{
    /// <summary>Images copied at once.</summary>
    public const int Lanes = 3;

    /// <summary>An image nobody started a container from for this long is no longer offered.</summary>
    public static readonly TimeSpan Forget = TimeSpan.FromDays(30);

    /// <summary>One this much older than the repository's most recently used image (a version since replaced) is not offered either.</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromDays(7);

    /// <summary>A copy whose peer sends nothing for this long is given up.</summary>
    public static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);

    /// <summary>Longer for the first piece: Docker's classic store writes the whole image to a temporary directory before it sends any.</summary>
    public static readonly TimeSpan FirstPiece = TimeSpan.FromMinutes(3);

    /// <summary>How often a peer that is busy with other copies says so to the one that waits.</summary>
    public TimeSpan QueuePing { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// One piece per lane on its way at a time (<c>WithBatchSize(1)</c>): 384 KiB in all, so that nothing else between the two
    /// machines waits long behind them (<see cref="Pace"/>), and still more than Docker writes per round trip on a LAN.
    /// </summary>
    private const int PieceBytes = 128 << 10;
    private const int Ahead = 32;

    /// <summary>Images this machine saves for others at once, whoever asks: each may cost a temporary copy.</summary>
    private readonly SemaphoreSlim _saving = new(Lanes, Lanes);

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _loading = new(StringComparer.Ordinal);

    /// <param name="Used">Reference to when a container last used it.</param>
    /// <param name="Copied">Reference to local image id, for images that came from a peer: Docker does not know where a loaded image is from.</param>
    /// <param name="Digests">Reference to the registry's digest, for the same images: what the peer said it had pulled.</param>
    private sealed record ImageList(Dictionary<string, DateTimeOffset> Used, Dictionary<string, string> Copied, Dictionary<string, string>? Digests = null);

    /// <summary>A line of <c>docker events</c>.</summary>
    public sealed record DockerEvent(string Type, DateTimeOffset At, string Id, string Attributes)
    {
        public static DockerEvent? Parse(string line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var actor = doc.RootElement.GetProperty("Actor");
                return new DockerEvent(doc.RootElement.GetProperty("Type").GetString() ?? "", DateTimeOffset.FromUnixTimeMilliseconds(doc.RootElement.GetProperty("timeNano").GetInt64() / 1_000_000),
                    actor.GetProperty("ID").GetString() ?? "", actor.GetProperty("Attributes").GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
        }
    }

    // ------------------------------------------------------------------ what a repository uses

    /// <summary>
    /// The reference as Docker lists it (<c>docker.io/library/postgres:18.3</c> is <c>postgres:18.3</c>), or null for one
    /// that cannot be shared: an id, a digest (Docker keeps no name to load it under; Testcontainers' 2 MB ryuk is one), an image
    /// Testcontainers built, or one from a registry on the machine itself.
    /// </summary>
    public static string? Normalize(string? image)
    {
        if (image is null || !Reference().IsMatch(image) || HexId().IsMatch(image) || image.StartsWith("sha256:", StringComparison.Ordinal) || OwnRegistry().IsMatch(image))
            return null;
        foreach (var prefix in (string[])["docker.io/library/", "docker.io/"])
        {
            if (image.StartsWith(prefix, StringComparison.Ordinal))
                image = image[prefix.Length..];
        }
        return image.LastIndexOf(':') > image.LastIndexOf('/') ? image : image + ":latest";
    }

    [GeneratedRegex("^[a-z0-9][A-Za-z0-9._/:-]{0,254}$")]
    private static partial Regex Reference();

    [GeneratedRegex(@"^(localhost|127\.[0-9.]+)(:[0-9]+)?/")]
    private static partial Regex OwnRegistry();

    /// <summary>A tag that is meant to move: a peer's copy may be long out of date, the registry's is not.</summary>
    private static bool Moving(string image) => image.EndsWith(":latest", StringComparison.Ordinal);

    [GeneratedRegex("^([0-9a-f]{12}|[0-9a-f]{64})$")]
    private static partial Regex HexId();

    /// <summary>The image of a container a test run created, from the attributes of its <c>create</c> event; null for any other container.</summary>
    /// <param name="environmentOf">
    /// A process's environment, or null when it cannot be read. Aspire's label names the process that created the container:
    /// one without <c>FLOCK_AGENT</c> belongs to somebody's own Aspire session on this machine, not to a run.
    /// </param>
    public static string? FromEvent(string attributesJson, Func<int, string?>? environmentOf = null)
    {
        const string aspire = "com.microsoft.developer.usvc-dev.";
        try
        {
            using var doc = JsonDocument.Parse(attributesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.EnumerateObject().Any(p =>
                    p.Name.StartsWith("org.testcontainers", StringComparison.Ordinal) || p.Name.StartsWith(aspire, StringComparison.Ordinal)))
                return null;
            if (doc.RootElement.TryGetProperty(aspire + "creatorProcessId", out var creator) && int.TryParse(creator.GetString(), out var pid)
                && (environmentOf ?? EnvironmentOf)(pid) is { } environment && !environment.Split('\0').Any(v => v.StartsWith("FLOCK_AGENT=", StringComparison.Ordinal)))
                return null;
            return doc.RootElement.TryGetProperty("image", out var image) ? Normalize(image.GetString()) : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? EnvironmentOf(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/environ"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Notes the images of the containers created for tests since <paramref name="since"/>, until cancelled. And which images
    /// this machine pulled (whoever did; as far back as Docker remembers): not every Docker can say so of an image later.
    /// </summary>
    public async Task WatchAsync(string repo, DateTimeOffset since, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var from = since.ToUnixTimeSeconds();
        try
        {
            await Cli.Wrap(docker)
                .WithArguments(["events", "--since", (from - 86400).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--filter", "type=container", "--filter", "type=image", "--filter", "event=create", "--filter", "event=pull", "--format", "{{json .}}"])
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(async (line, c) =>
                {
                    if (DockerEvent.Parse(line) is not { } e)
                        return;
                    if (e.Type == "image" && Normalize(e.Id) is { } pulled)
                        await NotePulledAsync(pulled, e.At, c);
                    else if (e.Type == "container" && e.At.ToUnixTimeSeconds() >= from && FromEvent(e.Attributes) is { } image && seen.Add(image))
                        Record(repo, [image]);
                }))
                .ExecuteAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Images this machine pulled, by reference: the local id they had then. Kept for every repository in one file.</summary>
    private string PulledFile => Path.Combine(root, "pulled");

    private Dictionary<string, string> Pulled()
    {
        try
        {
            lock (_gate)
                return File.Exists(PulledFile) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(PulledFile)) ?? [] : [];
        }
        catch (JsonException) { return []; }
    }

    private async Task NotePulledAsync(string image, DateTimeOffset at, CancellationToken ct)
    {
        // The name may have moved to another image (a build) since an old event.
        if ((await InspectAsync(image, ct)).Image is not { } found || found.Tagged > at + TimeSpan.FromSeconds(2))
            return;
        lock (_gate)
        {
            var all = Pulled();
            if (all.GetValueOrDefault(image) == found.Offer.Id)
                return;
            all[image] = found.Offer.Id;
            Directory.CreateDirectory(root);
            AtomicFile.Write(PulledFile, JsonSerializer.Serialize(all));
        }
    }

    /// <summary>Notes the images of the warm environment's containers (<c>&lt;repo&gt;/env/containers</c>): a reused environment creates none.</summary>
    public async Task RecordContainersAsync(string repo, string containersFile, CancellationToken ct)
    {
        if (!File.Exists(containersFile))
            return;
        var ids = (await File.ReadAllLinesAsync(containersFile, ct)).Select(l => l.Split(' ')[^1]).Where(id => HexId().IsMatch(id)).Distinct().ToList();
        if (ids.Count == 0)
            return;
        // Containers that are gone are named on stderr; the others are still printed.
        var r = await RunAsync(["container", "inspect", "--format", "{{.Config.Image}}", .. ids], ct);
        Record(repo, r.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize).OfType<string>());
    }

    public void Record(string repo, IEnumerable<string> images, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        Change(repo, list =>
        {
            foreach (var image in images)
                Touch(list, image, now);
        });
    }

    private static void Touch(ImageList list, string image, DateTimeOffset at) =>
        list.Used[image] = list.Used.TryGetValue(image, out var before) && before > at ? before : at;

    public IReadOnlyList<string> Recorded(string repo)
    {
        lock (_gate)
            return [.. Load(repo).Used.Keys.Order(StringComparer.Ordinal)];
    }

    private string FileOf(string repo) =>
        PlanParser.SafeName().IsMatch(repo) ? Path.Combine(root, repo + ".json") : throw new ArgumentException($"not a repository name: '{repo}'");

    private ImageList Load(string repo)
    {
        try
        {
            if (File.Exists(FileOf(repo)) && JsonSerializer.Deserialize<ImageList>(File.ReadAllText(FileOf(repo))) is { Used: not null, Copied: not null } list)
                return list.Digests is null ? list with { Digests = [] } : list;
        }
        catch (JsonException) { /* written by hand or damaged: start again */ }
        return new ImageList([], [], []);
    }

    private void Change(string repo, Action<ImageList> change)
    {
        lock (_gate)
        {
            var list = Load(repo);
            change(list);
            foreach (var old in list.Used.Where(u => DateTimeOffset.UtcNow - u.Value > Forget).Select(u => u.Key).ToList())
            {
                list.Used.Remove(old);
                list.Copied.Remove(old);
                list.Digests?.Remove(old);
            }
            Directory.CreateDirectory(root);
            AtomicFile.Write(FileOf(repo), JsonSerializer.Serialize(list));
        }
    }

    // ------------------------------------------------------------------ the peer's side

    /// <summary>
    /// The images this machine has for <paramref name="repo"/> and may hand out: those that came from a registry, here or on
    /// the peer they were copied from. An image built on this machine stays here: elsewhere it would be somebody's old build.
    /// </summary>
    public async Task<ImageOffer[]> OfferedAsync(string repo, CancellationToken ct = default)
    {
        ImageList list;
        lock (_gate)
            list = Load(repo);
        var pulled = Pulled();
        var offers = new List<ImageOffer>();
        var newest = list.Used.Count == 0 ? default : list.Used.Values.Max();
        foreach (var (image, used) in list.Used.Where(u => !Moving(u.Key) && DateTimeOffset.UtcNow - u.Value <= Forget && newest - u.Value <= Recent))
        {
            if ((await InspectAsync(image, ct)).Image is not { } found)
                continue;
            if (list.Copied.GetValueOrDefault(image) == found.Offer.Id)
                offers.Add(found.Offer with { Used = used, Digest = list.Digests?.GetValueOrDefault(image) });
            else if (found.Pulled || pulled.GetValueOrDefault(image) == found.Offer.Id)
                offers.Add(found.Offer with { Used = used });
        }
        return [.. offers];
    }

    /// <param name="Pulled">Docker says it came from a registry (as opposed to built, loaded, or not saying).</param>
    /// <param name="Tagged">When it got its name, when Docker says so.</param>
    public sealed record InspectedImage(ImageOffer Offer, bool Pulled, DateTimeOffset Tagged);

    /// <summary>The image, or whether Docker says there is none of that name (as opposed to not answering).</summary>
    private async Task<(InspectedImage? Image, bool Missing)> InspectAsync(string image, CancellationToken ct)
    {
        var r = await RunAsync(["image", "inspect", image], ct);
        return r.ExitCode == 0 ? (ParseInspect(image, r.StandardOutput), false) : (null, r.StandardError.Contains("No such image", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads <c>docker image inspect</c>: the image, and whether it was pulled from a registry (as opposed to built or loaded).</summary>
    public static InspectedImage? ParseInspect(string image, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var i = doc.RootElement[0];
            var id = i.GetProperty("Id").GetString()!;
            var digests = i.TryGetProperty("RepoDigests", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToList() : [];
            var offer = new ImageOffer(image, id, i.GetProperty("Size").GetInt64(), $"{i.GetProperty("Os").GetString()}/{i.GetProperty("Architecture").GetString()}",
                Digest: digests.Count == 0 ? null : digests[0][(digests[0].IndexOf('@') + 1)..]);
            var tagged = i.TryGetProperty("Metadata", out var meta) && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("LastTagTime", out var time)
                         && time.TryGetDateTimeOffset(out var t) ? t : default;
            // Newer versions of Docker 29 say how it got an image.
            if (i.TryGetProperty("Identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
                return new InspectedImage(offer, identity.TryGetProperty("Pull", out var pull) && pull.ValueKind == JsonValueKind.Array && pull.GetArrayLength() > 0, tagged);
            // Before that: the classic store gives only pulled images a registry digest, different from the image's id. The
            // containerd store gives every image one, equal to the id: that says nothing (WatchAsync notes the pulls).
            return new InspectedImage(offer, digests.Any(x => !x.EndsWith("@" + id, StringComparison.Ordinal)), tagged);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException) { return null; }
    }

    /// <summary>
    /// <c>docker save</c> of an image this machine offers for <paramref name="repo"/>, in pieces; nothing else can be asked for.
    /// The next pieces are read while the last ones travel. Ends with an exception when the image could not be read whole.
    /// </summary>
    public async IAsyncEnumerable<ContentChunk> SaveAsync(string repo, string image, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if ((await OfferedAsync(repo, ct)).FirstOrDefault(o => o.Ref == image) is not { } offer)
            throw new InvalidOperationException($"{image} is not offered for {repo}");
        // Empty pieces while it waits for its turn, so the receiver sees a busy peer and not a dead one.
        while (!await _saving.WaitAsync(QueuePing, ct))
            yield return ContentChunk.Pack("", 0, -1, []);
        using var saving = new Release(_saving);
        if (!await HasRoomAsync(offer.Size, ct))
            throw new IOException($"too little disk space here to save {image}");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var process = Start(["save", image]);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var pieces = Channel.CreateBounded<ContentChunk>(Ahead);
        var reading = Task.Run(async () =>
        {
            try
            {
                var buffer = new byte[PieceBytes];
                long offset = 0;
                int n;
                while ((n = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, PieceBytes, throwOnEndOfStream: false, stop.Token)) > 0)
                {
                    // The containerd store saves compressed layers, the classic store plain ones: Pack compresses only those.
                    await pieces.Writer.WriteAsync(ContentChunk.Pack("", offset, -1, buffer.AsSpan(0, n)), stop.Token);
                    offset += n;
                }
                await process.WaitForExitAsync(stop.Token);
                pieces.Writer.Complete(process.ExitCode == 0 ? null : new IOException($"docker save {image}: {(await error).Trim()}"));
            }
            catch (Exception ex) { pieces.Writer.TryComplete(ex); }
        }, CancellationToken.None);
        try
        {
            await foreach (var piece in pieces.Reader.ReadAllAsync(ct))
                yield return piece;
        }
        finally
        {
            await stop.CancelAsync();
            Kill(process);
            await reading;
        }
    }

    // ------------------------------------------------------------------ the new machine's side

    /// <summary>
    /// Copies the images online peers offer for <paramref name="repo"/> and this machine lacks. An image it has under that
    /// name, whatever its version, is never replaced. Returns what it copied, with the bytes that travelled; when
    /// <paramref name="ct"/> ends it early, what it had copied by then.
    /// </summary>
    public async Task<List<TransferSource>> FetchAsync(IGrainFactory grains, IReadOnlyList<string> peers, string repo, Action<string> log, CancellationToken ct)
    {
        var copied = new ConcurrentBag<TransferSource>();
        if (peers.Count == 0)
            return [];
        var offers = (await Task.WhenAll(peers.Select(async peer =>
        {
            try { return (await grains.GetGrain<IContentGrain>(peer).Images(repo).WaitAsync(TimeSpan.FromSeconds(10), ct)).Select(o => (Peer: peer, Offer: o)).ToArray(); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"Docker images: {peer} did not answer: {AgentCommand.FirstLine(ex)}");
                return [];
            }
        }))).SelectMany(o => o).Where(o => Normalize(o.Offer.Ref) == o.Offer.Ref && !Moving(o.Offer.Ref)).ToList();
        if (offers.Count == 0)
            return [];

        var platform = (await RunAsync(["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"], ct)).StandardOutput.Trim();
        var missing = new List<(string Ref, string[] Peers, ImageOffer Offer)>();
        foreach (var image in offers.Where(o => o.Offer.Platform == platform).GroupBy(o => o.Offer.Ref, StringComparer.Ordinal).OrderByDescending(g => g.Max(o => o.Offer.Size)))
        {
            var used = image.Max(o => o.Offer.Used);
            var here = await InspectAsync(image.Key, ct);
            if (here.Image is not null)
                Record(repo, [image.Key], used); // a peer still uses it: this machine can offer its own copy too
            else if (here.Missing && image.Select(o => o.Offer.Digest).OfType<string>().Distinct(StringComparer.Ordinal).Count() > 1)
                log($"Docker image {image.Key}: the peers have different versions, so the tests pull it");
            else if (here.Missing)
                missing.Add((image.Key, [.. image.Select(o => o.Peer)], image.MaxBy(o => o.Offer.Size).Offer with
                {
                    Used = used, Digest = image.Select(o => o.Offer.Digest).OfType<string>().FirstOrDefault(),
                }));
        }

        try
        {
            await Parallel.ForEachAsync(missing.Select((m, i) => (Image: m, Index: i)), new ParallelOptions { MaxDegreeOfParallelism = Lanes, CancellationToken = ct },
                async (x, c) =>
                {
                    if (await CopyAsync(grains, repo, x.Image.Ref, x.Image.Peers, x.Index, x.Image.Offer, log, c) is { } source)
                        copied.Add(source);
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* what is not copied, the tests pull */ }
        return [.. copied.OrderBy(s => s.What, StringComparer.Ordinal)];
    }

    /// <summary>One image from the first of <paramref name="peers"/> it works with (spread over them by <paramref name="index"/>), or null.</summary>
    private async Task<TransferSource?> CopyAsync(IGrainFactory grains, string repo, string image, string[] peers, int index, ImageOffer offer,
        Action<string> log, CancellationToken ct)
    {
        // Two runs at once on this machine want the same image: the second finds it there.
        var gate = _loading.GetOrAdd(image, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        using var loading = new Release(gate);
        if (!await HasRoomAsync(offer.Size, ct))
        {
            log($"Docker image {image}: too little disk space here to copy it");
            return null;
        }
        // One try more than there are peers: a copy can also fail because this machine's disk was busy for half a minute.
        for (var k = 0; k <= peers.Length; k++)
        {
            var peer = peers[(index + k) % peers.Length];
            var sw = Stopwatch.StartNew();
            try
            {
                // Looked at again right before the load and before its end: it would take the name from an image pulled or
                // built meanwhile.
                if (!(await InspectAsync(image, ct)).Missing)
                    return null;
                if (await LoadAsync(grains.GetGrain<IContentGrain>(peer).Image(repo, image, ct).WithBatchSize(1),
                        async () => (await InspectAsync(image, ct)).Missing, ct) is not { } bytes)
                    return null;
                if ((await InspectAsync(image, ct)).Image is not { } loaded)
                    throw new IOException($"docker load did not produce {image}");
                Change(repo, list =>
                {
                    Touch(list, image, offer.Used);
                    list.Copied[image] = loaded.Offer.Id;
                    if (offer.Digest is { } digest)
                        list.Digests![image] = digest;
                });
                log($"Docker image {image}: {FleetRun.FormatBytes(bytes)} from {peer} in {sw.Elapsed.TotalSeconds:0.0} s");
                return new TransferSource(peer, bytes, Math.Round(sw.Elapsed.TotalSeconds, 2), image);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"Docker image {image}: copying from {peer} failed: {AgentCommand.FirstLine(ex)}");
            }
        }
        return null;
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>
    /// Room for the image, a temporary copy of it, and 5 GB for the run. True when Docker's directory cannot be looked at
    /// (a daemon elsewhere).
    /// </summary>
    private async Task<bool> HasRoomAsync(long imageBytes, CancellationToken ct)
    {
        try
        {
            var dir = (await RunAsync(["info", "--format", "{{.DockerRootDir}}"], ct)).StandardOutput.Trim();
            return !Path.IsPathRooted(dir) || !Path.Exists(dir) || new DriveInfo(dir).AvailableFreeSpace > 2 * imageBytes + (5L << 30);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>
    /// <c>docker load</c> of a peer's pieces; returns the bytes that travelled. A stream that breaks off or stalls leaves
    /// nothing behind: the load is killed before its input ends, and Docker keeps no half image. So does one that
    /// <paramref name="wanted"/> no longer wants when only the last piece is missing: null.
    /// </summary>
    private async Task<long?> LoadAsync(IAsyncEnumerable<ContentChunk> pieces, Func<Task<bool>> wanted, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var process = Start(["load", "--quiet"]);
        var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(CancellationToken.None), process.StandardError.ReadToEndAsync(CancellationToken.None));
        // The next pieces travel while Docker takes the last ones.
        var ahead = Channel.CreateBounded<byte[]>(Ahead);
        long bytes = 0;
        var receiving = Task.Run(async () =>
        {
            try
            {
                long expected = 0;
                await using var e = pieces.GetAsyncEnumerator(stop.Token);
                while (await e.MoveNextAsync().AsTask().WaitAsync(expected == 0 ? FirstPiece : Stall, stop.Token))
                {
                    var raw = e.Current.Unpack();
                    if (e.Current.Offset != expected)
                        throw new IOException($"piece at {e.Current.Offset} instead of {expected}");
                    expected += raw.Length;
                    Interlocked.Add(ref bytes, e.Current.Data.Length);
                    await ahead.Writer.WriteAsync(raw, stop.Token);
                }
                ahead.Writer.Complete();
            }
            catch (Exception ex) { ahead.Writer.TryComplete(ex); }
        }, CancellationToken.None);
        try
        {
            try
            {
                byte[] last = [];
                await foreach (var raw in ahead.Reader.ReadAllAsync(ct))
                {
                    await process.StandardInput.BaseStream.WriteAsync(last, ct);
                    last = raw;
                }
                if (!await wanted())
                    return null;
                await process.StandardInput.BaseStream.WriteAsync(last, ct);
                process.StandardInput.Close();
            }
            catch (IOException) when (process.WaitForExit(1000)) { /* docker load gave up: its message says why */ }
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0)
                throw new IOException($"docker load: {string.Join(" ", await output).Trim()}");
        }
        finally
        {
            await stop.CancelAsync();
            Kill(process);
            // Telling a peer that no longer answers to stop takes as long as Orleans waits for it: not worth waiting for.
            await Task.WhenAny(receiving, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
        }
        return Interlocked.Read(ref bytes);
    }

    // ------------------------------------------------------------------ docker

    private Process Start(string[] arguments) => Process.Start(new ProcessStartInfo(docker, arguments)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
    }) ?? throw new IOException($"could not start {docker}");

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* it just ended */ }
    }

    private Task<BufferedCommandResult> RunAsync(string[] arguments, CancellationToken ct) =>
        Cli.Wrap(docker).WithArguments(arguments).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct).Task;
}
