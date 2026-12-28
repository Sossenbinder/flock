using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flock;

/// <summary>
/// A repository's own defaults for <c>flock test</c> without <c>--plan</c>: <c>.flock.json</c> at the repository root,
/// checked in. Every field is optional; a repository without the file still gets a plan.
/// </summary>
public sealed record RepoSettings(
    string? RepoName = null,
    string? Runsettings = null,
    string? Filter = null,
    EnvironmentSpec? Environment = null,
    IReadOnlyList<string>? Requires = null,
    IReadOnlyList<string>? TestProjects = null,
    IReadOnlyList<string>? Exclude = null,
    double? ShardSeconds = null,
    IReadOnlyDictionary<string, ProjectSettings>? Projects = null,
    IReadOnlyList<string>? Frameworks = null,
    bool? Retry = null,
    double? ShardTimeoutMinutes = null)
{
    public const string FileName = ".flock.json";

    /// <summary>
    /// The wall time a shard aims at, its start-up included, when the repository does not say: a project whose tests take
    /// longer is split by class. (One with about 50 s of start-up and 1,130 s of work gets 6 shards.) Less when there is less
    /// to do than the machines could share out, see <see cref="AutoPlan.TargetSeconds"/>.
    /// </summary>
    public const double DefaultShardSeconds = 240;
}

/// <summary>Per test project (keyed by the csproj file name without extension) in <c>.flock.json</c>.</summary>
public sealed record ProjectSettings(int? Shards = null, IReadOnlyList<string>? Requires = null);

public static class RepoSettingsFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private sealed class Raw
    {
        public string? RepoName { get; set; }
        public string? Runsettings { get; set; }
        public string? Filter { get; set; }
        public RawEnvironment? Environment { get; set; }
        public List<string?>? Requires { get; set; }
        public List<string?>? TestProjects { get; set; }
        public List<string?>? Exclude { get; set; }
        public double? ShardSeconds { get; set; }
        public Dictionary<string, RawProject?>? Projects { get; set; }
        public List<string?>? Frameworks { get; set; }
        public bool? Retry { get; set; }
        public double? ShardTimeoutMinutes { get; set; }
    }

    private sealed class RawEnvironment
    {
        public string? AppHost { get; set; }
        public int? ReadyTimeoutSeconds { get; set; }
    }

    private sealed class RawProject
    {
        public int? Shards { get; set; }
        public List<string?>? Requires { get; set; }
    }

    /// <summary>Keys the file has and flock does not know (a typo would otherwise be a setting that silently does nothing).</summary>
    public static IReadOnlyList<string> UnknownKeys(string json)
    {
        static HashSet<string> Known(Type t) => t.GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToHashSet(StringComparer.Ordinal);
        var unknown = new List<string>();
        void Check(JsonElement o, Type t, string at)
        {
            if (o.ValueKind == JsonValueKind.Object)
                unknown.AddRange(o.EnumerateObject().Select(p => p.Name).Where(n => n != "$schema" && !Known(t).Contains(n)).Select(n => at + n));
        }
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            Check(root, typeof(Raw), "");
            if (root.ValueKind != JsonValueKind.Object)
                return unknown;
            if (root.TryGetProperty("environment", out var env))
                Check(env, typeof(RawEnvironment), "environment.");
            if (root.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Object)
                foreach (var p in projects.EnumerateObject())
                    Check(p.Value, typeof(RawProject), $"projects.{p.Name}.");
        }
        catch (JsonException) { /* Parse says it */ }
        return unknown;
    }

    public static RepoSettings Load(string repoRoot)
    {
        var path = Path.Combine(repoRoot, RepoSettings.FileName);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : new RepoSettings();
    }

    public static RepoSettings Parse(string json)
    {
        Raw? raw;
        try { raw = JsonSerializer.Deserialize<Raw>(json, Options); }
        catch (JsonException ex) { throw new PlanException($"{RepoSettings.FileName} is not valid JSON: {ex.Message}"); }
        if (raw is null)
            return new RepoSettings();

        var f = RepoSettings.FileName;
        if (raw.RepoName is not null && !PlanParser.SafeName().IsMatch(raw.RepoName))
            throw new PlanException($"{f}: repoName '{raw.RepoName}' may only contain letters, digits, '.', '_' and '-'");
        if (raw.Runsettings is not null)
            PlanParser.ValidateRelativePath(raw.Runsettings, $"{f}: runsettings");
        foreach (var p in raw.TestProjects ?? [])
        {
            PlanParser.ValidateRelativePath(p ?? "", $"{f}: testProjects entry");
            if (!TestProjectFinder.IsProjectFile(p!))
                throw new PlanException($"{f}: testProjects entry '{p}' must be a .csproj, .fsproj or .vbproj file");
        }
        if (raw.ShardSeconds is { } s && (double.IsNaN(s) || s < 10))
            throw new PlanException($"{f}: shardSeconds must be at least 10");
        if (raw.ShardTimeoutMinutes is { } m && !(m is >= 1 and <= 1440))
            throw new PlanException($"{f}: shardTimeoutMinutes must be between 1 and 1440");

        var environment = raw.Environment is { } env ? PlanParser.ParseEnvironment(env.AppHost, env.ReadyTimeoutSeconds, $"{f}: environment") : null;

        var projects = new Dictionary<string, ProjectSettings>(StringComparer.Ordinal);
        foreach (var (name, p) in raw.Projects ?? [])
        {
            if (p is null)
                continue;
            if (p.Shards is < 1)
                throw new PlanException($"{f}: projects.{name}.shards must be at least 1");
            projects[name] = new ProjectSettings(p.Shards, PlanParser.ParseRequires(p.Requires, $"{f}: projects.{name}.requires").ToList());
        }

        return new RepoSettings(
            raw.RepoName,
            raw.Runsettings,
            string.IsNullOrWhiteSpace(raw.Filter) ? null : raw.Filter.Trim(),
            environment,
            PlanParser.ParseRequires(raw.Requires, $"{f}: requires").ToList(),
            raw.TestProjects?.Select(p => p!).ToList(),
            raw.Exclude?.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim()).ToList(),
            raw.ShardSeconds,
            projects,
            raw.Frameworks?.Select(x => PlanParser.ParseFramework(x, $"{f}: frameworks entry")).OfType<string>().ToList(),
            raw.Retry,
            raw.ShardTimeoutMinutes);
    }
}
