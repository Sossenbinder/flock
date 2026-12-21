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
/// <param name="Used">When a container last used it, on whichever machine that was: passing an offer on does not make it younger.</param>
[GenerateSerializer, Immutable]
public sealed record ImageOffer(string Ref, string Id, long Size, string Platform, DateTimeOffset Used = default);

/// <summary>
/// Docker images from a peer instead of the registry (docs/fleet.md, "Networking"). While an agent works on a run it
/// notes the images of the containers the repository's tests and warm environment create (Testcontainers' and Aspire's
/// labels tell them from anything else on that Docker daemon). A machine that lacks one of them gets it from a peer: that
/// peer's <c>docker save</c> streamed over the cluster into its own <c>docker load</c>, nothing on disk in between. Best
/// effort: what is not copied, the tests pull as before.
/// </summary>
/// <param name="root">Where the lists are kept: one <c>&lt;repo&gt;.json</c> per repository.</param>
public sealed partial class ImageShare(string root, string docker = "docker")
{
    /// <summary>Images copied at once.</summary>
    public const int Lanes = 3;

    /// <summary>An image nobody started a container from for this long is no longer offered.</summary>
    public static readonly TimeSpan Forget = TimeSpan.FromDays(30);

    /// <summary>A copy whose peer sends nothing for this long is given up.</summary>
    public static readonly TimeSpan Stall = TimeSpan.FromSeconds(60);

    private const int PieceBytes = 1 << 20;
    private const int Ahead = 8;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _fetching = new(1, 1);

    /// <param name="Used">Reference to when a container last used it.</param>
    /// <param name="Copied">Reference to local image id, for images that came from a peer: Docker does not know where a loaded image is from.</param>
    private sealed record ImageList(Dictionary<string, DateTimeOffset> Used, Dictionary<string, string> Copied);

    // ------------------------------------------------------------------ what a repository uses

    /// <summary>
    /// The reference as Docker lists it (<c>docker.io/library/postgres:18.3</c> is <c>postgres:18.3</c>), or null for one
    /// that cannot be shared: an id, a digest (Docker keeps no name to load it under; Testcontainers' 2 MB ryuk is one) or an image
    /// Testcontainers built.
    /// </summary>
    public static string? Normalize(string? image)
    {
        if (image is null || !Reference().IsMatch(image) || HexId().IsMatch(image) || image.StartsWith("sha256:", StringComparison.Ordinal)
            || image.StartsWith("localhost/", StringComparison.Ordinal))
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

    /// <summary>Notes the images of the containers created for tests since <paramref name="since"/>, until cancelled.</summary>
    public async Task WatchAsync(string repo, DateTimeOffset since, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await Cli.Wrap(docker)
                .WithArguments(["events", "--since", since.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--filter", "type=container", "--filter", "event=create", "--format", "{{json .Actor.Attributes}}"])
                .WithValidation(CommandResultValidation.None)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(line =>
                {
                    if (FromEvent(line) is { } image && seen.Add(image))
                        Record(repo, [image]);
                }))
                .ExecuteAsync(ct);
        }
        catch (OperationCanceledException) { }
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
                return list;
        }
        catch (JsonException) { /* written by hand or damaged: start again */ }
        return new ImageList([], []);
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
            }
            Directory.CreateDirectory(root);
            var tmp = FileOf(repo) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, FileOf(repo), overwrite: true);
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
        var offers = new List<ImageOffer>();
        foreach (var (image, used) in list.Used.Where(u => DateTimeOffset.UtcNow - u.Value <= Forget))
        {
            if (await InspectAsync(image, ct) is { } found && (found.Pulled || list.Copied.GetValueOrDefault(image) == found.Offer.Id))
                offers.Add(found.Offer with { Used = used });
        }
        return [.. offers];
    }

    private async Task<(ImageOffer Offer, bool Pulled)?> InspectAsync(string image, CancellationToken ct)
    {
        var r = await RunAsync(["image", "inspect", image], ct);
        return r.ExitCode == 0 ? ParseInspect(image, r.StandardOutput) : null;
    }

    /// <summary>Reads <c>docker image inspect</c>: the image, and whether it was pulled from a registry (as opposed to built or loaded).</summary>
    public static (ImageOffer Offer, bool Pulled)? ParseInspect(string image, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var i = doc.RootElement[0];
            var id = i.GetProperty("Id").GetString()!;
            var offer = new ImageOffer(image, id, i.GetProperty("Size").GetInt64(), $"{i.GetProperty("Os").GetString()}/{i.GetProperty("Architecture").GetString()}");
            // Docker 29 says how it got an image.
            if (i.TryGetProperty("Identity", out var identity) && identity.ValueKind == JsonValueKind.Object)
                return (offer, identity.TryGetProperty("Pull", out var pull) && pull.ValueKind == JsonValueKind.Array && pull.GetArrayLength() > 0);
            // Before that: the classic store gives only pulled images a registry digest, different from the image's id. The
            // containerd store gives every image one, equal to the id: that says nothing, so it does not count.
            var pulled = i.TryGetProperty("RepoDigests", out var digests) && digests.ValueKind == JsonValueKind.Array
                && digests.EnumerateArray().Any(d => d.GetString() is { } s && !s.EndsWith("@" + id, StringComparison.Ordinal));
            return (offer, pulled);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException) { return null; }
    }

    /// <summary>
    /// <c>docker save</c> of an image this machine offers for <paramref name="repo"/>, in pieces; nothing else can be asked for.
    /// The next pieces are read while the last ones travel. Ends with an exception when the image could not be read whole.
    /// </summary>
    public async IAsyncEnumerable<ContentChunk> SaveAsync(string repo, string image, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if ((await OfferedAsync(repo, ct)).All(o => o.Ref != image))
            throw new InvalidOperationException($"{image} is not offered for {repo}");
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
    /// name, whatever its version, is never replaced. Returns what it copied, with the bytes that travelled.
    /// </summary>
    public async Task<List<TransferSource>> FetchAsync(IGrainFactory grains, IReadOnlyList<string> peers, string repo, Action<string> log, CancellationToken ct)
    {
        if (peers.Count == 0)
            return [];
        // Two runs at once on this machine: the second looks again once the first has copied.
        await _fetching.WaitAsync(ct);
        try
        {
            var offers = (await Task.WhenAll(peers.Select(async peer =>
            {
                try { return (await grains.GetGrain<IContentGrain>(peer).Images(repo).WaitAsync(TimeSpan.FromSeconds(10), ct)).Select(o => (Peer: peer, Offer: o)).ToArray(); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"Docker images: {peer} did not answer: {AgentCommand.FirstLine(ex)}");
                    return [];
                }
            }))).SelectMany(o => o).Where(o => Normalize(o.Offer.Ref) == o.Offer.Ref).ToList();
            if (offers.Count == 0)
                return [];

            var platform = (await RunAsync(["version", "--format", "{{.Server.Os}}/{{.Server.Arch}}"], ct)).StandardOutput.Trim();
            var missing = new List<(string Ref, string[] Peers, DateTimeOffset Used)>();
            foreach (var image in offers.Where(o => o.Offer.Platform == platform).GroupBy(o => o.Offer.Ref, StringComparer.Ordinal).OrderByDescending(g => g.Max(o => o.Offer.Size)))
            {
                var used = image.Max(o => o.Offer.Used);
                if (await InspectAsync(image.Key, ct) is null)
                    missing.Add((image.Key, [.. image.Select(o => o.Peer)], used));
                else
                    Record(repo, [image.Key], used); // a peer still uses it: this machine can offer its own copy too
            }

            var copied = new ConcurrentBag<TransferSource>();
            await Parallel.ForEachAsync(missing.Select((m, i) => (m.Ref, m.Peers, m.Used, Index: i)), new ParallelOptions { MaxDegreeOfParallelism = Lanes, CancellationToken = ct },
                async (image, c) =>
                {
                    // Spread over the peers that have it; the next one when a copy fails.
                    for (var k = 0; k < image.Peers.Length; k++)
                    {
                        var peer = image.Peers[(image.Index + k) % image.Peers.Length];
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            var bytes = await LoadAsync(grains.GetGrain<IContentGrain>(peer).Image(repo, image.Ref, c).WithBatchSize(Ahead), c);
                            if (await InspectAsync(image.Ref, c) is not { } loaded)
                                throw new IOException($"docker load did not produce {image.Ref}");
                            Change(repo, list =>
                            {
                                Touch(list, image.Ref, image.Used);
                                list.Copied[image.Ref] = loaded.Offer.Id;
                            });
                            copied.Add(new TransferSource(peer, bytes, Math.Round(sw.Elapsed.TotalSeconds, 2), image.Ref));
                            log($"Docker image {image.Ref}: {FleetRun.FormatBytes(bytes)} from {peer} in {sw.Elapsed.TotalSeconds:0.0} s");
                            return;
                        }
                        catch (Exception ex) when (!c.IsCancellationRequested)
                        {
                            log($"Docker image {image.Ref}: copying from {peer} failed: {AgentCommand.FirstLine(ex)}");
                        }
                    }
                });
            return [.. copied.OrderBy(s => s.What, StringComparer.Ordinal)];
        }
        finally
        {
            _fetching.Release();
        }
    }

    /// <summary>
    /// <c>docker load</c> of a peer's pieces; returns the bytes that travelled. A stream that breaks off or stalls leaves
    /// nothing behind: the load is killed before its input ends, and Docker keeps no half image.
    /// </summary>
    public async Task<long> LoadAsync(IAsyncEnumerable<ContentChunk> pieces, CancellationToken ct)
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
                while (await e.MoveNextAsync().AsTask().WaitAsync(Stall, stop.Token))
                {
                    var raw = e.Current.Unpack();
                    if (e.Current.Offset != expected)
                        throw new IOException($"piece at {e.Current.Offset} instead of {expected}");
                    expected += raw.Length;
                    bytes += e.Current.Data.Length;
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
                await foreach (var raw in ahead.Reader.ReadAllAsync(ct))
                    await process.StandardInput.BaseStream.WriteAsync(raw, ct);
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
            await receiving;
        }
        return bytes;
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
