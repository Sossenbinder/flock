using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CliWrap;
using CliWrap.Buffered;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

internal sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flock-fleet-tests-" + Guid.NewGuid().ToString("N")[..10]);

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}

public sealed class CertificateTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_node_certificate_from_the_fleet_ca_is_accepted_and_one_from_another_ca_is_not()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        FleetCerts.CreateCa(_dir.Combine("other"), "evil");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("m1"), "m1", ["192.168.1.10", "m1.local"]);
        FleetCerts.Issue(_dir.Combine("other"), _dir.Combine("x"), "x", []);

        using var tls = FleetTls.Load(_dir.Combine("m1"));
        Assert.Equal("m1", tls.Name);
        Assert.True(FleetCerts.Validate(tls.Node, tls.Ca));

        using var foreign = FleetTls.Load(_dir.Combine("x"));
        Assert.False(FleetCerts.Validate(foreign.Node, tls.Ca, out var error));
        Assert.NotNull(error);

        var san = tls.Node.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains(IPAddress.Parse("192.168.1.10"), san.EnumerateIPAddresses());
        Assert.Contains("m1.local", san.EnumerateDnsNames());
        Assert.Contains(IPAddress.Loopback, san.EnumerateIPAddresses());
    }

    [Fact]
    public void A_self_signed_certificate_that_claims_the_fleet_organisation_is_rejected()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("m1"), "m1", []);
        using var tls = FleetTls.Load(_dir.Combine("m1"));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var fake = new CertificateRequest($"CN=m1, O={FleetCerts.Organization}", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.False(FleetCerts.Validate(fake, tls.Ca));
    }

    [Fact]
    public void Loading_a_node_certificate_with_the_wrong_ca_file_fails_clearly()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        FleetCerts.CreateCa(_dir.Combine("other"), "other");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("m1"), "m1", []);
        File.Copy(_dir.Combine("other", FleetCerts.CaCert), _dir.Combine("m1", FleetCerts.CaCert), overwrite: true);
        var ex = Assert.Throws<FleetCertException>(() => FleetTls.Load(_dir.Combine("m1")));
        Assert.Contains("does not belong", ex.Message);
    }

    [Fact]
    public void Init_refuses_to_overwrite_a_ca_and_keys_are_private()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        Assert.Throws<FleetCertException>(() => FleetCerts.CreateCa(_dir.Combine("ca"), "home"));
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("m1"), "m1", []);
        if (OperatingSystem.IsWindows())
            return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_dir.Combine("ca", FleetCerts.CaKey)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_dir.Combine("m1", FleetCerts.NodeKey)));
    }
}

public sealed class ToolCheckTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Commands_are_found_on_PATH_and_paths_may_end_in_a_glob()
    {
        if (OperatingSystem.IsWindows())
            return;
        var bin = _dir.Combine("bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "ffmpeg"), "#!/bin/sh\n");
        File.SetUnixFileMode(Path.Combine(bin, "ffmpeg"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(bin, "notexec"), "");
        Directory.CreateDirectory(_dir.Combine("home", ".cache", "ms-playwright", "chromium-1248"));

        var tools = new ToolCheck(() => bin, _dir.Combine("home"));
        Assert.Equal(["chrome", "notexec"],
            tools.Missing(["ffmpeg", "notexec", "chrome", "~/.cache/ms-playwright/chromium-*"]));
        Assert.True(tools.Has("~/.cache/ms-playwright/chromium-1248"));
        Assert.False(tools.Has("~/.cache/ms-playwright/firefox-*"));
        Assert.True(tools.Known["ffmpeg"]);
        Assert.True(tools.Has("~"));
        Assert.True(tools.Has("~/.cache/ms-playwright/chromium-124?"));
    }

    [Fact]
    public void The_agent_unit_quotes_and_escapes_every_value()
    {
        var unit = FleetCommand.AgentUnit("/home/a b/fleet 100%.json", ["/opt/my dotnet/dotnet", "/x/$y/Flock.dll"], "/opt/my dotnet", "/usr/bin:/p$q");
        Assert.Contains("""ExecStart="/opt/my dotnet/dotnet" "/x/$$y/Flock.dll" "agent" """.TrimEnd(), unit);
        Assert.Contains("""Environment="FLOCK_FLEET_FILE=/home/a b/fleet 100%%.json" """.TrimEnd(), unit);
        Assert.Contains("""Environment="DOTNET_ROOT=/opt/my dotnet" """.TrimEnd(), unit);
        Assert.Contains("""Environment="PATH=/usr/bin:/p$q" """.TrimEnd(), unit);
        Assert.Contains("KillMode=process", unit);
        Assert.Equal("\"a\\\"b\\\\c\"", FleetCommand.Quote("a\"b\\c", exec: false));
    }
}

public sealed class DeferralTests
{
    [Theory]
    [InlineData(4, 0.0, 0, 0, 2, 4.0)]   // idle
    [InlineData(4, 0.5, 1, 0, 2, 2.0)]   // its own shard uses its share: a full share is left
    [InlineData(4, 1.0, 0, 0, 2, 0.0)]   // something else eats every CPU
    [InlineData(4, 1.0, 1, 0, 2, 0.0)]   // one own shard, the rest someone else's
    [InlineData(4, 1.0, 0, 1, 1, 4.0)]   // a single slot whose shard just ended: its CPU lingers, the slot is free
    [InlineData(4, 0.75, 1, 1, 2, 2.0)]  // one running, one just ended: a share is left
    public void Cpu_left_for_a_shard_counts_own_and_just_ended_shards(double cpus, double load, int busy, int ended, int slots, double expected) =>
        Assert.Equal(expected, AgentWorker.CpuLeftForAShard(cpus, load, busy, ended, slots), 3);
}

public sealed class ResourceMonitorTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void In_a_container_cpu_and_memory_come_from_the_cgroup()
    {
        var cg = _dir.Combine("cg");
        Directory.CreateDirectory(cg);
        File.WriteAllText(_dir.Combine("self"), "0::/\n");
        File.WriteAllText(Path.Combine(cg, "cpu.max"), "150000 100000\n");
        File.WriteAllText(Path.Combine(cg, "memory.max"), (2L * 1024 * 1024 * 1024).ToString());
        File.WriteAllText(Path.Combine(cg, "memory.current"), (1536L * 1024 * 1024).ToString());
        File.WriteAllText(Path.Combine(cg, "memory.stat"), $"anon 1\ninactive_file {512L * 1024 * 1024}\n");
        File.WriteAllText(Path.Combine(cg, "cpu.stat"), "usage_usec 1000000\n");

        // A fake clock: the load is exact, however busy the machine running the test is.
        var clock = 0.0;
        var m = new ResourceMonitor(cg, _dir.Combine("self"), () => clock);
        var first = m.Sample();
        var cpus = Math.Min(1.5, Environment.ProcessorCount);
        Assert.Equal("cgroup", first.Source);
        Assert.Equal(cpus, first.Cpus);
        Assert.Equal(2048, first.MemoryTotalMb);
        Assert.True(first.MemoryAvailableMb <= 1024);

        // Every allowed CPU busy for 200 ms, then half of them for the next 200 ms.
        clock += 200_000;
        File.WriteAllText(Path.Combine(cg, "cpu.stat"), $"usage_usec {1_000_000 + (long)(200_000 * cpus)}\n");
        Assert.Equal(1.0, m.Sample().CpuLoad, 3);
        clock += 200_000;
        File.WriteAllText(Path.Combine(cg, "cpu.stat"), $"usage_usec {1_000_000 + (long)(300_000 * cpus)}\n");
        Assert.Equal(0.75, m.Sample().CpuLoad, 3); // smoothed: (1.0 + 0.5) / 2

        Assert.Null(m.OomKills());
        File.WriteAllText(Path.Combine(cg, "memory.events"), "low 0\nhigh 0\nmax 3\noom 2\noom_kill 1\n");
        Assert.Equal(1, m.OomKills());
    }

    [Fact]
    public void On_a_bare_machine_it_reads_proc()
    {
        var m = new ResourceMonitor(_dir.Combine("none"), _dir.Combine("missing"));
        m.Sample();
        Thread.Sleep(50);
        var s = m.Sample();
        Assert.Equal("proc", s.Source);
        Assert.True(s.MemoryTotalMb > 0);
        Assert.InRange(s.CpuLoad, 0, 1);
    }
}

/// <summary>The client's HTTPS endpoint with real git: mutual TLS, fetch by SHA of an unreferenced commit, delta size.</summary>
public sealed class CodeTransferTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private FleetServer _server = null!;
    private FleetTls _client = null!;
    private int _port;
    private readonly List<(string Machine, long Bytes)> _sent = [];

    public async ValueTask InitializeAsync()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "t");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("client"), "client", []);
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("agent"), "agent1", []);
        FleetCerts.CreateCa(_dir.Combine("evil-ca"), "evil");
        FleetCerts.Issue(_dir.Combine("evil-ca"), _dir.Combine("evil"), "agent1", []);
        _client = FleetTls.Load(_dir.Combine("client"));
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        _server = await FleetServer.StartAsync(_client, _port, _ => { }, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _client.Dispose();
        _dir.Dispose();
    }

    private static async Task<string> Git(string dir, params string[] args)
    {
        var r = await Cli.Wrap("git").WithWorkingDirectory(dir).WithArguments(args)
            .WithEnvironmentVariables(e => e.Set("GIT_TERMINAL_PROMPT", "0"))
            .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync();
        if (r.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)}: {r.StandardError}");
        return r.StandardOutput.Trim();
    }

    private async Task<(int Exit, string Error)> Fetch(string mirror, string certDir, string url, string sha, string runId)
    {
        var r = await Cli.Wrap("git").WithArguments([
                "-C", mirror,
                "-c", $"http.sslCAInfo={Path.Combine(certDir, "ca.crt")}", "-c", $"http.sslCert={Path.Combine(certDir, "node.crt")}",
                "-c", $"http.sslKey={Path.Combine(certDir, "node.key")}", "-c", "protocol.version=2",
                "fetch", "--no-tags", "--quiet", url, $"+{sha}:refs/flock/{runId}",
            ])
            .WithEnvironmentVariables(e => e.Set("GIT_TERMINAL_PROMPT", "0"))
            .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync();
        return (r.ExitCode, r.StandardError);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_agent_fetches_the_unreferenced_snapshot_and_the_second_run_sends_only_the_delta()
    {
        var repo = _dir.Combine("repo");
        Directory.CreateDirectory(repo);
        await Git(repo, "init", "-q", "-b", "main");
        // A few hundred KB of content so the first transfer is clearly bigger than a delta.
        for (var i = 0; i < 40; i++)
            File.WriteAllText(Path.Combine(repo, $"file{i}.txt"), string.Join('\n', Enumerable.Range(0, 400).Select(n => $"line {n} of file {i} {Guid.NewGuid()}")));
        await Git(repo, "add", "-A");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "base");
        var first = await Snapshot.CreateAsync(repo, CancellationToken.None);
        var gitDir = await Git(repo, "rev-parse", "--path-format=absolute", "--git-common-dir");
        _server.Serve(new ServedRun("run1", gitDir, _dir.Combine("results"), (m, b, _) => { lock (_sent) _sent.Add((m, b)); }));
        _server.Serve(new ServedRun("run2", gitDir, _dir.Combine("results"), (m, b, _) => { lock (_sent) _sent.Add((m, b)); }));

        var mirror = _dir.Combine("mirror.git");
        await Git(_dir.Path, "init", "-q", "--bare", mirror);
        var url = $"https://127.0.0.1:{_port}/git/run1";

        var ok = await Fetch(mirror, _dir.Combine("agent"), url, first.Commit, "run1");
        Assert.True(ok.Exit == 0, ok.Error);
        Assert.Equal(first.Commit, await Git(mirror, "rev-parse", "refs/flock/run1"));
        await Git(mirror, "update-ref", "refs/flock/last", first.Commit);

        // An uncommitted one-line change: a new snapshot commit, also unreferenced in the client's repository.
        File.AppendAllText(Path.Combine(repo, "file3.txt"), "\none more line\n");
        var second = await Snapshot.CreateAsync(repo, CancellationToken.None);
        var ok2 = await Fetch(mirror, _dir.Combine("agent"), $"https://127.0.0.1:{_port}/git/run2", second.Commit, "run2");
        Assert.True(ok2.Exit == 0, ok2.Error);

        Assert.Equal(2, _sent.Count);
        Assert.All(_sent, s => Assert.Equal("agent1", s.Machine));
        Assert.True(_sent[0].Bytes > 100_000, $"first fetch sent {_sent[0].Bytes} bytes");
        Assert.True(_sent[1].Bytes < 5_000, $"second fetch sent {_sent[1].Bytes} bytes");
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Without_a_fleet_certificate_nothing_is_served()
    {
        var repo = _dir.Combine("repo2");
        Directory.CreateDirectory(repo);
        await Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a");
        await Git(repo, "add", "-A");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "a");
        var sha = await Git(repo, "rev-parse", "HEAD");
        _server.Serve(new ServedRun("run3", await Git(repo, "rev-parse", "--path-format=absolute", "--git-common-dir"), _dir.Combine("r3")));
        var mirror = _dir.Combine("mirror3.git");
        await Git(_dir.Path, "init", "-q", "--bare", mirror);

        // A certificate from another CA: the TLS handshake fails.
        var evil = await Fetch(mirror, _dir.Combine("evil"), $"https://127.0.0.1:{_port}/git/run3", sha, "run3");
        Assert.NotEqual(0, evil.Exit);

        // No client certificate at all.
        using var http = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = new() { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        });
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            http.GetAsync($"https://127.0.0.1:{_port}/git/run3/info/refs?service=git-upload-pack", TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Results_are_accepted_only_for_the_callers_own_machine_and_receive_pack_is_refused()
    {
        _server.Serve(new ServedRun("run4", _dir.Path, _dir.Combine("results4")));
        using var agent = FleetTls.Load(_dir.Combine("agent"));
        using var http = AgentWorker.CreateHttpClient(agent);
        var ct = TestContext.Current.CancellationToken;

        var own = await http.PutAsync($"https://127.0.0.1:{_port}/runs/run4/results/agent1/a.trx", new StringContent("<TestRun/>"), ct);
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        Assert.Equal("<TestRun/>", File.ReadAllText(_dir.Combine("results4", "agent1", "a.trx")));

        var other = await http.PutAsync($"https://127.0.0.1:{_port}/runs/run4/results/agent2/a.trx", new StringContent("x"), ct);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        var traversal = await http.PutAsync($"https://127.0.0.1:{_port}/runs/run4/results/agent1/..%2Fx.trx", new StringContent("x"), ct);
        Assert.NotEqual(HttpStatusCode.NoContent, traversal.StatusCode);
        var push = await http.GetAsync($"https://127.0.0.1:{_port}/git/run4/info/refs?service=git-receive-pack", ct);
        Assert.Equal(HttpStatusCode.Forbidden, push.StatusCode);
        var unknown = await http.GetAsync($"https://127.0.0.1:{_port}/git/nope/info/refs?service=git-upload-pack", ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public void A_run_left_for_an_unreachable_coordinator_is_joined_again_and_a_finished_one_never()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(now.AddSeconds(10), AgentWorker.SkipAfterRun(orphaned: true, now));
        Assert.Null(AgentWorker.SkipAfterRun(orphaned: false, now));
    }

    [Fact]
    public void The_orphan_timeout_counts_from_the_start_of_the_first_failed_call()
    {
        var called = DateTimeOffset.UtcNow;
        // A dead coordinator silo: the call fails after Orleans' 10 s response timeout.
        Assert.True(AgentWorker.OrphanedSince(called, called.AddSeconds(10), TimeSpan.FromSeconds(4)));
        Assert.False(AgentWorker.OrphanedSince(called, called.AddSeconds(10), TimeSpan.FromMinutes(3)));
    }

    [Theory]
    [InlineData(null, 180)]
    [InlineData("", 180)]
    [InlineData("x", 180)]
    [InlineData("0", 180)]
    [InlineData("4", 4)]
    public void The_orphan_timeout_can_be_lowered_for_tests_only_by_a_positive_number(string? env, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), AgentOptions.OrphanTimeoutFrom(env));

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_client_port_already_taken_is_recognized_for_a_plain_message()
    {
        // _server holds _port: a second flock test on the same machine gets Kestrel's "address already in use".
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => FleetServer.StartAsync(_client, _port, _ => { }, TestContext.Current.CancellationToken));
        Assert.True(FleetRun.IsAddressInUse(ex), ex.ToString());
        Assert.Contains("--client-port", FleetRun.ClientPortInUse(_port));
        Assert.False(FleetRun.IsAddressInUse(new IOException("disk full")));
    }
}
