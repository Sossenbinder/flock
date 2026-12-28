using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flock;

/// <summary>A shard plan as emitted by the planner (see docs/plan-schema.md).</summary>
public sealed record TestPlan(string RepoName, string? Runsettings, IReadOnlyList<Shard> Shards, EnvironmentSpec? Environment = null);

/// <summary>
/// The plan's optional <c>environment</c>: a test AppHost that each host keeps warm across runs (docs/warm-env.md).
/// </summary>
public sealed record EnvironmentSpec(string AppHost, int ReadyTimeoutSeconds = EnvironmentSpec.DefaultReadyTimeoutSeconds)
{
    public const int DefaultReadyTimeoutSeconds = 180;
}

/// <summary>One shard. <see cref="Filter"/> is opaque and passed to <c>dotnet test --filter</c> unchanged.</summary>
/// <param name="Requires">
/// Tools a machine needs to run this shard (the plan's <c>requires</c> plus the shard's own): a command name looked
/// up on <c>PATH</c> (<c>ffmpeg</c>), or a path or glob (<c>~/.cache/ms-playwright/chromium-*</c>). Fleet mode never hands
/// the shard to a machine that lacks one; SSH mode ignores it.
/// </param>
/// <param name="Framework">The target framework to run (<c>dotnet test -f</c>), for a project with several; null: the project's only one.</param>
/// <param name="Runtime">
/// The framework whose shared runtime the tests need (<c>net8.0</c>), when flock's own plan knows it: a machine without it says so
/// before it builds (<see cref="MissingRuntime"/>). Null: unknown, or the project may roll forward to a newer major version.
/// </param>
/// <param name="ByClass">The filter ends with flock's own list of classes (<see cref="RunSettings.ExactClasses"/>).</param>
public sealed record Shard(string Id, string Project, string? Filter, double? EstimatedSeconds, IReadOnlyList<string>? Requires = null, string? Framework = null,
    string? Runtime = null, bool ByClass = false)
{
    /// <summary>The csproj file name without extension, and the framework when the shard names one; keys class-timings.json.</summary>
    public string ProjectStem => Path.GetFileNameWithoutExtension(Project.Split('/')[^1]) + FrameworkSuffix(Framework);

    /// <summary>What <c>.flock/timings.json</c> knows the shard's tests by: a project's frameworks are timed apart.</summary>
    public string TimingKey => Project + FrameworkSuffix(Framework);

    public static string FrameworkSuffix(string? framework) => framework is null ? "" : $" ({framework})";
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
        public RawEnvironment? Environment { get; set; }
        public List<string?>? Requires { get; set; }
    }

    private sealed class RawEnvironment
    {
        public string? AppHost { get; set; }
        public int? ReadyTimeoutSeconds { get; set; }
    }

    private sealed class RawShard
    {
        public string? Id { get; set; }
        public string? Project { get; set; }
        public string? Filter { get; set; }
        public double? EstimatedSeconds { get; set; }
        public List<string?>? Requires { get; set; }
        public string? Framework { get; set; }
        public string? Runtime { get; set; }
        public bool ByClass { get; set; }
    }

    /// <summary>The plan in the format <see cref="Parse"/> reads (docs/plan-schema.md).</summary>
    public static string Serialize(TestPlan plan) =>
        JsonSerializer.Serialize(new
        {
            plan.RepoName,
            plan.Runsettings,
            Environment = plan.Environment is { } e ? new { e.AppHost, e.ReadyTimeoutSeconds } : null,
            Shards = plan.Shards.Select(s => new { s.Id, s.Project, s.Framework, s.Runtime, s.Filter, ByClass = s.ByClass ? true : (bool?)null, s.EstimatedSeconds, s.Requires }),
        }, WriteOptions) + "\n";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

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
            var requires = ParseRequires(raw.Requires, "plan.requires").Concat(ParseRequires(s.Requires, $"{where}.requires"))
                .Distinct(StringComparer.Ordinal).ToList();
            shards.Add(new Shard(s.Id, s.Project, string.IsNullOrEmpty(s.Filter) ? null : s.Filter, estimate,
                requires.Count == 0 ? null : requires, ParseFramework(s.Framework, $"{where}.framework"),
                ParseFramework(s.Runtime, $"{where}.runtime"), s.ByClass));
        }

        return new TestPlan(raw.RepoName, raw.Runsettings, shards, ParseEnvironment(raw.Environment));
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9.-]*$")]
    private static partial Regex FrameworkName();

    internal static string? ParseFramework(string? framework, string what) =>
        string.IsNullOrWhiteSpace(framework) ? null
        : FrameworkName().IsMatch(framework.Trim()) ? framework.Trim()
        : throw new PlanException($"{what} '{framework}' is not a target framework such as net10.0");

    internal static IEnumerable<string> ParseRequires(List<string?>? values, string what)
    {
        foreach (var v in values ?? [])
        {
            if (string.IsNullOrWhiteSpace(v) || v.Contains('\n') || v.Contains('\0'))
                throw new PlanException($"{what} entries must be non-empty command names or paths");
            var t = v.Trim();
            if (t.StartsWith('~') && t != "~" && !t.StartsWith("~/", StringComparison.Ordinal))
                throw new PlanException($"{what}: '{t}': only ~/ (this user's home) is supported");
            if (Fleet.ToolCheck.IsPath(t) && t.TrimEnd('/').Split('/').SkipLast(1).Any(seg => seg.IndexOfAny(Fleet.ToolCheck.GlobChars) >= 0))
                throw new PlanException($"{what}: '{t}': * and ? may only appear in the last path segment");
            if (!Fleet.ToolCheck.IsPath(t) && t.IndexOfAny(Fleet.ToolCheck.GlobChars) >= 0)
                throw new PlanException($"{what}: '{t}': a command name cannot contain * or ?");
            yield return t;
        }
    }

    private static EnvironmentSpec? ParseEnvironment(RawEnvironment? env) =>
        env is null ? null : ParseEnvironment(env.AppHost, env.ReadyTimeoutSeconds, "plan.environment");

    internal static EnvironmentSpec ParseEnvironment(string? appHost, int? readyTimeoutSeconds, string what)
    {
        var env = new { AppHost = appHost, ReadyTimeoutSeconds = readyTimeoutSeconds };
        if (string.IsNullOrWhiteSpace(env.AppHost))
            throw new PlanException($"{what}.appHost is required");
        ValidateRelativePath(env.AppHost, $"{what}.appHost");
        if (!env.AppHost.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new PlanException($"{what}.appHost '{env.AppHost}' must be a .csproj file");
        var timeout = env.ReadyTimeoutSeconds ?? EnvironmentSpec.DefaultReadyTimeoutSeconds;
        if (timeout < 1)
            throw new PlanException($"{what}.readyTimeoutSeconds must be at least 1");
        return new EnvironmentSpec(env.AppHost, timeout);
    }

    internal static void ValidateRelativePath(string path, string what)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new PlanException($"{what} must not be empty");
        if (path.StartsWith('/') || path.StartsWith('~') || path.Contains('\\'))
            throw new PlanException($"{what} '{path}' must be a forward-slash path relative to the repository root");
        if (path.Split('/').Any(seg => seg == ".."))
            throw new PlanException($"{what} '{path}' must not contain '..'");
    }
}
