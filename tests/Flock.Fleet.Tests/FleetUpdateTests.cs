using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class FleetUpdateTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static MachineView View(string name, string? build, bool online = true, int busy = 0, string[]? runs = null) =>
        new(new MachineStatus(name, "s", "v", FleetProtocol.Version, 4, 0, 1, 1, 1, busy, false, null, [], runs ?? [], DateTimeOffset.UtcNow, Build: build), online);

    [Fact]
    public void Machines_busy_with_a_run_are_not_restarted_for_an_update()
    {
        Assert.Equal(["coordinating", "running"], FleetUpdate.Busy([View("idle", "x"), View("running", "x", busy: 1), View("coordinating", "x", runs: ["r1"]),
            View("off", "x", online: false, busy: 1)]).Order());
    }

    [Fact]
    public void Online_agents_on_another_build_or_protocol_are_stale()
    {
        var now = DateTimeOffset.UtcNow;
        var stale = FleetUpdate.Stale(
            [View("same", FleetProtocol.FlockBuild), View("other", "000000000000"), View("off", "000000000000", online: false), View("old-agent", null)],
            [new MemberInfo(FleetProtocol.Version - 1, "p-old", "a", MemberInfo.ActiveStatus, now),
             new MemberInfo(FleetProtocol.Version - 1, "p-dead", "a", MemberInfo.ActiveStatus, now - TimeSpan.FromMinutes(5))],
            now);
        // An agent from before builds were reported (null) is another build too.
        Assert.Equal(["old-agent", "other", "p-old"], stale);
    }

    [Fact]
    public void The_fleet_page_marks_machines_on_another_build()
    {
        var rows = OrleansFleetSource.Snapshot("home-p3", "s:6390", [View("same", FleetProtocol.FlockBuild), View("other", "000000000000"), View("unknown", null)],
            [], DateTimeOffset.UtcNow).Machines;
        Assert.Equal([false, true, false], rows.Select(r => r.OtherBuild));
    }

    [Fact]
    public void The_registry_keeps_one_entry_per_name_and_a_repo_once_given()
    {
        var fleetFile = _dir.Combine("fleet.json");
        Assert.Empty(MachineRegistry.Load(fleetFile));
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "stefan@10.0.0.2", ["10.0.0.2"], "/repos/next"));
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("server", "stefan@server"));
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "ssh://stefan@10.0.0.2:22"));
        var all = MachineRegistry.Load(fleetFile);
        Assert.Equal(["desktop", "server"], all.Select(m => m.Name));
        Assert.Equal(("ssh://stefan@10.0.0.2:22", "/repos/next", "10.0.0.2"), (all[0].Ssh, all[0].Repo, all[0].Sans!.Single()));
        Assert.Equal(_dir.Combine("machines.json"), MachineRegistry.PathFor(fleetFile));
    }

    [Fact]
    public async Task Update_without_a_registry_says_how_machines_get_there()
    {
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await FleetUpdate.CommandAsync(_dir.Combine("fleet.json"), [], null, 5, stdout, stderr, CancellationToken.None);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("add-machine records each machine", stderr.ToString());

        MachineRegistry.Upsert(_dir.Combine("fleet.json"), new RegisteredMachine("server", "u@s"));
        stderr.GetStringBuilder().Clear();
        code = await FleetUpdate.CommandAsync(_dir.Combine("fleet.json"), ["desktop"], null, 5, stdout, stderr, CancellationToken.None);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("desktop (known: server)", stderr.ToString());
    }

    [Fact]
    public void A_machine_on_another_protocol_counts_as_online_when_it_can_be_updated_from_here()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new MemberInfo(FleetProtocol.Version - 1, "old", "a", MemberInfo.ActiveStatus, now);
        var gone = new MemberInfo(FleetProtocol.Version, "gone", "a", MemberInfo.ActiveStatus, now - TimeSpan.FromMinutes(5));
        HashSet<string> mine = ["old", "gone"];
        Assert.Equal("old online on another flock protocol; updating them first", ModeSelection.Online([old, gone], mine, now));
        Assert.Null(ModeSelection.Online([old, gone], new HashSet<string>(), now));
        Assert.Equal("new online", ModeSelection.Online([old, gone, new MemberInfo(FleetProtocol.Version, "new", "b", MemberInfo.ActiveStatus, now)], mine, now));
    }
}
