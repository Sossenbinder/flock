using CliWrap;
using CliWrap.Buffered;

namespace Flock.Fleet;

/// <summary>
/// What an agent installs by itself, without root, when a run requires a tool it lacks. Today that is Playwright's
/// browsers (a requirement under <c>~/.cache/ms-playwright/</c>): after the build, the Playwright CLI the repository's
/// own build output carries (<c>.playwright/package/cli.js</c> with its bundled node) installs exactly the browser build
/// that repository's Playwright wants, into the user's cache. Anything else (a system package such as ffmpeg) needs
/// root and stays missing; <c>flock fleet doctor</c> prints the command.
/// </summary>
public static class ToolInstaller
{
    public sealed record Result(IReadOnlyList<string> Installed, IReadOnlyList<string> StillMissing, IReadOnlyList<string> Notes);

    // Longer prefixes first: chromium_headless_shell-1248 is not chromium.
    private static readonly (string Prefix, string Browser)[] Browsers =
    [
        ("chromium_headless_shell", "chromium-headless-shell"), ("chromium", "chromium"), ("firefox", "firefox"),
        ("webkit", "webkit"), ("ffmpeg", "ffmpeg"),
    ];

    /// <summary>The browser Playwright's CLI installs for a requirement in its cache, or null when it is not one.</summary>
    public static string? PlaywrightBrowser(string requirement)
    {
        if (!requirement.Contains("ms-playwright/", StringComparison.Ordinal))
            return null;
        var last = requirement.TrimEnd('/').Split('/')[^1];
        foreach (var (prefix, browser) in Browsers)
            if (last.StartsWith(prefix + "-", StringComparison.Ordinal) || last.StartsWith(prefix + "*", StringComparison.Ordinal) || last == prefix)
                return browser;
        return null;
    }

    /// <summary>Playwright CLIs in a built worktree: <c>…/bin/&lt;config&gt;/&lt;tfm&gt;/.playwright</c> with its node.</summary>
    public static IEnumerable<(string Node, string Cli)> PlaywrightClis(string worktree)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true, AttributesToSkip = 0 };
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(worktree, ".playwright", options).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "linux-arm64" : "linux-x64";
        foreach (var d in dirs.Where(d => d.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var cli = Path.Combine(d, "package", "cli.js");
            var node = Path.Combine(d, "node", arch, "node");
            if (File.Exists(cli) && File.Exists(node))
                yield return (node, cli);
        }
    }

    /// <summary>The version in the CLI's package.json (one per Playwright release), or null.</summary>
    public static string? PlaywrightVersion(string cli)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(cli)!, "package.json")));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Installs what it can of <paramref name="missing"/>, then checks again with <paramref name="tools"/>.</summary>
    public static async Task<Result> InstallAsync(string worktree, IReadOnlyList<string> missing, ToolCheck tools, CancellationToken ct,
        IReadOnlyDictionary<string, string?>? env = null)
    {
        var notes = new List<string>();
        // One that is here and lacks system libraries is not installed again: that needs root.
        var browsers = missing.Select(r => (Requirement: r, Browser: PlaywrightBrowser(r))).Where(x => x.Browser is not null && tools.MissingLibraries(x.Requirement).Count == 0).ToList();
        if (browsers.Count > 0)
        {
            // Every CLI found: test projects on different Playwright versions want different browser builds.
            var clis = PlaywrightClis(worktree).DistinctBy(c => PlaywrightVersion(c.Cli) ?? c.Cli).ToList();
            if (clis.Count == 0)
                notes.Add($"{string.Join(", ", browsers.Select(b => b.Requirement))}: no Playwright CLI in the build output to install it with");
            foreach (var cli in clis)
                foreach (var name in browsers.Select(b => b.Browser!).Distinct(StringComparer.Ordinal))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(10));
                    var cmd = Cli.Wrap(cli.Node).WithArguments([cli.Cli, "install", name]).WithValidation(CommandResultValidation.None);
                    if (env is not null)
                        cmd = cmd.WithEnvironmentVariables(env);
                    try
                    {
                        var r = await cmd.ExecuteBufferedAsync(timeout.Token);
                        if (r.ExitCode != 0)
                            notes.Add($"playwright install {name} failed: {(r.StandardError + r.StandardOutput).Trim().Split('\n').LastOrDefault()}");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        notes.Add($"playwright install {name} failed: {(ex is OperationCanceledException ? "no result in 10 minutes" : ex.Message)}");
                    }
                }
        }
        tools.Forget(missing);
        var still = tools.Missing(missing);
        var installed = missing.Except(still, StringComparer.Ordinal).ToList();
        foreach (var r in still)
            if (PlaywrightBrowser(r) is null)
                notes.Add($"{r}: needs installing by hand (root; flock fleet doctor prints the command)");
            else if (tools.MissingLibraries(r) is { Count: > 0 } libraries)
                notes.Add($"{r}: cannot start without {string.Join(", ", libraries)} (root; flock fleet doctor prints the command)");
        return new Result(installed, still, notes);
    }
}
