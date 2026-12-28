using System.Text;
using CliWrap;
using CliWrap.Buffered;

namespace Flock;

public sealed record ScriptResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
    public string ErrorText => string.IsNullOrWhiteSpace(StdErr) ? StdOut.Trim() : StdErr.Trim();
}

/// <summary>
/// Result of a supervised job (build or shard). <see cref="OutputTail"/> is the end of its log on failure.
/// <see cref="HostLost"/>: the SSH connection failed (ssh exit 255) before the job reported, so the host is
/// unreachable and the job's own outcome is unknown.
/// </summary>
/// <param name="Unfinished">A build that may have left half-written output behind (<see cref="Remote.StartWorktreeAsync"/>).</param>
public sealed record JobResult(int ExitCode, string OutputTail, bool HostLost = false, bool Unfinished = false);

/// <summary>
/// Runs commands on one host: <c>bash -s</c> locally, <c>ssh host bash -s</c> otherwise. Scripts go on stdin with
/// their values base64-encoded (see <see cref="BashScript"/>). Long-running work goes through
/// <see cref="RunJobAsync"/>, which starts the process under <c>setsid</c> with a pidfile so it can be killed as a
/// process group by <see cref="KillJobAsync"/> from a separate connection.
/// </summary>
public sealed class Remote
{
    public const int ProbeConnectTimeoutSeconds = 3;
    public const int DefaultConnectTimeoutSeconds = 10;

    private readonly string? _localFlockHome;
    private readonly List<Task> _background = [];

    /// <param name="host">The host.</param>
    /// <param name="localFlockHome">
    /// Only for the local host: overrides <c>~/.flock</c> (used by tests). Ignored for SSH hosts.
    /// </param>
    public Remote(HostConfig host, string? localFlockHome = null)
    {
        Host = host;
        if (host.IsLocal)
            _localFlockHome = localFlockHome ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".flock");
    }

    public HostConfig Host { get; }

    public string Name => Host.Name;

    public static IReadOnlyList<string> SshOptions(int connectTimeoutSeconds) =>
    [
        "-o", "BatchMode=yes",
        "-o", $"ConnectTimeout={connectTimeoutSeconds}",
        "-o", "ServerAliveInterval=15",
        "-o", "ServerAliveCountMax=4",
    ];

    /// <summary>A script with the per-host preamble: FLOCK_HOME and the configured dotnet on PATH.</summary>
    public BashScript NewScript()
    {
        var s = new BashScript();
        if (_localFlockHome is not null)
            s.Var("FLOCK_HOME", _localFlockHome);
        else
            s.Line("FLOCK_HOME=\"$HOME/.flock\"");
        // MSBuild keeps its worker processes for 15 minutes for the next build of the same session. Every flock job has a
        // session of its own, so nothing ever reused them: each build left up to one idle process of 100 MB per CPU.
        s.Line("export MSBUILDDISABLENODEREUSE=1");
        // flock reads what dotnet prints (errors, crashes, tests when there is no TRX).
        s.Line("""
            __FLOCK_LANGUAGE="${DOTNET_CLI_UI_LANGUAGE-}"
            export DOTNET_CLI_UI_LANGUAGE=en
            """);

        if (Host.Dotnet is { } dotnet)
        {
            s.Var("FLOCK_DOTNET", dotnet);
            s.Line("""
                case "$FLOCK_DOTNET" in "~/"*) FLOCK_DOTNET="$HOME/${FLOCK_DOTNET#"~/"}" ;; esac
                if [[ "$FLOCK_DOTNET" == */* ]]; then
                  DOTNET_ROOT="$(dirname -- "$FLOCK_DOTNET")"; export DOTNET_ROOT
                  PATH="$DOTNET_ROOT:$PATH"; export PATH
                fi
                """);
        }
        return s;
    }

    private Command BashCommand(int connectTimeoutSeconds) =>
        Host.IsLocal
            ? Cli.Wrap("bash").WithArguments(["-s"])
            : Cli.Wrap("ssh").WithArguments([.. SshOptions(connectTimeoutSeconds), Host.Ssh!, "bash -s"]);

    /// <summary>Runs a short script and buffers its output. Cancelling kills the local bash/ssh process.</summary>
    public async Task<ScriptResult> RunScriptAsync(BashScript script, CancellationToken ct,
        int connectTimeoutSeconds = DefaultConnectTimeoutSeconds)
    {
        var result = await BashCommand(connectTimeoutSeconds)
            .WithStandardInputPipe(PipeSource.FromString(script.ToString()))
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        return new ScriptResult(result.ExitCode, result.StandardOutput, result.StandardError);
    }

    // ---------------------------------------------------------------- jobs (setsid + pidfile)

    /// <summary>At the end of what a failed job printed, when <c>dotnet</c> did not speak English: flock cannot read it.</summary>
    public const string OtherLanguage = "(dotnet printed this in another language than English, so a retry runs everything again)";

    /// <summary>Token in job command arguments that is replaced with the host's absolute run directory.</summary>
    public const string RunDirToken = "@FLOCK_RUN_DIR@";

    /// <summary>Token in job command arguments that is replaced with the host's absolute FLOCK_HOME (~/.flock).</summary>
    public const string FlockHomeToken = "@FLOCK_HOME@";

    /// <summary>
    /// Runs <paramref name="command"/> in <c>$FLOCK_HOME/&lt;workDir&gt;</c> as a supervised job: a new session
    /// (<c>setsid</c>) whose leader writes <c>runs/&lt;runId&gt;/&lt;job&gt;.pid</c>. Output goes to
    /// <c>&lt;job&gt;.log</c>. <paramref name="files"/> (name → content) are written into the run directory first;
    /// <see cref="RunDirToken"/> in arguments is replaced with that directory. When <paramref name="ct"/> fires, the
    /// job's process group is killed through the pidfile before this method throws
    /// <see cref="OperationCanceledException"/>. <paramref name="environment"/> is exported to the job.
    /// </summary>
    /// <param name="builds">The worktree the job builds in: marked until the build has come to its end (<see cref="StartWorktreeAsync"/>).</param>
    /// <param name="ownLanguage">The job sees the language settings flock was started with: tests may look at them.</param>
    public async Task<JobResult> RunJobAsync(string runId, string job, string workDir, IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string>? files, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, string? builds = null, bool ownLanguage = false)
    {
        // Every variable here is called __FLOCK_…: the shell would hand a new value of LOG or JOB on to tests whose user exported one.
        var script = NewScript()
            .Var("__FLOCK_RUN_ID", runId).Var("__FLOCK_JOB", job).Var("__FLOCK_WORKDIR", workDir).Var("__FLOCK_BUILDS", builds ?? "")
            .Var("__FLOCK_RUN_DIR_TOKEN", RunDirToken).Var("__FLOCK_HOME_TOKEN", FlockHomeToken)
            .Array("__FLOCK_CMD", command);
        if (ownLanguage)
            script.Var("__FLOCK_OTHER", OtherLanguage).Line("""
                if [ -n "$__FLOCK_LANGUAGE" ]; then DOTNET_CLI_UI_LANGUAGE="$__FLOCK_LANGUAGE"; else unset DOTNET_CLI_UI_LANGUAGE; fi
                """);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            if (!EnvFile.IsValidVariableName(name))
                throw new ArgumentException($"invalid environment variable name '{name}'", nameof(environment));
            script.Line("export " + name + "=\"$(__flock_d '" + BashScript.B64(value) + "')\"");
        }
        script
            .Line("""
                __flock_exit() { echo "__FLOCK_JOB_EXIT=$1"; exit "$1"; }
                __FLOCK_RUN_DIR="$FLOCK_HOME/runs/$__FLOCK_RUN_ID"
                mkdir -p "$__FLOCK_RUN_DIR" || __flock_exit 96
                __FLOCK_PIDFILE="$__FLOCK_RUN_DIR/$__FLOCK_JOB.pid"; __FLOCK_CANCEL="$__FLOCK_RUN_DIR/$__FLOCK_JOB.cancel"; __FLOCK_LOG="$__FLOCK_RUN_DIR/$__FLOCK_JOB.log"
                [ -e "$__FLOCK_CANCEL" ] && __flock_exit 143
                # When memory runs out, the kernel takes the tests before the agent, the desktop or anything else here.
                [ "$(cat /proc/self/oom_score_adj 2>/dev/null || echo 1000)" -ge 500 ] || echo 500 2>/dev/null > /proc/self/oom_score_adj || true
                """);
        foreach (var (name, content) in files ?? new Dictionary<string, string>())
        {
            if (!PlanParser.SafeName().IsMatch(name))
                throw new ArgumentException($"unsafe job file name '{name}'", nameof(files));
            // Content is decoded by builtins and a pipe, never passed as an exec argument (ARG_MAX/MAX_ARG_STRLEN).
            script.Var("__FLOCK_FILE", name)
                .Line("__flock_d '" + BashScript.B64(content) + "' > \"$__FLOCK_RUN_DIR/$__FLOCK_FILE\" || __flock_exit 95");
        }
        script.Line("""
                cd "$FLOCK_HOME/$__FLOCK_WORKDIR" || __flock_exit 97
                __FLOCK_I=0
                while [ "$__FLOCK_I" -lt "${#__FLOCK_CMD[@]}" ]; do
                  __flock_replace "$__FLOCK_RUN_DIR_TOKEN" "$__FLOCK_RUN_DIR" "${__FLOCK_CMD[$__FLOCK_I]}"
                  __flock_replace "$__FLOCK_HOME_TOKEN" "$FLOCK_HOME" "$__FLOCK_REPLACED"
                  __FLOCK_CMD[$__FLOCK_I]="$__FLOCK_REPLACED"; __FLOCK_I=$((__FLOCK_I + 1))
                done
                __FLOCK_MARK=
                if [ -n "$__FLOCK_BUILDS" ]; then
                  __FLOCK_MARK="$FLOCK_HOME/$__FLOCK_BUILDS.unfinished.$__FLOCK_RUN_ID.$__FLOCK_JOB"
                  echo "$__FLOCK_PIDFILE" > "$__FLOCK_MARK" || __flock_exit 95
                fi
                # A shell starts background commands with SIGINT and SIGQUIT ignored, and everything below them inherits that:
                # tests that interrupt a child process would fail here and pass under a plain dotnet test.
                ( trap - INT QUIT
                  __flock_setsid bash -c 'echo $$ > "$1"; [ -e "$2" ] && exit 143; shift 2; exec "$@"' flock-job \
                    "$__FLOCK_PIDFILE" "$__FLOCK_CANCEL" "${__FLOCK_CMD[@]}" ) > "$__FLOCK_LOG" 2>&1 < /dev/null &
                __FLOCK_CHILD=$!
                wait "$__FLOCK_CHILD"; __FLOCK_RC=$?
                rm -f "$__FLOCK_PIDFILE"
                # Compilers and NuGet write nothing half when they find an error. After any other one (a tool the build starts was
                # killed or failed, the disk is full) a file may be there that the next build takes for finished.
                if [ -n "$__FLOCK_MARK" ]; then
                  __FLOCK_SOUND=': error (CS|FS|BC|RZ|NU|NETSDK|CA|IDE|SYSLIB)[0-9]+|: error MSB(1003|1009|4019|4025|4236)' # those: it could not begin
                  if [ "$__FLOCK_RC" -eq 0 ] || { [ "$__FLOCK_RC" -lt 128 ] && [ ! -e "$__FLOCK_CANCEL" ] && grep -qE "$__FLOCK_SOUND" "$__FLOCK_LOG" \
                      && ! grep -E ': error ' "$__FLOCK_LOG" | grep -qvE "$__FLOCK_SOUND" && ! grep -q 'No space left on device' "$__FLOCK_LOG"; }; then rm -f "$__FLOCK_MARK"
                  else echo __FLOCK_JOB_UNFINISHED; fi
                fi
                if [ "$__FLOCK_RC" -ne 0 ]; then
                  tail -n 80 "$__FLOCK_LOG" >&2
                  case "${DOTNET_CLI_UI_LANGUAGE:-${LC_ALL:-${LC_MESSAGES:-${LANG:-}}}}" in ''|C|C.*|POSIX|en*) ;; *) echo "${__FLOCK_OTHER-}" >&2 ;; esac
                fi
                __flock_exit "$__FLOCK_RC"
                """);

        // The local ssh/bash process is only killed after the remote job has been killed (or after a grace period),
        // so the job never outlives us unnoticed.
        using var killLocal = new CancellationTokenSource();
        var run = RunScriptAsync(script, killLocal.Token);
        ScriptResult? result = null;
        try
        {
            result = await run.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        var reported = result is null ? null : ParseJobExit(result.StdOut);
        // ssh exits 255 for its own errors (connection refused, timed out, keep-alive lost). Our supervisor always
        // reports before exiting, so 255 without a report means the host, not the job, went away.
        var hostLost = !Host.IsLocal && !ct.IsCancellationRequested && reported is null && result is { ExitCode: SshErrorExit };
        if (hostLost)
        {
            // The job may still be running if the connection comes back; try to kill it, but in the background so
            // the shard can move to another host now. Awaited by DrainBackgroundAsync before flock exits.
            Track(KillJobAsync(runId, job));
        }
        else if (ct.IsCancellationRequested || reported is null)
        {
            // Either we are cancelling, or the supervisor died without reporting the job's exit (Ctrl-C reached the
            // local ssh/bash before our token fired). The job may still be running, so kill its process group.
            await KillJobAsync(runId, job);
            killLocal.CancelAfter(TimeSpan.FromSeconds(5));
            try { await run; } catch { /* the local process was killed or failed; nothing left to do */ }
        }

        ct.ThrowIfCancellationRequested();
        if (hostLost)
            return new JobResult(SshErrorExit, $"lost the connection to {Name} (ssh exit 255) before the job reported\n{PrivateFeed.Redact(result!.StdErr.Trim())}".Trim(), HostLost: true);
        if (reported is null)
            return new JobResult(result!.ExitCode is 0 ? -1 : result.ExitCode,
                $"job supervisor on {Name} exited with {result.ExitCode} without reporting the job's exit code; the job was killed\n{PrivateFeed.Redact(result.StdErr.Trim())}".Trim());
        return new JobResult(reported.Value, PrivateFeed.Redact(result!.StdErr.Trim()), Unfinished: result.StdOut.Contains("__FLOCK_JOB_UNFINISHED", StringComparison.Ordinal));
    }

    private const int SshErrorExit = 255;

    private void Track(Task task)
    {
        lock (_background)
            _background.Add(task);
    }

    /// <summary>Waits for background clean-up (kills sent to an unreachable host). Each has its own timeout.</summary>
    public Task DrainBackgroundAsync()
    {
        lock (_background)
            return Task.WhenAll(_background.ToArray());
    }

    private const string JobExitSentinel = "__FLOCK_JOB_EXIT=";

    private static int? ParseJobExit(string stdout)
    {
        var line = stdout.Split('\n', StringSplitOptions.TrimEntries).LastOrDefault(l => l.StartsWith(JobExitSentinel, StringComparison.Ordinal));
        return line is not null && int.TryParse(line.AsSpan(JobExitSentinel.Length), out var rc) ? rc : null;
    }

    /// <summary>
    /// Kills a job's process group (TERM, then KILL after 10 s). Leaves a cancel marker first, so a job that has
    /// not written its pidfile yet exits on its own instead of starting. Never throws; uses its own timeout.
    /// </summary>
    public async Task<bool> KillJobAsync(string runId, string job)
    {
        var script = NewScript().Var("RUN_ID", runId).Var("JOB", job).Line("""
            RUN_DIR="$FLOCK_HOME/runs/$RUN_ID"
            mkdir -p "$RUN_DIR"
            PIDFILE="$RUN_DIR/$JOB.pid"
            touch "$RUN_DIR/$JOB.cancel"
            [ -s "$PIDFILE" ] || exit 0
            pid="$(cat "$PIDFILE")"
            case "$pid" in ''|*[!0-9]*) exit 0 ;; esac
            # In a container whose first process does not reap, dead processes stay as zombies and still answer kill -0.
            alive() {
              kill -0 -- "-$pid" 2>/dev/null || return 1
              { if [ -d /proc/self ]; then cat /proc/[0-9]*/stat 2>/dev/null | sed 's/^.*) //'; else ps -Ao stat=,ppid=,pgid=; fi; } | awk -v g="$pid" '$3 == g && $1 !~ /^Z/ { f = 1 } END { exit !f }'
            }
            alive || exit 0
            kill -TERM -- "-$pid" 2>/dev/null
            for _ in $(seq 1 50); do
              alive || exit 0
              sleep 0.2
            done
            kill -KILL -- "-$pid" 2>/dev/null
            exit 0
            """);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var r = await RunScriptAsync(script, timeout.Token);
            return r.Ok;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- probe / layout

    public sealed record Load(double LoadAvg1, int Cpus);

    /// <summary>Reads loadavg1 and nproc; null when the host is unreachable.</summary>
    public async Task<Load?> ProbeAsync(CancellationToken ct)
    {
        var script = NewScript().Line("__flock_load");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var r = await RunScriptAsync(script, timeout.Token, ProbeConnectTimeoutSeconds);
            if (!r.Ok)
                return null;
            var parts = r.StdOut.Trim().Split(' ');
            return parts.Length == 2
                   && double.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var l)
                   && int.TryParse(parts[1], out var n)
                ? new Load(l, n)
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<ScriptResult> EnsureMirrorAsync(string repo, CancellationToken ct)
    {
        var script = NewScript().Var("REPO", repo).Line("""
            BASE="$FLOCK_HOME/$REPO"
            mkdir -p "$BASE" || exit 1
            [ -d "$BASE/mirror.git" ] || git init -q --bare "$BASE/mirror.git"
            # A push from a shallow clone (git clone --depth 1) is refused without this.
            [ "$(git -C "$BASE/mirror.git" config receive.shallowUpdate)" = true ] || git -C "$BASE/mirror.git" config receive.shallowUpdate true
            # A snapshot has every file as it is on disk (Snapshot.AddRawAsync): nothing converts it on its way out either.
            # A checkout from before that keeps what was converted, for git goes by a file's time: without its index it is written anew.
            RAW='* -text -filter -ident !working-tree-encoding'
            if [ "$(cat "$BASE/mirror.git/info/attributes" 2>/dev/null)" != "$RAW" ]; then
              rm -f "$BASE/mirror.git/worktrees/"*/index
              mkdir -p "$BASE/mirror.git/info" && echo "$RAW" > "$BASE/mirror.git/info/attributes.$$" && mv -f "$BASE/mirror.git/info/attributes.$$" "$BASE/mirror.git/info/attributes"
            fi
            """);
        return await RunScriptAsync(script, ct);
    }

    /// <summary>Push URL of the host's bare mirror.</summary>
    public string MirrorUrl(string repo) =>
        Host.IsLocal
            ? Path.Combine(_localFlockHome!, repo, "mirror.git")
            : $"ssh://{Host.Ssh}/~/.flock/{repo}/mirror.git";

    /// <summary>Pushes <paramref name="sha"/> to <c>refs/flock/&lt;runId&gt;</c> in the host's mirror.</summary>
    public async Task<ScriptResult> PushAsync(string repoRoot, string repo, string sha, string runId, CancellationToken ct)
    {
        var cmd = Cli.Wrap("git")
            .WithWorkingDirectory(repoRoot)
            // Not the submodules' commits to where those come from (submodule.recurse, push.recurseSubmodules).
            .WithArguments(["push", "--quiet", "--no-verify", "--no-signed", "--recurse-submodules=no", MirrorUrl(repo), $"{sha}:refs/flock/{runId}"])
            .WithValidation(CommandResultValidation.None);
        if (!Host.IsLocal)
            cmd = cmd.WithEnvironmentVariables(e => e.Set("GIT_SSH_COMMAND",
                "ssh " + string.Join(' ', SshOptions(DefaultConnectTimeoutSeconds))));
        var r = await cmd.ExecuteBufferedAsync(ct);
        return new ScriptResult(r.ExitCode, r.StandardOutput, r.StandardError);
    }

    /// <summary>
    /// Before the files of a run go into <paramref name="workDir"/>. MSBuild builds what is newer than its output, so output from
    /// before the clock was set back would pass for newer than any change, in whatever project of the graph: a worktree with a file
    /// written in the future is deleted, and everything is built anew. So it is when <paramref name="anew"/> says so. When a file
    /// was written is its ctime; its mtime may be any a test, a package or the repository gave it.
    /// It is deleted, too, when the last run was cut off while it wrote files or built there (<c>wt-N.unfinished.*</c>). NuGet, killed
    /// between its two files, takes the packages of one version for those of the next; a source file nobody listed yet would
    /// be compiled into every later build.
    /// And it is deleted when another repository was there: they share it when their folders have the same name, and what one built would
    /// stay among the other's output.
    /// Returns why it was deleted (null: it was not), and the machine's clock to compare with <see cref="ClockAsync"/> after the build.
    /// </summary>
    /// <param name="now">For tests: what counts as now.</param>
    /// <param name="repository">Tells one repository from another (<see cref="Git.RepositoryAsync"/>).</param>
    public async Task<(string? Deleted, ClockReading Clock)> StartWorktreeAsync(string workDir, bool anew, CancellationToken ct, DateTimeOffset? now = null, string? repository = null)
    {
        var before = await ClockAsync(ct);
        // Moved away first: what cannot be deleted (files a container wrote as root) must not stay in the way of the next checkout.
        var r = await RunScriptAsync(NewScript().Var("WORKDIR", workDir).Var("ANEW", anew ? "1" : "").Var("REPOSITORY", repository ?? "").Var("NOW", now?.ToLocalTime().ToString("yyyyMMddHHmm.ss", System.Globalization.CultureInfo.InvariantCulture) ?? "").Line("""
            WT="$FLOCK_HOME/$WORKDIR"
            __flock_old() { rm -rf -- "$1" 2>/dev/null || { find "$1" -type d ! -perm -700 -exec chmod u+rwx {} \;; rm -rf -- "$1"; } 2>/dev/null; }
            for OLD in "$WT".old.*; do [ -e "$OLD" ] && __flock_old "$OLD"; done
            UNFINISHED=; ROOT="$(cd -P "$WT" 2>/dev/null && pwd)"
            for MARK in "$WT".unfinished.*; do
              [ -e "$MARK" ] || continue
              UNFINISHED=1
              # That build may still be running when only the agent was killed.
              PIDFILE="$(cat "$MARK")"; PID=
              [ -n "$PIDFILE" ] && [ -s "$PIDFILE" ] && PID="$(cat "$PIDFILE")"
              case "$PID$ROOT" in "$ROOT"|"$PID"|*[!0-9]"$ROOT") continue ;; esac
              CWD="$(readlink "/proc/$PID/cwd" 2>/dev/null || lsof -a -p "$PID" -d cwd -Fn 2>/dev/null | sed -n 's/^n//p')" # macOS has no /proc
              case "$CWD/" in "$ROOT"/*) kill -KILL -- "-$PID" 2>/dev/null; sleep 1 ;; esac
            done
            OTHER=; [ -z "$REPOSITORY" ] || [ ! -f "$WT.repository" ] || [ "$(cat "$WT.repository")" = "$REPOSITORY" ] || OTHER=1
            # Only once what the other one left is gone: this may be cut off, too.
            __flock_mine() { [ -z "$REPOSITORY" ] || echo "$REPOSITORY" > "$WT.repository" || exit 1; }
            [ -d "$WT" ] || { rm -f -- "$WT".unfinished.*; __flock_mine; exit 0; }
            : > "$WT.now" || exit 1
            [ -z "$NOW" ] || touch -t "$NOW" "$WT.now" || exit 1
            WRITTEN=-cnewer; find "$WT.now" -cnewer "$WT.now" >/dev/null 2>&1 || WRITTEN=-newer # BusyBox
            FUTURE="$(find "$WT" -name node_modules -prune -o -type f "$WRITTEN" "$WT.now" -print 2>/dev/null | head -n 1)"
            rm -f "$WT.now"
            [ -n "$ANEW$FUTURE$UNFINISHED$OTHER" ] || { __flock_mine; exit 0; }
            : > "$WT.unfinished.moved" # should this be cut off
            rm -rf -- "$WT.state" "$WT.built" "$WT.files" "$WT.changed" "$WT.keep" "$WT.links"
            mv -- "$WT" "$WT.old.$$" || exit 1
            rm -f -- "$WT".unfinished.*
            __flock_mine
            __flock_old "$WT.old.$$"
            # What a warm environment serves from there is gone: it starts again.
            for FROM in "${WT%/*}"/env/*/worktree; do
              [ -f "$FROM" ] && [ "$(cat "$FROM")" = "$WORKDIR" ] && rm -f -- "$FROM" "${FROM%/*}/env.json"
            done
            if [ -n "$OTHER" ]; then printf 'another repository in a folder of the same name was tested here before (repoName in .flock.json gives one a place of its own)'
            elif [ -n "$UNFINISHED" ]; then printf 'the last run was cut off while it wrote or built here'
            elif [ -n "$FUTURE" ]; then printf '%s' "${FUTURE#"$WT/"} is from the future: this machine's clock was set back since the last run"; fi
            """), ct);
        if (!r.Ok)
            throw new InvalidOperationException($"could not look through the checkout {workDir}: {r.ErrorText}");
        return (r.StdOut.Length > 0 ? r.StdOut : null, before);
    }

    /// <param name="Offset">The machine's clock minus the time since it started, in seconds: constant unless somebody sets the clock.</param>
    /// <param name="SetBack">On this machine: how often its clock was set back since flock started, also when it was corrected at once.</param>
    public sealed record ClockReading(double? Offset, long SetBack)
    {
        public bool WentBackUntil(ClockReading later) => later.SetBack > SetBack || later.Offset < Offset - 1.5;
    }

    /// <summary>How often this machine's clock was set back; tests pretend it was.</summary>
    public Func<long> TimesSetBack { get; init; } = () => ClockWatch.SetBack;

    public async Task<ClockReading> ClockAsync(CancellationToken ct)
    {
        if (Host.IsLocal)
            return new ClockReading(null, TimesSetBack());
        var r = await RunScriptAsync(NewScript().Line("""
            read -r UP _ < /proc/uptime || exit 1
            NOW="$(date +%s.%N)"
            case "$NOW" in *[!0-9.]*|*.) NOW="$(date +%s)" ;; esac # BusyBox knows no nanoseconds
            echo "$NOW $UP"
            """), ct);
        if (!r.Ok)
            throw new InvalidOperationException($"could not read the machine's clock: {r.ErrorText}");
        return new ClockReading(r.StdOut.Trim().Split(' ') is [var now, var up]
            && double.TryParse(now, System.Globalization.CultureInfo.InvariantCulture, out var n) && double.TryParse(up, System.Globalization.CultureInfo.InvariantCulture, out var u) ? n - u : null, 0);
    }

    /// <summary>
    /// <c>__flock_files</c>: the files and folders below the current directory without those that are caches, whoever wrote them
    /// (<c>Fleet.Worktree</c>), one per line. What has a line break in its name is not among them: half a name may lead out of the checkout.
    /// What nobody may read is left out. <c>__flock_remove</c> deletes what such a list names, also from folders nobody may write to; what
    /// belongs to root (a container wrote it) stays.
    /// </summary>
    private const string FilesOfWorktree = """
        __flock_files() {
          LC_ALL=C find . \( -type d \( -name obj -o -name node_modules -o -name .playwright -o -name .local-browsers -o -name '.?*' ! -path '*/bin/*' \) -o -path ./.git -o -name '*
        *' \) -prune -o \( -type f -o -type l -o -type d \) "$@" -print 2>/dev/null || :
        }
        __flock_remove() {
          tr '\n' '\0' < "$1" | xargs -0 rm -rf -- 2>/dev/null
          while IFS= read -r LEFT; do
            [ -e "$LEFT" ] || [ -L "$LEFT" ] || continue
            [ -w "${LEFT%/*}" ] || chmod u+rwx "${LEFT%/*}"
            [ -L "$LEFT" ] || [ ! -d "$LEFT" ] || find "$LEFT" -type d ! -perm -700 -exec chmod u+rwx {} \;
            rm -rf -- "$LEFT"
          done < "$1" 2>/dev/null
          :
        }
        """;

    /// <summary>
    /// Notes which files and folders are there once everything is built and before the first test starts; the next
    /// <see cref="CheckoutAsync"/> deletes what has appeared since, and puts back what tests are known to change (<c>wt-N.volatile</c>):
    /// that is copied now to <c>wt-N.keep</c>.
    /// </summary>
    public async Task RecordBuiltAsync(string workDir, CancellationToken ct)
    {
        var r = await RunScriptAsync(NewScript().Var("WORKDIR", workDir).Line(FilesOfWorktree).Line("""
            WT="$FLOCK_HOME/$WORKDIR"
            # The last line tells that the disk had room for all of it.
            cd "$WT" && { __flock_files; echo ./; } > "$WT.files.new" && [ "$(head -n 1 "$WT.files.new")$(tail -n 1 "$WT.files.new")" = ../ ] || exit 1
            rm -rf -- "$WT.keep"
            if [ -s "$WT.volatile" ]; then
              while IFS= read -r FILE; do
                [ -e "$FILE" ] || [ -L "$FILE" ] || continue
                mkdir -p "$WT.keep/${FILE%/*}"
                if [ -L "$FILE" ]; then ln -s -- "$(readlink "$FILE")" "$WT.keep/$FILE"
                elif [ -d "$FILE" ]; then mkdir -p "$WT.keep/$FILE"
                else cp -p "$FILE" "$WT.keep/$FILE" || rm -f "$WT.keep/$FILE"; fi
              done < "$WT.volatile" 2>/dev/null
            fi
            mv -f "$WT.files.new" "$WT.files"
            """), ct);
        if (!r.Ok)
            throw new InvalidOperationException($"could not list what was built: {r.ErrorText}");
    }

    /// <summary>
    /// The built files that tests had changed or deleted for the first time, so that there was no copy to put back, and that this build
    /// did not make again: a target of the project's own may go by a note in <c>obj</c>. Those that are back are forgotten.
    /// </summary>
    public async Task<IReadOnlyList<string>> NotBuiltAgainAsync(string workDir, CancellationToken ct)
    {
        var r = await RunScriptAsync(NewScript().Var("WORKDIR", workDir).Line("""
            WT="$FLOCK_HOME/$WORKDIR"
            [ -s "$WT.changed" ] || exit 0
            cd "$WT" || exit 1
            while IFS= read -r FILE; do [ -e "$FILE" ] || [ -L "$FILE" ] || printf '%s\n' "$FILE"; done < "$WT.changed" > "$WT.changed.new"
            mv -f "$WT.changed.new" "$WT.changed" && cat "$WT.changed"
            """), ct);
        return r.Ok ? r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries) : throw new InvalidOperationException($"could not look through what was built: {r.ErrorText}");
    }

    /// <summary>
    /// Checks out <paramref name="sha"/> detached in worktree <c>wt-&lt;index&gt;</c>, creating it on first use. MSBuild sees a
    /// linked file with the timestamp of the link, so a link is then made as new as its file, and what lies in a linked directory
    /// as new as the link (as <c>Fleet.Worktree</c> does it).
    /// </summary>
    public async Task<ScriptResult> CheckoutAsync(string repo, int index, string sha, CancellationToken ct)
    {
        var script = NewScript().Var("REPO", repo).Var("WT_NAME", $"wt-{index}").Var("SHA", sha).Line(FilesOfWorktree).Line("""
            BASE="$FLOCK_HOME/$REPO"; MIRROR="$BASE/mirror.git"; WT="$BASE/$WT_NAME"
            : > "$WT.unfinished.files" || exit 1
            # An agent on this machine makes a repository of its own there.
            if [ -e "$WT/.git" ] && [ "$(cd "$WT" && cd -P "$(git rev-parse --git-common-dir 2>/dev/null)" && pwd)" = "$(cd -P "$MIRROR" && pwd)" ]; then
              # A warm environment that runs here has files of its own open; then nothing goes.
              for FROM in "$BASE"/env/*/worktree; do
                [ -f "$FROM" ] && [ "$(cat "$FROM")" = "$REPO/$WT_NAME" ] && PID="$(cat "${FROM%/*}/apphost.pid" 2>/dev/null)" && [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null && rm -f "$WT.files"
              done
              if [ "$(head -n 1 "$WT.files" 2>/dev/null)" = . ]; then
                # What the last run's tests left here goes, as Fleet.Worktree does it: a test that looks for a file finds the one from last time.
                # A folder of theirs goes as a whole. What they changed is put back, or goes, too: a build copies it again when it is not there.
                WRITTEN=-cnewer; find "$WT.files" -cnewer "$WT.files" >/dev/null 2>&1 || WRITTEN=-newer # BusyBox
                (
                  cd "$WT" && __flock_files > "$WT.there" && __flock_files ! -type d "$WRITTEN" "$WT.files" > "$WT.touched" &&
                  LC_ALL=C awk 'NR == FNR { built[$0]; next } !($0 in built) { came[$0]; up = $0; sub("/[^/]*$", "", up); if (!(up in came)) print }' "$WT.files" "$WT.there" > "$WT.left" &&
                  { echo ./; git -c core.quotePath=false ls-files | sed 's|^|./|'; } > "$WT.tracked" && # those the checkout below brings back
                  { LC_ALL=C awk 'NR == FNR { built[$0]; next } $0 in built' "$WT.files" "$WT.touched"
                    LC_ALL=C awk 'NR == FNR { there[$0]; next } !($0 in there)' "$WT.there" "$WT.files"; } |
                    LC_ALL=C awk 'NR == FNR { tracked[$0]; next } !($0 in tracked)' "$WT.tracked" - > "$WT.lost" &&
                  __flock_remove "$WT.left" && __flock_remove "$WT.touched" && ROOT="$(pwd -P)" &&
                  while IFS= read -r FILE; do
                    KEPT="$WT.keep/$FILE"
                    if [ -e "$KEPT" ] || [ -L "$KEPT" ]; then
                      mkdir -p "${FILE%/*}"
                      case "$(cd -P "${FILE%/*}" && pwd)/" in "$ROOT"/*) ;; *) continue ;; esac
                      if [ -L "$KEPT" ]; then ln -s -- "$(readlink "$KEPT")" "$FILE"
                      elif [ -d "$KEPT" ]; then mkdir -p "$FILE"
                      elif [ ! -e "$FILE" ] && [ ! -L "$FILE" ]; then cp -p "$KEPT" "$FILE" || rm -f "$FILE"; fi
                    fi
                    [ -e "$FILE" ] || [ -L "$FILE" ] || printf '%s\n' "$FILE" >> "$WT.changed"
                  done < "$WT.lost" 2>/dev/null || exit 1
                  cat "$WT.lost" "$WT.volatile" 2>/dev/null | LC_ALL=C sort -u > "$WT.volatile.new" && mv -f "$WT.volatile.new" "$WT.volatile"
                ) || exit 1
              fi
              rm -f "$WT.left" "$WT.there" "$WT.touched" "$WT.tracked" "$WT.lost" "$WT.files"
              git -C "$WT" checkout -q --detach -f "$SHA" && git -C "$WT" clean -fdq || {
                find "$WT" -type d ! -perm -700 -exec chmod u+rwx {} \; # a test left a folder nobody may write to
                git -C "$WT" checkout -q --detach -f "$SHA" && git -C "$WT" clean -fdq || exit 1
              }
            else
              rm -rf -- "$WT" "$WT.state" "$WT.built" "$WT.files" "$WT.changed" "$WT.keep" "$WT.links"
              git -C "$MIRROR" worktree prune
              git -C "$MIRROR" worktree add -q --detach "$WT" "$SHA" || exit 1
            fi
            git -C "$WT" ls-files -s -z | tr '\0' '\n' | LC_ALL=C grep -a '^120000 ' > "$WT.links.new"
            if [ -s "$WT.links.new" ] || [ -s "$WT.links" ]; then
              ROOT="$(cd -P "$WT" && pwd)" || exit 1
              SAME=; cmp -s "$WT.links.new" "$WT.links" && SAME=1
              STAMP="$WT.links.new"
              while IFS="$(printf '\t')" read -r _ LINK; do
                if [ -d "$WT/$LINK" ]; then
                  [ -n "$SAME" ] && continue
                  DIR="$(cd -P "$WT/$LINK" && pwd)" || continue
                  case "$DIR/" in "$ROOT"/*) (cd "$DIR" && git ls-files -z | xargs -0 touch -c -h -r "$STAMP" --) ;; esac
                elif [ -f "$WT/$LINK" ]; then
                  # -newer looks at the link itself.
                  FILE="$(readlink -f "$WT/$LINK")"
                  [ -n "$SAME" ] && [ -n "$(find "$WT/$LINK" -prune -newer "$FILE")" ] || touch -h -r "$STAMP" -- "$WT/$LINK"
                fi
              done < "$WT.links.new"
              mv -f "$WT.links.new" "$WT.links"
            fi
            rm -f "$WT.links.new" "$WT.unfinished.files"
            exit 0
            """);
        return await RunScriptAsync(script, ct);
    }

    /// <summary>Deletes <c>refs/flock/&lt;runId&gt;</c> from the host's mirror. Never throws.</summary>
    public async Task<bool> DeleteRefAsync(string repo, string runId)
    {
        var script = NewScript().Var("REPO", repo).Var("REF", $"refs/flock/{runId}").Line("""
            MIRROR="$FLOCK_HOME/$REPO/mirror.git"
            [ -d "$MIRROR" ] || exit 0
            git -C "$MIRROR" update-ref -d "$REF"
            """);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return (await RunScriptAsync(script, timeout.Token)).Ok;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Copies <c>~/.flock/runs/&lt;runId&gt;/&lt;fileName&gt;</c> from the host to <paramref name="localPath"/>.</summary>
    public async Task<bool> FetchAsync(string runId, string fileName, string localPath, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        if (Host.IsLocal)
        {
            var src = Path.Combine(_localFlockHome!, "runs", runId, fileName);
            if (!File.Exists(src))
                return false;
            File.Copy(src, localPath, overwrite: true);
            return true;
        }

        var r = await Cli.Wrap("scp")
            .WithArguments(["-q", .. SshOptions(DefaultConnectTimeoutSeconds), $"{Host.Ssh}:.flock/runs/{runId}/{fileName}", localPath])
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(ct);
        return r.ExitCode == 0 && File.Exists(localPath);
    }

    // ---------------------------------------------------------------- worktree locks

    /// <summary>
    /// Takes the first free worktree lock (<c>flock -n</c> on <c>wt-N.lock</c>) and holds it for as long as the
    /// returned lease lives: the lock is held by a remote bash that blocks reading its stdin, so it is released when
    /// the lease is disposed, when the connection drops, or when this process dies. Returns null if all
    /// <paramref name="poolSize"/> worktrees are taken.
    /// </summary>
    public async Task<LockLease?> AcquireWorktreeAsync(string repo, int poolSize, CancellationToken ct)
    {
        var script = NewScript().Var("REPO", repo).Var("POOL", poolSize.ToString()).Line("""
            BASE="$FLOCK_HOME/$REPO"
            mkdir -p "$BASE" || exit 1
            i=0
            while [ "$i" -lt "$POOL" ]; do
              exec 9>"$BASE/wt-$i.lock"
              if __flock_util -n 9; then
                echo "LOCKED $i"
                read -r _ || true
                exit 0
              fi
              exec 9>&-
              i=$((i + 1))
            done
            echo BUSY
            """);

        var lease = await HoldLockAsync(script, ct);
        if (lease is null)
            return null;
        lease.Index = int.Parse(lease.Status!.AsSpan(7));
        return lease;
    }

    /// <summary>
    /// Waits up to <paramref name="waitSeconds"/> for the warm-environment lock of <paramref name="repo"/>
    /// (<c>~/.flock/&lt;repo&gt;/env/.lock</c>), so that only one run at a time checks, builds or starts a host's
    /// environment. Returns null when the wait times out.
    /// </summary>
    public async Task<LockLease?> AcquireEnvLockAsync(string repo, int waitSeconds, CancellationToken ct)
    {
        var script = NewScript().Var("REPO", repo).Var("WAIT", waitSeconds.ToString()).Line("""
            DIR="$FLOCK_HOME/$REPO/env"
            mkdir -p "$DIR" || exit 1
            exec 9>"$DIR/.lock"
            if __flock_util -w "$WAIT" 9; then
              echo "LOCKED 0"
              read -r _ || true
              exit 0
            fi
            echo BUSY
            """);
        return await HoldLockAsync(script, ct);
    }

    /// <summary>
    /// Runs a lock script that prints <c>LOCKED …</c> and then blocks reading stdin, or prints <c>BUSY</c>. The lock
    /// is held by that remote bash, so it is released when the lease is disposed, when the connection drops, or when
    /// this process dies.
    /// </summary>
    private async Task<LockLease?> HoldLockAsync(BashScript script, CancellationToken ct)
    {
        var release = new CancellationTokenSource();
        var kill = new CancellationTokenSource();
        var firstLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderr = new StringBuilder();
        var scriptBytes = Encoding.UTF8.GetBytes(script.ToString());

        var stdin = PipeSource.Create(async (stream, token) =>
        {
            await stream.WriteAsync(scriptBytes, token);
            await stream.FlushAsync(token);
            // Keep stdin open until released; returning closes it, which ends the remote `read`.
            try { await Task.Delay(Timeout.Infinite, release.Token).WaitAsync(token); }
            catch (OperationCanceledException) { }
        });

        Task<CommandResult> process;
        try
        {
            process = BashCommand(DefaultConnectTimeoutSeconds)
                .WithStandardInputPipe(stdin)
                .WithStandardOutputPipe(PipeTarget.ToDelegate(line => firstLine.TrySetResult(line)))
                .WithStandardErrorPipe(PipeTarget.ToStringBuilder(stderr))
                .WithValidation(CommandResultValidation.None)
                .ExecuteAsync(kill.Token);
        }
        catch
        {
            release.Dispose();
            kill.Dispose();
            throw;
        }

        var lease = new LockLease(this, process, release, kill);
        try
        {
            var done = await Task.WhenAny(firstLine.Task, process).WaitAsync(ct);
            if (done == firstLine.Task && firstLine.Task.Result.StartsWith("LOCKED ", StringComparison.Ordinal)
                && int.TryParse(firstLine.Task.Result.AsSpan(7), out _))
            {
                lease.Status = firstLine.Task.Result;
                return lease;
            }

            await lease.DisposeAsync();
            if (firstLine.Task.IsCompletedSuccessfully && firstLine.Task.Result == "BUSY")
                return null;
            throw new InvalidOperationException(
                $"could not take a lock on {Name}: {stderr.ToString().Trim()}".TrimEnd(' ', ':'));
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
    }
}

/// <summary>A held lock (worktree or environment). Disposing releases it (gracefully, then by killing the holder).</summary>
public sealed class LockLease : IAsyncDisposable
{
    private readonly Remote _remote;
    private readonly Task<CommandResult> _holder;
    private readonly CancellationTokenSource _release;
    private readonly CancellationTokenSource _kill;
    private int _disposed;

    internal LockLease(Remote remote, Task<CommandResult> holder, CancellationTokenSource release, CancellationTokenSource kill)
    {
        _remote = remote;
        _holder = holder;
        _release = release;
        _kill = kill;
    }

    public int Index { get; internal set; } = -1;

    /// <summary>The first line the holder script printed (<c>LOCKED …</c>).</summary>
    public string? Status { get; internal set; }

    /// <summary>True while the lock-holder process is alive (the lock is held).</summary>
    public bool IsHeld => !_holder.IsCompleted;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        try
        {
            await _release.CancelAsync();
            try { await _holder.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException) { await _kill.CancelAsync(); }
            catch { /* already gone */ }
            try { await _holder; } catch { /* killed */ }
        }
        finally
        {
            _release.Dispose();
            _kill.Dispose();
        }
    }
}
