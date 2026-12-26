using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace Flock.Tests;

/// <summary>Starts the real <c>flock ui</c> server on a free loopback port against a temporary state directory.</summary>
public sealed class UiServerTests : IAsyncLifetime
{
    private const string RunId = "20261208-215454-4f2c1a";

    private readonly TempDir _state = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private RunEventLog _log = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        // The test process plays the flock test process: meta.json carries our pid, so the run counts as active.
        _log = RunEventLog.Create(_state.Path, RunId, "/home/u/Shop", "Shop");
        _log.Append(new RunEvent
        {
            Type = EventTypes.RunStarted, RunId = RunId, Repo = "/home/u/Shop", RepoName = "Shop", Commit = "0ba1ddbf4390",
            Hosts = [new RunHostInfo("local", null, 1)],
            Shards = [new RunShardInfo("s1", "src/A/A.csproj", 10), new RunShardInfo("s2", "src/A/A.csproj", 5)],
        });
        _log.Append(new RunEvent { Type = EventTypes.HostJoined, Host = "local", Slots = 1 });
        _log.Append(new RunEvent { Type = EventTypes.ShardQueued, Shard = "s1", Attempt = 1 });

        var finished = RunEventLog.Create(_state.Path, "20261208-200000-aaaaaa", "/home/u/Shop", "Shop");
        finished.Finish(RunStates.Passed);
        finished.Dispose();

        _app = UiServer.Build(new UiOptions(Port: 0, StateDir: _state.Path) { PollInterval = TimeSpan.FromMilliseconds(50) });
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{UiServer.BoundPort(_app)}"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _log.Dispose();
        _state.Dispose();
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Runs_endpoint_lists_the_active_run_and_recent_ones()
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("/api/runs", Ct));

        var active = doc.RootElement.GetProperty("active");
        Assert.Equal(1, active.GetArrayLength());
        Assert.Equal(RunId, active[0].GetProperty("runId").GetString());
        Assert.Equal("running", active[0].GetProperty("state").GetString());
        Assert.Equal("0ba1ddbf4390", active[0].GetProperty("commit").GetString());
        Assert.Equal(2, active[0].GetProperty("shardsTotal").GetInt32());
        var recent = doc.RootElement.GetProperty("recent");
        Assert.Equal(["20261208-200000-aaaaaa"], recent.EnumerateArray().Select(r => r.GetProperty("runId").GetString()));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Run_endpoint_returns_the_events_so_far()
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync($"/api/runs/{RunId}", Ct));

        Assert.Equal(["runStarted", "hostJoined", "shardQueued"],
            doc.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
        Assert.Equal("running", doc.RootElement.GetProperty("meta").GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/runs/nope", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/runs/..%2F..%2Fetc", Ct)).StatusCode);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Stream_replays_events_then_tails_new_lines_and_ends_with_the_run()
    {
        using var response = await _http.GetAsync($"/api/runs/{RunId}/stream", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var sse = new SseReader(await response.Content.ReadAsStreamAsync(Ct));

        var replay = new[] { await sse.NextAsync(Ct), await sse.NextAsync(Ct), await sse.NextAsync(Ct) };
        Assert.Equal(["1", "2", "3"], replay.Select(m => m.Id));
        Assert.Equal(["runStarted", "hostJoined", "shardQueued"], replay.Select(m => Type(m.Data)));

        // A writer caught mid-line: nothing is sent until the line is complete.
        var events = _state.Combine("runs", RunId, "events.jsonl");
        await File.AppendAllTextAsync(events, "{\"type\":\"shardStarted\",\"shard\":\"s1\",", Ct);
        var pending = sse.NextAsync(Ct);
        await Task.Delay(300, Ct);
        Assert.False(pending.IsCompleted);
        await File.AppendAllTextAsync(events, "\"attempt\":1,\"host\":\"local\",\"slot\":0}\n", Ct);
        var started = await pending.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(("4", "shardStarted"), (started.Id, Type(started.Data)));

        _log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "s1", Attempt = 1, Host = "local", Slot = 0, Outcome = "passed", Passed = 3 });
        _log.Append(new RunEvent { Type = EventTypes.RunFinished, Outcome = "passed", ExitCode = 0 });
        _log.Finish(RunStates.Passed);

        Assert.Equal("shardFinished", Type((await sse.NextAsync(Ct)).Data));
        Assert.Equal("runFinished", Type((await sse.NextAsync(Ct)).Data));
        Assert.Equal("end", (await sse.NextAsync(Ct)).Event);
        Assert.Null(await sse.NextOrNullAsync(Ct)); // server closed the stream
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Stream_resumes_after_last_event_id()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/runs/{RunId}/stream");
        request.Headers.Add("Last-Event-ID", "2");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        using var sse = new SseReader(await response.Content.ReadAsStreamAsync(Ct));

        var first = await sse.NextAsync(Ct);
        Assert.Equal(("3", "shardQueued"), (first.Id, Type(first.Data)));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Failures_endpoint_returns_failed_tests_with_message_and_stack()
    {
        var trx = _state.Combine("s2.trx");
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        _log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "s2", Attempt = 1, Host = "local", Slot = 0, Outcome = "failed", Failed = 1, ExitCode = 1, Trx = trx });

        using var doc = JsonDocument.Parse(await _http.GetStringAsync($"/api/runs/{RunId}/shards/s2/failures", Ct));

        var test = Assert.Single(doc.RootElement.GetProperty("tests").EnumerateArray());
        Assert.Equal("Shop.Tests.Media.UploadTests.Rejects_empty_file", test.GetProperty("name").GetString());
        Assert.StartsWith("Assert.Equal() Failure", test.GetProperty("message").GetString());
        Assert.Contains("UploadTests.cs:line 42", test.GetProperty("stackTrace").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/runs/{RunId}/shards/s1/failures", Ct)).StatusCode);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Serves_the_page_for_run_urls_and_refuses_foreign_host_headers()
    {
        var page = await _http.GetAsync($"/runs/{RunId}", Ct);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("/assets/app.js", await page.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/assets/app.css", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/assets/missing.js", Ct)).StatusCode);

        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/api/runs");
        rebound.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await _http.SendAsync(rebound, Ct)).StatusCode);
    }

    private static string? Type(string data) => JsonDocument.Parse(data).RootElement.GetProperty("type").GetString();

    private sealed record SseMessage(string? Id, string Event, string Data);

    private sealed class SseReader(Stream stream) : IDisposable
    {
        private readonly StreamReader _reader = new(stream);

        public async Task<SseMessage> NextAsync(CancellationToken ct) =>
            await NextOrNullAsync(ct) ?? throw new EndOfStreamException("stream ended");

        public async Task<SseMessage?> NextOrNullAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            string? id = null, ev = null, data = null;
            while (await _reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Length == 0)
                {
                    if (data is not null)
                        return new SseMessage(id, ev ?? "message", data);
                    id = ev = null;
                    continue;
                }
                if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
                else if (line.StartsWith("event: ", StringComparison.Ordinal)) ev = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            }
            return null;
        }

        public void Dispose() => _reader.Dispose();
    }

    private sealed class FakeFleet(FleetSnapshot snapshot) : IFleetSource
    {
        public Task<FleetSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(snapshot);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static FleetMachineRow Machine(string name, int busy, bool transient = false) =>
        new(name, "online", transient, 2, busy, 24, 0.25, 32768, 16384, true, "11.0.101", "0.1.0", ["ffmpeg"], ["chromium"], ["Shop/abc: warm"], [], DateTimeOffset.UtcNow);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Fleet_endpoint_shows_machines_with_the_shards_running_on_them_and_the_coordinator()
    {
        _log.Append(new RunEvent { Type = EventTypes.CoordinatorActivated, Host = "server", Reason = "started" });
        _log.Append(new RunEvent { Type = EventTypes.ShardStarted, Host = "desktop", Shard = "s1", Attempt = 1, Slot = 1 });
        _log.Append(new RunEvent { Type = EventTypes.ShardStarted, Host = "desktop", Shard = "s2", Attempt = 1, Slot = 2 });
        _log.Append(new RunEvent { Type = EventTypes.ShardFinished, Host = "desktop", Shard = "s2", Attempt = 1, Outcome = "passed" });
        var snapshot = new FleetSnapshot("home-p3", "10.0.0.5:6390", null, [Machine("desktop", 1, transient: true), Machine("server", 0)],
            [new FleetRunRow(RunId, "Shop", DateTimeOffset.UtcNow), new FleetRunRow("20261208-220000-bbbbbb", "Other", DateTimeOffset.UtcNow)]);
        await using var app = UiServer.Build(new UiOptions(Port: 0, StateDir: _state.Path) { Fleet = new FakeFleet(snapshot) });
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{UiServer.BoundPort(app)}") };

        using var doc = JsonDocument.Parse(await http.GetStringAsync("/api/fleet", Ct));
        var root = doc.RootElement;
        Assert.Equal("home-p3", root.GetProperty("cluster").GetString());
        var machines = root.GetProperty("machines");
        Assert.Equal(2, machines.GetArrayLength());
        var desktop = machines[0];
        Assert.Equal("desktop", desktop.GetProperty("machine").GetProperty("name").GetString());
        Assert.True(desktop.GetProperty("machine").GetProperty("transient").GetBoolean());
        Assert.Equal(["s1"], desktop.GetProperty("shards").EnumerateArray().Select(s => s.GetProperty("shard").GetString()));
        Assert.Equal(0, desktop.GetProperty("coordinates").GetArrayLength());
        var server = machines[1];
        Assert.Equal(0, server.GetProperty("shards").GetArrayLength());
        Assert.Equal([RunId], server.GetProperty("coordinates").EnumerateArray().Select(c => c.GetString()));
        var runs = root.GetProperty("runs");
        Assert.True(runs[0].GetProperty("local").GetBoolean());
        Assert.Equal("server", runs[0].GetProperty("coordinator").GetString());
        Assert.False(runs[1].GetProperty("local").GetBoolean());

        // The page itself is served at /fleet.
        Assert.Contains("app.js", await http.GetStringAsync("/fleet", Ct));
        using var noPage = await http.GetAsync("/nosuch", Ct);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, noPage.StatusCode);
        Assert.Contains("no such page", await noPage.Content.ReadAsStringAsync(Ct));
        await app.StopAsync(CancellationToken.None);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Fleet_endpoint_says_why_there_is_no_fleet()
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("/api/fleet", Ct));
        Assert.Equal("no fleet configured for this view", doc.RootElement.GetProperty("problem").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("machines").GetArrayLength());
    }

    [Fact]
    public void Running_shards_leave_with_their_machine_and_the_last_coordinator_counts()
    {
        var (running, coordinator) = FleetRunActivity.Read("r",
        [
            new RunEvent { Type = EventTypes.CoordinatorActivated, Host = "a" },
            new RunEvent { Type = EventTypes.ShardStarted, Host = "b", Shard = "x", Attempt = 1 },
            new RunEvent { Type = EventTypes.ShardStarted, Host = "c", Shard = "y", Attempt = 1 },
            new RunEvent { Type = EventTypes.HostDropped, Host = "b" },
            new RunEvent { Type = EventTypes.ShardStarted, Host = "c", Shard = "x", Attempt = 2 },
            new RunEvent { Type = EventTypes.CoordinatorActivated, Host = "c" },
        ]);
        Assert.Equal(["y", "x"], running.Select(r => r.Shard));
        Assert.All(running, r => Assert.Equal("c", r.Machine));
        Assert.Equal("c", coordinator);
    }
}
