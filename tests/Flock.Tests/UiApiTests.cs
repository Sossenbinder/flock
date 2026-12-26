using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace Flock.Tests;

/// <summary>
/// flock ui's history, run failures, fleet extras and actions (docs/ui.md), against the real server on a free loopback
/// port and a temporary state directory.
/// </summary>
public sealed class UiApiTests : IAsyncLifetime
{
    private static readonly string Token = new('a', 32);

    private readonly TempDir _state = new();
    private readonly TempDir _repo = new();
    private readonly FakeFleet _fleet = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _app = UiServer.Build(new UiOptions(Port: 0, StateDir: _state.Path)
        {
            Fleet = _fleet,
            ActionToken = Token,
            PollInterval = TimeSpan.FromMilliseconds(50),
            FleetSampleInterval = TimeSpan.FromMilliseconds(50),
        });
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{UiServer.BoundPort(_app)}"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        _state.Dispose();
        _repo.Dispose();
    }

    /// <summary>A finished fleet run: shard a passed with a flaky test, shard b failed after a retry, its TRX and class timings.</summary>
    private string FinishedRun(string runId, double seconds, string outcome, double deliverySeconds, bool withRerun = false)
    {
        var results = _repo.Combine(".flock", "runs", runId);
        Directory.CreateDirectory(results);
        var log = RunEventLog.Create(_state.Path, runId, _repo.Path, "Sample");
        log.Append(new RunEvent
        {
            Type = EventTypes.RunStarted, RunId = runId, Repo = _repo.Path, RepoName = "Sample", Commit = "abc1234def", Mode = "fleet",
            ResultsDir = results, Hosts = [],
            Shards = [new RunShardInfo("a", "Sample.Tests/Sample.Tests.csproj", 10), new RunShardInfo("b", "Sample.Tests/Sample.Tests.csproj", 5)],
        });
        log.Append(new RunEvent { Type = EventTypes.CodeTransferred, Host = "m1", Bytes = 2048, DurationSeconds = 0.5, PeerBytes = 1024 });
        log.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = "a", Attempt = 1, Host = "m1", Slot = 0 });
        log.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = "b", Attempt = 1, Host = "m2", Slot = 0 });
        log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "a", Attempt = 1, Host = "m1", Outcome = "passed", Passed = 3, Failed = 0, Flaky = ["Sample.Tests.PaymentsTests.Planted"] });
        var trx = Path.Combine(results, "b.trx");
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "b", Attempt = 1, Host = "m2", Outcome = "failed", Passed = 3, Failed = 1, Trx = trx });
        log.Append(new RunEvent { Type = EventTypes.ShardRetried, Shard = "b", Attempt = 2, Host = "m2" });
        log.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = "b", Attempt = 2, Host = "m1", Slot = 0 });
        log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "b", Attempt = 2, Host = "m1", Outcome = outcome, Passed = 3, Failed = outcome == "passed" ? 0 : 1, Trx = outcome == "passed" ? null : trx });
        log.Append(new RunEvent { Type = EventTypes.RunFinished, Outcome = outcome, DurationSeconds = seconds, Passed = 6, Failed = outcome == "passed" ? 0 : 1, Skipped = 0 });
        File.WriteAllText(Path.Combine(results, "class-timings.json"),
            "{\"version\":1,\"projects\":{\"Sample.Tests\":{\"Sample.Tests.DeliveryTests\":" + deliverySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"Sample.Tests.EmailsTests\":2.5}}}");
        if (withRerun)
            File.WriteAllText(Path.Combine(results, "rerun.json"), "{}");
        log.Finish(outcome);
        log.Dispose();
        return runId;
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task History_lists_runs_with_wall_time_machines_and_flaky_tests_and_ranks_classes()
    {
        FinishedRun("20261220-100000-aaaaaa", 40, "passed", deliverySeconds: 18);
        await Task.Delay(20, Ct);
        FinishedRun("20261220-110000-bbbbbb", 55.25, "failed", deliverySeconds: 21.5);

        using var doc = JsonDocument.Parse(await _http.GetStringAsync("/api/history", Ct));
        var runs = doc.RootElement.GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(["20261220-110000-bbbbbb", "20261220-100000-aaaaaa"], runs.Select(r => r.GetProperty("runId").GetString()));
        var newest = runs[0];
        Assert.Equal("failed", newest.GetProperty("state").GetString());
        Assert.Equal("fleet", newest.GetProperty("mode").GetString());
        Assert.Equal(55.3, newest.GetProperty("durationSeconds").GetDouble(), 1);
        Assert.Equal(["m1", "m2"], newest.GetProperty("machines").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(1, newest.GetProperty("retries").GetInt32());
        Assert.Equal(["b"], newest.GetProperty("failedShards").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("passed", runs[1].GetProperty("state").GetString());
        Assert.Equal(0, runs[1].GetProperty("shardsFailed").GetInt32());

        var slowest = doc.RootElement.GetProperty("slowestClasses")[0];
        Assert.Equal("Sample.Tests.DeliveryTests", slowest.GetProperty("className").GetString());
        Assert.Equal(21.5, slowest.GetProperty("lastSeconds").GetDouble());
        Assert.Equal(18, slowest.GetProperty("previousSeconds").GetDouble());
        Assert.Equal(2, slowest.GetProperty("runs").GetInt32());

        var flaky = Assert.Single(doc.RootElement.GetProperty("flakiestTests").EnumerateArray());
        Assert.Equal("Sample.Tests.PaymentsTests.Planted", flaky.GetProperty("name").GetString());
        Assert.Equal(2, flaky.GetProperty("runs").GetInt32());
        Assert.Equal(_repo.Path, doc.RootElement.GetProperty("repos")[0].GetProperty("repo").GetString());

        using var other = JsonDocument.Parse(await _http.GetStringAsync("/api/history?repo=%2Fnowhere", Ct));
        Assert.Empty(other.RootElement.GetProperty("runs").EnumerateArray());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Run_failures_name_each_failed_test_with_a_command_and_the_rerun_plan()
    {
        var runId = FinishedRun("20261220-120000-cccccc", 30, "failed", deliverySeconds: 10, withRerun: true);

        using var doc = JsonDocument.Parse(await _http.GetStringAsync($"/api/runs/{runId}/failures", Ct));
        var test = Assert.Single(doc.RootElement.GetProperty("tests").EnumerateArray());
        Assert.Equal("Shop.Tests.Media.UploadTests.Rejects_empty_file", test.GetProperty("name").GetString());
        Assert.Equal("b", test.GetProperty("shard").GetString());
        Assert.Equal(2, test.GetProperty("attempt").GetInt32());
        Assert.StartsWith("Assert.Equal() Failure", test.GetProperty("message").GetString());
        Assert.Equal($"cd {_repo.Path} && dotnet test Sample.Tests/Sample.Tests.csproj --filter FullyQualifiedName=Shop.Tests.Media.UploadTests.Rejects_empty_file",
            test.GetProperty("command").GetString());
        Assert.Equal($"cd {_repo.Path} && flock test --plan .flock/runs/{runId}/rerun.json", doc.RootElement.GetProperty("rerunCommand").GetString());
        Assert.Empty(doc.RootElement.GetProperty("retrying").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/runs/nope/failures", Ct)).StatusCode);

        // A shard that passed on its retry is no failure.
        var passed = FinishedRun("20261220-130000-dddddd", 30, "passed", deliverySeconds: 10);
        using var none = JsonDocument.Parse(await _http.GetStringAsync($"/api/runs/{passed}/failures", Ct));
        Assert.Empty(none.RootElement.GetProperty("tests").EnumerateArray());
        Assert.False(none.RootElement.TryGetProperty("rerunCommand", out _));
    }

    [Fact]
    public void A_test_command_escapes_what_the_filter_and_the_shell_treat_specially()
    {
        Assert.Equal("cd '/src/my repo' && dotnet test T/T.csproj --filter 'FullyQualifiedName=N.C.Has\\(x\\)'",
            RunFailures.DotnetTestCommand("/src/my repo", "T/T.csproj", "N.C.Has(x)"));
        Assert.Equal("'it'\\''s'", UiActions.ShellQuote("it's"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Actions_need_the_page_header_and_no_foreign_origin()
    {
        var plain = await _http.PostAsync("/api/fleet/machines/m1/drain", JsonContent.Create(new { drain = true }), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);

        using var cross = new HttpRequestMessage(HttpMethod.Post, "/api/fleet/machines/m1/drain") { Content = JsonContent.Create(new { drain = true }) };
        cross.Headers.Add("X-Flock-Action", "1");
        cross.Headers.Add("Origin", "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(cross, Ct)).StatusCode);
        Assert.Empty(_fleet.Drains);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/fleet/machines/m1/drain", new { drain = true }, origin: _http.BaseAddress!.ToString().TrimEnd('/'))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/fleet/machines/m1/drain", new { drain = false })).StatusCode);
        Assert.Equal([("m1", true), ("m1", false)], _fleet.Drains);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("/api/fleet/machines/nope/drain", new { drain = true })).StatusCode);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Actions_need_the_token_cookie_which_the_printed_url_sets()
    {
        // Another local user can reach loopback too, but not the token.
        using var noCookie = new HttpRequestMessage(HttpMethod.Post, "/api/fleet/machines/m1/drain") { Content = JsonContent.Create(new { drain = true }) };
        noCookie.Headers.Add("X-Flock-Action", "1");
        var refused = await _http.SendAsync(noCookie, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("token", await ErrorOf(refused));
        using (var config = JsonDocument.Parse(await _http.GetStringAsync("/api/config", Ct)))
        {
            Assert.False(config.RootElement.GetProperty("actions").GetBoolean());
            Assert.True(config.RootElement.GetProperty("locked").GetBoolean());
        }

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var browser = new HttpClient(handler) { BaseAddress = _http.BaseAddress };
        var wrong = await browser.GetAsync("/fleet?token=nope", Ct);
        Assert.Equal(HttpStatusCode.Redirect, wrong.StatusCode);
        Assert.False(wrong.Headers.Contains("Set-Cookie"));
        var right = await browser.GetAsync($"/fleet?token={Token}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Equal("/fleet", right.Headers.Location?.OriginalString);
        var cookie = Assert.Single(right.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{UiServer.TokenCookie}={Token}", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_fleet.Drains);
    }

    [Fact]
    public void The_token_is_kept_in_the_state_directory_for_its_owner_only()
    {
        var first = UiServer.LoadOrCreateToken(_state.Path);
        Assert.Equal(32, first.Length);
        Assert.Equal(first, UiServer.LoadOrCreateToken(_state.Path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_state.Path, "ui-token")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task With_lan_the_page_is_read_only()
    {
        await using var app = UiServer.Build(new UiOptions(Port: 0, Lan: true, StateDir: _state.Path) { Fleet = _fleet });
        await app.StartAsync(Ct);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{UiServer.BoundPort(app)}") };
        using var config = JsonDocument.Parse(await http.GetStringAsync("/api/config", Ct));
        Assert.False(config.RootElement.GetProperty("actions").GetBoolean());
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/runs") { Content = JsonContent.Create(new { repo = _repo.Path }) };
        req.Headers.Add("X-Flock-Action", "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(req, Ct)).StatusCode);
        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/api/runs") { Headers = { Host = "attacker.example" } };
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await http.SendAsync(rebound, Ct)).StatusCode);
        await app.StopAsync(CancellationToken.None);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_opens_a_warm_environments_dashboard_goes_only_to_the_browser_with_the_token()
    {
        var log = RunEventLog.Create(_state.Path, "env-run", _repo.Path, "Sample");
        log.Append(new RunEvent { Type = EventTypes.EnvReady, Host = "m1", DashboardUrl = "http://192.0.2.7:18888/login?t=opensesame" });
        log.Finish("passed");
        await using var lan = UiServer.Build(new UiOptions(Port: 0, Lan: true, StateDir: _state.Path));
        await lan.StartAsync(Ct);
        using var stranger = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{UiServer.BoundPort(lan)}") };
        foreach (var path in (string[])["/api/runs/env-run", "/api/runs/env-run/stream"])
        {
            foreach (var client in (HttpClient[])[stranger, _http])
            {
                var text = await client.GetStringAsync(path, Ct);
                Assert.Contains("http://192.0.2.7:18888", text);
                Assert.DoesNotContain("opensesame", text);
            }
            using var mine = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { { "Cookie", $"{UiServer.TokenCookie}={Token}" } } };
            Assert.Contains("opensesame", await (await _http.SendAsync(mine, Ct)).Content.ReadAsStringAsync(Ct));
        }
        await lan.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("localhost", true, true)]
    [InlineData("192.0.2.7", false, true)]
    [InlineData("[2001:db8::7]", false, true)]
    [InlineData("desktop", false, true)]
    [InlineData("other.local", false, true)]
    [InlineData("Desktop.home.example", false, true)]
    [InlineData("desktop.attacker.example", false, false)]
    [InlineData("other.home.example", false, false)]
    [InlineData("desktop-attacker.example", false, false)]
    [InlineData("attacker.example", false, false)]
    [InlineData("", false, false)]
    public void Only_names_of_this_machine_are_answered(string host, bool onLoopback, bool withLan)
    {
        Assert.Equal(onLoopback, UiServer.IsOurName(host, lan: false, "desktop", ["home.example"]));
        Assert.Equal(withLan, UiServer.IsOurName(host, lan: true, "desktop", ["home.example"]));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_page_runs_no_script_but_its_own_and_cannot_be_framed()
    {
        using var page = await _http.GetAsync("/", Ct);
        var policy = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
        Assert.Matches("script-src 'self' 'sha256-[A-Za-z0-9+/=]{44}';", policy);
        Assert.Contains("frame-ancestors 'none'", policy);
        // Scripts in the page itself: only the one the hash is for.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(await page.Content.ReadAsStringAsync(Ct), "<script(?! [^>]*src=)"));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Starting_a_run_needs_an_absolute_git_repository_and_a_known_mode()
    {
        Assert.Contains("absolute", await ErrorOf(await PostAsync("/api/runs", new { repo = "relative/path" })));
        Assert.Contains("not the top of a git repository", await ErrorOf(await PostAsync("/api/runs", new { repo = _repo.Path })));
        Assert.Contains("mode must be one of", await ErrorOf(await PostAsync("/api/runs", new { repo = _repo.Path, mode = "everywhere" })));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Stopping_a_run_sends_its_flock_process_sigterm()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var sleeper = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        const string runId = "20261220-140000-eeeeee";
        Directory.CreateDirectory(StateDir.RunDir(_state.Path, runId));
        File.WriteAllText(Path.Combine(StateDir.RunDir(_state.Path, runId), StateDir.MetaFile),
            JsonSerializer.Serialize(new RunMeta(runId, _repo.Path, "Sample", null, DateTimeOffset.Now, RunStates.Running, sleeper.Id), EventJson.Options));

        Assert.Equal(HttpStatusCode.OK, (await PostAsync($"/api/runs/{runId}/stop", new { })).StatusCode);
        Assert.True(sleeper.WaitForExit(10_000));
        Assert.Contains("not running", await ErrorOf(await PostAsync($"/api/runs/{runId}/stop", new { })));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("/api/runs/20261220-000000-ffffff/stop", new { })).StatusCode);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Fleet_view_has_sparkline_samples_the_last_transfer_and_machines_that_dropped_out()
    {
        FinishedRun("20261220-150000-gggggg", 30, "passed", deliverySeconds: 10);
        _fleet.Machines = [Row("m1", 0.5, DateTimeOffset.UtcNow.AddSeconds(-10)), Row("m2", 0.25, DateTimeOffset.UtcNow.AddSeconds(-10))];
        await _http.GetStringAsync("/api/fleet", Ct);
        _fleet.Machines = [Row("m1", 0.75, DateTimeOffset.UtcNow) with { Draining = true }];

        using var doc = JsonDocument.Parse(await _http.GetStringAsync("/api/fleet", Ct));
        var machines = doc.RootElement.GetProperty("machines").EnumerateArray().ToList();
        Assert.Equal(["m1", "m2"], machines.Select(m => m.GetProperty("machine").GetProperty("name").GetString()));
        var m1 = machines[0];
        Assert.True(m1.GetProperty("machine").GetProperty("draining").GetBoolean());
        Assert.Equal([0.5, 0.75], m1.GetProperty("samples").EnumerateArray().Select(s => s.GetProperty("cpu").GetDouble()));
        Assert.Equal(2048, m1.GetProperty("lastTransfer").GetProperty("bytes").GetInt64());
        // Of it, what the machine copied from other machines (fleet protocol 5).
        Assert.Equal(1024, m1.GetProperty("lastTransfer").GetProperty("peerBytes").GetInt64());
        var m2 = machines[1].GetProperty("machine");
        Assert.Equal("offline", m2.GetProperty("state").GetString());
        Assert.True(m2.GetProperty("gone").GetBoolean());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Doctor_reports_its_checks_or_why_it_could_not_run()
    {
        using var ok = JsonDocument.Parse(await (await PostAsync("/api/fleet/doctor", new { })).Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, ok.RootElement.GetProperty("problems").GetInt32());
        var check = Assert.Single(ok.RootElement.GetProperty("machines")[0].GetProperty("checks").EnumerateArray());
        Assert.Equal("sudo loginctl enable-linger dev", check.GetProperty("fix").GetString());

        _fleet.DoctorError = "no fleet.json";
        Assert.Contains("no fleet.json", await ErrorOf(await PostAsync("/api/fleet/doctor", new { })));
    }

    [Fact]
    public void Fleet_samples_keep_the_newest_and_skip_a_report_seen_before()
    {
        var samples = new FleetSamples(keep: 3);
        var at = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
            samples.Record(new FleetSnapshot("c", "s", null, [Row("m", i / 10.0, at.AddSeconds(i))], []));
        samples.Record(new FleetSnapshot("c", "s", null, [Row("m", 0.9, at.AddSeconds(4))], []));
        Assert.Equal([0.2, 0.3, 0.4], samples.Of("m").Select(s => s.Cpu));
        Assert.Empty(samples.Gone(FleetSnapshot.Unavailable("store down")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Fleet_view_shows_where_each_machine_got_code_nuget_and_browsers_its_traffic_and_wake_on_lan()
    {
        const string runId = "20261221-030000-netnet";
        var log = RunEventLog.Create(_state.Path, runId, _repo.Path, "Sample");
        log.Append(new RunEvent { Type = EventTypes.RunStarted, RunId = runId, Repo = _repo.Path, RepoName = "Sample", Commit = "abc", Mode = "fleet", Hosts = [], Shards = [] });
        log.Append(new RunEvent
        {
            Type = EventTypes.CodeTransferred, Host = "m1", Bytes = 5000, PeerBytes = 4000, DurationSeconds = 1.5,
            Sources = [new TransferSource(TransferSource.Client, 1000), new TransferSource("m2", 4000)],
        });
        log.Append(new RunEvent { Type = EventTypes.PrepareStats, Host = "m1", ContentSeconds = 2.5, NugetBytes = 300, NugetPeerBytes = 9000, NugetPeer = "m2", NugetPeerSeconds = 0.75,
            Images = [new TransferSource("m2", 150_000_000, 4.5, "postgres:18.3")] });
        log.Append(new RunEvent { Type = EventTypes.ToolsInstalled, Host = "m1", Reason = "installed without root: chromium",
            Sources = [new TransferSource("m2", 120_000, 3.5, "~/.cache/ms-playwright/chromium-1200")] });
        log.Append(new RunEvent { Type = EventTypes.ToolsInstalled, Host = "m1", Reason = "installed without root: firefox",
            Sources = [new TransferSource("m3", 80_000, 2, "~/.cache/ms-playwright/firefox-1500")] });
        log.Append(new RunEvent { Type = EventTypes.NetworkStats, Host = "m1", SentBytes = 700, ReceivedBytes = 14_000, Messages = 42 });
        log.Finish(RunStates.Passed);
        log.Dispose();
        _fleet.Registry = [new Fleet.RegisteredMachine("m1", "dev@m1", Mac: "02:00:00:00:00:01", Broadcast: "192.0.2.255"),
            new Fleet.RegisteredMachine("desktop", "dev@desktop", Mac: "02:00:00:00:00:02")];
        _fleet.Machines = [Row("m1", 0.5, DateTimeOffset.UtcNow) with { Traffic = new Fleet.Traffic(1000, 2000, 10, 20) }];

        using var doc = JsonDocument.Parse(await _http.GetStringAsync("/api/fleet", Ct));
        Assert.True(doc.RootElement.GetProperty("wakeOnRun").GetBoolean());
        var machines = doc.RootElement.GetProperty("machines").EnumerateArray().ToList();
        Assert.Equal(["m1", "desktop"], machines.Select(m => m.GetProperty("machine").GetProperty("name").GetString()));
        var m1 = machines[0];
        Assert.Equal(["client", "m2"], m1.GetProperty("lastTransfer").GetProperty("sources").EnumerateArray().Select(x => x.GetProperty("from").GetString()));
        Assert.Equal(9000, m1.GetProperty("lastNuget").GetProperty("peerBytes").GetInt64());
        Assert.Equal("m2", m1.GetProperty("lastNuget").GetProperty("peer").GetString());
        Assert.Equal(300, m1.GetProperty("lastNuget").GetProperty("downloaded").GetInt64());
        // Both browser copies of the run, as the run page shows them.
        Assert.Equal(["m2", "m3"], m1.GetProperty("lastBrowsers").GetProperty("sources").EnumerateArray().Select(x => x.GetProperty("from").GetString()));
        Assert.Equal(["postgres:18.3"], m1.GetProperty("lastImages").GetProperty("sources").EnumerateArray().Select(x => x.GetProperty("what").GetString()));
        Assert.Equal(14_000, m1.GetProperty("lastTraffic").GetProperty("received").GetInt64());
        Assert.Equal("192.0.2.255", m1.GetProperty("wake").GetProperty("broadcast").GetString());
        var desktop = machines[1].GetProperty("machine");
        Assert.True(desktop.GetProperty("registered").GetBoolean());
        Assert.Equal("offline", desktop.GetProperty("state").GetString());

        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/api/fleet/machines/desktop/wake", new { })).StatusCode);
        Assert.Contains("no MAC", await ErrorOf(await PostAsync("/api/fleet/machines/nope/wake", new { })));
        Assert.Equal(["desktop"], _fleet.Wakes);
    }

    [Fact]
    public void Traffic_rates_come_from_two_readings_of_a_machines_counters()
    {
        var samples = new FleetSamples();
        var t0 = DateTimeOffset.UtcNow;
        FleetSnapshot With(long sent, long received, DateTimeOffset at) =>
            new("c", "s", null, [Row("m", 0.1, at) with { Traffic = new Fleet.Traffic(sent, received, 0, 0) }], []);
        samples.Record(With(1_000, 10_000, t0), t0);
        samples.Record(With(1_500, 11_000, t0.AddSeconds(1)), t0.AddSeconds(1)); // too soon: not a rate
        samples.Record(With(5_000, 50_000, t0.AddSeconds(4)), t0.AddSeconds(4));
        var rate = Assert.Single(samples.RatesOf("m"));
        Assert.Equal(1_000, rate.Sent);
        Assert.Equal(10_000, rate.Received);
        // The agent restarted: its counters start from zero; no negative rate, the next reading starts again.
        samples.Record(With(100, 100, t0.AddSeconds(8)), t0.AddSeconds(8));
        samples.Record(With(300, 500, t0.AddSeconds(10)), t0.AddSeconds(10));
        Assert.Equal([10_000d, 200d], samples.RatesOf("m").Select(r => r.Received));
    }

    [Fact]
    public void Readings_far_apart_give_no_rate()
    {
        var samples = new FleetSamples();
        var t0 = DateTimeOffset.UtcNow;
        FleetSnapshot With(long bytes, DateTimeOffset at) =>
            new("c", "s", null, [Row("m", 0.1, at) with { Traffic = new Fleet.Traffic(bytes, bytes, 0, 0) }], []);
        samples.Record(With(0, t0), t0);
        samples.Record(With(600_000, t0.AddMinutes(10)), t0.AddMinutes(10)); // nobody looked for 10 minutes
        Assert.Empty(samples.RatesOf("m"));
        samples.Record(With(610_000, t0.AddMinutes(10).AddSeconds(5)), t0.AddMinutes(10).AddSeconds(5));
        Assert.Equal(2_000, Assert.Single(samples.RatesOf("m")).Sent);
    }

    [Fact]
    public void A_machine_named_twice_in_machines_json_does_not_break_the_fleet_view()
    {
        var snapshot = OrleansFleetSource.WithRegistry(new FleetSnapshot("c", "s", null, [], []),
            [new Fleet.RegisteredMachine("desktop", "a", Mac: "02:00:00:00:00:01"), new Fleet.RegisteredMachine("desktop", "b", Mac: "02:00:00:00:00:02")],
            wakeOnRun: false);
        Assert.Equal("desktop", Assert.Single(snapshot.Machines).Name);
        Assert.Equal("02:00:00:00:00:01", snapshot.Wake!["desktop"].Mac);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Without_the_fleet_the_machines_json_machines_are_still_there_to_wake()
    {
        // A store nobody answers at: the machine that holds it may be the one asleep.
        Fleet.FleetCerts.CreateCa(_repo.Combine("ca"), "home");
        Fleet.FleetCerts.Issue(_repo.Combine("ca"), _repo.Combine("tls"), "laptop", ["127.0.0.1"]);
        var fleetFile = _repo.Combine("fleet.json");
        File.WriteAllText(fleetFile, $$"""{ "clusterId": "home", "redis": "127.0.0.1:1", "tlsDir": "{{_repo.Combine("tls")}}", "name": "laptop" }""");
        Fleet.MachineRegistry.Upsert(fleetFile, new Fleet.RegisteredMachine("server", "dev@server", Mac: "02:00:00:00:00:05", Broadcast: "192.0.2.255"));
        await using var source = new OrleansFleetSource(fleetFile);

        var snapshot = await source.ReadAsync(Ct);
        Assert.NotNull(snapshot.Problem);
        Assert.False(snapshot.None);
        await using (var nowhere = new OrleansFleetSource(_repo.Combine("no-fleet.json")))
            Assert.True((await nowhere.ReadAsync(Ct)).None); // no fleet at all is not a problem: the page says how to make one
        var server = Assert.Single(snapshot.Machines);
        Assert.True(server.Registered);
        Assert.Equal("02:00:00:00:00:05", snapshot.Wake!["server"].Mac);
        Assert.Contains("not in machines.json", await source.WakeAsync("nope", Ct));
    }

    [Fact]
    public void Code_sources_name_the_client_and_each_peer_largest_first()
    {
        Assert.Equal([new TransferSource("client", 100), new TransferSource("b", 900), new TransferSource("a", 50)],
            Fleet.FleetRun.TransferSources(100, new Dictionary<string, long> { ["a"] = 50, ["b"] = 900, ["c"] = 0 }));
        Assert.Equal([new TransferSource("a", 50)], Fleet.FleetRun.TransferSources(0, new Dictionary<string, long> { ["a"] = 50 }));
        Assert.Equal([new TransferSource("client", 0)], Fleet.FleetRun.TransferSources(0, new Dictionary<string, long>()));
    }

    private static FleetMachineRow Row(string name, double cpu, DateTimeOffset at) =>
        new(name, "online", false, 2, 1, 8, cpu, 16000, 8000, true, "10.0.100", "0.1.0", [], [], [], [], at);

    private async Task<HttpResponseMessage> PostAsync(string url, object body, string? origin = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Flock-Action", "1");
        req.Headers.Add("Cookie", $"{UiServer.TokenCookie}={Token}");
        if (origin is not null)
            req.Headers.Add("Origin", origin);
        return await _http.SendAsync(req, Ct);
    }

    private static async Task<string> ErrorOf(HttpResponseMessage response)
    {
        Assert.False(response.IsSuccessStatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return doc.RootElement.GetProperty("error").GetString()!;
    }

    private sealed class FakeFleet : IFleetSource
    {
        public IReadOnlyList<FleetMachineRow> Machines { get; set; } = [];
        public List<(string, bool)> Drains { get; } = [];
        public string? DoctorError { get; set; }

        public IReadOnlyList<Fleet.RegisteredMachine> Registry { get; set; } = [];
        public List<string> Wakes { get; } = [];

        public Task<FleetSnapshot> ReadAsync(CancellationToken ct) =>
            Task.FromResult(OrleansFleetSource.WithRegistry(new FleetSnapshot("home-p5", "127.0.0.1:6390", null, Machines, []), Registry, wakeOnRun: true));

        public Task<string?> WakeAsync(string machine, CancellationToken ct)
        {
            if (Registry.All(r => r.Name != machine || r.Mac is null))
                return Task.FromResult<string?>($"no MAC address recorded for {machine}");
            lock (Wakes)
                Wakes.Add(machine);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> SetDrainAsync(string machine, bool drain, CancellationToken ct)
        {
            if (machine != "m1")
                return Task.FromResult<string?>($"no machine '{machine}' in the fleet");
            lock (Drains)
                Drains.Add((machine, drain));
            return Task.FromResult<string?>(null);
        }

        public Task<Fleet.FleetDoctor.Report> DoctorAsync(string? repoDir, CancellationToken ct) =>
            DoctorError is { } e
                ? throw new Fleet.FleetDoctor.DoctorException(e)
                : Task.FromResult(new Fleet.FleetDoctor.Report("fleet home", new Fleet.FleetDoctor.Check("store", true, "answers"), "repository x", [
                    new Fleet.FleetDoctor.MachineReport("desktop", "dev@desktop",
                        [new Fleet.FleetDoctor.Check("linger", false, "off", "sudo loginctl enable-linger dev", Root: true)], null),
                ], null));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
