using CliWrap.Buffered;

namespace Flock.Fleet;

/// <summary>The warm environments under a flock home, as the agent reports them.</summary>
public static class WarmEnvScan
{
    public static WarmEnvInfo[] Scan(string flockHome)
    {
        var result = new List<WarmEnvInfo>();
        if (!Directory.Exists(flockHome))
            return [];
        try
        {
            foreach (var envRoot in Directory.EnumerateDirectories(flockHome).Select(r => Path.Combine(r, "env")).Where(Directory.Exists))
            {
                var repo = Path.GetFileName(Path.GetDirectoryName(envRoot)!);
                foreach (var dir in Directory.EnumerateDirectories(envRoot))
                {
                    var pidFile = Path.Combine(dir, "apphost.pid");
                    if (!File.Exists(pidFile))
                        continue;
                    var alive = int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid) && Directory.Exists($"/proc/{pid}");
                    var ready = false;
                    var envJson = Path.Combine(dir, "env.json");
                    if (alive && File.Exists(envJson))
                    {
                        try { ready = EnvFile.Parse(File.ReadAllText(envJson)).Ready; }
                        catch (EnvFileException) { }
                    }
                    var ports = File.Exists(Path.Combine(dir, "ports.json")) ? EnvPorts.TryParse(File.ReadAllText(Path.Combine(dir, "ports.json"))) : null;
                    result.Add(new WarmEnvInfo(repo, Path.GetFileName(dir), alive, ready, ports is null ? null : $":{ports.Dashboard}"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result.ToArray();
    }
}
