using CliWrap;
using System.Text.Json;
using CliWrap.Buffered;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// What a host needs to build and run a repo's tests: the SDK its global.json asks for (or, without one, an SDK new
/// enough for its test projects) and the shared runtimes of the test projects' target frameworks.
/// </summary>
/// <param name="SdkVersion">global.json <c>sdk.version</c>, or null when there is no global.json version.</param>
/// <param name="RollForward">global.json <c>sdk.rollForward</c> (default <c>patch</c> with a version).</param>
/// <param name="MinSdkMajor">Without a global.json version: the lowest SDK major that builds every test project.</param>
/// <param name="RuntimeMajors">Major versions of the test projects' <c>netX.Y</c> target frameworks.</param>
public sealed record SetupRequirements(
    string? SdkVersion,
    string RollForward,
    int? MinSdkMajor,
    IReadOnlyList<int> RuntimeMajors,
    IReadOnlyList<string> Sources)
{
    public const string DefaultRollForward = "patch";

    /// <summary>False when nothing in the repository says that its tests start containers.</summary>
    public bool Docker { get; init; } = true;

    public string DescribeSdk() =>
        SdkVersion is { } v ? $"SDK {v} (global.json, rollForward {RollForward})"
        : MinSdkMajor is { } m ? $"SDK {m}.0 or newer (no global.json; newest test target framework)"
        : "any SDK (no global.json, no test projects)";
}

/// <summary>One dotnet installation on a host, as <c>--list-sdks</c> and <c>--list-runtimes</c> report it.</summary>
public sealed record DotnetInstall(string Path, IReadOnlyList<string> Sdks, IReadOnlyList<(string Name, string Version)> Runtimes, string? Broken);

/// <summary>What the read-only inventory script found on a host.</summary>
public sealed record HostInventory(
    string User,
    string? PackageManager,
    string? Git,
    IReadOnlyList<string> MissingTools,
    bool CanFetch,
    string Docker,
    DotnetInstall? Current,
    DotnetInstall? Home,
    string HomeDir);

/// <summary>One dotnet-install.sh invocation: its arguments (without the install dir) and what it installs.</summary>
public sealed record InstallStep(IReadOnlyList<string> Arguments, string Label);

/// <summary>A command the user has to run, and why. <paramref name="Where"/> null: as root on the host itself.</summary>
public sealed record RootStep(string Reason, string Command, string? Where = null);

public sealed record HostSetupReport(
    string Host,
    string Result,
    IReadOnlyList<string> Done,
    IReadOnlyList<string> Notes,
    IReadOnlyList<RootStep> RootCommands);

/// <summary>
/// <c>flock hosts setup</c>: makes each host able to run the repo's tests without root. Over SSH it installs the
/// .NET SDK from global.json and the test projects' runtimes into <c>~/.dotnet</c> with dotnet-install.sh, checks git,
/// util-linux and docker, and prints what needs root (sshd, firewall, packages, the docker group) as commands.
/// Running it again installs nothing new.
/// </summary>
public static partial class HostSetup
{
    public const string InstallDir = "~/.dotnet";
    public const string DotnetInstallUrl = "https://dot.net/v1/dotnet-install.sh";
    private static readonly string[] SharedFrameworks = ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"];

    public static async Task<int> RunAsync(string? hostsFile, IReadOnlyList<string>? hostNames, string? planPath,
        TextWriter stdout, TextWriter log, CancellationToken ct, string? localFlockHome = null,
        string? installScriptSource = null, string? installDir = null)
    {
        IReadOnlyList<HostConfig> all, hosts;
        TestPlan? plan = null;
        try
        {
            all = Hosts.Load(hostsFile);
            hosts = Hosts.Select(all, hostNames);
            if (planPath is not null)
                plan = PlanParser.Load(planPath);
        }
        catch (Exception ex) when (ex is HostsConfigException or PlanException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }

        string repoRoot;
        try { repoRoot = await Git.TopLevelAsync(Environment.CurrentDirectory, ct); }
        catch (GitException)
        {
            log.WriteLine("flock: not inside a git repository (setup reads the repo's global.json and the plan's projects)");
            return ExitCodes.Usage;
        }

        if (plan is null)
        {
            // The plan flock test would make here: its test projects decide the runtimes too.
            try
            {
                var head = (await Snapshot.CreateAsync(repoRoot, ct)).Commit;
                plan = (await AutoPlan.CreateAsync(repoRoot, head, m => stdout.WriteLine(m), ct)).Plan;
            }
            catch (Exception ex) when (ex is PlanException or GitException)
            {
                stdout.WriteLine($"no test projects to read runtimes from ({ex.Message})");
            }
        }
        var clientDotnet = all.FirstOrDefault(h => h.IsLocal)?.Dotnet;
        var req = await DiscoverAsync(repoRoot, plan, clientDotnet, ct);
        stdout.WriteLine($"needs: {req.DescribeSdk()}" +
                         (req.RuntimeMajors.Count > 0 ? $"; runtimes {string.Join(", ", req.RuntimeMajors.Select(m => $"{m}.0"))} (test projects)" : "") +
                         (plan is null ? "; no test projects found, so no runtimes of theirs" : ""));
        foreach (var s in req.Sources)
            stdout.WriteLine($"  {s}");
        stdout.WriteLine();

        var reports = await Task.WhenAll(hosts.Select(h =>
            SetUpAsync(new Remote(h, h.IsLocal ? localFlockHome : null), req, ct, installScriptSource, installDir ?? InstallDir)));

        foreach (var r in reports)
        {
            foreach (var d in r.Done)
                stdout.WriteLine($"{r.Host}: {d}");
            foreach (var n in r.Notes)
                stdout.WriteLine($"{r.Host}: {n}");
            foreach (var where in r.RootCommands.GroupBy(c => c.Where))
            {
                stdout.WriteLine($"{r.Host}: run {where.Key ?? $"on {r.Host} (needs root)"}:");
                foreach (var group in where.GroupBy(c => c.Reason))
                {
                    stdout.WriteLine($"    # {group.Key}");
                    foreach (var c in group)
                        stdout.WriteLine($"    {c.Command}");
                }
            }
            stdout.WriteLine();
        }

        Results.WriteTable(stdout, ["MACHINE", "RESULT"], reports.Select(r => new[] { r.Host, r.Result }).ToList());
        return ct.IsCancellationRequested ? ExitCodes.Cancelled
            : reports.All(r => r.Result == "ready") ? ExitCodes.Passed : ExitCodes.Failed;
    }

    // ------------------------------------------------------------------ requirements (client side)

    public static async Task<SetupRequirements> DiscoverAsync(string repoRoot, TestPlan? plan, string? clientDotnet, CancellationToken ct)
    {
        var sources = new List<string>();
        string? version = null;
        var rollForward = SetupRequirements.DefaultRollForward;
        var globalJson = Path.Combine(repoRoot, "global.json");
        if (File.Exists(globalJson))
        {
            (version, var rf) = ParseGlobalJson(await File.ReadAllTextAsync(globalJson, ct));
            if (version is not null)
                rollForward = rf ?? SetupRequirements.DefaultRollForward;
            sources.Add(version is null ? "global.json: no sdk.version" : $"global.json: sdk {version}, rollForward {rollForward}");
        }

        var majors = new SortedSet<int>();
        foreach (var project in plan?.Shards.Select(s => s.Project).Distinct(StringComparer.Ordinal) ?? [])
        {
            var (tfms, how) = await TargetFrameworksAsync(repoRoot, project, clientDotnet, ct);
            sources.Add($"{project}: {(tfms.Count == 0 ? "no target framework found" : string.Join(";", tfms))} ({how})");
            foreach (var tfm in tfms)
                if (NetTfm().Match(tfm) is { Success: true } m)
                    majors.Add(int.Parse(m.Groups[1].Value));
        }

        return new SetupRequirements(version, rollForward, version is null && majors.Count > 0 ? majors.Max : null, majors.ToList(), sources)
        {
            Docker = plan is null || plan.Environment is not null || plan.Shards.Any(s => s.Requires?.Contains("docker") == true) || await StartsContainersAsync(repoRoot, ct),
        };
    }

    /// <summary>Whether a project file mentions Testcontainers, Aspire or Docker; true when that cannot be told.</summary>
    private static async Task<bool> StartsContainersAsync(string repoRoot, CancellationToken ct)
    {
        var r = await Cli.Wrap("git").WithWorkingDirectory(repoRoot).WithValidation(CommandResultValidation.None)
            .WithArguments(["grep", "--untracked", "-qiE", "Testcontainers|Aspire\\.|Docker", "--", "*.csproj", "*.fsproj", "*.vbproj", "*.props", "*.targets"]).ExecuteAsync(ct);
        return r.ExitCode != 1;
    }

    public static (string? Version, string? RollForward) ParseGlobalJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (!doc.RootElement.TryGetProperty("sdk", out var sdk) || sdk.ValueKind != JsonValueKind.Object)
                return (null, null);
            string? Str(string name) => sdk.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Str("version"), Str("rollForward"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// The project's target frameworks: evaluated by MSBuild on this machine when that works (it follows imports and
    /// properties), otherwise read from the project file and the Directory.Build.props files above it.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Tfms, string How)> TargetFrameworksAsync(string repoRoot, string project,
        string? clientDotnet, CancellationToken ct)
    {
        var dotnet = clientDotnet is null ? "dotnet"
            : clientDotnet.StartsWith("~/") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), clientDotnet[2..])
            : clientDotnet;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var r = await CliWrap.Cli.Wrap(dotnet)
                .WithArguments(["msbuild", project, "-getProperty:TargetFramework", "-getProperty:TargetFrameworks", "-nologo"])
                .WithWorkingDirectory(repoRoot)
                .WithEnvironmentVariables(e => e.Set("DOTNET_CLI_TELEMETRY_OPTOUT", "1").Set("DOTNET_NOLOGO", "1"))
                .WithValidation(CliWrap.CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            if (r.ExitCode == 0 && ParseEvaluated(r.StandardOutput) is { Count: > 0 } tfms)
                return (tfms, "evaluated");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // dotnet missing, or the SDK global.json asks for is not on this machine: fall back to reading files.
        }
        return (ReadTargetFrameworks(repoRoot, project), "read from the project files");
    }

    public static IReadOnlyList<string> ParseEvaluated(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var props = doc.RootElement.GetProperty("Properties");
            var values = new[] { "TargetFrameworks", "TargetFramework" }
                .Select(n => props.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "")
                .FirstOrDefault(v => v.Trim().Length > 0) ?? "";
            return SplitTfms(values);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>The first literal TargetFramework(s) in the project file, then in Directory.Build.props up to the repo root.</summary>
    public static IReadOnlyList<string> ReadTargetFrameworks(string repoRoot, string project)
    {
        var root = Path.GetFullPath(repoRoot);
        var file = Path.GetFullPath(Path.Combine(root, project));
        var candidates = new List<string> { file };
        for (var dir = Path.GetDirectoryName(file); dir is not null && dir.StartsWith(root, StringComparison.Ordinal); dir = Path.GetDirectoryName(dir))
            candidates.Add(Path.Combine(dir, "Directory.Build.props"));

        foreach (var c in candidates.Where(File.Exists))
        {
            var tfms = TargetFrameworkElement().Matches(File.ReadAllText(c))
                .SelectMany(m => SplitTfms(m.Groups[1].Value))
                .Where(t => !t.Contains('$'))
                .ToList();
            if (tfms.Count > 0)
                return tfms;
        }
        return [];
    }

    private static List<string> SplitTfms(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<]+?)\s*</TargetFrameworks?>")]
    private static partial Regex TargetFrameworkElement();

    [GeneratedRegex(@"^net(\d+)\.\d+")]
    private static partial Regex NetTfm();

    // ------------------------------------------------------------------ decisions (pure)

    public sealed record SdkVersion(int Major, int Minor, int Band, int Patch, string Text)
    {
        public static SdkVersion? Parse(string text)
        {
            var core = text.Split('-', '+')[0].Split('.');
            if (core.Length < 3 || !int.TryParse(core[0], out var major) || !int.TryParse(core[1], out var minor) || !int.TryParse(core[2], out var p))
                return null;
            return new SdkVersion(major, minor, p / 100, p % 100, text);
        }

        public bool IsPrerelease => Text.Contains('-');
        public int CompareTo(SdkVersion o) =>
            (Major, Minor, Band, Patch).CompareTo((o.Major, o.Minor, o.Band, o.Patch)) is var c and not 0 ? c
            : IsPrerelease == o.IsPrerelease ? 0 : IsPrerelease ? -1 : 1;
    }

    /// <summary>Whether an installed SDK satisfies global.json's version under its rollForward policy.</summary>
    public static bool SdkSatisfies(string installed, string requested, string rollForward)
    {
        if (SdkVersion.Parse(installed) is not { } i || SdkVersion.Parse(requested) is not { } r)
            return string.Equals(installed, requested, StringComparison.Ordinal);
        if (i.CompareTo(r) < 0)
            return false;
        return rollForward switch
        {
            "disable" => string.Equals(installed, requested, StringComparison.Ordinal),
            "patch" or "latestPatch" => (i.Major, i.Minor, i.Band) == (r.Major, r.Minor, r.Band),
            "feature" or "latestFeature" => (i.Major, i.Minor) == (r.Major, r.Minor),
            "minor" or "latestMinor" => i.Major == r.Major,
            _ => true, // major, latestMajor
        };
    }

    public static bool HasSdk(DotnetInstall d, SetupRequirements req) =>
        req.SdkVersion is { } v ? d.Sdks.Any(s => SdkSatisfies(s, v, req.RollForward))
        : req.MinSdkMajor is { } m ? d.Sdks.Any(s => SdkVersion.Parse(s) is { } p && p.Major >= m)
        : d.Sdks.Count > 0;

    public static bool HasRuntime(DotnetInstall d, string framework, int major) =>
        d.Runtimes.Any(r => r.Name == framework && r.Version.StartsWith($"{major}.", StringComparison.Ordinal));

    public static bool Satisfies(DotnetInstall? d, SetupRequirements req) =>
        d is { Broken: null } && HasSdk(d, req) && req.RuntimeMajors.All(m => SharedFrameworks.All(f => HasRuntime(d, f, m)));

    /// <summary>The dotnet-install.sh runs that make <paramref name="home"/> (the <c>~/.dotnet</c> install) satisfy <paramref name="req"/>.</summary>
    public static IReadOnlyList<InstallStep> StepsFor(DotnetInstall? home, SetupRequirements req)
    {
        var empty = new DotnetInstall("", [], [], null);
        var have = home ?? empty;
        var steps = new List<InstallStep>();
        if (!HasSdk(have, req))
        {
            if (req.SdkVersion is { } v)
            {
                // Pinned policies get the exact version; the others the newest SDK of the allowed line.
                var p = SdkVersion.Parse(v);
                steps.Add(req.RollForward is "disable" or "patch" or "latestPatch" || p is null
                    ? new InstallStep(["--version", v], $"SDK {v}")
                    : new InstallStep(["--channel", $"{p.Major}.{p.Minor}"], $"SDK {p.Major}.{p.Minor} (newest, for global.json {v})"));
            }
            else
            {
                var major = req.MinSdkMajor ?? req.RuntimeMajors.DefaultIfEmpty(0).Max();
                if (major > 0)
                    steps.Add(new InstallStep(["--channel", $"{major}.0"], $"SDK {major}.0 (newest)"));
            }
        }

        // An SDK brings the runtimes of its own major version; install the others.
        var sdkMajor = steps.Count > 0 ? SdkMajorOfStep(steps[0]) : null;
        foreach (var m in req.RuntimeMajors)
        {
            if (m == sdkMajor)
                continue;
            if (!HasRuntime(have, "Microsoft.NETCore.App", m))
                steps.Add(new InstallStep(["--channel", $"{m}.0", "--runtime", "dotnet"], $"runtime Microsoft.NETCore.App {m}.0"));
            if (!HasRuntime(have, "Microsoft.AspNetCore.App", m))
                steps.Add(new InstallStep(["--channel", $"{m}.0", "--runtime", "aspnetcore"], $"runtime Microsoft.AspNetCore.App {m}.0"));
        }
        return steps;
    }

    private static int? SdkMajorOfStep(InstallStep s) =>
        int.TryParse(s.Arguments[1].Split('.')[0], out var m) ? m : null;

    /// <summary>The command that installs <paramref name="packages"/> with the host's package manager.</summary>
    public static string InstallCommand(string? packageManager, params string[] packages) => packageManager switch
    {
        "pacman" => $"sudo pacman -S --needed --noconfirm {string.Join(' ', packages)}",
        "apt-get" => $"sudo apt-get update && sudo apt-get install -y {string.Join(' ', packages)}",
        "dnf" => $"sudo dnf install -y {string.Join(' ', packages)}",
        "zypper" => $"sudo zypper install -y {string.Join(' ', packages)}",
        "apk" => $"sudo apk add {string.Join(' ', packages)}",
        _ => $"# install {string.Join(", ", packages)} (no package manager flock knows)",
    };

    /// <summary>Commands that need root on a reachable host, for the package manager it has.</summary>
    public static IReadOnlyList<RootStep> RootCommandsFor(HostInventory inv, bool docker = true)
    {
        var cmds = new List<RootStep>();
        string Install(params string[] packages) => InstallCommand(inv.PackageManager, packages);

        var packages = new List<string>();
        if (inv.Git is null)
            packages.Add("git");
        if (inv.MissingTools.Any(t => t is "flock" or "setsid"))
            packages.Add("util-linux");
        if (inv.MissingTools.Contains("tar"))
            packages.Add("tar");
        if (!inv.CanFetch)
            packages.Add("curl");
        if (packages.Count > 0)
            cmds.Add(new RootStep($"missing: {string.Join(", ", packages)}", Install([.. packages])));

        if (inv.Home?.Broken is { } broken && broken.Contains("ICU", StringComparison.OrdinalIgnoreCase))
            cmds.Add(IcuStep(inv.PackageManager));
        if (docker)
            cmds.AddRange(DockerSteps(inv));
        return cmds;
    }

    public static RootStep IcuStep(string? packageManager) => new(".NET needs ICU", InstallCommand(packageManager, packageManager switch
    {
        "pacman" => "icu",
        "apt-get" => "libicu-dev",
        "dnf" or "zypper" => "libicu",
        "apk" => "icu-libs",
        _ => "icu",
    }));

    /// <summary>What Docker still needs on a host; empty when it is usable.</summary>
    public static IReadOnlyList<RootStep> DockerSteps(HostInventory inv) => inv.Docker switch
    {
        "missing" =>
        [
            new RootStep("docker is not installed (new sessions get the group)", InstallCommand(inv.PackageManager, inv.PackageManager switch
            {
                "apt-get" => "docker.io",
                "dnf" => "moby-engine",
                _ => "docker",
            })),
            new RootStep("docker is not installed (new sessions get the group)", "sudo systemctl enable --now docker.service"),
            new RootStep("docker is not installed (new sessions get the group)", $"sudo usermod -aG docker {inv.User}"),
        ],
        "down" => [new RootStep("the docker daemon is not running", "sudo systemctl enable --now docker.service")],
        "denied" => [new RootStep($"{inv.User} may not use docker (new sessions get the group)", $"sudo usermod -aG docker {inv.User}")],
        _ => [],
    };

    /// <summary>What to do when SSH itself fails: commands for the host's console and for this machine.</summary>
    /// <param name="fleetRerun">The fleet command to run again (null: SSH mode, whose hosts are in hosts.json).</param>
    public static (string Problem, IReadOnlyList<RootStep> Commands) UnreachableHelp(HostConfig host, string sshError, string? fleetRerun = null)
    {
        const string here = "on this machine";
        var dest = host.Ssh!;
        var at = dest.IndexOf('@');
        var console = $"on {(at >= 0 ? dest[(at + 1)..] : dest)} at its console, as {(at >= 0 ? dest[..at] : "your user")} with sudo";
        var e = sshError.ToLowerInvariant();
        if (e.Contains("permission denied"))
            return ($"ssh {dest}: this machine's key is not authorized",
                [new RootStep("authorize this machine's key (asks for the password once; or append ~/.ssh/id_*.pub to the host's ~/.ssh/authorized_keys)", $"ssh-copy-id {dest}", here)]);
        if (e.Contains("host key verification failed"))
            return ($"ssh {dest}: the host key is not known yet",
                [new RootStep("connect once and confirm the host key fingerprint", $"ssh {dest} true", here)]);
        if (e.Contains("could not resolve"))
            return ($"ssh {dest}: the name does not resolve",
                [fleetRerun is not null
                    ? new RootStep("use its LAN address", fleetRerun.Replace($"ssh {dest}", $"ssh {(at >= 0 ? dest[..(at + 1)] : "")}<its LAN address>", StringComparison.Ordinal), here)
                    : new RootStep("fix \"ssh\" in hosts.json", $"edit the \"ssh\" of {host.Name} in {Hosts.DefaultPath}", here)]);

        var problem = e.Contains("refused") ? $"ssh {dest}: connection refused (sshd is not running)"
            : e.Contains("timed out") ? $"ssh {dest}: connection timed out (sshd not running, or a firewall drops port 22)"
            : $"ssh {dest}: {sshError.Trim()}";
        return (problem,
        [
            new RootStep("start sshd: Arch, CachyOS, Fedora", "sudo systemctl enable --now sshd", console),
            new RootStep("start sshd: Debian, Ubuntu", "sudo apt-get install -y openssh-server && sudo systemctl enable --now ssh", console),
            new RootStep("open port 22 if a firewall runs: ufw", "sudo ufw allow 22/tcp", console),
            new RootStep("open port 22 if a firewall runs: firewalld", "sudo firewall-cmd --permanent --add-service=ssh && sudo firewall-cmd --reload", console),
            new RootStep("then authorize this machine's key (no root)", $"ssh-copy-id {dest}", $"{here}, after that"),
            new RootStep("and run this again", fleetRerun ?? $"flock hosts setup --host {host.Name}", $"{here}, after that"),
        ]);
    }

    // ------------------------------------------------------------------ host side

    private const string InventoryScript = """
        DIR="$INSTALL_DIR"
        case "$DIR" in "~") DIR="$HOME" ;; "~/"*) DIR="$HOME/${DIR#"~/"}" ;; esac
        echo "user=$(id -un)"
        for p in pacman apt-get dnf zypper apk; do if command -v "$p" >/dev/null 2>&1; then echo "pm=$p"; break; fi; done
        echo "git=$(git --version 2>/dev/null | awk '{print $3}')"
        [ "$(uname -s)" = Darwin ] || for t in flock setsid; do command -pv "$t" >/dev/null 2>&1 || command -v "$t" >/dev/null 2>&1 || echo "missing=$t"; done
        command -v tar >/dev/null 2>&1 || echo "missing=tar"
        for t in curl wget; do command -v "$t" >/dev/null 2>&1 && echo "fetch=$t"; done
        if ! command -v docker >/dev/null 2>&1; then
          echo "docker=missing"
        elif out="$(timeout 20 docker info 2>&1 >/dev/null)"; then
          echo "docker=ok"
        else
          case "$out" in
            *"ermission denied"*) echo "docker=denied" ;;
            *"Cannot connect"*|*"daemon running"*) echo "docker=down" ;;
            *) echo "docker=error: $(printf '%s\n' "$out" | grep -v '^$' | tail -n 1)" ;;
          esac
        fi
        inv() {
          local d="$2" v
          [ -n "$d" ] && [ -x "$d" ] || return 0
          echo "$1.path=$d"
          (cd "$HOME" && "$d" --list-sdks 2>/dev/null) | awk -v t="$1" '{ print t ".sdk=" $1 }'
          (cd "$HOME" && "$d" --list-runtimes 2>/dev/null) | awk -v t="$1" '{ print t ".runtime=" $1 " " $2 }'
          if ! v="$(cd "$HOME" && DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 timeout 60 "$d" msbuild -version -nologo 2>&1)"; then
            # A missing ICU kills dotnet with a stack trace, and timeout adds "dumped core" after it: name the cause.
            b="$(printf '%s\n' "$v" | grep -m 1 'ICU')" || b="$(printf '%s\n' "$v" | grep -v '^$' | tail -n 1)"
            echo "$1.broken=$b"
          fi
        }
        cur="${FLOCK_DOTNET:-dotnet}"
        case "$cur" in */*) ;; *) cur="$(command -v "$cur" 2>/dev/null || true)" ;; esac
        [ -n "$cur" ] && [ "$(readlink -f -- "$cur" 2>/dev/null)" = "$(readlink -f -- "$DIR/dotnet" 2>/dev/null)" ] && echo "current.ishome=1"
        inv current "$cur"
        inv home "$DIR/dotnet"
        echo "home.dir=$DIR"
        exit 0
        """;

    private const string InstallScript = """
        DIR="$INSTALL_DIR"
        case "$DIR" in "~") DIR="$HOME" ;; "~/"*) DIR="$HOME/${DIR#"~/"}" ;; esac
        mkdir -p "$DIR" "$FLOCK_HOME" || { echo "error=cannot create $DIR"; exit 0; }
        s="$FLOCK_HOME/dotnet-install.sh"
        if [ -n "$SCRIPT_SOURCE" ]; then
          cp -- "$SCRIPT_SOURCE" "$s.tmp"
        elif command -v curl >/dev/null 2>&1; then
          curl -fsSL --retry 3 -o "$s.tmp" "$SCRIPT_URL"
        else
          wget -q -O "$s.tmp" "$SCRIPT_URL"
        fi && mv -f "$s.tmp" "$s" || { echo "error=could not download $SCRIPT_URL"; exit 0; }
        step() {
          local label="$1"; shift
          local out
          if out="$(DOTNET_NOLOGO=1 bash "$s" --install-dir "$DIR" --no-path "$@" 2>&1)"; then
            echo "installed=$label"
          else
            echo "failed=$label: $(printf '%s\n' "$out" | grep -v '^$' | tail -n 1)"
          fi
        }
        """;

    public static HostInventory ParseInventory(string stdout)
    {
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r').Split('=', 2)).Where(p => p.Length == 2).ToList();
        string? Get(string k) => lines.FirstOrDefault(p => p[0] == k)?[1] is { Length: > 0 } v ? v.Trim() : null;
        IEnumerable<string> All(string k) => lines.Where(p => p[0] == k).Select(p => p[1].Trim());

        DotnetInstall? Install(string tag) => Get($"{tag}.path") is not { } path ? null
            : new DotnetInstall(path, All($"{tag}.sdk").ToList(),
                All($"{tag}.runtime").Select(r => r.Split(' ', 2)).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToList(),
                Get($"{tag}.broken"));

        var home = Install("home");
        return new HostInventory(Get("user") ?? "?", Get("pm"), Get("git"), All("missing").ToList(), All("fetch").Any(),
            Get("docker") ?? "unknown", Get("current.ishome") == "1" ? home : Install("current"), home, Get("home.dir") ?? "~/.dotnet");
    }

    public static async Task<HostSetupReport> SetUpAsync(Remote remote, SetupRequirements req, CancellationToken ct,
        string? installScriptSource = null, string installDir = InstallDir)
    {
        var host = remote.Host;
        HostInventory inv;
        try
        {
            var r = await InventoryAsync(remote, installDir, ct);
            if (!r.Ok)
            {
                if (!host.IsLocal && r.ExitCode == 255)
                {
                    var (problem, commands) = UnreachableHelp(host, LastLine(r.StdErr) ?? "ssh failed");
                    return new HostSetupReport(host.Name, "unreachable", [], [problem], commands);
                }
                return new HostSetupReport(host.Name, "failed", [], [$"inventory script failed: {LastLine(r.ErrorText) ?? $"exit {r.ExitCode}"}"], []);
            }
            inv = ParseInventory(r.StdOut);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HostSetupReport(host.Name, "failed", [], ["no answer within the time limit"], []);
        }

        var done = new List<string>();
        var notes = new List<string>();
        var failed = false;

        // The dotnet flock uses already has everything: leave it alone.
        if (!Satisfies(inv.Current, req))
        {
            var steps = StepsFor(inv.Home, req);
            if (steps.Count > 0)
            {
                if (!inv.CanFetch && installScriptSource is null)
                {
                    notes.Add($"cannot download dotnet-install.sh: neither curl nor wget is installed");
                    failed = true;
                }
                else
                {
                    var script = remote.NewScript()
                        .Var("INSTALL_DIR", installDir).Var("SCRIPT_URL", DotnetInstallUrl).Var("SCRIPT_SOURCE", installScriptSource ?? "")
                        .Line(InstallScript);
                    for (var i = 0; i < steps.Count; i++)
                        script.Var($"LABEL{i}", steps[i].Label).Array($"ARGS{i}", steps[i].Arguments).Line($"step \"$LABEL{i}\" \"${{ARGS{i}[@]}}\"");
                    script.Line("exit 0");
                    var r = await remote.RunScriptAsync(script, ct);
                    foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (line.StartsWith("installed="))
                            done.Add($"installed {line["installed=".Length..]} into {installDir}");
                        else if (line.StartsWith("failed=") || line.StartsWith("error="))
                        {
                            notes.Add($"install failed: {line[(line.IndexOf('=') + 1)..]}");
                            failed = true;
                        }
                    }
                    if (!r.Ok)
                    {
                        notes.Add($"install script failed: {LastLine(r.ErrorText) ?? $"exit {r.ExitCode}"}");
                        failed = true;
                    }

                    var again = await InventoryAsync(remote, installDir, ct);
                    if (again.Ok)
                        inv = ParseInventory(again.StdOut);
                }
            }
        }

        var ready = Satisfies(inv.Current, req) || Satisfies(inv.Home, req);
        if (Satisfies(inv.Current, req))
            done.Add($"dotnet ok: {inv.Current!.Path} has {Describe(inv.Current, req)}");
        else if (Satisfies(inv.Home, req))
        {
            done.Add($"dotnet ok: {installDir}/dotnet has {Describe(inv.Home!, req)}");
            notes.Add($"flock uses {(inv.Current?.Path ?? "no dotnet (none on PATH)")} on this machine; set \"dotnet\": \"{installDir}/dotnet\" for {host.Name} in hosts.json");
        }
        else if (inv.Home?.Broken is { } broken)
            notes.Add($"{installDir}/dotnet does not run: {broken}");
        else if (!failed)
            notes.Add($"dotnet: {req.DescribeSdk()} is still missing");

        done.Add(inv.Git is null ? "git: missing" : $"git {inv.Git} ok");
        if (!inv.MissingTools.Any(t => t is "flock" or "setsid"))
            done.Add("util-linux (flock, setsid) ok");
        done.Add(inv.Docker switch
        {
            "ok" => "docker ok",
            "missing" => "docker: not installed",
            "down" => "docker: the daemon is not running",
            "denied" => $"docker: {inv.User} is not in the docker group",
            var other => $"docker: {other}",
        });

        var root = RootCommandsFor(inv, req.Docker);
        var result = failed || !ready ? "failed" : root.Count > 0 ? "needs root" : "ready";
        return new HostSetupReport(host.Name, result, done, notes, root);
    }

    private static string Describe(DotnetInstall d, SetupRequirements req)
    {
        var sdk = req.SdkVersion is { } v ? d.Sdks.First(s => SdkSatisfies(s, v, req.RollForward))
            : req.MinSdkMajor is { } m ? d.Sdks.Last(s => SdkVersion.Parse(s) is { } p && p.Major >= m)
            : d.Sdks.LastOrDefault() ?? "?";
        return $"SDK {sdk}" + (req.RuntimeMajors.Count > 0 ? $", runtimes {string.Join(", ", req.RuntimeMajors.Select(x => $"{x}.0"))}" : "");
    }

    internal static async Task<ScriptResult> InventoryAsync(Remote remote, string installDir, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        return await remote.RunScriptAsync(remote.NewScript().Var("INSTALL_DIR", installDir).Line(InventoryScript), timeout.Token,
            Remote.ProbeConnectTimeoutSeconds);
    }

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
}
