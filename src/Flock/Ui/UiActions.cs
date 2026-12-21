using System.Diagnostics;

namespace Flock;

/// <summary>A <c>flock test</c> that <c>flock ui</c> started; its output goes to <see cref="Log"/>.</summary>
public sealed record Launch(string Id, string Repo, string Mode, DateTimeOffset StartedAt, int Pid, string Log, IReadOnlyList<string> Command);

/// <summary>
/// What <c>flock ui</c> may change: start a <c>flock test</c> in a repository and stop a run of this machine. Both
/// only on loopback (UiServer refuses them with <c>--lan</c>).
/// </summary>
public sealed class UiActions(RunStore store, string? fleetFile)
{
    public static readonly string[] Modes = ["auto", "fleet", "ssh", "local"];

    private readonly List<Launch> _launches = [];
    private readonly Lock _gate = new();

    /// <summary>The command that starts a run (the same flock as this one): for the page, and for <see cref="Start"/>.</summary>
    public IReadOnlyList<string> TestCommand(string mode)
    {
        var args = new List<string>(Fleet.FleetCommand.CurrentFlockCommand()) { "test" };
        if (mode != "auto")
            args.Add("--" + mode);
        if (fleetFile is not null && mode is "auto" or "fleet")
            args.AddRange(["--fleet-file", fleetFile]);
        return args;
    }

    /// <summary>
    /// Starts <c>flock test</c> in <paramref name="repo"/>, detached (setsid), so the run outlives <c>flock ui</c>.
    /// Returns an error for the page instead when the repository or mode is not acceptable.
    /// </summary>
    public (Launch? Launch, string? Error) Start(string? repo, string? mode)
    {
        mode ??= "auto";
        if (!Modes.Contains(mode))
            return (null, $"mode must be one of {string.Join(", ", Modes)}");
        if (string.IsNullOrWhiteSpace(repo) || !Path.IsPathFullyQualified(repo))
            return (null, "repo must be an absolute path");
        repo = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo));
        if (!Directory.Exists(repo))
            return (null, $"{repo} does not exist");
        if (!Directory.Exists(Path.Combine(repo, ".git")) && !File.Exists(Path.Combine(repo, ".git")))
            return (null, $"{repo} is not the top of a git repository");
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return (null, "starting runs from the page needs Linux or macOS");

        var dir = Path.Combine(store.Root, "launches");
        Directory.CreateDirectory(dir);
        var id = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var log = Path.Combine(dir, id + ".log");
        var command = TestCommand(mode);
        // sh writes flock's exit code after its output; setsid (Linux) keeps the run alive when flock ui stops.
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsLinux() ? "setsid" : "/bin/sh",
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardInput = true,
        };
        if (OperatingSystem.IsLinux())
            psi.ArgumentList.Add("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("log=\"$1\"; shift; \"$@\" > \"$log\" 2>&1 < /dev/null; echo \"flock ui: exit code $?\" >> \"$log\"");
        psi.ArgumentList.Add("flock-ui-launch");
        psi.ArgumentList.Add(log);
        foreach (var a in command)
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi);
        if (p is null)
            return (null, "could not start flock test");
        p.StandardInput.Close();
        var launch = new Launch(id, repo, mode, DateTimeOffset.Now, p.Id, log, command);
        lock (_gate)
        {
            _launches.Insert(0, launch);
            if (_launches.Count > 20)
                _launches.RemoveAt(_launches.Count - 1);
        }
        return (launch, null);
    }

    /// <summary>This server's launches, newest first, with the tail of their output and whether they still run.</summary>
    public IReadOnlyList<object> Launches()
    {
        List<Launch> list;
        lock (_gate)
            list = [.. _launches];
        return list.Select(l =>
        {
            var tail = Tail(l.Log, 30);
            var exit = tail.LastOrDefault(x => x.StartsWith("flock ui: exit code ", StringComparison.Ordinal));
            return (object)new
            {
                l.Id, l.Repo, l.Mode, l.StartedAt, l.Command,
                running = exit is null,
                exitCode = exit is null ? (int?)null : int.TryParse(exit["flock ui: exit code ".Length..], out var c) ? c : null,
                tail = tail.Where(x => x != exit).ToList(),
            };
        }).ToList();
    }

    /// <summary>
    /// Stops a running run of this machine the way Ctrl-C does (SIGTERM: flock cancels and cleans up). Returns an error
    /// for the page when the run is not running here.
    /// </summary>
    public string? Stop(string runId)
    {
        if (store.ReadMeta(runId) is not { } meta)
            return $"no run '{runId}'";
        if (RunStore.EffectiveState(meta) != RunStates.Running)
            return $"run {runId} is not running";
        if (meta.Pid == Environment.ProcessId)
            return "that run belongs to this process";
        if (OperatingSystem.IsWindows())
            return "stopping runs from the page needs Linux or macOS";
        using var kill = Process.Start(new ProcessStartInfo("kill", ["-TERM", meta.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)])
        {
            UseShellExecute = false,
            RedirectStandardError = true,
        });
        if (kill is null)
            return "could not run kill";
        kill.WaitForExit(5000);
        return kill.HasExited && kill.ExitCode == 0 ? null : $"kill failed: {kill.StandardError.ReadToEnd().Trim()}";
    }

    /// <summary>A command line to copy into a POSIX shell.</summary>
    public static string Shell(IEnumerable<string> args) => string.Join(' ', args.Select(ShellQuote));

    public static string ShellQuote(string a) =>
        a.Length > 0 && a.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:,+@%".Contains(c)) ? a : "'" + a.Replace("'", "'\\''") + "'";

    private static List<string> Tail(string path, int lines)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - 16 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(fs);
            var all = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (start > 0 && all.Count > 0)
                all.RemoveAt(0);
            if (all.Count > 0 && all[^1].Length == 0)
                all.RemoveAt(all.Count - 1);
            return all.TakeLast(lines).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
