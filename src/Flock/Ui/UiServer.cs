using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using HttpResults = Microsoft.AspNetCore.Http.Results;

namespace Flock;

public sealed record UiOptions(int Port = UiCommand.DefaultPort, bool Lan = false, string? StateDir = null)
{
    /// <summary>How often the SSE stream looks for new lines in events.jsonl.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The fleet view's machines (flock ui: this machine's fleet.json; default: none).</summary>
    public IFleetSource? Fleet { get; init; }
}

/// <summary>
/// <c>flock ui</c>: a read-only web view of the runs in the state directory. It only reads files that
/// <c>flock test</c> writes, so runs never depend on it.
/// </summary>
public static class UiCommand
{
    public const int DefaultPort = 5180;

    public static string RunUrl(string runId) => $"http://localhost:{DefaultPort}/runs/{runId}";

    public static async Task<int> RunAsync(UiOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        WebApplication app;
        try
        {
            app = UiServer.Build(o);
            await app.StartAsync(ct);
        }
        catch (IOException ex)
        {
            log.WriteLine($"flock: cannot listen on port {o.Port}: {ex.Message}");
            return ExitCodes.Usage;
        }

        var port = UiServer.BoundPort(app);
        stdout.WriteLine($"flock ui: http://localhost:{port}");
        if (o.Lan)
            foreach (var ip in UiServer.LanAddresses())
                stdout.WriteLine($"flock ui: http://{ip}:{port} (LAN)");
        stdout.WriteLine($"reading runs from {o.StateDir ?? StateDir.Default}; Ctrl-C to stop");

        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
        }
        await app.StopAsync(CancellationToken.None);
        await app.DisposeAsync();
        if (o.Fleet is not null)
            await o.Fleet.DisposeAsync();
        return ExitCodes.Passed;
    }
}

public static class UiServer
{
    public static WebApplication Build(UiOptions o)
    {
        // Our own Listen() below decides the address. Without this, ASPNETCORE_URLS / HTTP_PORTS (set in the .NET
        // container images, for one) make Kestrel warn on every start that it ignores them.
        foreach (var name in (string[])["ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "DOTNET_URLS"])
            Environment.SetEnvironmentVariable(name, null);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            // Keep appsettings.json and friends of whatever directory flock ui is started in out of the picture.
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => c.SingleLine = true).SetMinimumLevel(LogLevel.Warning);
        // Startup failures (port in use) are reported by UiCommand in one line; skip the host's stack dump.
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.None);
        builder.Services.Configure<ConsoleLifetimeOptions>(c => c.SuppressStatusMessages = true);
        builder.Services.Configure<HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.WebHost.ConfigureKestrel(k => k.Listen(o.Lan ? IPAddress.Any : IPAddress.Loopback, o.Port));

        var app = builder.Build();
        var store = new RunStore(o.StateDir ?? StateDir.Default);
        var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        if (!o.Lan)
            app.Use(RejectForeignHosts);

        var fleet = o.Fleet ?? new NoFleetSource();
        app.MapGet("/api/fleet", async (CancellationToken ct) =>
            HttpResults.Json(await FleetAsync(store, fleet, ct), EventJson.Options));

        app.MapGet("/api/runs", () =>
        {
            var (active, recent) = store.List();
            return HttpResults.Json(new { active, recent }, EventJson.Options);
        });

        app.MapGet("/api/runs/{id}", (string id) =>
        {
            var meta = store.ReadMeta(id);
            if (meta is null)
                return HttpResults.NotFound(new { error = $"no run '{id}'" });
            var events = EventFileReader.ReadAll(store.EventsPath(id));
            return HttpResults.Json(new { meta = meta with { State = RunStore.EffectiveState(meta) }, events }, EventJson.Options);
        });

        app.MapGet("/api/runs/{id}/stream", (string id, HttpContext http) =>
            store.ReadMeta(id) is null
                ? Task.FromResult<IResult>(HttpResults.NotFound(new { error = $"no run '{id}'" }))
                : StreamAsync(store, id, http, o.PollInterval, stopping));

        app.MapGet("/api/runs/{id}/shards/{shardId}/failures", (string id, string shardId, int? attempt) =>
            Failures(store, id, shardId, attempt));

        app.MapGet("/", () => Asset("index.html"));
        app.MapGet("/runs/{id}", (string id) => Asset("index.html"));
        app.MapGet("/fleet", () => Asset("index.html"));
        app.MapGet("/assets/{name}", (string name) => Asset(name));

        return app;
    }

    /// <summary>
    /// The fleet view: machines and runs as the fleet reports them, plus, from this machine's own active runs'
    /// events, which shard runs where right now and which machine holds each run's coordinator.
    /// </summary>
    private static async Task<object> FleetAsync(RunStore store, IFleetSource fleet, CancellationToken ct)
    {
        var snapshot = await fleet.ReadAsync(ct);
        var running = new List<RunningShard>();
        var coordinators = new Dictionary<string, string>(StringComparer.Ordinal);
        var active = store.List().Active;
        foreach (var run in active)
        {
            var (shards, coordinator) = FleetRunActivity.Read(run.RunId, EventFileReader.ReadAll(store.EventsPath(run.RunId)));
            running.AddRange(shards);
            if (coordinator is not null)
                coordinators[run.RunId] = coordinator;
        }
        var localRuns = active.Select(r => r.RunId).ToHashSet(StringComparer.Ordinal);
        return new
        {
            snapshot.Cluster,
            snapshot.Store,
            snapshot.Problem,
            Machines = snapshot.Machines.Select(m => new
            {
                Machine = m,
                Shards = running.Where(r => r.Machine == m.Name).ToList(),
                Coordinates = coordinators.Where(c => c.Value == m.Name).Select(c => c.Key).ToList(),
            }),
            Runs = snapshot.Runs.Select(r => new
            {
                r.RunId,
                r.RepoName,
                r.StartedAt,
                Local = localRuns.Contains(r.RunId),
                Coordinator = coordinators.GetValueOrDefault(r.RunId),
            }),
        };
    }

    public static int BoundPort(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(address.Replace("0.0.0.0", "localhost", StringComparison.Ordinal)).Port;
    }

    // Container and VM bridges: not reachable from other machines on the LAN.
    private static readonly string[] VirtualPrefixes = ["docker", "br-", "veth", "virbr", "podman", "cni", "flannel"];

    public static IEnumerable<IPAddress> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        && !VirtualPrefixes.Any(p => n.Name.StartsWith(p, StringComparison.Ordinal)))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

    /// <summary>
    /// Bound to loopback, the only legitimate Host headers are loopback names. Anything else is a page on another
    /// site reaching us through DNS rebinding, so refuse it.
    /// </summary>
    private static Task RejectForeignHosts(HttpContext http, Func<Task> next)
    {
        var host = http.Request.Host.Host;
        if (host is "localhost" or "127.0.0.1" or "[::1]" or "::1")
            return next();
        http.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Server-Sent Events that tail events.jsonl: one <c>message</c> per complete line, with the line number as its
    /// id so a reconnecting EventSource resumes where it stopped (<c>Last-Event-ID</c>, or <c>?after=N</c>). Ends with
    /// an <c>end</c> event once the run has finished or its flock process is gone.
    /// </summary>
    private static async Task<IResult> StreamAsync(RunStore store, string id, HttpContext http, TimeSpan poll, CancellationToken stopping)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        var ct = cts.Token;
        var after = 0;
        if (int.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), out var last))
            after = last;
        else if (int.TryParse(http.Request.Query["after"].ToString(), out var q))
            after = q;

        var res = http.Response;
        res.Headers.ContentType = "text/event-stream";
        res.Headers.CacheControl = "no-cache";
        res.Headers["X-Accel-Buffering"] = "no";
        await res.WriteAsync("retry: 2000\n\n", ct);
        await res.Body.FlushAsync(ct);

        var reader = new EventFileReader(store.EventsPath(id));
        var finished = false;
        var lastWrite = DateTime.UtcNow;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var sb = new StringBuilder();
                foreach (var (line, e, json) in reader.ReadNew())
                {
                    if (e.Type == EventTypes.RunFinished)
                        finished = true;
                    if (line <= after)
                        continue;
                    sb.Append("id: ").Append(line).Append('\n').Append("data: ").Append(json).Append("\n\n");
                }

                if (!finished && store.ReadMeta(id) is { } meta && RunStore.EffectiveState(meta) != RunStates.Running)
                {
                    // Finished between reads (pick up the last lines first) or the flock process died.
                    foreach (var (line, e, json) in reader.ReadNew())
                        if (line > after)
                            sb.Append("id: ").Append(line).Append('\n').Append("data: ").Append(json).Append("\n\n");
                    finished = true;
                }

                if (finished)
                    sb.Append("event: end\ndata: {}\n\n");
                else if (sb.Length == 0 && DateTime.UtcNow - lastWrite > TimeSpan.FromSeconds(15))
                    sb.Append(": keep-alive\n\n");

                if (sb.Length > 0)
                {
                    await res.WriteAsync(sb.ToString(), ct);
                    await res.Body.FlushAsync(ct);
                    lastWrite = DateTime.UtcNow;
                }
                if (finished)
                    break;
                await Task.Delay(poll, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Client went away or the server is stopping.
        }
        return HttpResults.Empty;
    }

    private static IResult Failures(RunStore store, string id, string shardId, int? attempt)
    {
        if (store.ReadMeta(id) is null)
            return HttpResults.NotFound(new { error = $"no run '{id}'" });

        var finish = EventFileReader.ReadAll(store.EventsPath(id))
            .LastOrDefault(e => e.Type is EventTypes.ShardFinished or EventTypes.ShardTimedOut
                                && e.Shard == shardId && (attempt is null || e.Attempt == attempt));
        if (finish is null)
            return HttpResults.NotFound(new { error = $"shard '{shardId}' has not finished" });

        var tests = new List<object>();
        string? trxError = null;
        if (finish.Trx is null || !File.Exists(finish.Trx))
        {
            trxError = "no TRX file for this attempt";
        }
        else
        {
            try
            {
                tests.AddRange(Trx.Load(finish.Trx).Failures.Select(t => new
                {
                    t.Name, t.ClassName, t.Outcome, DurationSeconds = Math.Round(t.Duration.TotalSeconds, 3), t.Message, t.StackTrace,
                }));
            }
            catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException)
            {
                trxError = $"unreadable TRX: {ex.Message}";
            }
        }

        return HttpResults.Json(new
        {
            shard = shardId, finish.Attempt, finish.Host, finish.Outcome, finish.ExitCode, finish.Trx, finish.Error, trxError, tests,
        }, EventJson.Options);
    }

    private static readonly Assembly Self = typeof(UiServer).Assembly;

    private static IResult Asset(string name)
    {
        var contentType = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            _ => null,
        };
        var stream = contentType is null ? null : Self.GetManifestResourceStream("wwwroot/" + name);
        return stream is null ? HttpResults.NotFound() : HttpResults.Stream(stream, contentType);
    }
}
