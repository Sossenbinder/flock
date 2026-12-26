namespace Flock.Fleet;

/// <summary>
/// What an always-on agent throws away so its disk does not fill up: logs, settings and TRX files of old runs
/// (<c>runs/&lt;runId&gt;</c>, <c>fleet-results/&lt;runId&gt;</c>; the client has its own copy of the results), and the AppHost builds of
/// warm environments no run has used since (<c>&lt;repo&gt;/env/&lt;envKey&gt;</c>).
/// </summary>
public static class Housekeeping
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    /// <summary>Deletes what is older than <see cref="MaxAge"/>; returns how many runs and environments. Never throws for a file it may not delete.</summary>
    public static (int Runs, int Environments) Collect(string flockHome, string resultsDir, DateTime nowUtc)
    {
        var runs = Directories(Path.Combine(flockHome, "runs")).Where(d => StateDir.IsValidRunId(Path.GetFileName(d)) && Old(d, nowUtc)).Count(Delete);
        foreach (var dir in Directories(resultsDir).Where(d => StateDir.IsValidRunId(Path.GetFileName(d)) && Old(d, nowUtc)))
            Delete(dir);
        return (runs, Directories(flockHome).Sum(repo => Environments(Path.Combine(repo, "env"), nowUtc)));
    }

    private static int Environments(string dir, DateTime nowUtc)
    {
        if (!File.Exists(Path.Combine(dir, ".lock")))
            return 0;
        try
        {
            // The lock a run holds while it checks, builds or starts an environment: flock(2), as util-linux' flock takes it.
            using var held = new FileStream(Path.Combine(dir, ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return Directories(dir).Where(d => EnvKeyName(Path.GetFileName(d)) && Old(d, nowUtc) && !Alive(d)).Count(Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>How long the client keeps TRX files (12 MB per run for about 5,900 tests); summaries, timings and the UI's history stay.</summary>
    public static readonly TimeSpan KeepTrx = TimeSpan.FromDays(30);

    /// <summary>Deletes the TRX files of runs older than <see cref="KeepTrx"/> under a repository's <c>.flock/runs</c>. Returns how many.</summary>
    public static int DropOldTrx(string runsDir, DateTime nowUtc)
    {
        var dropped = 0;
        foreach (var run in Directories(runsDir).Where(d => StateDir.IsValidRunId(Path.GetFileName(d)) && nowUtc - Directory.GetLastWriteTimeUtc(d) > KeepTrx))
        {
            try
            {
                foreach (var trx in Directory.GetFiles(run, "*.trx", SearchOption.AllDirectories))
                {
                    File.Delete(trx);
                    dropped++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return dropped;
    }

    /// <summary>The newest of a directory and the files directly in it: a run's logs, an environment's env.json and apphost.log.</summary>
    private static bool Old(string dir, DateTime nowUtc)
    {
        try
        {
            var newest = new DirectoryInfo(dir).EnumerateFileSystemInfos().Select(e => e.LastWriteTimeUtc).Append(Directory.GetLastWriteTimeUtc(dir)).Max();
            return nowUtc - newest > MaxAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>An AppHost may stay up, and be reused, for weeks without writing anything. A pid that was given to another process only keeps the directory longer.</summary>
    private static bool Alive(string environment)
    {
        try
        {
            return int.TryParse(File.ReadAllText(Path.Combine(environment, "apphost.pid")).Trim(), out var pid) && Directory.Exists($"/proc/{pid}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool EnvKeyName(string name) => name.Length == 16 && name.All(char.IsAsciiHexDigitLower);

    private static string[] Directories(string dir)
    {
        try { return Directory.Exists(dir) ? Directory.GetDirectories(dir) : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool Delete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
