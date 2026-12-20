using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class FleetDoctorTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_unreachable_store_and_machine_are_reported_with_their_fixes()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("tls"), "laptop", ["127.0.0.1"]);
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, $$"""{ "clusterId": "home", "redis": "127.0.0.1:1", "tlsDir": "{{_dir.Combine("tls")}}", "name": "laptop" }""");
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "ssh://nobody@127.0.0.1:1"));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await FleetDoctor.RunAsync(fleetFile, [], stdout, stderr, TestContext.Current.CancellationToken);
        var text = stdout.ToString();
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Contains("FAIL store", text);
        Assert.Contains("fix: flock fleet init --store-ssh", text);
        Assert.Contains("desktop", text);
        Assert.Contains("FAIL ssh: ssh://nobody@127.0.0.1:1", text);
        Assert.Contains("problem", text);
    }

    [Fact]
    public async Task Unknown_machines_are_a_usage_error()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "home");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("tls"), "laptop", ["127.0.0.1"]);
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, $$"""{ "clusterId": "home", "redis": "127.0.0.1:1", "tlsDir": "{{_dir.Combine("tls")}}" }""");
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        Assert.Equal(ExitCodes.Usage, await FleetDoctor.RunAsync(fleetFile, ["nope"], stdout, stderr, CancellationToken.None));
        Assert.Contains("not in", stderr.ToString());
    }
}
