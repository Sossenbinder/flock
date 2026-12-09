using System.Globalization;

namespace Flock;

/// <summary>One warm environment on one host, as <c>flock env status</c> reports it.</summary>
public sealed record EnvStatus(string Host, string Repo, string EnvKey, bool Alive, bool Ready, double? UptimeSeconds, string? DashboardUrl);

/// <summary><c>flock env status</c> and <c>flock env down</c>: look at or stop the warm environments on the hosts.</summary>
public static class EnvCommand
{
    public static async Task<int> StatusAsync(string? hostsFile, IReadOnlyList<string>? hostNames, TextWriter stdout, TextWriter log,
        CancellationToken ct, string? localFlockHome = null)
    {
        if (SelectHosts(hostsFile, hostNames, log) is not { } hosts)
            return ExitCodes.Usage;

        var results = await Task.WhenAll(hosts.Select(async h =>
        {
            var remote = new Remote(h, h.IsLocal ? localFlockHome : null);
            try
            {
                var r = await remote.RunScriptAsync(remote.NewScript().Line(RemoteEnvHost.Functions).Line("""
                    for d in "$FLOCK_HOME"/*/env/*/; do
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

        var rows = new List<string[]> { new[] { "HOST", "REPO", "ENVKEY", "APPHOST", "READY", "UPTIME", "DASHBOARD" } };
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

    public static async Task<int> DownAsync(string? hostsFile, IReadOnlyList<string>? hostNames, bool purge, TextWriter stdout,
        TextWriter log, CancellationToken ct, string? localFlockHome = null)
    {
        if (SelectHosts(hostsFile, hostNames, log) is not { } hosts)
            return ExitCodes.Usage;

        var failed = false;
        var results = await Task.WhenAll(hosts.Select(async h =>
        {
            var remote = new Remote(h, h.IsLocal ? localFlockHome : null);
            var script = remote.NewScript().Var("PURGE", purge ? "1" : "0").Line(RemoteEnvHost.Functions).Line("""
                for d in "$FLOCK_HOME"/*/env/*/; do
                  d="${d%/}"
                  [ -d "$d" ] || continue
                  key="${d##*/}"; repo="${d%/env/*}"; repo="${repo##*/}"
                  [ -n "$(__env_stop "$d")" ] && echo "stopped the AppHost of $repo (envKey $key)"
                done
                [ "$PURGE" = 1 ] || exit 0
                for rec in "$FLOCK_HOME"/*/env/containers; do
                  [ -f "$rec" ] || continue
                  if ! command -v docker >/dev/null 2>&1; then echo "docker not found; containers not removed" >&2; exit 1; fi
                  while read -r id; do
                    [ -n "$id" ] || continue
                    name="$(docker inspect -f '{{.Name}}' "$id" 2>/dev/null)" || continue
                    vols="$(docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}} {{end}}{{end}}' "$id")"
                    docker rm -f "$id" >/dev/null && echo "removed container ${name#/}"
                    for v in $vols; do docker volume rm "$v" >/dev/null 2>&1 && echo "removed volume $v"; done
                  done < "$rec"
                  rm -f -- "$rec"
                done
                exit 0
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

    private static IReadOnlyList<HostConfig>? SelectHosts(string? hostsFile, IReadOnlyList<string>? names, TextWriter log)
    {
        try
        {
            return Hosts.Select(Hosts.Load(hostsFile), names);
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
