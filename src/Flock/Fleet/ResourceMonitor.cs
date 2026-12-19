using System.Globalization;
using System.Runtime.CompilerServices;
using Orleans.Statistics;

namespace Flock.Fleet;

/// <summary>One reading of a machine's resources.</summary>
/// <param name="Cpus">CPUs this machine (or container) may use: the cgroup CPU quota, else the CPU count.</param>
/// <param name="CpuLoad">Share of <paramref name="Cpus"/> in use, 0..1, smoothed over a few samples.</param>
/// <param name="RawCpuLoad">The same over the last interval only, unsmoothed (for decisions that must not lag).</param>
public sealed record ResourceSample(double Cpus, double CpuLoad, long MemoryTotalMb, long MemoryAvailableMb, string Source, double RawCpuLoad = 0);

/// <summary>
/// Samples CPU and memory of the whole machine, or of the whole container when the agent runs in one: every process
/// counts (builds, <c>dotnet test</c>, anything else), not just the agent. Inside a container (cgroup v2 namespace
/// root, <c>/proc/self/cgroup</c> is <c>0::/</c>) it reads the cgroup's <c>cpu.stat</c>, <c>cpu.max</c>,
/// <c>memory.current</c> and <c>memory.max</c>; on a bare machine <c>/proc/stat</c> and <c>/proc/meminfo</c>.
/// </summary>
public sealed class ResourceMonitor
{
    private readonly string _cgroup;
    private readonly bool _useCgroup;
    private long _lastUsageUsec = -1;
    private double _lastWallUsec;
    private (long Busy, long Total) _lastProc = (-1, -1);
    private double _smoothed = -1;
    private double _raw;
    private readonly object _gate = new();

    private readonly Func<double> _wallMicroseconds;

    /// <param name="wallMicroseconds">Monotonic clock in microseconds (tests pass their own).</param>
    public ResourceMonitor(string cgroupRoot = "/sys/fs/cgroup", string? procSelfCgroup = "/proc/self/cgroup",
        Func<double>? wallMicroseconds = null)
    {
        _cgroup = cgroupRoot;
        _wallMicroseconds = wallMicroseconds
            ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency);
        var self = procSelfCgroup is not null && File.Exists(procSelfCgroup) ? File.ReadAllText(procSelfCgroup).Trim() : "";
        var forced = Environment.GetEnvironmentVariable("FLOCK_AGENT_RESOURCES");
        _useCgroup = forced switch
        {
            "cgroup" => true,
            "proc" => false,
            _ => self == "0::/" && File.Exists(Path.Combine(cgroupRoot, "cpu.stat")),
        };
    }

    public ResourceSample Latest { get; private set; } = new(Environment.ProcessorCount, 0, 0, 0, "none");

    /// <summary>
    /// Processes the kernel's out-of-memory killer has killed so far: in this container's cgroup
    /// (<c>memory.events</c> <c>oom_kill</c>), or machine-wide (<c>/proc/vmstat</c> <c>oom_kill</c>). Null when unknown.
    /// </summary>
    public long? OomKills()
    {
        try
        {
            var (path, key) = _useCgroup ? (Path.Combine(_cgroup, "memory.events"), "oom_kill ") : ("/proc/vmstat", "oom_kill ");
            if (!File.Exists(path))
                return null;
            foreach (var line in File.ReadLines(path))
                if (line.StartsWith(key, StringComparison.Ordinal))
                    return long.Parse(line.AsSpan(key.Length), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Takes a reading. Call every second or two; the CPU figure is the use since the previous call.</summary>
    public ResourceSample Sample()
    {
        lock (_gate)
        {
            try
            {
                var (cpus, raw) = _useCgroup ? CgroupCpu() : ProcCpu();
                if (raw >= 0)
                {
                    _smoothed = _smoothed < 0 ? raw : 0.5 * _smoothed + 0.5 * raw;
                    _raw = raw;
                }
                var (total, available) = _useCgroup ? CgroupMemory() : ProcMemory();
                Latest = new ResourceSample(Math.Round(cpus, 2), Math.Round(Math.Clamp(_smoothed < 0 ? 0 : _smoothed, 0, 1), 3),
                    total / (1024 * 1024), available / (1024 * 1024), _useCgroup ? "cgroup" : "proc",
                    Math.Round(Math.Clamp(_raw, 0, 1), 3));
            }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
            {
                // Keep the last reading.
            }
            return Latest;
        }
    }

    private (double Cpus, double Load) CgroupCpu()
    {
        var cpus = (double)Environment.ProcessorCount;
        var max = Path.Combine(_cgroup, "cpu.max");
        if (File.Exists(max))
        {
            var parts = File.ReadAllText(max).Trim().Split(' ');
            if (parts.Length == 2 && parts[0] != "max"
                && long.TryParse(parts[0], out var quota) && long.TryParse(parts[1], out var period) && period > 0)
                cpus = Math.Min(cpus, (double)quota / period);
        }

        long usage = -1;
        foreach (var line in File.ReadLines(Path.Combine(_cgroup, "cpu.stat")))
            if (line.StartsWith("usage_usec ", StringComparison.Ordinal))
                usage = long.Parse(line.AsSpan(11), CultureInfo.InvariantCulture);
        var now = _wallMicroseconds();
        double load = -1;
        if (_lastUsageUsec >= 0 && usage >= _lastUsageUsec)
        {
            var wallUsec = now - _lastWallUsec;
            if (wallUsec > 0)
                load = (usage - _lastUsageUsec) / (wallUsec * cpus);
        }
        _lastUsageUsec = usage;
        _lastWallUsec = now;
        return (cpus, load);
    }

    private (double Cpus, double Load) ProcCpu()
    {
        var first = File.ReadLines("/proc/stat").First();
        var f = first.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(v => long.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        var idle = f[3] + (f.Length > 4 ? f[4] : 0);
        var total = f.Take(Math.Min(f.Length, 8)).Sum();
        double load = -1;
        if (_lastProc.Total >= 0 && total > _lastProc.Total)
            load = (double)(total - idle - _lastProc.Busy) / (total - _lastProc.Total);
        _lastProc = (total - idle, total);
        return (Environment.ProcessorCount, load);
    }

    private (long Total, long Available) CgroupMemory()
    {
        var (hostTotal, hostAvailable) = ProcMemory();
        var maxText = File.Exists(Path.Combine(_cgroup, "memory.max")) ? File.ReadAllText(Path.Combine(_cgroup, "memory.max")).Trim() : "max";
        var current = File.Exists(Path.Combine(_cgroup, "memory.current"))
            ? long.Parse(File.ReadAllText(Path.Combine(_cgroup, "memory.current")).Trim(), CultureInfo.InvariantCulture)
            : 0;
        // Page cache the kernel can drop is not "used" for our purpose.
        long inactiveFile = 0;
        var stat = Path.Combine(_cgroup, "memory.stat");
        if (File.Exists(stat))
            foreach (var line in File.ReadLines(stat))
                if (line.StartsWith("inactive_file ", StringComparison.Ordinal))
                    inactiveFile = long.Parse(line.AsSpan(14), CultureInfo.InvariantCulture);
        if (maxText == "max" || !long.TryParse(maxText, out var max))
            return (hostTotal, hostAvailable);
        var used = Math.Max(0, current - inactiveFile);
        return (max, Math.Max(0, Math.Min(max - used, hostAvailable)));
    }

    private static (long Total, long Available) ProcMemory()
    {
        long total = 0, available = 0;
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                total = KiB(line);
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                available = KiB(line);
        }
        return (total, available);

        static long KiB(string line) =>
            long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
    }
}

/// <summary>
/// Feeds Orleans the machine's numbers instead of the silo process's. Orleans' own provider reads the
/// <c>System.Runtime</c> <c>cpu-usage</c> counter and GC memory, which see the agent process only: builds, test
/// processes and containers are invisible to it, so <c>[ResourceOptimizedPlacement]</c> would place by noise.
/// <see cref="EnvironmentStatistics"/> has no public constructor in Orleans 10.4, hence the accessor.
/// </summary>
public sealed class MachineStatisticsProvider(ResourceMonitor monitor) : IEnvironmentStatisticsProvider
{
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern EnvironmentStatistics Create(float cpuUsagePercentage, float rawCpuUsagePercentage, long memoryUsageBytes,
        long rawMemoryUsageBytes, long availableMemoryBytes, long rawAvailableMemoryBytes, long maximumAvailableMemoryBytes);

    public EnvironmentStatistics GetEnvironmentStatistics()
    {
        var s = monitor.Latest;
        var total = s.MemoryTotalMb * 1024 * 1024;
        var available = s.MemoryAvailableMb * 1024 * 1024;
        var cpu = (float)(s.CpuLoad * 100);
        return Create(cpu, cpu, total - available, total - available, available, available, total);
    }
}
