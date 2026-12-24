namespace Flock.Fleet;

/// <summary>
/// Whether this machine has the tools a plan requires (<see cref="Shard.Requires"/>). A requirement is a command
/// name looked up on <c>PATH</c> (<c>ffmpeg</c>), or a path, where <c>~/</c> is the home directory and the last
/// segment may hold <c>*</c> (<c>~/.cache/ms-playwright/chromium-*</c>). Results are cached for a few minutes.
/// </summary>
public sealed class ToolCheck(Func<string?>? path = null, string? home = null, Func<string, string>? ldd = null)
{
    private readonly Func<string?> _path = path ?? (() => Environment.GetEnvironmentVariable("PATH"));
    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly Dictionary<string, (bool Present, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    /// <summary>What was missing is looked for again sooner: the owner may just have installed it.</summary>
    public static readonly TimeSpan MissingFor = TimeSpan.FromSeconds(5);

    /// <summary>The requirements checked in the last <see cref="CacheFor"/> and whether each was present.</summary>
    public IReadOnlyDictionary<string, bool> Known
    {
        get
        {
            lock (_cache)
            {
                foreach (var stale in _cache.Where(k => DateTimeOffset.UtcNow - k.Value.At >= CacheFor).Select(k => k.Key).ToList())
                    _cache.Remove(stale);
                return _cache.ToDictionary(k => k.Key, k => k.Value.Present, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>A requirement that is a path rather than a command name.</summary>
    public static bool IsPath(string requirement) => requirement.Contains('/') || requirement.StartsWith('~');

    /// <summary>Glob characters, allowed in a path's last segment only.</summary>
    public static readonly char[] GlobChars = ['*', '?'];

    /// <summary>Drops cached answers, so the next check looks again (after an install).</summary>
    public void Forget(IEnumerable<string> requirements)
    {
        lock (_cache)
            foreach (var r in requirements)
                _cache.Remove(r);
    }

    public string[] Missing(IEnumerable<string> requirements) =>
        requirements.Distinct(StringComparer.Ordinal).Where(r => !Has(r)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The system libraries a Playwright Chromium that is here cannot start without; empty for anything else.</summary>
    public IReadOnlyList<string> MissingLibraries(string requirement) =>
        ToolInstaller.PlaywrightBrowser(requirement)?.StartsWith("chromium", StringComparison.Ordinal) == true
        && Find(requirement) is { } folder && BrowserLibraries.Program(folder) is { } program
            ? BrowserLibraries.NotFound((ldd ?? BrowserLibraries.Ldd)(program))
            : [];

    public bool Has(string requirement)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(requirement, out var c) && DateTimeOffset.UtcNow - c.At < (c.Present ? CacheFor : MissingFor))
                return c.Present;
            var present = Check(requirement);
            _cache[requirement] = (present, DateTimeOffset.UtcNow);
            return present;
        }
    }

    private bool Check(string requirement)
    {
        if (IsPath(requirement))
            return Find(requirement) is not null && MissingLibraries(requirement).Count == 0;
        foreach (var d in (_path() ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(d, requirement);
            if (File.Exists(candidate) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & UnixFileMode.UserExecute) != 0))
                return true;
        }
        return false;
    }

    /// <summary>The file or folder a path requirement names (the first a glob matches), or null.</summary>
    private string? Find(string requirement)
    {
        var full = requirement == "~" ? _home
            : requirement.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(_home, requirement[2..])
            : requirement;
        var dir = Path.GetDirectoryName(full);
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return null;
        if (name.IndexOfAny(GlobChars) < 0)
            return File.Exists(full) || Directory.Exists(full) ? full : null;
        return Directory.EnumerateFileSystemEntries(dir, name).FirstOrDefault();
    }
}
