using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>
/// The identity of a warm environment (docs/warm-env.md): a hash of the AppHost project's directory tree plus every
/// <c>Directory.Build.props</c>, <c>Directory.Packages.props</c> and <c>global.json</c> that MSBuild or the SDK could
/// pick up for it (the AppHost's directory and each parent up to the repository root), all at the run's snapshot.
/// </summary>
public static class EnvKey
{
    public static readonly string[] SharedFiles = ["Directory.Build.props", "Directory.Packages.props", "global.json"];

    /// <summary>16 hex characters. Throws <see cref="PlanException"/> when the AppHost is not in the snapshot.</summary>
    public static async Task<string> ComputeAsync(string repoRoot, string commit, string appHost, CancellationToken ct)
    {
        var dir = appHost.Contains('/') ? appHost[..appHost.LastIndexOf('/')] : "";

        // The AppHost file itself must be there; its directory's tree covers its content.
        var listed = await LsTreeAsync(repoRoot, commit, [appHost], ct);
        if (!listed.Any(e => e.Path == appHost && e.Type == "blob"))
            throw new PlanException($"environment.appHost '{appHost}' is not in the snapshot");

        var dirTree = dir.Length == 0
            ? await Git.RunAsync(repoRoot, ["rev-parse", $"{commit}^{{tree}}"], ct)
            : (await LsTreeAsync(repoRoot, commit, [dir], ct)).Single(e => e.Path == dir && e.Type == "tree").Hash;

        var shared = new List<string>();
        for (var d = dir; ; d = d.Contains('/') ? d[..d.LastIndexOf('/')] : "")
        {
            shared.AddRange(SharedFiles.Select(f => d.Length == 0 ? f : $"{d}/{f}"));
            if (d.Length == 0)
                break;
        }
        var files = await LsTreeAsync(repoRoot, commit, shared, ct);

        var input = new StringBuilder();
        input.Append("apphost ").Append(appHost).Append('\n');
        input.Append("tree ").Append(dirTree).Append(' ').Append(dir).Append('\n');
        foreach (var f in files.Where(f => f.Type == "blob").OrderBy(f => f.Path, StringComparer.Ordinal))
            input.Append("blob ").Append(f.Hash).Append(' ').Append(f.Path).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString())))[..16];
    }

    private sealed record TreeEntry(string Type, string Hash, string Path);

    private static async Task<List<TreeEntry>> LsTreeAsync(string repoRoot, string commit, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var output = await Git.RunAsync(repoRoot, ["ls-tree", "--full-tree", "-z", commit, "--", .. paths], ct);
        var entries = new List<TreeEntry>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // <mode> SP <type> SP <hash> TAB <path>
            var tab = record.IndexOf('\t');
            var meta = record[..tab].Split(' ');
            entries.Add(new TreeEntry(meta[1], meta[2], record[(tab + 1)..]));
        }
        return entries;
    }
}

/// <summary>The environment file the AppHost writes to <c>FLOCK_ENV_FILE</c>: <c>{ "ready": true, "variables": {…} }</c>.</summary>
public sealed record EnvFileContent(bool Ready, IReadOnlyDictionary<string, string> Variables);

public sealed class EnvFileException(string message) : Exception(message);

public static partial class EnvFile
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex VariableName();

    public static bool IsValidVariableName(string name) => VariableName().IsMatch(name);

    /// <summary>Parses an environment file. Throws <see cref="EnvFileException"/> when it is not one.</summary>
    public static EnvFileContent Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new EnvFileException($"env.json is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new EnvFileException("env.json must be a JSON object");
            var ready = root.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;

            var variables = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("variables", out var vars) && vars.ValueKind != JsonValueKind.Null)
            {
                if (vars.ValueKind != JsonValueKind.Object)
                    throw new EnvFileException("env.json: variables must be an object of name → string");
                foreach (var p in vars.EnumerateObject())
                {
                    if (!IsValidVariableName(p.Name))
                        throw new EnvFileException($"env.json: '{p.Name}' is not a usable environment variable name");
                    if (p.Name == ShardIds.Variable)
                        throw new EnvFileException($"env.json: {ShardIds.Variable} is set by flock");
                    if (p.Value.ValueKind != JsonValueKind.String)
                        throw new EnvFileException($"env.json: variable '{p.Name}' must be a string");
                    variables[p.Name] = p.Value.GetString()!;
                }
            }
            return new EnvFileContent(ready, variables);
        }
    }
}

/// <summary><c>FLOCK_SHARD_ID</c>: lowercase <c>[a-z0-9]</c>, starts with a letter, at most 30 characters, unique per shard attempt.</summary>
public static class ShardIds
{
    public const string Variable = "FLOCK_SHARD_ID";
    public const int MaxLength = 30;

    /// <summary>
    /// <c>f</c> + 10 base-36 characters of a hash of the run id + the shard's position in the plan + <c>a</c> +
    /// the attempt, e.g. <c>fk3x09qzb1m4a1</c>. The run hash keeps ids apart between runs (also runs started from
    /// different machines against one host); the <c>a</c> keeps (shard 1, attempt 12) apart from (shard 11, attempt 2).
    /// </summary>
    public static string For(string runId, int shardIndex, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(shardIndex);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(runId));
        var run = new StringBuilder(10);
        var n = BitConverter.ToUInt64(hash, 0);
        for (var i = 0; i < 10; i++, n /= 36)
            run.Append("0123456789abcdefghijklmnopqrstuvwxyz"[(int)(n % 36)]);
        var id = $"f{run}{shardIndex.ToString(CultureInfo.InvariantCulture)}a{attempt.ToString(CultureInfo.InvariantCulture)}";
        return id.Length <= MaxLength ? id : throw new ArgumentOutOfRangeException(nameof(shardIndex), "shard id would exceed 30 characters");
    }
}

/// <summary>
/// What starting a new environment cleared away: the other envKeys whose AppHost was still running, and the
/// persistent containers and volumes recorded for other envKeys.
/// </summary>
public sealed record EnvCleanup(IReadOnlyList<string> PreviousEnvKeys, IReadOnlyList<string> Containers, IReadOnlyList<string> Volumes)
{
    public static readonly EnvCleanup None = new([], [], []);

    public bool IsEmpty => PreviousEnvKeys.Count == 0 && Containers.Count == 0 && Volumes.Count == 0;

    /// <summary>Parses the cleanup script's <c>old &lt;key&gt;</c>, <c>container &lt;name&gt;</c> and <c>volume &lt;name&gt;</c> lines.</summary>
    public static EnvCleanup Parse(string stdout)
    {
        List<string> keys = [], containers = [], volumes = [];
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.IndexOf(' ');
            if (space < 0)
                continue;
            var (kind, value) = (line[..space], line[(space + 1)..]);
            (kind switch { "old" => keys, "container" => containers, "volume" => volumes, _ => null })?.Add(value);
        }
        return new EnvCleanup(keys, containers, volumes);
    }
}

/// <summary>
/// The ports of one environment's AppHost (<c>ports.json</c> in its env directory): the dashboard (on the host's LAN
/// address), the dashboard's OTLP endpoint and the AppHost's resource service (both on localhost).
/// </summary>
public sealed record EnvPorts(int Dashboard, int Otlp, int ResourceService)
{
    /// <summary>Allocation starts here: Aspire's usual dashboard port, so a host's first environment keeps it.</summary>
    public const int First = 18888;
    public const int Last = 19887;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<int> All => [Dashboard, Otlp, ResourceService];

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Null when <paramref name="json"/> is not a ports.json with three valid ports.</summary>
    public static EnvPorts? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var p = JsonSerializer.Deserialize<EnvPorts>(json, Json);
            return p is not null && p.All.All(x => x is > 0 and < 65536) && p.All.Distinct().Count() == 3 ? p : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ports for an environment that is about to start. Each of <paramref name="previous"/>'s ports is kept while it is
    /// free (not listening and not recorded by another environment), so a restarted AppHost keeps its dashboard URL;
    /// the others are the lowest free ports from <see cref="First"/>.
    /// </summary>
    public static EnvPorts Allocate(EnvPorts? previous, IReadOnlySet<int> listening, IReadOnlySet<int> reserved)
    {
        var taken = new HashSet<int>(listening);
        taken.UnionWith(reserved);
        int? Keep(int? port) => port is { } p && !taken.Contains(p) && taken.Add(p) ? p : null;
        var (dashboard, otlp, resources) = (Keep(previous?.Dashboard), Keep(previous?.Otlp), Keep(previous?.ResourceService));

        int Next()
        {
            for (var port = First; port <= Last; port++)
                if (taken.Add(port))
                    return port;
            throw new EnvStartException($"no free port between {First} and {Last} for the AppHost");
        }
        return new EnvPorts(dashboard ?? Next(), otlp ?? Next(), resources ?? Next());
    }
}

/// <summary>What the host said about ports before an AppHost starts.</summary>
public sealed record EnvPortsQuery(EnvPorts? Previous, IReadOnlySet<int> Listening, IReadOnlySet<int> Reserved)
{
    /// <summary>
    /// Parses <c>previous &lt;base64 ports.json&gt;</c>, <c>reserved &lt;base64 ports.json&gt;</c> and
    /// <c>listen &lt;hex port&gt;</c> (from /proc/net/tcp) lines.
    /// </summary>
    public static EnvPortsQuery Parse(string stdout)
    {
        EnvPorts? previous = null;
        HashSet<int> listening = [], reserved = [];
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.IndexOf(' ');
            if (space < 0)
                continue;
            var (kind, value) = (line[..space], line[(space + 1)..]);
            switch (kind)
            {
                case "listen" when int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port):
                    listening.Add(port);
                    break;
                case "previous":
                    previous = EnvPorts.TryParse(Decode(value));
                    break;
                case "reserved" when EnvPorts.TryParse(Decode(value)) is { } other:
                    reserved.UnionWith(other.All);
                    break;
            }
        }
        return new EnvPortsQuery(previous, listening, reserved);

        static string? Decode(string b64)
        {
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
            catch (FormatException) { return null; }
        }
    }
}

/// <summary>What one look at a host's environment directory found.</summary>
public sealed record EnvProbe(bool Alive, int? Pid, double? UptimeSeconds, string? EnvJson, string? LogTail);

public sealed class EnvStartException(string message) : Exception(message);

public static class EnvReadyWait
{
    /// <summary>
    /// Polls <paramref name="probe"/> until the environment file says ready, the AppHost exits, or
    /// <paramref name="timeout"/> passes. Throws <see cref="EnvStartException"/> on anything but ready; an env file
    /// that is there but unparsable fails at once.
    /// </summary>
    public static async Task<EnvFileContent> WaitAsync(Func<CancellationToken, Task<EnvProbe>> probe, TimeSpan timeout,
        TimeSpan interval, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var p = await probe(ct);
            if (p.EnvJson is { Length: > 0 } json)
            {
                EnvFileContent content;
                try { content = EnvFile.Parse(json); }
                catch (EnvFileException ex) { throw new EnvStartException(ex.Message); }
                if (content.Ready)
                    return content;
            }
            if (!p.Alive)
                throw new EnvStartException("the AppHost exited before it was ready" + LogSuffix(p.LogTail));
            if (sw.Elapsed >= timeout)
                throw new EnvStartException($"not ready after {timeout.TotalSeconds:0} s" + LogSuffix(p.LogTail));
            await Task.Delay(interval, ct);
        }
    }

    private static string LogSuffix(string? tail) => string.IsNullOrWhiteSpace(tail) ? "" : $"; apphost.log ends with:\n{tail.Trim()}";
}

/// <summary>Host-side operations on a warm environment. <see cref="RemoteEnvHost"/> runs them over <see cref="Remote"/>.</summary>
public interface IEnvHost
{
    /// <summary>Waits for and holds the repo's environment lock on the host; null when the wait timed out.</summary>
    Task<IAsyncDisposable?> LockAsync(int waitSeconds, CancellationToken ct);

    Task<EnvProbe> ProbeAsync(string envKey, CancellationToken ct);

    /// <summary>
    /// Stops every AppHost of the repo, removes the other env directories, and purges the persistent containers (and
    /// their volumes) recorded for any other envKey. Throws when a recorded container cannot be removed.
    /// </summary>
    Task<EnvCleanup> StopOthersAsync(string envKey, CancellationToken ct);

    /// <summary>Builds the AppHost from the worktree into the env directory. Throws on failure.</summary>
    Task BuildAsync(string envKey, CancellationToken ct);

    /// <summary>Starts the AppHost detached; returns its dashboard URL. Throws on failure.</summary>
    Task<string> StartAsync(string envKey, CancellationToken ct);

    /// <summary>Notes the persistent containers this AppHost created, for <c>flock env down --purge</c>. Best effort.</summary>
    Task RecordContainersAsync(string envKey, CancellationToken ct);

    Task<string?> DashboardUrlAsync(string envKey, CancellationToken ct);
}

/// <summary>
/// Brings up or reuses a host's warm environment during host preparation. Never fails the host: any problem ends in
/// an <c>envFailed</c> event and a null result, and the host runs its shards without the variables.
/// </summary>
public sealed class WarmEnvironment(IEnvHost host, string hostName, string envKey, EnvironmentSpec spec,
    IRunEventSink? events, Action<string> log)
{
    /// <summary>How often the ready wait looks at env.json.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest a run waits for another run on the same host to finish starting the environment.</summary>
    public int LockWaitSeconds => spec.ReadyTimeoutSeconds + 900;

    /// <summary>The variables for this host's shards, or null when the environment is not available.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> PrepareAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var starting = false;
        try
        {
            await using var held = await host.LockAsync(LockWaitSeconds, ct)
                ?? throw new EnvStartException($"another run held the environment lock for more than {LockWaitSeconds} s");

            var probe = await host.ProbeAsync(envKey, ct);
            if (probe.Alive && probe.EnvJson is { Length: > 0 } json && TryParse(json) is { Ready: true } current)
            {
                var url = await host.DashboardUrlAsync(envKey, ct);
                log($"[{hostName}] environment {envKey} is warm (AppHost up {FormatUptime(probe.UptimeSeconds)}); reusing it");
                events?.Append(new RunEvent
                {
                    Type = EventTypes.EnvReused, Host = hostName, EnvKey = envKey, DashboardUrl = url,
                    UptimeSeconds = probe.UptimeSeconds, DurationSeconds = Seconds(sw.Elapsed),
                });
                return current.Variables;
            }

            starting = true;
            log($"[{hostName}] starting environment {envKey} ({(probe.Alive ? "AppHost running but not ready" : "no AppHost running")})");
            events?.Append(new RunEvent { Type = EventTypes.EnvStarting, Host = hostName, EnvKey = envKey });

            var cleanup = await host.StopOthersAsync(envKey, ct);
            if (!cleanup.IsEmpty)
            {
                // A changed AppHost: its old containers would otherwise live on with stale settings (Aspire keeps
                // an existing persistent container even when its arguments change).
                log($"[{hostName}] replaced environment {string.Join(", ", cleanup.PreviousEnvKeys.DefaultIfEmpty("(none left)"))}: "
                    + $"removed {Plural(cleanup.Containers.Count, "container")} and {Plural(cleanup.Volumes.Count, "volume")}"
                    + (cleanup.Containers.Count > 0 ? $" ({string.Join(", ", cleanup.Containers)})" : ""));
                events?.Append(new RunEvent
                {
                    Type = EventTypes.EnvPurged, Host = hostName, EnvKey = envKey, PreviousEnvKeys = cleanup.PreviousEnvKeys,
                    Containers = cleanup.Containers, Volumes = cleanup.Volumes,
                });
            }
            await host.BuildAsync(envKey, ct);
            var dashboard = await host.StartAsync(envKey, ct);
            var ready = await EnvReadyWait.WaitAsync(c => host.ProbeAsync(envKey, c),
                TimeSpan.FromSeconds(spec.ReadyTimeoutSeconds), PollInterval, ct);
            await host.RecordContainersAsync(envKey, ct);

            log($"[{hostName}] environment {envKey} ready ({sw.Elapsed.TotalSeconds:0} s); dashboard {dashboard}");
            events?.Append(new RunEvent
            {
                Type = EventTypes.EnvReady, Host = hostName, EnvKey = envKey, DashboardUrl = dashboard,
                DurationSeconds = Seconds(sw.Elapsed),
            });
            return ready.Variables;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var reason = ex.Message.Trim();
            log($"[{hostName}] warning: environment {envKey} is not available, running shards without it: {FirstLine(reason)}");
            events?.Append(new RunEvent
            {
                Type = EventTypes.EnvFailed, Host = hostName, EnvKey = envKey, Error = Tail(reason, 4000),
                Reason = starting ? "start" : "check", DurationSeconds = Seconds(sw.Elapsed),
            });
            return null;
        }
    }

    private static EnvFileContent? TryParse(string json)
    {
        try { return EnvFile.Parse(json); }
        catch (EnvFileException) { return null; }
    }

    public static string FormatUptime(double? seconds) => seconds switch
    {
        null => "?",
        < 60 => $"{seconds:0} s",
        < 3600 => $"{seconds / 60:0} min",
        < 86400 => $"{seconds / 3600:0.#} h",
        _ => $"{seconds / 86400:0.#} d",
    };

    private static string FirstLine(string s) => s.Split('\n')[0];

    private static string Plural(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    private static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];

    private static double Seconds(TimeSpan t) => Math.Round(t.TotalSeconds, 1);
}

/// <summary>
/// The warm environment's host side, as bash run through <see cref="Remote"/>. Layout:
/// <c>~/.flock/&lt;repo&gt;/env/&lt;envKey&gt;/</c> holds <c>bin/</c> (the AppHost build), <c>env.json</c>,
/// <c>apphost.pid</c> and <c>apphost.log</c>; <c>~/.flock/&lt;repo&gt;/env/containers</c> lists the persistent
/// containers its AppHosts created, one <c>&lt;envKey&gt; &lt;container id&gt;</c> per line; <c>~/.flock/&lt;repo&gt;/env/.lock</c> serialises runs.
/// </summary>
public sealed class RemoteEnvHost(Remote remote, string repo, string runId, string appHost, Func<string> workDir) : IEnvHost
{
    /// <summary>Exported to the AppHost besides <c>FLOCK_ENV_FILE</c> (a fleet agent sets <c>FLOCK_AGENT</c>).</summary>
    public IReadOnlyDictionary<string, string>? ExtraEnvironment { get; init; }

    /// <summary>Exit code of the start script when another environment took one of the chosen ports meanwhile.</summary>
    private const int PortsTakenExit = 75;

    /// <summary>Shell helpers shared by the env scripts (also used by <c>flock env</c>).</summary>
    internal const string Functions = """
        # Prints the pid of the AppHost of env dir $1 if it is running.
        __env_pid() {
          local pid
          pid="$(cat "$1/apphost.pid" 2>/dev/null)" || return 1
          case "$pid" in ''|*[!0-9]*) return 1 ;; esac
          kill -0 "$pid" 2>/dev/null || return 1
          tr '\0' ' ' < "/proc/$pid/cmdline" 2>/dev/null | grep -qF -- "$1/bin/" || return 1
          echo "$pid"
        }
        # Processes in session $1 (the AppHost and the DCP processes it started).
        __env_session() { ps -e -o pid= -o sid= 2>/dev/null | awk -v s="$1" '$2 == s { print $1 }'; }
        # Stops the AppHost of env dir $1: SIGTERM, so it shuts DCP down cleanly; SIGKILL to its session after 30 s.
        __env_stop() {
          local pid
          pid="$(__env_pid "$1")" || { rm -f "$1/apphost.pid"; return 0; }
          kill -TERM "$pid" 2>/dev/null
          for _ in $(seq 1 150); do
            [ -z "$(__env_session "$pid")" ] && break
            sleep 0.2
          done
          for p in $(__env_session "$pid"); do kill -KILL "$p" 2>/dev/null; done
          rm -f "$1/apphost.pid"
          echo "stopped $1"
        }
        # Removes the persistent containers recorded in $1 (lines "<envKey> <container id>") except those of envKey $2
        # (empty: all of them), and the volumes mounted into them. Prints "container <name>" and "volume <name>";
        # returns 1 if a recorded container still exists and could not be removed (it stays recorded).
        __env_purge() {
          local rec="$1" keep="$2" key id name vols v rc=0
          [ -s "$rec" ] || { rm -f -- "$rec"; return 0; }
          : > "$rec.tmp"
          while read -r key id; do
            [ -n "$key" ] || continue
            [ -n "$id" ] || { id="$key"; key="?"; }
            if [ -n "$keep" ] && [ "$key" = "$keep" ]; then echo "$key $id" >> "$rec.tmp"; continue; fi
            if ! command -v docker >/dev/null 2>&1; then
              echo "docker not found; cannot remove container $id" >&2; echo "$key $id" >> "$rec.tmp"; rc=1; continue
            fi
            name="$(docker inspect -f '{{.Name}}' "$id" 2>/dev/null < /dev/null)" || continue  # already gone
            vols="$(docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}} {{end}}{{end}}' "$id" < /dev/null)"
            if ! docker rm -f "$id" >/dev/null < /dev/null; then
              echo "could not remove container ${name#/}" >&2; echo "$key $id" >> "$rec.tmp"; rc=1; continue
            fi
            echo "container ${name#/}"
            for v in $vols; do docker volume rm "$v" >/dev/null 2>&1 < /dev/null && echo "volume $v"; done
          done < "$rec"
          if [ -s "$rec.tmp" ]; then mv -f -- "$rec.tmp" "$rec"; else rm -f -- "$rec.tmp" "$rec"; fi
          return "$rc"
        }
        # The dashboard URL of a running AppHost $1 (from its environment).
        __env_url() {
          local url token
          url="$(tr '\0' '\n' < "/proc/$1/environ" 2>/dev/null | sed -n 's/^ASPNETCORE_URLS=//p' | head -n 1)"
          token="$(tr '\0' '\n' < "/proc/$1/environ" 2>/dev/null | sed -n 's/^ASPIRE_DASHBOARD_FRONTEND_BROWSERTOKEN=//p' | head -n 1)"
          [ -z "$url" ] || echo "$url${token:+/login?t=$token}"
        }
        """;

    private BashScript Script(string envKey) =>
        remote.NewScript().Var("REPO", repo).Var("KEY", envKey).Line(Functions).Line("""
            BASE="$FLOCK_HOME/$REPO/env"; ENV_DIR="$BASE/$KEY"
            """);

    public async Task<IAsyncDisposable?> LockAsync(int waitSeconds, CancellationToken ct) =>
        await remote.AcquireEnvLockAsync(repo, waitSeconds, ct);

    public async Task<EnvProbe> ProbeAsync(string envKey, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(Script(envKey).Line("""
            if pid="$(__env_pid "$ENV_DIR")"; then
              echo "alive $pid $(ps -o etimes= -p "$pid" 2>/dev/null | tr -d ' ')"
            else
              echo "dead"
            fi
            if [ -s "$ENV_DIR/env.json" ]; then base64 -w0 < "$ENV_DIR/env.json"; fi; echo
            if [ -s "$ENV_DIR/apphost.log" ]; then tail -n 40 "$ENV_DIR/apphost.log" | base64 -w0; fi; echo
            """), ct);
        if (!r.Ok)
            throw new EnvStartException($"could not look at the environment: {r.ErrorText}");
        return ParseProbe(r.StdOut);
    }

    internal static EnvProbe ParseProbe(string stdout)
    {
        var lines = stdout.Split('\n');
        var head = lines[0].Trim().Split(' ');
        var alive = head[0] == "alive";
        int? pid = alive && head.Length > 1 && int.TryParse(head[1], out var p) ? p : null;
        double? uptime = alive && head.Length > 2 && double.TryParse(head[2], CultureInfo.InvariantCulture, out var u) ? u : null;
        return new EnvProbe(alive, pid, uptime, Decode(lines, 1), Decode(lines, 2));

        static string? Decode(string[] lines, int i) =>
            lines.Length > i && lines[i].Trim() is { Length: > 0 } b64 ? Encoding.UTF8.GetString(Convert.FromBase64String(b64)) : null;
    }

    public async Task<EnvCleanup> StopOthersAsync(string envKey, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(Script(envKey).Line("""
            mkdir -p "$BASE" || exit 1
            for d in "$BASE"/*/; do
              d="${d%/}"
              [ -d "$d" ] || continue
              stopped="$(__env_stop "$d")"
              if [ "$d" != "$ENV_DIR" ]; then
                rm -rf -- "$d"
                [ -z "$stopped" ] || echo "old ${d##*/}"
              fi
            done
            # Containers recorded for another envKey belong to a changed AppHost: remove them, so the new AppHost
            # creates fresh ones instead of reusing them with stale settings.
            __env_purge "$BASE/containers" "$KEY" || exit 1
            rm -rf -- "$ENV_DIR/bin"
            rm -f -- "$ENV_DIR/env.json" "$ENV_DIR/env.json.tmp"
            mkdir -p "$ENV_DIR"
            """), ct);
        if (!r.Ok)
            throw new EnvStartException($"could not stop the previous AppHost and remove its containers: {r.ErrorText}");
        return EnvCleanup.Parse(r.StdOut);
    }

    public async Task BuildAsync(string envKey, CancellationToken ct)
    {
        var job = $"{remote.Name}.env-build";
        var result = await remote.RunJobAsync(runId, job, workDir(),
            ["dotnet", "build", appHost, "-c", "Release", "-o", $"{Remote.FlockHomeToken}/{repo}/env/{envKey}/bin",
                .. RemoteHostExecutor.BuildProperties], files: null, ct);
        if (result.HostLost)
            throw new EnvStartException("lost the connection while building the AppHost");
        if (result.ExitCode != 0)
            throw new EnvStartException($"building {appHost} failed (exit {result.ExitCode}):\n{string.Join('\n', result.OutputTail.Split('\n').TakeLast(25))}");
    }

    /// <summary>What the host says about ports: this env's ports.json, other envs' ports.json, listening TCP ports.</summary>
    public async Task<EnvPortsQuery> QueryPortsAsync(string envKey, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(Script(envKey).Line("""
            [ -s "$ENV_DIR/ports.json" ] && echo "previous $(base64 -w0 < "$ENV_DIR/ports.json")"
            for f in "$FLOCK_HOME"/*/env/*/ports.json; do
              [ -f "$f" ] && [ "$f" != "$ENV_DIR/ports.json" ] && echo "reserved $(base64 -w0 < "$f")"
            done
            # Listening TCP sockets (state 0A), any address; the port is hex.
            awk '$4 == "0A" { n = split($2, a, ":"); print "listen " a[n] }' /proc/net/tcp /proc/net/tcp6 2>/dev/null
            exit 0
            """), ct);
        if (!r.Ok)
            throw new EnvStartException($"could not look at the host's ports: {r.ErrorText}");
        return EnvPortsQuery.Parse(r.StdOut);
    }

    public async Task<string> StartAsync(string envKey, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var query = await QueryPortsAsync(envKey, ct);
            var ports = EnvPorts.Allocate(query.Previous, query.Listening, query.Reserved);
            var r = await StartWithPortsAsync(envKey, ports, ct);
            if (r.ExitCode == PortsTakenExit && attempt < 3)
                continue; // another environment on this host recorded one of them in between; choose again
            if (!r.Ok)
                throw new EnvStartException($"could not start the AppHost: {r.ErrorText}");
            return r.StdOut.Trim().Split('\n')[^1];
        }
    }

    private async Task<ScriptResult> StartWithPortsAsync(string envKey, EnvPorts ports, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(appHost.Split('/')[^1]);
        var script = Script(envKey);
        foreach (var (name, value) in ExtraEnvironment ?? new Dictionary<string, string>())
        {
            if (!EnvFile.IsValidVariableName(name))
                throw new EnvStartException($"invalid environment variable name '{name}'");
            script.Line("export " + name + "=\"$(__flock_d '" + BashScript.B64(value) + "')\"");
        }
        return await remote.RunScriptAsync(script.Var("STEM", stem)
            .Var("DASH_PORT", ports.Dashboard.ToString(CultureInfo.InvariantCulture))
            .Var("OTLP_PORT", ports.Otlp.ToString(CultureInfo.InvariantCulture))
            .Var("RES_PORT", ports.ResourceService.ToString(CultureInfo.InvariantCulture))
            .Var("PORTS_JSON", ports.ToJson())
            .Var("PORTS_TAKEN", PortsTakenExit.ToString(CultureInfo.InvariantCulture))
            .Line(Remote.UtilLinuxFlock)
            .Line("""
            cd "$ENV_DIR" || exit 1
            DLL="$ENV_DIR/bin/$STEM.dll"
            if [ ! -f "$DLL" ]; then
              rc="$(ls bin/*.runtimeconfig.json 2>/dev/null | head -n 1)"
              [ -n "$rc" ] || { echo "no AppHost build output in $ENV_DIR/bin" >&2; exit 1; }
              DLL="$ENV_DIR/${rc%.runtimeconfig.json}.dll"
            fi
            # Record the ports under a host-wide lock, so two repos starting at once cannot both take them.
            exec 8>"$FLOCK_HOME/.env-ports.lock"
            __flock_util -w 30 8 || { echo "could not take $FLOCK_HOME/.env-ports.lock" >&2; exit 1; }
            for f in "$FLOCK_HOME"/*/env/*/ports.json; do
              [ -f "$f" ] && [ "$f" != "$ENV_DIR/ports.json" ] || continue
              for p in $(grep -o '[0-9][0-9]*' "$f"); do
                case " $DASH_PORT $OTLP_PORT $RES_PORT " in *" $p "*) echo "port $p is taken by $f" >&2; exit "$PORTS_TAKEN" ;; esac
              done
            done
            printf '%s\n' "$PORTS_JSON" > ports.json.tmp && mv -f ports.json.tmp ports.json || exit 1
            exec 8>&-
            # The dashboard listens on the host's LAN address, so it can be opened from other machines.
            # In a fleet that is the address the other machines know it by, which on one with several networks may be another.
            LAN="${FLOCK_ADVERTISE:-}"
            [ -n "$LAN" ] && ip -4 -o addr show 2>/dev/null | grep -qF " $LAN/" || LAN=""
            [ -n "$LAN" ] || LAN="$(ip -4 route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p' | head -n 1)"
            [ -n "$LAN" ] || LAN="$(hostname -I 2>/dev/null | awk '{ print $1 }')"
            [ -n "$LAN" ] || LAN=127.0.0.1
            rm -f env.json env.json.tmp apphost.pid
            export FLOCK_ENV_FILE="$ENV_DIR/env.json"
            export DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development
            export ASPNETCORE_URLS="http://$LAN:$DASH_PORT"
            export ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL="http://localhost:$OTLP_PORT"
            export ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL="http://localhost:$RES_PORT"
            # It shows connection strings and can stop containers: only with the token in the link that flock prints.
            TOKEN="$(head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n')"
            [ "${#TOKEN}" -eq 32 ] || { echo "could not make a token for the dashboard" >&2; exit 1; }
            export ASPIRE_DASHBOARD_FRONTEND_BROWSERTOKEN="$TOKEN" DOTNET_DASHBOARD_FRONTEND_BROWSERTOKEN="$TOKEN" # the second: before Aspire 9.2
            export ASPIRE_ALLOW_UNSECURED_TRANSPORT=true
            unset ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS
            unset ASPNETCORE_HTTP_PORTS ASPNETCORE_HTTPS_PORTS DOTNET_URLS
            # Its own session, detached from this connection: the AppHost outlives the run.
            setsid bash -c 'echo $$ > "$1"; shift; exec "$@"' flock-apphost "$ENV_DIR/apphost.pid" dotnet "$DLL" \
              > "$ENV_DIR/apphost.log" 2>&1 < /dev/null &
            for _ in $(seq 1 100); do [ -s apphost.pid ] && break; sleep 0.1; done
            [ -s apphost.pid ] || { echo "the AppHost did not start" >&2; exit 1; }
            echo "http://$LAN:$DASH_PORT/login?t=$TOKEN"
            """), ct);
    }

    public async Task RecordContainersAsync(string envKey, CancellationToken ct)
    {
        // DCP labels each container with the pid of the DCP process that created it. Which AppHost that DCP serves:
        // older Aspire ran DCP in the AppHost's session (setsid made the AppHost its leader); Aspire 13 detaches it
        // into a session of its own, but its API server runs with `--monitor <AppHost pid>`, and the creating
        // `dcp run-controllers` is that server's child. So walk up from the creator a few levels, looking for either.
        await remote.RunScriptAsync(Script(envKey).Line("""
            command -v docker >/dev/null 2>&1 || exit 0
            pid="$(__env_pid "$ENV_DIR")" || exit 0
            __served_by() { # creator pid -> 0 when it belongs to AppHost $pid
              local p="$1" i=0
              while [ "$i" -lt 6 ] && [ -n "$p" ] && [ "$p" -gt 1 ] 2>/dev/null; do
                [ "$(ps -o sid= -p "$p" 2>/dev/null | tr -d ' ')" = "$pid" ] && return 0
                case " $(tr '\0' ' ' < "/proc/$p/cmdline" 2>/dev/null) " in *" --monitor $pid "*) return 0 ;; esac
                p="$(ps -o ppid= -p "$p" 2>/dev/null | tr -d ' ')"
                i=$((i + 1))
              done
              return 1
            }
            __started() { # pid -> its start time, seconds since the epoch
              local f t
              f="$(sed 's/^.*) //' "/proc/$1/stat" 2>/dev/null)" || return 1
              t="$(echo "$f" | cut -d' ' -f20)"
              case "$t" in ''|*[!0-9]*) return 1 ;; esac
              echo $(( $(awk '/^btime/ { print $2 }' /proc/stat) + t / $(getconf CLK_TCK) ))
            }
            REC="$BASE/containers"
            touch "$REC"
            for id in $(docker ps -aq --no-trunc --filter label=com.microsoft.developer.usvc-dev.persistent=true); do
              cpid="$(docker inspect -f '{{index .Config.Labels "com.microsoft.developer.usvc-dev.creatorProcessId"}}' "$id" 2>/dev/null)"
              case "$cpid" in ''|*[!0-9]*) continue ;; esac
              # A creator that started after the container was made is a reused pid, not its creator.
              # (Locale-free: the start from /proc, not ps's localised lstart.)
              created="$(LC_ALL=C date -d "$(docker inspect -f '{{.Created}}' "$id" 2>/dev/null)" +%s 2>/dev/null)"
              started="$(__started "$cpid")"
              [ -n "$created" ] && [ -n "$started" ] && [ "$started" -gt "$((created + 2))" ] && continue
              __served_by "$cpid" || continue
              awk -v id="$id" '$NF == id { found = 1 } END { exit !found }' "$REC" || echo "$KEY $id" >> "$REC"
            done
            exit 0
            """), ct);
    }

    public async Task<string?> DashboardUrlAsync(string envKey, CancellationToken ct)
    {
        var r = await remote.RunScriptAsync(Script(envKey).Line("""
            pid="$(__env_pid "$ENV_DIR")" && __env_url "$pid"
            exit 0
            """), ct);
        return r.Ok && r.StdOut.Trim() is { Length: > 0 } url ? url : null;
    }
}
