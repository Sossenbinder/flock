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
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("m1"), "m1", ["192.0.2.10", "m1.local"]);
        FleetCerts.Issue(_dir.Combine("other"), _dir.Combine("x"), "x", []);

        using var tls = FleetTls.Load(_dir.Combine("m1"));
        Assert.Equal("m1", tls.Name);
        Assert.True(FleetCerts.Validate(tls.Node, tls.Ca));

        using var foreign = FleetTls.Load(_dir.Combine("x"));
        Assert.False(FleetCerts.Validate(foreign.Node, tls.Ca, out var error));
        Assert.NotNull(error);

        var san = tls.Node.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains(IPAddress.Parse("192.0.2.10"), san.EnumerateIPAddresses());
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
        Assert.Contains("OOMPolicy=continue", unit);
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

/// <summary>When an agent leaves a run whose coordinator stays unreachable, and when it joins it again.</summary>
public sealed class OrphanTests
{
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
}
