using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class AddMachineTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("stefan@192.168.178.71", "192.168.178.71")]
    [InlineData("desktop", "desktop")]
    [InlineData("ssh://dev@127.0.0.1:2222", "127.0.0.1")]
    [InlineData("ssh://dev@[fe80::1]:2222", "fe80::1")]
    public void The_ssh_host_is_the_default_advertise_address(string ssh, string host) =>
        Assert.Equal(host, AddMachine.SshHost(ssh));

    [Fact]
    public void The_probe_is_read_from_key_value_lines()
    {
        var p = MachineProbe.Parse("user=stefan\nusersystemd=yes\nlinger=no\nfirewall=firewalld\nflockhash=abc\nnoise\n");
        Assert.Equal("stefan", p.User);
        Assert.True(p.UserSystemd);
        Assert.False(p.Linger);
        Assert.Equal("firewalld", p.Firewall);
        Assert.Equal("abc", p.FlockHash);
        Assert.Null(p.NodeCert);
    }

    [Fact]
    public void Root_steps_are_printed_for_linger_and_the_firewall_and_nothing_else()
    {
        var o = new AddMachineOptions("desktop", "s@d", [], SiloPort: 11111, GatewayPort: 30000);
        var steps = AddMachine.RootStepsFor(new MachineProbe("stefan", true, false, "firewalld", null, null, null), o);
        Assert.Contains(steps, s => s.Command == "sudo loginctl enable-linger stefan");
        Assert.Contains(steps, s => s.Command.Contains("--add-port=11111/tcp --add-port=30000/tcp"));
        Assert.Empty(AddMachine.RootStepsFor(new MachineProbe("stefan", true, true, null, null, null, null), o));
        Assert.Contains(AddMachine.RootStepsFor(new MachineProbe("u", true, true, "ufw", null, null, null), o),
            s => s.Command == "sudo ufw allow 11111,30000/tcp");
    }

    [Fact]
    public void The_client_port_is_opened_on_this_machine_when_a_firewall_is_active()
    {
        Assert.Equal("sudo ufw allow 7480/tcp", Assert.Single(AddMachine.ClientRootSteps("ufw", 7480)).Command);
        Assert.Contains("--add-port=7480/tcp", Assert.Single(AddMachine.ClientRootSteps("firewalld", 7480)).Command);
        Assert.Empty(AddMachine.ClientRootSteps(null, 7480));
    }

    [Fact]
    public void A_certificate_is_kept_only_when_it_is_from_this_ca_for_this_name_and_has_every_address()
    {
        FleetCerts.CreateCa(_dir.Combine("ca"), "t");
        FleetCerts.CreateCa(_dir.Combine("other"), "o");
        FleetCerts.Issue(_dir.Combine("ca"), _dir.Combine("d"), "desktop", ["192.168.178.71"]);
        FleetCerts.Issue(_dir.Combine("other"), _dir.Combine("x"), "desktop", ["192.168.178.71"]);
        using var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(_dir.Combine("ca", "ca.crt"));
        var pem = File.ReadAllText(_dir.Combine("d", "node.crt"));
        Assert.True(AddMachine.CertificateFits(pem, ca, "desktop", ["192.168.178.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "laptop", ["192.168.178.71"]));
        Assert.False(AddMachine.CertificateFits(pem, ca, "desktop", ["192.168.178.99"]));
        Assert.False(AddMachine.CertificateFits(File.ReadAllText(_dir.Combine("x", "node.crt")), ca, "desktop", []));
        Assert.False(AddMachine.CertificateFits("not a certificate", ca, "desktop", []));
    }

    [Fact]
    public void The_machines_fleet_json_takes_cluster_and_store_from_this_one()
    {
        var local = new FleetConfig("home", "192.168.178.91:6390", "/x", "192.168.178.91", ClientPort: 7480);
        var json = AddMachine.RemoteFleetJson(local, new AddMachineOptions("desktop", "s@d", [], Slots: 2, Transient: true), "192.168.178.71",
            "/home/s/.dotnet/dotnet");
        var path = _dir.Combine("fleet.json");
        File.WriteAllText(path, json);
        var cfg = FleetConfig.Load(path);
        Assert.Equal(("home", "192.168.178.91:6390", "192.168.178.71", "desktop", 2), (cfg.ClusterId, cfg.Redis, cfg.Advertise, cfg.Name, cfg.Slots));
        Assert.Equal("/home/s/.dotnet/dotnet", cfg.Dotnet);
        Assert.EndsWith(Path.Combine(".config", "flock", "fleet"), cfg.TlsDir);
    }
}
