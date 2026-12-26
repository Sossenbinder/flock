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

    /// <summary><c>--fleet-file</c>, passed on to the runs the page starts.</summary>
    public string? FleetFile { get; init; }

    /// <summary>
    /// The secret a browser must hold (cookie, set from <c>?token=</c> in the URL flock ui prints) for the page's actions.
    /// Null: <see cref="UiServer.LoadOrCreateToken"/> of the state directory. Not used with <see cref="Lan"/>.
    /// </summary>
    public string? ActionToken { get; init; }

    /// <summary>How often the fleet is sampled for the sparklines while a page is open.</summary>
    public TimeSpan FleetSampleInterval { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// <c>flock ui</c>: a web view of the runs in the state directory and of the fleet. It reads files that
/// <c>flock test</c> writes, so runs never depend on it. On loopback (not <c>--lan</c>) it can also start and stop
/// runs, drain machines and run the fleet doctor (docs/ui.md).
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
            if (!o.Lan)
                o = o with { ActionToken = o.ActionToken ?? UiServer.LoadOrCreateToken(o.StateDir ?? StateDir.Default) };
            app = UiServer.Build(o);
            await app.StartAsync(ct);
        }
        catch (IOException ex)
        {
            log.WriteLine($"flock: cannot listen on port {o.Port}: {ex.Message}");
            return ExitCodes.Usage;
        }

        var port = UiServer.BoundPort(app);
        // The token lets this browser start and stop runs and drain machines (a cookie from then on); without it the
        // page is read-only. It stays the same across restarts (in the state directory, readable only by you).
        stdout.WriteLine(o.Lan ? $"flock ui: http://localhost:{port}" : $"flock ui: http://localhost:{port}/?token={o.ActionToken}");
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

        app.Use((http, next) => RejectForeignHosts(http, next, o.Lan));
        var policy = ContentSecurityPolicy();
        app.Use((http, next) =>
        {
            // Test names, messages and output come from the code under test: should the page ever forget to escape some, a
            // browser still runs no script but the page's own, and no other site can frame it.
            http.Response.Headers.ContentSecurityPolicy = policy;
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            return next();
        });
        var token = o.Lan ? null : o.ActionToken ?? LoadOrCreateToken(store.Root);
        if (token is not null)
            app.Use((http, next) => TakeToken(http, next, token));

        var fleet = o.Fleet ?? new NoFleetSource();
        var history = new RunHistory(store);
        var samples = new FleetSamples();
        var actions = new UiActions(store, o.FleetFile);
        var lastSeen = DateTimeOffset.MinValue;
        app.Use((http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api"))
                lastSeen = DateTimeOffset.UtcNow;
            // The page's modules change with every flock build: always ask (an unchanged one costs a small request).
            if (http.Request.Path.StartsWithSegments("/assets"))
                http.Response.Headers.CacheControl = "no-cache";
            return next();
        });
        // The sparklines need a history: sample the fleet while a page was open in the last minutes.
        if (o.Fleet is not null)
            _ = SampleFleetAsync(fleet, samples, () => DateTimeOffset.UtcNow - lastSeen < TimeSpan.FromMinutes(5), o.FleetSampleInterval, stopping);

        app.MapGet("/api/config", (HttpContext http) => HttpResults.Json(new
        {
            actions = Unlocked(http, token),
            locked = !o.Lan && !Unlocked(http, token),
            version = Flock.Fleet.FleetProtocol.FlockVersion,
            build = Flock.Fleet.FleetProtocol.FlockBuild,
            protocol = Flock.Fleet.FleetProtocol.Version,
            modes = UiActions.Modes,
            testCommand = UiActions.Modes.ToDictionary(m => m, m => UiActions.Shell(actions.TestCommand(m))),
        }, EventJson.Options));

        app.MapGet("/api/fleet", async (CancellationToken ct) =>
            HttpResults.Json(await FleetAsync(store, fleet, history, samples, ct), EventJson.Options));

        app.MapPost("/api/fleet/machines/{name}/drain", async (string name, HttpContext http, CancellationToken ct) =>
        {
            if (Refuse(http, o, token) is { } refused)
                return refused;
            var body = await ReadBodyAsync(http, ct);
            var drain = body.TryGetProperty("drain", out var d) && d.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
                ? d.GetBoolean() : true;
            return await fleet.SetDrainAsync(name, drain, ct) is { } error
                ? HttpResults.Json(new { error }, EventJson.Options, statusCode: StatusCodes.Status409Conflict)
                : HttpResults.Json(new { machine = name, draining = drain }, EventJson.Options);
        });

        app.MapPost("/api/fleet/machines/{name}/wake", async (string name, HttpContext http, CancellationToken ct) =>
        {
            if (Refuse(http, o, token) is { } refused)
                return refused;
            return await fleet.WakeAsync(name, ct) is { } error
                ? HttpResults.Json(new { error }, EventJson.Options, statusCode: StatusCodes.Status409Conflict)
                : HttpResults.Json(new { machine = name, woken = true }, EventJson.Options);
        });

        app.MapPost("/api/fleet/doctor", async (HttpContext http, CancellationToken ct) =>
        {
            if (Refuse(http, o, token) is { } refused)
                return refused;
            var body = await ReadBodyAsync(http, ct);
            var repo = body.TryGetProperty("repo", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String ? r.GetString() : null;
            try
            {
                var report = await fleet.DoctorAsync(repo, ct);
                return HttpResults.Json(new
                {
                    report.Header, report.Store, report.Repository, report.Machines, report.Empty, report.Problems, at = DateTimeOffset.Now,
                }, EventJson.Options);
            }
            catch (Flock.Fleet.FleetDoctor.DoctorException ex)
            {
                return HttpResults.Json(new { error = ex.Message }, EventJson.Options, statusCode: StatusCodes.Status409Conflict);
            }
        });

        app.MapGet("/api/history", (string? repo, int? limit) =>
        {
            var runs = history.Runs(Math.Clamp(limit ?? 200, 1, 1000), string.IsNullOrEmpty(repo) ? null : repo);
            return HttpResults.Json(new
            {
                runs,
                slowestClasses = history.SlowestClasses(runs),
                flakiestTests = RunHistory.FlakiestTests(runs),
                repos = history.Repos(),
            }, EventJson.Options);
        });

        app.MapGet("/api/launches", () => HttpResults.Json(actions.Launches(), EventJson.Options));

        app.MapPost("/api/runs", async (HttpContext http, CancellationToken ct) =>
        {
            if (Refuse(http, o, token) is { } refused)
                return refused;
            var body = await ReadBodyAsync(http, ct);
            string? Str(string name) => body.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            var (launch, error) = actions.Start(Str("repo"), Str("mode"));
            return error is not null
                ? HttpResults.Json(new { error }, EventJson.Options, statusCode: StatusCodes.Status400BadRequest)
                : HttpResults.Json(launch, EventJson.Options, statusCode: StatusCodes.Status202Accepted);
        });

        app.MapPost("/api/runs/{id}/stop", (string id, HttpContext http) =>
        {
            if (Refuse(http, o, token) is { } refused)
                return refused;
            return actions.Stop(id) is { } error
                ? HttpResults.Json(new { error }, EventJson.Options, statusCode: StatusCodes.Status409Conflict)
                : HttpResults.Json(new { runId = id, stopping = true }, EventJson.Options);
        });

        app.MapGet("/api/runs/{id}/failures", (string id) => RunFailures.Read(store, id) is { } failures
            ? HttpResults.Json(failures, EventJson.Options)
            : HttpResults.NotFound(new { error = $"no run '{id}'" }));

        app.MapGet("/api/runs", () =>
        {
            var (active, recent) = store.List();
            return HttpResults.Json(new { active, recent }, EventJson.Options);
        });

        app.MapGet("/api/runs/{id}", (string id, HttpContext http) =>
        {
            var meta = store.ReadMeta(id);
            if (meta is null)
                return HttpResults.NotFound(new { error = $"no run '{id}'" });
            var events = EventFileReader.ReadAll(store.EventsPath(id));
            if (!Unlocked(http, token))
                events = events.Select(e => e.DashboardUrl is { } url ? e with { DashboardUrl = WithoutDashboardToken(url) } : e).ToList();
            return HttpResults.Json(new { meta = meta with { State = RunStore.EffectiveState(meta) }, events }, EventJson.Options);
        });

        app.MapGet("/api/runs/{id}/stream", (string id, HttpContext http) =>
            store.ReadMeta(id) is null
                ? Task.FromResult<IResult>(HttpResults.NotFound(new { error = $"no run '{id}'" }))
                : StreamAsync(store, id, http, o.PollInterval, !Unlocked(http, token), stopping));

        app.MapGet("/api/runs/{id}/shards/{shardId}/failures", (string id, string shardId, int? attempt) =>
            Failures(store, id, shardId, attempt));

        app.MapGet("/", () => Asset("index.html"));
        app.MapGet("/runs/{id}", (string id) => Asset("index.html"));
        app.MapGet("/fleet", () => Asset("index.html"));
        app.MapGet("/history", () => Asset("index.html"));
        app.MapGet("/assets/{name}", (string name) => Asset(name));
        app.MapFallback(() => HttpResults.Text("There is no such page. The runs are at /, the machines at /fleet, earlier runs at /history.\n", statusCode: 404));

        return app;
    }

    /// <summary>
    /// The fleet view: machines and runs as the fleet reports them, plus, from this machine's own active runs'
    /// events, which shard runs where right now and which machine holds each run's coordinator.
    /// </summary>
    private static async Task<object> FleetAsync(RunStore store, IFleetSource fleet, RunHistory history, FleetSamples samples, CancellationToken ct)
    {
        var snapshot = await fleet.ReadAsync(ct);
        samples.Record(snapshot);
        // The newest code transfer, NuGet, browsers and cluster traffic of each machine, from this machine's newest runs.
        var recent = history.Runs(20);
        var transfers = recent.SelectMany(r => r.Transfers)
            .GroupBy(t => t.Host, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.MaxBy(t => t.At), StringComparer.Ordinal);
        static Dictionary<string, T> Newest<T>(IEnumerable<IReadOnlyDictionary<string, T>> perRun) where T : class =>
            perRun.SelectMany(d => d).GroupBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal); // runs are newest first
        var nuget = Newest(recent.Select(r => r.Nuget));
        var traffic = Newest(recent.Select(r => r.Traffic));
        var browsers = Newest(recent.Select(r => r.Browsers));
        var images = Newest(recent.Select(r => r.Images));
        // Machines the fleet lists, then ones this view saw before that it no longer lists, then ones only machines.json knows.
        var listed = snapshot.Machines.Where(m => !m.Registered).ToList();
        var gone = samples.Gone(snapshot with { Machines = listed });
        var machines = listed.Concat(gone)
            .Concat(snapshot.Machines.Where(m => m.Registered && gone.All(g => g.Name != m.Name))).ToList();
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
            snapshot.WakeOnRun,
            snapshot.None,
            Machines = machines.Select(m => new
            {
                Machine = m,
                Shards = running.Where(r => r.Machine == m.Name).ToList(),
                Coordinates = coordinators.Where(c => c.Value == m.Name).Select(c => c.Key).ToList(),
                Samples = samples.Of(m.Name),
                Rates = samples.RatesOf(m.Name),
                Wake = snapshot.Wake?.GetValueOrDefault(m.Name),
                LastTransfer = transfers.GetValueOrDefault(m.Name),
                LastNuget = nuget.GetValueOrDefault(m.Name),
                LastBrowsers = browsers.GetValueOrDefault(m.Name),
                LastImages = images.GetValueOrDefault(m.Name),
                LastTraffic = traffic.GetValueOrDefault(m.Name),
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

    private static async Task SampleFleetAsync(IFleetSource fleet, FleetSamples samples, Func<bool> inUse, TimeSpan interval, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                if (!inUse())
                    continue;
                try
                {
                    samples.Record(await fleet.ReadAsync(ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The fleet view shows the problem; the sampler just tries again.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The page's actions change things, so they need more than a GET: not with <c>--lan</c>, only from the page itself
    /// (a header a cross-site form cannot send without a CORS preflight, which this server never answers), and an
    /// <c>Origin</c>, when the browser sends one, that is this server.
    /// </summary>
    private static IResult? Refuse(HttpContext http, UiOptions o, string? token)
    {
        if (o.Lan || token is null)
            return HttpResults.Json(new { error = "flock ui --lan is read-only" }, EventJson.Options, statusCode: StatusCodes.Status403Forbidden);
        if (!Unlocked(http, token))
            return HttpResults.Json(new { error = "read-only in this browser: open the URL flock ui printed (with ?token=) once" }, EventJson.Options,
                statusCode: StatusCodes.Status403Forbidden);
        if (http.Request.Headers["X-Flock-Action"] != "1")
            return HttpResults.Json(new { error = "missing X-Flock-Action header" }, EventJson.Options, statusCode: StatusCodes.Status403Forbidden);
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var u) || u.Authority != http.Request.Host.Value))
            return HttpResults.Json(new { error = "cross-origin request" }, EventJson.Options, statusCode: StatusCodes.Status403Forbidden);
        return null;
    }

    public const string TokenCookie = "flock-ui";

    /// <summary>
    /// The action token of a state directory: <c>ui-token</c> there (created with mode 0600), so a browser's cookie stays
    /// valid across restarts of flock ui while other local users, who cannot read the file, cannot act.
    /// </summary>
    public static string LoadOrCreateToken(string stateDir)
    {
        var path = Path.Combine(stateDir, "ui-token");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 32 } existing && existing.All(char.IsAsciiHexDigit))
                return existing;
            Directory.CreateDirectory(stateDir);
            var token = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var w = new StreamWriter(path, System.Text.Encoding.ASCII, options))
                w.Write(token);
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No writable state directory: a token for this process only.
            return Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        }
    }

    private static bool Unlocked(HttpContext http, string? token) =>
        token is not null && http.Request.Cookies.TryGetValue(TokenCookie, out var c) && Same(c, token);

    private static bool Same(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    /// <summary><c>?token=</c> with the right token: remember it in a cookie and go to the same page without it.</summary>
    private static Task TakeToken(HttpContext http, Func<Task> next, string token)
    {
        if (http.Request.Method != HttpMethods.Get || http.Request.Query["token"].ToString() is not { Length: > 0 } given)
            return next();
        if (Same(given, token))
            http.Response.Cookies.Append(TokenCookie, token, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(400), IsEssential = true,
            });
        http.Response.Redirect(http.Request.PathBase + http.Request.Path);
        return Task.CompletedTask;
    }

    private static readonly System.Text.Json.JsonElement EmptyBody = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>The request's JSON object, or an empty one (no body, not JSON, not an object).</summary>
    private static async Task<System.Text.Json.JsonElement> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object ? doc.RootElement.Clone() : EmptyBody;
        }
        catch (System.Text.Json.JsonException)
        {
            return EmptyBody;
        }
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
    /// A page on another site can reach this server through DNS rebinding, but its requests still carry that site's name. On
    /// loopback only loopback names are ours; with <c>--lan</c> also addresses and names no public site can have: one label
    /// (<c>desktop</c>), <c>.local</c>, or this machine's own name in a domain that its network settings name.
    /// </summary>
    private static Task RejectForeignHosts(HttpContext http, Func<Task> next, bool lan)
    {
        if (IsOurName(http.Request.Host.Host, lan, Environment.MachineName, lan ? NetworkDomains.Value : []))
            return next();
        http.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        return Task.CompletedTask;
    }

    private static readonly Lazy<IReadOnlyList<string>> NetworkDomains = new(() =>
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetIPProperties().DnsSuffix)
                .Append(IPGlobalProperties.GetIPGlobalProperties().DomainName)
                .Where(d => d is { Length: > 0 } and not "(none)").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException)
        {
            return [];
        }
    });

    public static bool IsOurName(string host, bool lan, string machine, IReadOnlyList<string> domains)
    {
        if (host is "localhost" or "127.0.0.1" or "[::1]" or "::1")
            return true;
        return lan && host.Length > 0
               && (IPAddress.TryParse(host.Trim('[', ']'), out _) || !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                   || machine.Contains('.') && host.Equals(machine, StringComparison.OrdinalIgnoreCase)
                   || domains.Any(d => host.Equals($"{machine.Split('.')[0]}.{d}", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Only this server's own scripts, and the one line in index.html that sets the theme, by its hash.</summary>
    private static string ContentSecurityPolicy()
    {
        using var stream = typeof(UiServer).Assembly.GetManifestResourceStream("wwwroot/index.html")!;
        var html = new StreamReader(stream).ReadToEnd();
        var from = html.IndexOf("<script>", StringComparison.Ordinal) + "<script>".Length;
        var script = html[from..html.IndexOf("</script>", from, StringComparison.Ordinal)];
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(script)));
        return $"default-src 'self'; script-src 'self' 'sha256-{hash}'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
               + "base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    }

    /// <summary>
    /// Server-Sent Events that tail events.jsonl: one <c>message</c> per complete line, with the line number as its
    /// id so a reconnecting EventSource resumes where it stopped (<c>Last-Event-ID</c>, or <c>?after=N</c>). Ends with
    /// an <c>end</c> event once the run has finished or its flock process is gone.
    /// </summary>
    private static async Task<IResult> StreamAsync(RunStore store, string id, HttpContext http, TimeSpan poll, bool locked, CancellationToken stopping)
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
                    sb.Append("id: ").Append(line).Append('\n').Append("data: ").Append(locked ? WithoutDashboardToken(json) : json).Append("\n\n");
                }

                if (!finished && store.ReadMeta(id) is { } meta && RunStore.EffectiveState(meta) != RunStates.Running)
                {
                    // Finished between reads (pick up the last lines first) or the flock process died.
                    foreach (var (line, e, json) in reader.ReadNew())
                        if (line > after)
                            sb.Append("id: ").Append(line).Append('\n').Append("data: ").Append(locked ? WithoutDashboardToken(json) : json).Append("\n\n");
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

    /// <summary>
    /// For a browser without the page's token (everyone with <c>--lan</c>, this machine's other users without): a warm
    /// environment's Aspire dashboard shows connection strings and can stop containers, so the link goes out without what
    /// opens it.
    /// </summary>
    public static string WithoutDashboardToken(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"/login\?t=[0-9A-Za-z_\-]+", "");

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
