using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class ReviewFixRound8Tests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Store_on_a_machine_with_a_fleet_json_but_no_CA_does_not_start_a_new_fleet()
    {
        var fleetFile = _dir.Combine("fleet.json");
        File.WriteAllText(fleetFile, """{ "clusterId": "work", "redis": "r:6390" }""");
        var (stdout, stderr) = (new StringWriter(), new StringWriter());
        var code = await AddMachine.RunAsync(new AddMachineOptions("server", "u@server", [], CaDir: _dir.Combine("ca"), FleetFile: fleetFile, Store: true),
            stdout, stderr, CancellationToken.None);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("no fleet CA", stderr.ToString());
        Assert.False(Directory.Exists(_dir.Combine("ca")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Each_playwright_version_in_the_build_output_installs_its_own_browser()
    {
        if (OperatingSystem.IsWindows())
            return;
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        var log = _dir.Combine("installs.log");
        foreach (var (project, version) in new[] { ("A", "1.50.0"), ("B", "1.56.0"), ("C", "1.56.0") })
        {
            var pw = _dir.Combine("wt", project, "bin", "Release", "net10.0", ".playwright");
            Directory.CreateDirectory(Path.Combine(pw, "package"));
            Directory.CreateDirectory(Path.Combine(pw, "node", arch));
            File.WriteAllText(Path.Combine(pw, "package", "cli.js"), "");
            File.WriteAllText(Path.Combine(pw, "package", "package.json"), $$"""{ "version": "{{version}}" }""");
            var node = Path.Combine(pw, "node", arch, "node");
            File.WriteAllText(node, $"#!/bin/sh\necho \"{version} $3\" >> \"{log}\"\n");
            File.SetUnixFileMode(node, (UnixFileMode)0b111_101_101);
        }
        var r = await ToolInstaller.InstallAsync(_dir.Combine("wt"), ["~/.cache/ms-playwright/chromium-1"], new ToolCheck(() => "/x", _dir.Path), CancellationToken.None);
        Assert.Equal(["1.50.0 chromium", "1.56.0 chromium"], File.ReadAllLines(log).Order(StringComparer.Ordinal));
        Assert.Empty(r.Installed); // the stand-in installs nothing
    }
}
