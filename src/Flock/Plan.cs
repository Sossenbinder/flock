using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>A shard plan as emitted by the planner (see docs/plan-schema.md).</summary>
public sealed record TestPlan(string RepoName, string? Runsettings, IReadOnlyList<Shard> Shards);

/// <summary>One shard. <see cref="Filter"/> is opaque and passed to <c>dotnet test --filter</c> unchanged.</summary>
public sealed record Shard(string Id, string Project, string? Filter, double? EstimatedSeconds)
{
    /// <summary>The csproj file name without extension; keys class-timings.json.</summary>
    public string ProjectStem => Path.GetFileNameWithoutExtension(Project.Split('/')[^1]);
}

public sealed class PlanException(string message) : Exception(message);

public static partial class PlanParser
{
    // Names end up in file names and remote paths, so keep them to a safe alphabet.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    internal static partial Regex SafeName();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private sealed class RawPlan
    {
        public string? RepoName { get; set; }
        public string? Runsettings { get; set; }
        public List<RawShard?>? Shards { get; set; }
    }

    private sealed class RawShard
    {
        public string? Id { get; set; }
        public string? Project { get; set; }
        public string? Filter { get; set; }
        public double? EstimatedSeconds { get; set; }
    }

    public static TestPlan Load(string path)
    {
        if (!File.Exists(path))
            throw new PlanException($"plan file not found: {path}");
        return Parse(File.ReadAllText(path));
    }

    public static TestPlan Parse(string json)
    {
        RawPlan? raw;
        try
        {
            raw = JsonSerializer.Deserialize<RawPlan>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new PlanException($"plan is not valid JSON: {ex.Message}");
        }

        if (raw is null)
            throw new PlanException("plan is empty");
        if (string.IsNullOrWhiteSpace(raw.RepoName))
            throw new PlanException("plan.repoName is required");
        if (!SafeName().IsMatch(raw.RepoName))
            throw new PlanException($"plan.repoName '{raw.RepoName}' may only contain letters, digits, '.', '_' and '-'");
        if (raw.Runsettings is not null)
            ValidateRelativePath(raw.Runsettings, "plan.runsettings");
        if (raw.Shards is null || raw.Shards.Count == 0)
            throw new PlanException("plan.shards must contain at least one shard");

        var shards = new List<Shard>(raw.Shards.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < raw.Shards.Count; i++)
        {
            var s = raw.Shards[i] ?? throw new PlanException($"plan.shards[{i}] is null");
            var where = $"plan.shards[{i}]";
            if (string.IsNullOrWhiteSpace(s.Id))
                throw new PlanException($"{where}.id is required");
            if (!SafeName().IsMatch(s.Id))
                throw new PlanException($"{where}.id '{s.Id}' may only contain letters, digits, '.', '_' and '-'");
            if (!ids.Add(s.Id))
                throw new PlanException($"{where}.id '{s.Id}' is duplicated");
            if (string.IsNullOrWhiteSpace(s.Project))
                throw new PlanException($"{where}.project is required");
            ValidateRelativePath(s.Project, $"{where}.project");
            var estimate = s.EstimatedSeconds;
            if (estimate is { } e && (double.IsNaN(e) || double.IsInfinity(e) || e < 0))
                throw new PlanException($"{where}.estimatedSeconds must be a non-negative number or null");
            shards.Add(new Shard(s.Id, s.Project, string.IsNullOrEmpty(s.Filter) ? null : s.Filter, estimate));
        }

        return new TestPlan(raw.RepoName, raw.Runsettings, shards);
    }

    private static void ValidateRelativePath(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new PlanException($"{what} must not be empty");
        if (path.StartsWith('/') || path.StartsWith('~') || path.Contains('\\'))
            throw new PlanException($"{what} '{path}' must be a forward-slash path relative to the repository root");
        if (path.Split('/').Any(seg => seg == ".."))
            throw new PlanException($"{what} '{path}' must not contain '..'");
    }
}
