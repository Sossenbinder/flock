namespace Flock.Fleet;

/// <summary>The tools a repository's shards require that a machine lacks, as <c>add-machine</c> and <c>doctor</c> tell the owner.</summary>
/// <param name="Commands">Commands (<c>ffmpeg</c>): installing one needs root.</param>
/// <param name="Browsers">Playwright browsers: the agent gets them by itself (<see cref="ToolInstaller"/>).</param>
/// <param name="Paths">Any other path: only the repository knows where it comes from.</param>
/// <param name="Libraries">System libraries a required Chromium loads (<see cref="BrowserLibraries"/>): need root.</param>
/// <param name="T64">Its Debian or Ubuntu names packages with 64-bit times.</param>
public sealed record MissingTools(string[] Commands, string[] Browsers, string[] Paths, string[] Libraries, bool T64 = false)
{
    /// <summary>What the owner has to see to.</summary>
    public string[] OwnersPart => [.. Commands, .. Paths, .. Libraries.Length == 0 ? [] : (string[])[$"Chromium's libraries ({string.Join(", ", Libraries)})"]];

    /// <summary>
    /// Installs the libraries, then the commands, taking each package to be named like its command: a guess that can fail, so it
    /// goes after every step that is not one (<see cref="AddMachine.RootOneLiner"/> stops at the first failure).
    /// </summary>
    public IReadOnlyList<RootStep> InstallSteps(string? packageManager)
    {
        var steps = new List<RootStep>();
        if (BrowserLibraries.InstallStep(Libraries, packageManager, T64) is { } libraries)
            steps.Add(libraries);
        if (Commands.Length > 0)
            steps.Add(new RootStep($"the tests need {string.Join(", ", Commands)} (the package may be named differently)", HostSetup.InstallCommand(packageManager, Commands)));
        return steps;
    }

    /// <summary>Reads what <see cref="Script"/> prints: a requirement, <c>lib:</c> and a library, or <c>t64</c> per line.</summary>
    public static MissingTools Of(IEnumerable<string> missing)
    {
        const string lib = "lib:";
        var lines = missing.ToList();
        var all = lines.Where(l => l != "t64:" && !l.StartsWith(lib, StringComparison.Ordinal))
            .ToLookup(t => !ToolCheck.IsPath(t) ? 0 : ToolInstaller.PlaywrightBrowser(t) is not null ? 1 : 2);
        return new MissingTools([.. all[0]], [.. all[1]], [.. all[2]],
            [.. lines.Where(l => l.StartsWith(lib, StringComparison.Ordinal)).Select(l => l[lib.Length..]).Distinct(StringComparer.Ordinal)], lines.Contains("t64:"));
    }

    public static async Task<(MissingTools? Missing, string? Problem)> FindAsync(Remote remote, IReadOnlyList<string> required, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(remote.NewScript().Var("REQS", string.Join('\n', required)).Var("LIBS", string.Join('\n', BrowserLibraries.HeadlessShell)).Line(Script), ct);
        return r.Ok
            ? (Of(r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), null)
            : (null, r.ErrorText.Split('\n')[0]);
    }

    /// <summary>
    /// Prints each requirement in <c>$REQS</c> (one per line, as <see cref="ToolCheck"/> reads them) that the machine lacks, and
    /// the libraries a required Chromium lacks: asked of the browser when it is there, else those in <c>$LIBS</c>.
    /// </summary>
    public const string Script = """
        libs() {
          local exe
          exe="$([ -z "$1" ] || find "$1" -maxdepth 3 -type f \( -name chrome-headless-shell -o -name headless_shell -o -name chrome \) 2>/dev/null | head -n 1)"
          if [ -n "$exe" ]; then
            ldd "$exe" 2>/dev/null | awk '/=> not found/ { print "lib:" $1 }'
          elif cache="$(/sbin/ldconfig -p 2>/dev/null)" && [ -n "$cache" ]; then
            while IFS= read -r l; do case "$cache" in *[[:space:]]"$l "*) ;; *) [ -z "$l" ] || echo "lib:$l" ;; esac; done <<< "$LIBS"
          fi
        }
        while IFS= read -r r; do
          [ -n "$r" ] || continue
          case "$r" in
            */*|'~'*) p="${r/#\~/$HOME}"; at="$(compgen -G "$p" | head -n 1)"
              [ -n "$at" ] || echo "$r"
              case "$r" in *ms-playwright/chromium*) libs "$at" ;; esac ;;
            *) command -v "$r" >/dev/null 2>&1 || echo "$r" ;;
          esac
        done <<< "$REQS"
        [ -z "$(dpkg-query -W 'lib*t64' 2>/dev/null)" ] || echo "t64:"
        """;
}
