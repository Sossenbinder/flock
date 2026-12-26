using System.Text.RegularExpressions;

namespace Flock;

public sealed record DoctorReport(
    string Host,
    string Ssh,
    string Git,
    string Dotnet,
    IReadOnlyList<string> Sdks,
    string Docker,
    string Result,
    IReadOnlyList<string> Notes);

/// <summary><c>flock doctor</c>: checks every configured host in parallel and prints a table.</summary>
public static partial class Doctor
{
    private const string CheckScript = """
        echo "git=$(git --version 2>/dev/null | awk '{print $3}')"
        [ "$(uname -s)" = Darwin ] || for t in flock setsid; do command -pv "$t" >/dev/null 2>&1 || command -v "$t" >/dev/null 2>&1 || echo "missing=$t"; done
        if command -v dotnet >/dev/null 2>&1; then
          echo "dotnet=$(cd "$HOME" && dotnet --version 2>/dev/null)"
          dotnet --list-sdks 2>/dev/null | while read -r v _; do echo "sdk=$v"; done
        else
          echo "dotnet="
        fi
        if ! command -v docker >/dev/null 2>&1; then
          echo "docker=not installed"
        elif out="$(timeout 20 docker info 2>&1 >/dev/null)"; then
          echo "docker=ok"
        else
          echo "docker=$(printf '%s\n' "$out" | grep -v '^$' | tail -n 1)"
        fi
        exit 0
        """;

    public static async Task<int> RunAsync(string? hostsConfigPath, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        IReadOnlyList<HostConfig> hosts;
        try
        {
            hosts = hostsConfigPath is null && !File.Exists(Hosts.DefaultPath) ? [Hosts.ImplicitLocal()] : Hosts.Load(hostsConfigPath);
        }
        catch (HostsConfigException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }

        var client = new Remote(hosts.FirstOrDefault(h => h.IsLocal) ?? new HostConfig("client", null, 1));
        var clientVersionTask = ClientDotnetVersionAsync(client, ct);
        var repoTfMajorTask = RepoTargetFrameworkMajorAsync(ct);
        var clientVersion = await clientVersionTask;
        var repoTf = await repoTfMajorTask;

        var reports = await Task.WhenAll(hosts.Select(h => CheckAsync(new Remote(h), MajorOf(clientVersion), repoTf, ct)));

        stdout.WriteLine($"client: dotnet {clientVersion ?? "not found"}" +
                         (repoTf is { } tf ? $", repo targets net{tf}.0 (src/Directory.Build.props)" : ""));
        stdout.WriteLine();
        Results.WriteTable(stdout, ["MACHINE", "SSH", "GIT", "DOTNET", "SDKS", "DOCKER", "RESULT"],
            reports.Select(r => new[]
            {
                r.Host, r.Ssh, r.Git, r.Dotnet, r.Sdks.Count == 0 ? "-" : string.Join(",", r.Sdks), r.Docker, r.Result,
            }).ToList());

        var notes = reports.SelectMany(r => r.Notes.Select(n => $"{r.Host}: {n}")).ToList();
        if (notes.Count > 0)
        {
            stdout.WriteLine();
            foreach (var n in notes)
                stdout.WriteLine(n);
        }

        return reports.Any(r => r.Result == "FAIL") ? ExitCodes.Failed : ExitCodes.Passed;
    }

    public static async Task<DoctorReport> CheckAsync(Remote remote, int? clientMajor, int? repoTfMajor, CancellationToken ct)
    {
        var notes = new List<string>();
        ScriptResult r;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            r = await remote.RunScriptAsync(remote.NewScript().Line(CheckScript), timeout.Token, Remote.ProbeConnectTimeoutSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DoctorReport(remote.Name, "timeout", "-", "-", [], "-", "FAIL", ["no answer within 60 s"]);
        }

        var ssh = remote.Host.IsLocal ? "local" : "ok";
        if (!r.Ok)
        {
            var err = LastLine(r.StdErr) ?? $"exit {r.ExitCode}";
            if (!remote.Host.IsLocal && r.ExitCode == 255)
                return new DoctorReport(remote.Name, "FAIL", "-", "-", [], "-", "FAIL", [$"ssh {remote.Host.Ssh}: {err}"]);
            return new DoctorReport(remote.Name, ssh, "-", "-", [], "-", "FAIL", [$"check script failed: {err}"]);
        }

        var values = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToList();
        string Get(string key) => values.FirstOrDefault(p => p[0] == key)?[1].Trim() ?? "";
        var sdks = values.Where(p => p[0] == "sdk").Select(p => p[1].Trim()).ToList();

        var fail = false;
        var warn = false;

        var git = Get("git");
        if (git.Length == 0) { fail = true; notes.Add("git not found"); }
        foreach (var tool in values.Where(p => p[0] == "missing").Select(p => p[1].Trim()))
        {
            fail = true;
            notes.Add($"{tool} not found (util-linux)");
        }

        var dotnet = Get("dotnet");
        if (dotnet.Length == 0)
        {
            fail = true;
            notes.Add(remote.Host.Dotnet is null ? "dotnet not found on PATH (set \"dotnet\" in hosts.json?)" : $"dotnet not found at {remote.Host.Dotnet}");
        }
        else if (clientMajor is { } cm && MajorOf(dotnet) != cm)
        {
            fail = true;
            notes.Add($"dotnet {dotnet} does not match the client's major version {cm}");
        }

        if (repoTfMajor is { } tf && !sdks.Any(s => MajorOf(s) >= tf))
        {
            warn = true;
            notes.Add($"no SDK can build net{tf}.0 (SDKs: {(sdks.Count == 0 ? "none" : string.Join(", ", sdks))})");
        }

        var docker = Get("docker");
        if (docker != "ok")
        {
            warn = true;
            notes.Add($"no Docker, for tests that start containers: {(docker.Length == 0 ? "docker info failed" : docker)}");
            docker = "-";
        }

        return new DoctorReport(remote.Name, ssh, git.Length == 0 ? "FAIL" : git, dotnet.Length == 0 ? "FAIL" : dotnet,
            sdks, docker, fail ? "FAIL" : warn ? "WARN" : "ok", notes);
    }

    private static async Task<string?> ClientDotnetVersionAsync(Remote client, CancellationToken ct)
    {
        try
        {
            var r = await client.RunScriptAsync(client.NewScript().Line("dotnet --version"), ct);
            return r.Ok ? r.StdOut.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Major version of the repo's TargetFramework(s) from src/Directory.Build.props, if present.</summary>
    public static async Task<int?> RepoTargetFrameworkMajorAsync(CancellationToken ct)
    {
        string root;
        try { root = await Git.TopLevelAsync(Environment.CurrentDirectory, ct); }
        catch (GitException) { return null; }
        var props = Path.Combine(root, "src", "Directory.Build.props");
        return File.Exists(props) ? TargetFrameworkMajor(await File.ReadAllTextAsync(props, ct)) : null;
    }

    public static int? TargetFrameworkMajor(string propsXml)
    {
        var majors = TargetFrameworkElement().Matches(propsXml)
            .SelectMany(m => m.Groups[1].Value.Split(';'))
            .Select(tfm => NetTfm().Match(tfm.Trim()))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value))
            .ToList();
        return majors.Count == 0 ? null : majors.Max();
    }

    public static int? MajorOf(string? version) =>
        version is not null && int.TryParse(version.Split('.')[0], out var m) ? m : null;

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    [GeneratedRegex(@"<TargetFrameworks?>\s*([^<]+?)\s*</TargetFrameworks?>")]
    private static partial Regex TargetFrameworkElement();

    [GeneratedRegex(@"^net(\d+)\.\d+")]
    private static partial Regex NetTfm();
}
