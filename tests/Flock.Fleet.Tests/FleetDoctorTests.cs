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

    [Fact]
    public void The_stores_and_this_machines_certificates_are_checked_too()
    {
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal("answers at s:6390; certificates valid until 2027-06-01", FleetDoctor.StoreCheck("s:6390", now.AddYears(1), new(2027, 6, 1, 0, 0, 0, TimeSpan.Zero), now).Detail);
        var ending = FleetDoctor.StoreCheck("s:6390", now.AddDays(20), now.AddYears(1), now);
        Assert.False(ending.Ok);
        Assert.Equal("answers at s:6390, but its certificate expires on 2027-01-21", ending.Detail);
        Assert.Contains("init --store-ssh", ending.Fix);
        Assert.False(FleetDoctor.StoreCheck("s:6390", null, now.AddDays(3), now).Ok);
    }

    [Fact]
    public void Installing_the_agent_changes_only_the_settings_it_is_given()
    {
        const string before = """{ "clusterId": "home", /* mine */ "slots": 1, "flockHome": "/data", }""";
        var after = System.Text.Json.JsonDocument.Parse(FleetCommand.WithSettings(before, 3, null)).RootElement;
        Assert.Equal((3, "/data"), (after.GetProperty("slots").GetInt32(), after.GetProperty("flockHome").GetString()));
        Assert.False(after.TryGetProperty("transient", out _));
        Assert.True(System.Text.Json.JsonDocument.Parse(FleetCommand.WithSettings(before, null, true)).RootElement.GetProperty("transient").GetBoolean());
    }
}
