using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class DiagnosticsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 18, 0, 0, TimeSpan.Zero);

    private static MemberInfo M(int protocol, string name, int status = MemberInfo.ActiveStatus, int ageSeconds = 10) =>
        new(protocol, name, "127.0.0.1:1@1", status, Now.AddSeconds(-ageSeconds));

    [Fact]
    public void A_membership_entry_is_read_from_orleans_json_and_the_version_field_is_skipped()
    {
        var m = FleetDiagnostics.ParseEntry(2, """
            {"SiloAddress":{"SiloAddress":"127.0.0.1:11115@156705381"},"Status":3,"SuspectTimes":[],"ProxyPort":30005,"HostName":"h",
             "SiloName":"agent-p2","StartTime":"2026-12-19T17:16:21.4661792Z","IAmAliveTime":"2026-12-19T17:17:03.7383475Z"}
            """)!;
        Assert.Equal((2, "agent-p2", "127.0.0.1:11115@156705381", 3), (m.Protocol, m.SiloName, m.Address, m.Status));
        Assert.Equal(new DateTimeOffset(2026, 12, 19, 17, 17, 3, TimeSpan.Zero), m.IAmAlive!.Value.AddTicks(-(m.IAmAlive.Value.Ticks % TimeSpan.TicksPerSecond)));
        Assert.Null(FleetDiagnostics.ParseEntry(2, "2"));
        Assert.Null(FleetDiagnostics.ParseEntry(2, "not json"));
    }

    /// <summary>A silo older than another one at its address counts as dead, so one started with the clock ahead has to be outdone.</summary>
    [Fact]
    public void The_newest_silo_at_an_address_is_found() =>
        Assert.Equal((157476737, 0), (AgentCommand.NewestGeneration(["10.0.0.1:11311@157476295", "10.0.0.1:11311@157476737", "10.0.0.2:11311@157999999", "10.0.0.1:1131@157999999", "?"], "10.0.0.1:11311"),
            AgentCommand.NewestGeneration([], "10.0.0.1:11311")));

    [Fact]
    public void No_explanation_is_needed_while_an_agent_of_this_protocol_is_live()
    {
        Assert.Null(FleetDiagnostics.Explain([M(2, "desktop")], 2, Now));
    }

    [Fact]
    public void Agents_of_other_protocols_are_named()
    {
        var why = FleetDiagnostics.Explain([M(1, "desktop"), M(1, "server"), M(3, "laptop"), M(2, "old", ageSeconds: 600)], 2, Now)!;
        Assert.Contains("protocol 1: desktop, server", why);
        Assert.Contains("protocol 3: laptop", why);
        Assert.Contains("update flock there", why);
    }

    [Fact]
    public void A_dead_or_silent_agent_is_reported_as_last_seen()
    {
        var why = FleetDiagnostics.Explain([M(2, "desktop", status: 6, ageSeconds: 3600)], 2, Now)!;
        Assert.Contains("last one seen was desktop", why);
        Assert.Contains("ever joined", FleetDiagnostics.Explain([], 2, Now));
    }

    [Theory]
    [InlineData("It was not possible to connect to the redis server(s). AuthenticationFailure on 127.0.0.1:6390", "certificate")]
    [InlineData("It was not possible to connect to the redis server(s). UnableToConnect on 127.0.0.1:6399", "unreachable")]
    public void Store_errors_are_told_apart(string message, string expected) =>
        Assert.Contains(expected, FleetDiagnostics.ClassifyStoreError(message));

    [Fact]
    public void Only_a_rejected_certificate_counts_as_permanent()
    {
        Assert.True(new FleetDiagnostics.Report(FleetDiagnostics.ClassifyStoreError("AuthenticationFailure"), []).Rejected);
        Assert.False(new FleetDiagnostics.Report(FleetDiagnostics.ClassifyStoreError("UnableToConnect"), []).Rejected);
        Assert.Contains("firewall", FleetDiagnostics.ClassifyStoreError("UnableToConnect"));
    }
}
