using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Flock.Fleet;

/// <summary>A run the client serves: its repository (read-only) and where its agents' result files go.</summary>
public sealed record ServedRun(string RunId, string GitDir, string ResultsDir, Action<string, long, double>? Transferred = null);

/// <summary>
/// The client's HTTPS endpoint, mutual TLS with the fleet CA (nothing answers without a fleet certificate):
/// <list type="bullet">
/// <item><c>/git/&lt;runId&gt;/…</c>: the client's repository over git's smart HTTP, served by <c>git http-backend</c>
/// (upload-pack only: <c>REMOTE_USER</c> is never set, so receive-pack stays off). <c>uploadpack.allowAnySHA1InWant</c>
/// lets agents fetch the unreferenced snapshot commit by SHA; git negotiates, so only missing objects travel.</item>
/// <item><c>PUT /runs/&lt;runId&gt;/results/&lt;machine&gt;/&lt;file&gt;.trx</c>: an agent's TRX file. The machine must
/// be the name in the agent's certificate.</item>
/// </list>
/// Bytes sent by upload-pack are counted per run and machine (<see cref="ServedRun.Transferred"/>).
/// </summary>
public sealed class FleetServer : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ServedRun> _runs = new(StringComparer.Ordinal);
    private readonly WebApplication _app;

    public const long MaxResultBytes = 512L * 1024 * 1024;

    private FleetServer(WebApplication app) => _app = app;

    public static async Task<FleetServer> StartAsync(FleetTls tls, int port, Action<string> log, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = MaxResultBytes;
            k.ListenAnyIP(port, l => l.UseHttps(h =>
            {
                h.ServerCertificate = tls.Node;
                h.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                h.ClientCertificateValidation = (cert, _, errors) => tls.ValidateRemote(cert, errors);
            }));
        });
        var app = builder.Build();
        var server = new FleetServer(app);
        app.Map("/git/{runId}/{**path}", server.GitAsync);
        app.MapPut("/runs/{runId}/results/{machine}/{file}", server.PutResultAsync);
        try { await app.StartAsync(ct); }
        catch
        {
            await app.DisposeAsync(); // the port was taken: the caller may try the next one
            throw;
        }
        return server;
    }

    public void Serve(ServedRun run) => _runs[run.RunId] = run;

    public void Stop(string runId) => _runs.TryRemove(runId, out _);

    private static string? Caller(HttpContext ctx) => FleetCerts.CommonName(ctx.Connection.ClientCertificate);

    private async Task GitAsync(HttpContext ctx, string runId, string? path)
    {
        if (!_runs.TryGetValue(runId, out var run))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        path = "/" + (path ?? "");
        var service = ctx.Request.Query["service"].ToString();
        var allowed = (path == "/info/refs" && service == "git-upload-pack" && HttpMethods.IsGet(ctx.Request.Method))
            || (path == "/git-upload-pack" && HttpMethods.IsPost(ctx.Request.Method));
        if (!allowed)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var psi = new ProcessStartInfo("git", ["http-backend"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var env = psi.Environment;
        env["GIT_PROJECT_ROOT"] = run.GitDir;
        env["GIT_HTTP_EXPORT_ALL"] = "1";
        env["PATH_INFO"] = path;
        env["REQUEST_METHOD"] = ctx.Request.Method;
        env["QUERY_STRING"] = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value![1..] : "";
        env["CONTENT_TYPE"] = ctx.Request.ContentType ?? "";
        if (ctx.Request.ContentLength is { } len)
            env["CONTENT_LENGTH"] = len.ToString(System.Globalization.CultureInfo.InvariantCulture);
        env["REMOTE_ADDR"] = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
        env.Remove("REMOTE_USER");
        if (ctx.Request.Headers["Git-Protocol"].ToString() is { Length: > 0 } proto)
            env["GIT_PROTOCOL"] = proto;
        if (ctx.Request.Headers.ContentEncoding.ToString() is { Length: > 0 } encoding)
            env["HTTP_CONTENT_ENCODING"] = encoding;
        // The snapshot commit has no ref in the client's repository; let agents ask for it by SHA (protocol v0; v2 allows it anyway).
        env["GIT_CONFIG_COUNT"] = "2";
        env["GIT_CONFIG_KEY_0"] = "uploadpack.allowAnySHA1InWant";
        env["GIT_CONFIG_VALUE_0"] = "true";
        env["GIT_CONFIG_KEY_1"] = "http.receivepack";
        env["GIT_CONFIG_VALUE_1"] = "false";

        var sw = Stopwatch.StartNew();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("could not start git http-backend");
        var stderr = process.StandardError.ReadToEndAsync(ctx.RequestAborted);
        var feed = Task.Run(async () =>
        {
            try { await ctx.Request.Body.CopyToAsync(process.StandardInput.BaseStream, ctx.RequestAborted); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            finally { try { process.StandardInput.Close(); } catch (IOException) { } }
        });

        long sent;
        try
        {
            var stdout = process.StandardOutput.BaseStream;
            var (status, headers, rest) = await ReadCgiHeadersAsync(stdout, ctx.RequestAborted);
            ctx.Response.StatusCode = status;
            foreach (var (name, value) in headers)
                ctx.Response.Headers.Append(name, value);
            await ctx.Response.Body.WriteAsync(rest, ctx.RequestAborted);
            sent = rest.Length + await CopyCountingAsync(stdout, ctx.Response.Body, ctx.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { /* gone */ }
            throw;
        }
        await feed;
        await process.WaitForExitAsync(CancellationToken.None);
        var err = await stderr;
        if (process.ExitCode != 0 && err.Length > 0)
            run.Transferred?.Invoke($"{Caller(ctx) ?? "?"}:error", 0, 0);
        if (path == "/git-upload-pack")
            run.Transferred?.Invoke(Caller(ctx) ?? "?", sent, sw.Elapsed.TotalSeconds);
    }

    private static async Task<(int Status, List<(string, string)> Headers, byte[] Body)> ReadCgiHeadersAsync(Stream stdout, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var n = await stdout.ReadAsync(chunk, ct);
            if (n == 0)
                break;
            buffer.Write(chunk, 0, n);
            var data = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            var end = data.IndexOf("\r\n\r\n"u8);
            var sepLength = 4;
            if (end < 0)
            {
                end = data.IndexOf("\n\n"u8);
                sepLength = 2;
            }
            if (end < 0)
                continue;
            var head = Encoding.ASCII.GetString(data[..end]);
            var rest = data[(end + sepLength)..].ToArray();
            var status = 200;
            var headers = new List<(string, string)>();
            foreach (var line in head.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Status", StringComparison.OrdinalIgnoreCase))
                    status = int.Parse(value.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
                else
                    headers.Add((name, value));
            }
            return (status, headers, rest);
        }
        return (StatusCodes.Status502BadGateway, [], []);
    }

    private static async Task<long> CopyCountingAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await from.ReadAsync(buffer, ct)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct);
            total += n;
        }
        return total;
    }

    private async Task PutResultAsync(HttpContext ctx, string runId, string machine, string file)
    {
        if (!_runs.TryGetValue(runId, out var run))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!PlanParser.SafeName().IsMatch(machine) || !PlanParser.SafeName().IsMatch(file)
            || !file.EndsWith(".trx", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!string.Equals(Caller(ctx), machine, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var dir = Path.Combine(run.ResultsDir, machine);
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, file);
        var tmp = target + ".part";
        await using (var f = File.Create(tmp))
            await ctx.Request.Body.CopyToAsync(f, ctx.RequestAborted);
        File.Move(tmp, target, overwrite: true);
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async ValueTask DisposeAsync()
    {
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await _app.StopAsync(stop.Token);
        await _app.DisposeAsync();
    }
}
