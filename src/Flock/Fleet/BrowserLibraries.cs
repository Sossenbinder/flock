using System.Diagnostics;

namespace Flock.Fleet;

/// <summary>
/// The shared libraries Playwright's Chromium loads. An agent installs the browser itself (<see cref="ToolInstaller"/>), but
/// its libraries are system packages, which a server without a desktop usually lacks: every test that starts it would fail there.
/// </summary>
public static class BrowserLibraries
{
    /// <summary>Library to package: Debian and Ubuntu, Arch. dnf and zypper find a package by the library it contains.</summary>
    private static readonly Dictionary<string, (string Apt, string Pacman)> Packages = new(StringComparer.Ordinal)
    {
        ["libnspr4.so"] = ("libnspr4", "nspr"), ["libnss3.so"] = ("libnss3", "nss"), ["libnssutil3.so"] = ("libnss3", "nss"), ["libsmime3.so"] = ("libnss3", "nss"),
        ["libglib-2.0.so.0"] = ("libglib2.0-0*", "glib2"), ["libgobject-2.0.so.0"] = ("libglib2.0-0*", "glib2"), ["libgio-2.0.so.0"] = ("libglib2.0-0*", "glib2"),
        ["libatk-1.0.so.0"] = ("libatk1.0-0*", "at-spi2-core"), ["libatk-bridge-2.0.so.0"] = ("libatk-bridge2.0-0*", "at-spi2-core"), ["libatspi.so.0"] = ("libatspi2.0-0*", "at-spi2-core"),
        ["libdbus-1.so.3"] = ("libdbus-1-3", "dbus"), ["libexpat.so.1"] = ("libexpat1", "expat"), ["libudev.so.1"] = ("libudev1", "systemd-libs"),
        ["libX11.so.6"] = ("libx11-6", "libx11"), ["libXcomposite.so.1"] = ("libxcomposite1", "libxcomposite"), ["libXdamage.so.1"] = ("libxdamage1", "libxdamage"),
        ["libXext.so.6"] = ("libxext6", "libxext"), ["libXfixes.so.3"] = ("libxfixes3", "libxfixes"), ["libXrandr.so.2"] = ("libxrandr2", "libxrandr"),
        ["libxcb.so.1"] = ("libxcb1", "libxcb"), ["libxkbcommon.so.0"] = ("libxkbcommon0", "libxkbcommon"),
        ["libgbm.so.1"] = ("libgbm1", "mesa"), ["libdrm.so.2"] = ("libdrm2", "libdrm"), ["libasound.so.2"] = ("libasound2*", "alsa-lib"),
        ["libcups.so.2"] = ("libcups2*", "libcups"), ["libpango-1.0.so.0"] = ("libpango-1.0-0", "pango"), ["libcairo.so.2"] = ("libcairo2", "cairo"),
    };

    /// <summary>What the headless shell loads: looked for before the browser itself is there to ask.</summary>
    public static readonly IReadOnlyList<string> HeadlessShell =
    [
        "libnspr4.so", "libnss3.so", "libnssutil3.so", "libglib-2.0.so.0", "libatk-1.0.so.0", "libatk-bridge-2.0.so.0", "libatspi.so.0", "libdbus-1.so.3",
        "libexpat.so.1", "libX11.so.6", "libXcomposite.so.1", "libXdamage.so.1", "libXext.so.6", "libXfixes.so.3", "libXrandr.so.2", "libxcb.so.1",
        "libxkbcommon.so.0", "libgbm.so.1", "libasound.so.2",
    ];

    /// <summary>The step that installs <paramref name="libraries"/>; null when there are none.</summary>
    /// <param name="t64">Debian 13 and Ubuntu 24.04 renamed packages with 64-bit times (<c>libasound2t64</c>).</param>
    public static RootStep? InstallStep(IReadOnlyCollection<string> libraries, string? packageManager, bool t64)
    {
        if (libraries.Count == 0)
            return null;
        var reason = $"Playwright's Chromium needs {string.Join(", ", libraries)}";
        if (packageManager is "dnf" or "zypper")
            return new RootStep(reason, HostSetup.InstallCommand(packageManager, [.. libraries.Select(l => $"'{l}()(64bit)'")]));
        var packages = libraries.Select(l => !Packages.TryGetValue(l, out var p) ? null : packageManager switch
        {
            "apt-get" => p.Apt.Replace("*", t64 ? "t64" : ""),
            "pacman" => p.Pacman,
            _ => null,
        }).Distinct(StringComparer.Ordinal).ToArray();
        return packages.Contains(null)
            ? new RootStep(reason, $"# install the packages that contain {string.Join(", ", libraries)}")
            : new RootStep(reason, HostSetup.InstallCommand(packageManager, packages!));
    }

    /// <summary>The names in <c>ldd</c>'s output that it did not find.</summary>
    public static IReadOnlyList<string> NotFound(string ldd) =>
        [.. ldd.Split('\n').Where(l => l.Contains("=> not found", StringComparison.Ordinal)).Select(l => l.Split("=>")[0].Trim()).Distinct(StringComparer.Ordinal)];

    /// <summary>The browser's program in its Playwright folder, or null (another browser, or half a folder).</summary>
    public static string? Program(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                .FirstOrDefault(f => Path.GetFileName(f) is "chrome-headless-shell" or "headless_shell" or "chrome");
        }
        catch (IOException) { return null; }
    }

    /// <summary>What <c>ldd</c> prints about a program; empty when it cannot be asked.</summary>
    public static string Ldd(string program)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ldd", [program]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (p is null)
                return "";
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (p.WaitForExit(TimeSpan.FromSeconds(10)))
                return output.GetAwaiter().GetResult();
            p.Kill();
            return "";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return ""; }
    }
}
