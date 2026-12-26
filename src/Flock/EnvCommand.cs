using System.Globalization;

namespace Flock;

/// <summary>One warm environment on one host, as <c>flock env status</c> reports it.</summary>
public sealed record EnvStatus(string Host, string Repo, string EnvKey, bool Alive, bool Ready, double? UptimeSeconds, string? DashboardUrl);

/// <summary><c>flock env status</c> and <c>flock env down</c>: look at or stop the warm environments on the hosts.</summary>
public static class EnvCommand
{
    /// <summary>
    /// Bash that sets <c>"$@"</c> to the env directories of repo <c>$REPO</c>, or of every repo when it is empty.
    /// </summary>
    private const string SelectEnvs = """
        if [ -n "$REPO" ]; then set -- "$FLOCK_HOME/$REPO/env/"*/; else set -- "$FLOCK_HOME"/*/env/*/; fi
        """;

    /// <param name="repo">Only this repo's environments (its plan's <c>repoName</c>); null for every repo.</param>
    public static async Task<int> StatusAsync(string? hostsFile, IReadOnlyList<string>? hostNames, TextWriter stdout, TextWriter log,
        CancellationToken ct, string? localFlockHome = null, string? repo = null)
    {
        if (!ValidRepo(repo, log) || SelectHosts(hostsFile, hostNames, log) is not { } hosts)
            return ExitCodes.Usage;

        var results = await Task.WhenAll(hosts.Select(async h =>
        {
            var remote = new Remote(h, h.IsLocal ? localFlockHome : null);
            try
            {
                var r = await remote.RunScriptAsync(remote.NewScript().Var("REPO", repo ?? "").Line(RemoteEnvHost.Functions).Line(SelectEnvs).Line("""
                    for d in "$@"; do
                      d="${d%/}"
                      [ -d "$d" ] || continue
                      key="${d##*/}"; repo="${d%/env/*}"; repo="${repo##*/}"
                      alive=0; ready=0; up=; url=
                      if pid="$(__env_pid "$d")"; then
                        alive=1
                        up="$(ps -o etimes= -p "$pid" 2>/dev/null | tr -d ' ')"
                        url="$(__env_url "$pid")"
                        grep -Eq '"ready"[[:space:]]*:[[:space:]]*true' "$d/env.json" 2>/dev/null && ready=1
                      fi
                      printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$repo" "$key" "$alive" "$ready" "$up" "$url"
                    done
                    exit 0
                    """), ct, Remote.ProbeConnectTimeoutSeconds);
                return (h.Name, error: r.Ok ? null : Unreachable(r), envs: r.Ok ? ParseStatus(h.Name, r.StdOut) : []);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (h.Name, error: ex.Message, envs: (IReadOnlyList<EnvStatus>)[]);
            }
        }));

        var rows = new List<string[]> { new[] { "MACHINE", "REPO", "ENVKEY", "APPHOST", "READY", "UPTIME", "DASHBOARD" } };
        foreach (var (name, error, envs) in results)
        {
            if (error is not null)
                rows.Add([name, "-", "-", error, "", "", ""]);
            else if (envs.Count == 0)
                rows.Add([name, "-", "-", "none", "", "", ""]);
            else
                rows.AddRange(envs.Select(e => new[]
                {
                    name, e.Repo, e.EnvKey, e.Alive ? "running" : "stopped", e.Alive ? (e.Ready ? "yes" : "no") : "",
                    e.Alive ? WarmEnvironment.FormatUptime(e.UptimeSeconds) : "", e.DashboardUrl ?? "",
                }));
        }
        PrintTable(rows, stdout);
        return ct.IsCancellationRequested ? ExitCodes.Cancelled : ExitCodes.Passed;
    }

    public static IReadOnlyList<EnvStatus> ParseStatus(string host, string stdout) =>
        // No TrimEntries: a stopped environment's line ends in empty, tab-separated fields.
        stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .Where(f => f.Length >= 6)
            .Select(f => new EnvStatus(host, f[0], f[1], f[2] == "1", f[3] == "1",
                double.TryParse(f[4], CultureInfo.InvariantCulture, out var up) ? up : null,
                f[5].Length > 0 ? f[5] : null))
            .ToList();

    /// <param name="repo">
    /// Only this repo's environments (its plan's <c>repoName</c>), so tearing down one project leaves the others warm;
    /// null for every repo.
    /// </param>
    public static async Task<int> DownAsync(string? hostsFile, IReadOnlyList<string>? hostNames, bool purge, TextWriter stdout,
        TextWriter log, CancellationToken ct, string? localFlockHome = null, string? repo = null)
    {
        if (!ValidRepo(repo, log) || SelectHosts(hostsFile, hostNames, log) is not { } hosts)
            return ExitCodes.Usage;

        var failed = false;
        var results = await Task.WhenAll(hosts.Select(async h =>
        {
            var remote = new Remote(h, h.IsLocal ? localFlockHome : null);
            var script = remote.NewScript().Var("PURGE", purge ? "1" : "0").Var("REPO", repo ?? "")
                .Line(RemoteEnvHost.Functions).Line(SelectEnvs).Line("""
                for d in "$@"; do
                  d="${d%/}"
                  [ -d "$d" ] || continue
                  key="${d##*/}"; repo="${d%/env/*}"; repo="${repo##*/}"
                  [ -n "$(__env_stop "$d")" ] && echo "stopped the AppHost of $repo (envKey $key)"
                done
                [ "$PURGE" = 1 ] || exit 0
                rc=0
                if [ -n "$REPO" ]; then set -- "$FLOCK_HOME/$REPO/env/containers"; else set -- "$FLOCK_HOME"/*/env/containers; fi
                for rec in "$@"; do
                  [ -f "$rec" ] || continue
                  out="$(__env_purge "$rec" "")" || rc=1
                  [ -z "$out" ] || printf '%s\n' "$out" | sed 's/^/removed /'
                done
                exit "$rc"
                """);
            try
            {
                var r = await remote.RunScriptAsync(script, ct, Remote.ProbeConnectTimeoutSeconds);
                return (h.Name, ok: r.Ok, lines: r.Ok ? r.StdOut : Unreachable(r));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (h.Name, ok: false, lines: ex.Message);
            }
        }));

        foreach (var (name, ok, lines) in results)
        {
            failed |= !ok;
            var text = lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!ok)
                stdout.WriteLine($"{name}: {string.Join("; ", text)}");
            else if (text.Length == 0)
                stdout.WriteLine($"{name}: nothing running");
            else
                foreach (var line in text)
                    stdout.WriteLine($"{name}: {line}");
        }
        return ct.IsCancellationRequested ? ExitCodes.Cancelled : failed ? ExitCodes.Failed : ExitCodes.Passed;
    }

    private static string Unreachable(ScriptResult r) =>
        r.ExitCode == 255 && r.StdOut.Length == 0 ? "unreachable" : $"error: {r.ErrorText.Split('\n')[0]}";

    private static bool ValidRepo(string? repo, TextWriter log)
    {
        if (repo is null || PlanParser.SafeName().IsMatch(repo))
            return true;
        log.WriteLine($"flock: --repo '{repo}' is not a repo name (letters, digits, '.', '_', '-')");
        return false;
    }

    /// <summary>
    /// The SSH hosts of hosts.json, the machines <c>flock fleet add-machine</c> set up (machines.json), each once, and this
    /// machine; with <c>--hosts-file</c> only that file's.
    /// </summary>
    private static IReadOnlyList<HostConfig> Known(string? hostsFile)
    {
        if (hostsFile is not null)
            return Hosts.Load(hostsFile);
        IReadOnlyList<Fleet.RegisteredMachine> machines;
        try { machines = Fleet.MachineRegistry.Load(null); }
        catch (Fleet.FleetConfigException) { machines = []; }
        return WithHere(File.Exists(Hosts.DefaultPath) ? Hosts.Load() : [], machines);
    }

    public static IReadOnlyList<HostConfig> WithHere(IReadOnlyList<HostConfig> hosts, IReadOnlyList<Fleet.RegisteredMachine> machines)
    {
        List<HostConfig> all = [.. hosts, .. machines.Where(m => hosts.All(h => h.Name != m.Name)).Select(m => new HostConfig(m.Name, m.Ssh, 1))];
        var here = Hosts.ImplicitLocal();
        if (!all.Any(h => h.IsLocal || h.Name == here.Name))
            all.Add(here);
        return all;
    }

    private static IReadOnlyList<HostConfig>? SelectHosts(string? hostsFile, IReadOnlyList<string>? names, TextWriter log)
    {
        try
        {
            return Hosts.Select(Known(hostsFile), names);
        }
        catch (HostsConfigException ex)
        {
            log.WriteLine($"flock: {ex.Message}");
            return null;
        }
    }

    private static void PrintTable(List<string[]> rows, TextWriter stdout)
    {
        var widths = Enumerable.Range(0, rows[0].Length).Select(c => rows.Max(r => r[c].Length)).ToArray();
        foreach (var r in rows)
            stdout.WriteLine(string.Join("  ", r.Select((cell, c) => cell.PadRight(widths[c]))).TrimEnd());
    }
}
