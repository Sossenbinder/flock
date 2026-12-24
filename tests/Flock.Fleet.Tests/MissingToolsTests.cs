using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class MissingToolsTests
{
    [Fact]
    public void Commands_are_the_owners_to_install_and_browsers_the_agents()
    {
        var m = MissingTools.Of(["ffmpeg", "~/.cache/ms-playwright/chromium_headless_shell-1248", "/opt/licence.key"]);
        Assert.Equal(["ffmpeg", "/opt/licence.key"], m.OwnersPart);
        Assert.Equal(["~/.cache/ms-playwright/chromium_headless_shell-1248"], m.Browsers);
        Assert.Equal(("the tests need ffmpeg (the package may be named differently)", "sudo apt-get update && sudo apt-get install -y ffmpeg"), (Assert.Single(m.InstallSteps("apt-get")).Reason, Assert.Single(m.InstallSteps("apt-get")).Command));
        Assert.Empty(MissingTools.Of(["~/.cache/ms-playwright/chromium-1"]).InstallSteps("apt-get"));
        // Without a package manager it is advice, never part of the one line to paste.
        Assert.Null(AddMachine.RootOneLiner("dev@d", [.. m.InstallSteps(null)]));
    }

    [Fact]
    public void The_libraries_chromium_lacks_are_named_with_the_packages_that_have_them()
    {
        var m = MissingTools.Of(["~/.cache/ms-playwright/chromium_headless_shell-1248", "ffmpeg", "lib:libnss3.so", "lib:libnssutil3.so", "lib:libasound.so.2", "t64:"]);
        Assert.Equal(["ffmpeg", "Chromium's libraries (libnss3.so, libnssutil3.so, libasound.so.2)"], m.OwnersPart);
        // The certain step first: the one line stops at the first failure.
        Assert.Equal(["sudo apt-get update && sudo apt-get install -y libnss3 libasound2t64", "sudo apt-get update && sudo apt-get install -y ffmpeg"], m.InstallSteps("apt-get").Select(s => s.Command));
        string? Step(string? pm, params string[] libs) => BrowserLibraries.InstallStep(libs, pm, t64: false)?.Command;
        Assert.EndsWith("-y libasound2", Step("apt-get", "libasound.so.2"));
        Assert.EndsWith(" nss mesa", Step("pacman", "libnss3.so", "libgbm.so.1"));
        Assert.Equal("sudo dnf install -y 'libnss3.so()(64bit)'", Step("dnf", "libnss3.so"));
        Assert.StartsWith("#", Step("apt-get", "libnss3.so", "libnew.so.9"));
        Assert.StartsWith("#", Step("apk", "libnss3.so"));
        Assert.Null(Step("apt-get"));
        Assert.All(BrowserLibraries.HeadlessShell, l => Assert.StartsWith("sudo", Step("apt-get", l)));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_browser_that_cannot_start_counts_as_missing_until_its_libraries_are_there()
    {
        var home = Directory.CreateTempSubdirectory("flock-browser-");
        try
        {
            const string browser = "~/.cache/ms-playwright/chromium_headless_shell-1248";
            var folder = Directory.CreateDirectory(Path.Combine(home.FullName, ".cache/ms-playwright/chromium_headless_shell-1248/chrome-headless-shell-linux64"));
            File.WriteAllText(Path.Combine(folder.FullName, "chrome-headless-shell"), "");
            var ldd = "\tlibnspr4.so => not found\n\tlibc.so.6 => /usr/lib/libc.so.6 (0x1)\n\tlibnspr4.so => not found\n";
            var tools = new ToolCheck(() => "", home.FullName, _ => ldd);
            Assert.Equal([browser], tools.Missing([browser]));
            Assert.Equal(["libnspr4.so"], tools.MissingLibraries(browser));

            var r = await ToolInstaller.InstallAsync(home.FullName, [browser], tools, TestContext.Current.CancellationToken);
            Assert.Equal([browser], r.StillMissing);
            Assert.Contains("cannot start without libnspr4.so", Assert.Single(r.Notes));

            ldd = "";
            tools.Forget([browser]);
            Assert.Empty(tools.Missing([browser]));
        }
        finally { home.Delete(recursive: true); }
    }
}
