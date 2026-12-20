using CliWrap;
using CliWrap.Buffered;

namespace Flock.Fleet;

/// <summary>
/// Code and results over SSH, for a client that accepts no incoming connections (<c>"transfer": "push"</c> in
/// fleet.json, or <c>flock test --push</c>). The client pushes the snapshot into each agent's mirror with <c>git push</c>
/// over SSH (git negotiates, so only missing objects travel, as with the pull) and copies each TRX file back with
/// <c>scp</c>. It uses the SSH access <c>flock fleet add-machine</c> needed anyway (machines.json); the agent waits for
/// the pushed ref instead of fetching. Every connection goes from the client out.
/// </summary>
public static class PushTransfer
{
    /// <summary>A git URL for <paramref name="absolutePath"/> on the machine <paramref name="ssh"/> (<c>user@host</c> or <c>ssh://user@host:port</c>).</summary>
    public static string GitUrl(string ssh, string absolutePath) =>
        (ssh.StartsWith("ssh://", StringComparison.Ordinal) ? ssh.TrimEnd('/') : "ssh://" + ssh) + "/" + absolutePath.TrimStart('/');

    /// <summary>scp's port arguments and source for <paramref name="absolutePath"/> on <paramref name="ssh"/>.</summary>
    public static (string[] Port, string Source) ScpSource(string ssh, string absolutePath)
    {
        if (!ssh.StartsWith("ssh://", StringComparison.Ordinal))
            return ([], $"{ssh}:{absolutePath}");
        var rest = ssh[6..].TrimEnd('/');
        var at = rest.LastIndexOf('@');
        var colon = rest.LastIndexOf(':');
        if (colon > at && !rest.EndsWith(']') && int.TryParse(rest[(colon + 1)..], out var port))
            return (["-P", port.ToString(System.Globalization.CultureInfo.InvariantCulture)], $"{rest[..colon]}:{absolutePath}");
        return ([], $"{rest}:{absolutePath}");
    }

    /// <summary>
    /// Whether an agent-reported result path may be copied: a <c>.trx</c> file of this run under the agent's flock home,
    /// without <c>..</c>.
    /// </summary>
    public static bool IsResultPath(string path, string flockHome, string runId) =>
        path.StartsWith(flockHome.TrimEnd('/') + "/", StringComparison.Ordinal)
        && path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)
        && !path.Split('/').Contains("..")
        && path.Split('/').Contains(runId);

    private static string SshCommand => "ssh " + string.Join(' ', Remote.SshOptions(Remote.DefaultConnectTimeoutSeconds));

    /// <summary>
    /// Makes sure the agent's mirror exists, then pushes <paramref name="sha"/> to <c>refs/flock/&lt;runId&gt;</c> there. A
    /// machine without <see cref="RegisteredMachine.Ssh"/> is this one (an agent on the client's machine): a local push.
    /// </summary>
    public static async Task<ScriptResult> PushAsync(RegisteredMachine machine, string flockHome, string repo, string repoRoot, string sha,
        string runId, CancellationToken ct)
    {
        var mirror = $"{flockHome.TrimEnd('/')}/{repo}/mirror.git";
        if (string.IsNullOrEmpty(machine.Ssh))
        {
            if (!Directory.Exists(mirror))
            {
                var made = await Cli.Wrap("git").WithArguments(["init", "-q", "--bare", mirror]).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
                if (made.ExitCode != 0)
                    return new ScriptResult(made.ExitCode, made.StandardOutput, made.StandardError);
            }
            var local = await Cli.Wrap("git").WithWorkingDirectory(repoRoot)
                .WithArguments(["push", "--progress", "--no-verify", mirror, $"{sha}:refs/flock/{runId}"])
                .WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(ct);
            return new ScriptResult(local.ExitCode, local.StandardOutput, local.StandardError);
        }
        var remote = new Remote(new HostConfig(machine.Name, machine.Ssh, 1));
        var init = await remote.RunScriptAsync(remote.NewScript().Var("M", mirror).Line("""
            mkdir -p "$(dirname "$M")" && { [ -d "$M" ] || git init -q --bare "$M"; }
            """), ct);
        if (!init.Ok)
            return init;
        var r = await Cli.Wrap("git")
            .WithWorkingDirectory(repoRoot)
            .WithArguments(["push", "--progress", "--no-verify", GitUrl(machine.Ssh, mirror), $"{sha}:refs/flock/{runId}"])
            .WithEnvironmentVariables(e => e.Set("GIT_SSH_COMMAND", SshCommand))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        return new ScriptResult(r.ExitCode, r.StandardOutput, r.StandardError);
    }

    /// <summary>
    /// What a <c>git push --progress</c> sent, from its last "Writing objects: 100% (n/n), 1.20 MiB | ..." line: the
    /// objects and the size as git printed it. Null when it wrote no objects (the agent had them all).
    /// </summary>
    public static (int Objects, string Size)? PushedSize(string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains("Writing objects:", StringComparison.Ordinal)).ToList();
        if (lines.Count == 0)
            return null;
        var m = System.Text.RegularExpressions.Regex.Match(lines[^1], @"\((\d+)/(\d+)\)(?:,\s*([\d.]+ [KMG]?i?B))?");
        if (!m.Success)
            return null;
        return (int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[3].Success ? m.Groups[3].Value : "");
    }

    /// <summary>Copies <paramref name="remotePath"/> from the machine to <paramref name="localPath"/>; false when it failed.</summary>
    public static async Task<bool> FetchFileAsync(string? ssh, string remotePath, string localPath, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        if (string.IsNullOrEmpty(ssh))
        {
            if (!File.Exists(remotePath))
                return false;
            File.Copy(remotePath, localPath, overwrite: true);
            return true;
        }
        var (port, source) = ScpSource(ssh, remotePath);
        var r = await Cli.Wrap("scp")
            .WithArguments(["-q", .. Remote.SshOptions(Remote.DefaultConnectTimeoutSeconds), .. port, source, localPath])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        return r.ExitCode == 0 && File.Exists(localPath);
    }
}
