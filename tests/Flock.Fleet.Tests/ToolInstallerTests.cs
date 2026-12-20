using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class ToolInstallerTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("~/.cache/ms-playwright/chromium_headless_shell-1248", "chromium-headless-shell")]
    [InlineData("~/.cache/ms-playwright/chromium_headless_shell-*", "chromium-headless-shell")]
    [InlineData("~/.cache/ms-playwright/chromium-1248", "chromium")]
    [InlineData("~/.cache/ms-playwright/firefox-1490", "firefox")]
    [InlineData("~/.cache/ms-playwright/ffmpeg-1011", "ffmpeg")]
    [InlineData("ffmpeg", null)]
    [InlineData("~/.cache/other/chromium-1", null)]
    public void Playwright_cache_requirements_name_the_browser_to_install(string requirement, string? browser) =>
        Assert.Equal(browser, ToolInstaller.PlaywrightBrowser(requirement));

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task The_cli_from_the_build_output_installs_the_browser_and_the_rest_stays_missing()
    {
        if (OperatingSystem.IsWindows())
            return;
        var home = _dir.Combine("home");
        Directory.CreateDirectory(home);
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        var pw = _dir.Combine("wt", "src", "T.Tests", "bin", "Release", "net10.0", ".playwright");
        Directory.CreateDirectory(Path.Combine(pw, "package"));
        Directory.CreateDirectory(Path.Combine(pw, "node", arch));
        File.WriteAllText(Path.Combine(pw, "package", "cli.js"), "");
        // A stand-in for node + cli.js: "install <browser>" creates the browser's cache directory, as Playwright does.
        var node = Path.Combine(pw, "node", arch, "node");
        File.WriteAllText(node, $"#!/bin/sh\n[ \"$2\" = install ] && mkdir -p \"{home}/.cache/ms-playwright/$(echo $3 | tr - _)-1248\"\n");
        File.SetUnixFileMode(node, (UnixFileMode)0b111_101_101);

        var tools = new ToolCheck(() => "/nonexistent", home);
        string[] missing = ["~/.cache/ms-playwright/chromium_headless_shell-1248", "no-such-tool-xyz"];
        Assert.Equal(missing.Order(StringComparer.Ordinal), tools.Missing(missing));
        var r = await ToolInstaller.InstallAsync(_dir.Combine("wt"), missing, tools, TestContext.Current.CancellationToken);
        Assert.Equal(["~/.cache/ms-playwright/chromium_headless_shell-1248"], r.Installed);
        Assert.Equal(["no-such-tool-xyz"], r.StillMissing);
        Assert.Contains(r.Notes, n => n.StartsWith("no-such-tool-xyz: needs installing by hand", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_playwright_build_it_says_so()
    {
        var tools = new ToolCheck(() => "/nonexistent", _dir.Path);
        var r = await ToolInstaller.InstallAsync(_dir.Path, ["~/.cache/ms-playwright/chromium-1"], tools, CancellationToken.None);
        Assert.Empty(r.Installed);
        Assert.Contains(r.Notes, n => n.Contains("no Playwright CLI in the build output", StringComparison.Ordinal));
    }
}
