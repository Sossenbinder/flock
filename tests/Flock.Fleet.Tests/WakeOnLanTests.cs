using System.Net;
using System.Net.Sockets;
using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class WakeOnLanTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void The_magic_packet_is_six_ff_then_the_mac_sixteen_times()
    {
        var mac = WakeOnLan.ParseMac("AA:bb:cc:01:02:03")!;
        var p = WakeOnLan.Packet(mac);
        Assert.Equal(102, p.Length);
        Assert.All(p[..6], b => Assert.Equal(0xFF, b));
        for (var i = 0; i < 16; i++)
            Assert.Equal(mac, p[(6 + i * 6)..(12 + i * 6)]);
        Assert.Null(WakeOnLan.ParseMac("00:00:00:00:00:00"));
        Assert.Null(WakeOnLan.ParseMac("aa:bb:cc"));
        Assert.Null(WakeOnLan.ParseMac("zz:bb:cc:01:02:03"));
        Assert.NotNull(WakeOnLan.ParseMac("aa-bb-cc-01-02-03"));
    }

    [Theory]
    [InlineData("192.168.178.71/24", "192.168.178.255")]
    [InlineData("10.1.2.3/8", "10.255.255.255")]
    [InlineData("172.16.5.4/20", "172.16.15.255")]
    [InlineData("10.0.0.1/32", "10.0.0.1")]
    [InlineData("fd00::1/64", null)]
    [InlineData("garbage", null)]
    [InlineData(null, null)]
    public void The_broadcast_address_comes_from_the_network(string? cidr, string? expected) =>
        Assert.Equal(expected, WakeOnLan.Broadcast(cidr));

    [Fact]
    public void Add_machine_records_the_mac_and_network_and_a_later_entry_without_them_keeps_them()
    {
        var probe = MachineProbe.Parse("user=dev\nmac=AA:BB:CC:01:02:03\nnet4=192.168.178.71/24\n");
        Assert.Equal(("aa:bb:cc:01:02:03", "192.168.178.71/24"), (probe.Mac, probe.Net4));
        Assert.Null(MachineProbe.Parse("user=dev\nmac=nonsense\n").Mac);
        var fleetFile = _dir.Combine("fleet.json");
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "u@d", Mac: probe.Mac, Broadcast: WakeOnLan.Broadcast(probe.Net4)));
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "u@d"));
        var m = Assert.Single(MachineRegistry.Load(fleetFile));
        Assert.Equal(("aa:bb:cc:01:02:03", "192.168.178.255"), (m.Mac, m.Broadcast));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Wake_sends_the_packet_to_the_recorded_network()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var fleetFile = _dir.Combine("fleet.json");
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("desktop", "u@d", Mac: "aa:bb:cc:01:02:03", Broadcast: "127.0.0.1"));
        MachineRegistry.Upsert(fleetFile, new RegisteredMachine("server", "u@s"));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        Assert.Equal(ExitCodes.Passed, await WakeOnLan.CommandAsync(fleetFile, [], port, stdout, stderr, CancellationToken.None));
        var got = await listener.ReceiveAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(WakeOnLan.Packet(WakeOnLan.ParseMac("aa:bb:cc:01:02:03")!), got.Buffer);
        Assert.Contains("desktop: wake packet sent", stdout.ToString());
        // Named, but without a MAC: says how to get one.
        Assert.Equal(ExitCodes.Usage, await WakeOnLan.CommandAsync(fleetFile, ["server"], port, stdout, stderr, CancellationToken.None));
        Assert.Contains("flock fleet update server --force", stderr.ToString());
    }
}
