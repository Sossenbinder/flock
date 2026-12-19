namespace Flock.Fleet;

/// <summary>
/// Whether this machine has the tools a plan requires (<see cref="Shard.Requires"/>). A requirement is a command
/// name looked up on <c>PATH</c> (<c>ffmpeg</c>), or a path, where <c>~/</c> is the home directory and the last
/// segment may hold <c>*</c> (<c>~/.cache/ms-playwright/chromium-*</c>). Results are cached for a few minutes.
/// </summary>
public sealed class ToolCheck(Func<string?>? path = null, string? home = null)
{
    private readonly Func<string?> _path = path ?? (() => Environment.GetEnvironmentVariable("PATH"));
    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly Dictionary<string, (bool Present, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    /// <summary>The requirements checked so far and whether each was present.</summary>
    public IReadOnlyDictionary<string, bool> Known
    {
        get
        {
            lock (_cache)
                return _cache.ToDictionary(k => k.Key, k => k.Value.Present, StringComparer.Ordinal);
        }
    }

    public string[] Missing(IEnumerable<string> requirements) =>
        requirements.Distinct(StringComparer.Ordinal).Where(r => !Has(r)).Order(StringComparer.Ordinal).ToArray();

    public bool Has(string requirement)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(requirement, out var c) && DateTimeOffset.UtcNow - c.At < CacheFor)
                return c.Present;
            var present = Check(requirement);
            _cache[requirement] = (present, DateTimeOffset.UtcNow);
            return present;
        }
    }

    private bool Check(string requirement)
    {
        if (requirement.Contains('/') || requirement.StartsWith('~'))
        {
            var full = requirement.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(_home, requirement[2..]) : requirement;
            var dir = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return false;
            if (!name.Contains('*'))
                return File.Exists(full) || Directory.Exists(full);
            return Directory.EnumerateFileSystemEntries(dir, name).Any();
        }
        foreach (var d in (_path() ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(d, requirement);
            if (File.Exists(candidate) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & UnixFileMode.UserExecute) != 0))
                return true;
        }
        return false;
    }
}
