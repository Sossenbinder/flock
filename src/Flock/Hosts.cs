using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flock;

/// <summary>
/// One entry of ~/.config/flock/hosts.json. A host without <see cref="Ssh"/> is the local machine.
/// <see cref="Dotnet"/> is the dotnet executable on that host (default: <c>dotnet</c> from PATH); a leading
/// <c>~/</c> means the host user's home.
/// </summary>
public sealed record HostConfig(string Name, string? Ssh, int Slots, string? Dotnet = null)
{
    public bool IsLocal => Ssh is null;
}

public sealed class HostsConfigException(string message) : Exception(message);

public static class Hosts
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "flock", "hosts.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private sealed class RawHost
    {
        public string? Name { get; set; }
        public string? Ssh { get; set; }
        public int? Slots { get; set; }
        public string? Dotnet { get; set; }
    }

    public static IReadOnlyList<HostConfig> Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            throw new HostsConfigException($"hosts config not found: {path} (see samples/hosts.json in the Flock repo)");
        return Parse(File.ReadAllText(path), path);
    }

    public static IReadOnlyList<HostConfig> Parse(string json, string source = "hosts.json")
    {
        List<RawHost?>? raw;
        try
        {
            raw = JsonSerializer.Deserialize<List<RawHost?>>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new HostsConfigException($"{source} is not valid JSON: {ex.Message}");
        }

        if (raw is null || raw.Count == 0)
            throw new HostsConfigException($"{source} must be a non-empty array of hosts");

        var hosts = new List<HostConfig>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < raw.Count; i++)
        {
            var h = raw[i] ?? throw new HostsConfigException($"{source}[{i}] is null");
            if (string.IsNullOrWhiteSpace(h.Name) || !PlanParser.SafeName().IsMatch(h.Name))
                throw new HostsConfigException($"{source}[{i}].name must be a non-empty name of letters, digits, '.', '_' or '-'");
            if (!names.Add(h.Name))
                throw new HostsConfigException($"{source}[{i}].name '{h.Name}' is duplicated");
            var slots = h.Slots ?? 1;
            if (slots < 1)
                throw new HostsConfigException($"{source}[{i}].slots must be >= 1");
            var ssh = string.IsNullOrWhiteSpace(h.Ssh) ? null : h.Ssh.Trim();
            if (ssh is not null && (ssh.StartsWith('-') || ssh.Any(char.IsWhiteSpace)))
                throw new HostsConfigException($"{source}[{i}].ssh '{ssh}' is not a valid ssh destination");
            var dotnet = string.IsNullOrWhiteSpace(h.Dotnet) ? null : h.Dotnet.Trim();
            hosts.Add(new HostConfig(h.Name, ssh, slots, dotnet));
        }

        if (hosts.Count(h => h.IsLocal) > 1)
            throw new HostsConfigException($"{source} may contain at most one local host (an entry without \"ssh\")");
        return hosts;
    }

    /// <summary>
    /// This machine, for <c>flock test</c> without hosts.json or a fleet.
    /// </summary>
    public static HostConfig ImplicitLocal() =>
        new("local", null, DefaultSlots(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1L << 30)));

    /// <summary>
    /// How many shards a machine runs at once when nobody says: one per 2 CPUs and 2.5 GiB, between 1 and 4. <c>dotnet test</c>
    /// runs a test project per CPU at once, and most of them keep little more than one busy: with one shard at a time a machine
    /// loses against it. Each shard may start its own containers, hence no more than 4.
    /// </summary>
    public static int DefaultSlots(int cpus, double memoryGiB) => (int)Math.Clamp(Math.Min(cpus / 2, memoryGiB / 2.5), 1, 4);

    /// <summary>Applies <c>--host a,b</c>. Null or empty selects every configured host.</summary>
    public static IReadOnlyList<HostConfig> Select(IReadOnlyList<HostConfig> hosts, IReadOnlyCollection<string>? names)
    {
        if (names is null || names.Count == 0)
            return hosts;
        var unknown = names.Where(n => hosts.All(h => h.Name != n)).ToList();
        if (unknown.Count > 0)
            throw new HostsConfigException($"unknown host(s): {string.Join(", ", unknown)}; configured: {string.Join(", ", hosts.Select(h => h.Name))}");
        return hosts.Where(h => names.Contains(h.Name)).ToList();
    }
}
