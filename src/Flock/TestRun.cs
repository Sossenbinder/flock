using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

namespace Flock;

/// <summary>Where <c>flock test</c> runs: <see cref="Auto"/> picks the fleet when agents are online, else SSH hosts, else this machine.</summary>
public enum RunMode { Auto, Fleet, Ssh, Local }

public sealed record TestRunOptions(
    string? PlanPath,
    bool Json,
    IReadOnlyList<string>? Hosts,
    bool IncludeBusy,
    string? HostsConfigPath = null,
    string? LocalFlockHome = null,
    string? StateDir = null,
    RunMode Mode = RunMode.Auto,
    string? FleetFile = null,
    int AgentWaitSeconds = 120,
    IReadOnlyList<string>? Frameworks = null,
    bool NoRetry = false)
{
    /// <summary>How the run's shards are attempted; the repository's <c>"retry": false</c> counts like <see cref="NoRetry"/>.</summary>
    public SchedulerOptions Scheduling(RepoSettings settings) =>
        NoRetry || settings.Retry == false ? new SchedulerOptions { MaxAttempts = 1 } : new SchedulerOptions();
}

/// <summary>Everything a host needs to know about the current run.</summary>
public sealed record RunContext(
    string RunId,
    TestPlan Plan,
    string RepoRoot,
    string Commit,
    string LocalRunDir,
    string? BaseRunsettings,
    string? EnvKey = null,
    string? EnvKeyError = null);

public static class ExitCodes
{
    public const int Passed = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    public const int Cancelled = 130;
}

/// <summary>Host-side work for one run: worktree lock, push, checkout, build, and shard attempts.</summary>
/// <param name="prepareWorktree">
/// Fills worktree <c>wt-&lt;index&gt;</c> with the run's files. Default (SSH mode): <c>git push</c> from the client's
/// repository into the host's mirror, then a checkout; a fleet agent builds it from its content store instead
/// (<see cref="Flock.Fleet.Worktree"/>).
/// </param>
/// <param name="extraEnvironment">Exported to every shard and to the warm environment's AppHost (fleet: <c>FLOCK_AGENT</c>).</param>
/// <param name="beforeEnvironment">The warm environment starts after this (fleet: its Docker images from a peer); the build does not wait.</param>
public sealed class RemoteHostExecutor(Remote remote, RunContext run, Action<string> log, IRunEventSink? events = null,
    Func<int, CancellationToken, Task<ScriptResult>>? prepareWorktree = null, IReadOnlyDictionary<string, string>? extraEnvironment = null,
    Task? beforeEnvironment = null)
    : IHostExecutor, IAsyncDisposable
{
    public const int WorktreePoolSize = 2;

    private LockLease? _lease;
    private bool _refPushed;
    private IReadOnlyDictionary<string, string>? _envVariables;
    /// <summary>By project, when the repository runs its tests on Microsoft.Testing.Platform; null: VSTest.</summary>
    private IReadOnlyDictionary<string, TestApp>? _testApps;
    private readonly Dictionary<(string Project, string? Framework), string> _notBuilt = [];
    private readonly Dictionary<string, int> _shardIndex = run.Plan.Shards
        .Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);

    public string Name => remote.Name;
    public int Slots => remote.Host.Slots;

    private string Repo => run.Plan.RepoName;
    private string WorkDir => $"{Repo}/wt-{_lease!.Index}";

    /// <summary>The worktree this executor holds, once prepared (wt-&lt;index&gt; under the repository's directory).</summary>
    public int? WorktreeIndex => _lease?.Index;

    public async Task<bool> PrepareAsync(CancellationToken ct)
    {
        if (prepareWorktree is null)
        {
            var mirror = await remote.EnsureMirrorAsync(Repo, ct);
            if (!mirror.Ok)
                throw new InvalidOperationException($"could not create the mirror: {mirror.ErrorText}");
        }

        _lease = await remote.AcquireWorktreeAsync(Repo, WorktreePoolSize, ct);
        if (_lease is null)
            throw new InvalidOperationException($"no free worktree (all {WorktreePoolSize} locked by other runs)");
        log($"[{Name}] runs in its checkout wt-{_lease.Index}");

        if (prepareWorktree is not null)
        {
            var prepared = await prepareWorktree(_lease.Index, ct);
            if (!prepared.Ok)
                throw new InvalidOperationException($"code transfer failed: {prepared.ErrorText}");
        }
        else
        {
            _refPushed = true; // set first: a push that dies halfway may still have created the ref
            var push = await remote.PushAsync(run.RepoRoot, Repo, run.Commit, run.RunId, ct);
            if (!push.Ok)
                throw new InvalidOperationException($"git push failed: {push.ErrorText}");

            var checkout = await remote.CheckoutAsync(Repo, _lease.Index, run.Commit, ct);
            if (!checkout.Ok)
                throw new InvalidOperationException($"checkout failed: {checkout.ErrorText}");
        }

        // The warm environment comes up alongside the test build (docs/warm-env.md).
        using var envCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var envTask = PrepareEnvironmentAsync(envCts.Token);
        try
        {
            await BuildTestsAsync(ct);
        }
        catch
        {
            await envCts.CancelAsync();
            try { await envTask; } catch (OperationCanceledException) { }
            throw;
        }
        _envVariables = await envTask;
        return true;
    }

    /// <summary>
    /// Keeps the snapshot's commit out of the build. Since .NET 8 the SDK stamps the git commit into every assembly
    /// (<c>InformationalVersion</c> "1.0.0+&lt;sha&gt;") and its SourceLink data. Every flock run snapshots a new commit,
    /// even when nothing changed, so every project of the graph recompiled on every run: one large project took 61 s
    /// after checking out an identical tree, 2 s with these properties (docs/architecture.md).
    /// Code analyzers do not run either: they change nothing about the tests and took two thirds of the compiler's time in a
    /// repository with a few of them. Source generators still run.
    /// </summary>
    public static readonly IReadOnlyList<string> BuildProperties =
    [
        "-p:IncludeSourceRevisionInInformationalVersion=false",
        "-p:EnableSourceControlManagerQueries=false",
        "-p:RunAnalyzers=false",
    ];

    private Task<IReadOnlyDictionary<string, string>?> PrepareEnvironmentAsync(CancellationToken ct)
    {
        if (run.Plan.Environment is not { } spec)
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
        if (OperatingSystem.IsMacOS() && remote.Host.IsLocal)
        {
            const string why = "warm environments need Linux";
            log($"[{Name}] warning: no environment for this run: {why}");
            events?.Append(new RunEvent { Type = EventTypes.EnvFailed, Host = Name, Error = why });
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
        }
        if (run.EnvKey is null)
        {
            log($"[{Name}] warning: no environment for this run: {run.EnvKeyError}");
            events?.Append(new RunEvent { Type = EventTypes.EnvFailed, Host = Name, Error = run.EnvKeyError, Reason = "envKey" });
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
        }
        var host = new RemoteEnvHost(remote, Repo, run.RunId, spec.AppHost, () => WorkDir) { ExtraEnvironment = extraEnvironment };
        return Task.Run(async () =>
        {
            if (beforeEnvironment is not null)
                await beforeEnvironment.WaitAsync(ct);
            return await new WarmEnvironment(host, Name, run.EnvKey, spec, events, log).PrepareAsync(ct);
        }, ct);
    }

    private async Task BuildTestsAsync(CancellationToken ct)
    {
        var targets = run.Plan.Shards.Select(s => (s.Project, s.Framework)).Distinct().ToList();
        if (await MissingRuntime.SdkAsync(remote, WorkDir, ct) is { } noSdk)
            throw new InvalidOperationException(noSdk);
        await LeaveOutWithoutRuntimeAsync(targets, ct);
        var projects = targets.Select(t => t.Project).ToList();
        if (targets.Count > 1 && await BuildTogetherAsync(targets, ct))
        {
            _testApps = await TestAppsAsync(projects.Distinct(StringComparer.Ordinal).ToList(), ct);
            return;
        }
        var errors = new List<string>();
        for (var i = 0; i < projects.Count; i++)
        {
            var label = projects[i] + Shard.FrameworkSuffix(targets[i].Framework);
            var sw = Stopwatch.StartNew();
            log($"[{Name}] building {label}");
            events?.Append(new RunEvent { Type = EventTypes.BuildStarted, Host = Name, Project = projects[i] });
            JobResult build;
            try
            {
                build = await remote.RunJobAsync(run.RunId, $"{Name}.build-{i}", WorkDir,
                    ["dotnet", "build", projects[i], "-c", "Release", .. (string[])(targets[i].Framework is { } f ? ["-f", f] : []), .. BuildProperties], files: null, ct);
            }
            catch (Exception ex)
            {
                events?.Append(new RunEvent
                {
                    Type = EventTypes.BuildFailed, Host = Name, Project = projects[i],
                    DurationSeconds = Seconds(sw.Elapsed), Error = ex is OperationCanceledException ? "cancelled" : ex.Message,
                });
                throw;
            }
            if (build.ExitCode != 0)
            {
                var reason = MissingRuntime.Describe(build.OutputTail) ?? PrivateFeed.Describe(build.OutputTail, remote.Host is { Dotnet: null, IsLocal: true }
                    ? PrivateFeed.DotnetHere(Environment.GetEnvironmentVariable("PATH"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) : remote.Host.Dotnet ?? "dotnet");
                var error = reason ?? BuildErrors(build.OutputTail, WorkDir) ?? Tail(build.OutputTail, 25);
                events?.Append(new RunEvent
                {
                    Type = EventTypes.BuildFailed, Host = Name, Project = projects[i],
                    DurationSeconds = Seconds(sw.Elapsed), ExitCode = build.ExitCode, Error = error,
                });
                _notBuilt[targets[i]] = $"build of {label} failed (exit {build.ExitCode}): {reason ?? "\n" + error}";
                // One project that does not build here fails its own shards; a host where nothing builds is no use to the run.
                // The same error three times and nothing built: something they share is broken, the rest would only repeat it.
                errors.Add((reason ?? FirstError(error)).Split(" [")[0]);
                if (errors.Count == targets.Count || (i == 2 && errors.Count == 3 && errors.Distinct().Count() == 1))
                    throw new InvalidOperationException(_notBuilt[targets[0]]);
                log($"[{Name}] could not build {label}, its shards fail here: {reason ?? FirstError(error)}");
                continue;
            }
            log($"[{Name}] built {label} ({sw.Elapsed.TotalSeconds:0} s)");
            events?.Append(new RunEvent
            {
                Type = EventTypes.BuildFinished, Host = Name, Project = projects[i], DurationSeconds = Seconds(sw.Elapsed),
            });
        }
        _testApps = await TestAppsAsync(targets.Where(t => !_notBuilt.ContainsKey(t)).Select(t => t.Project).Distinct(StringComparer.Ordinal).ToList(), ct);
    }

    /// <summary>
    /// Takes out what this machine has no runtime for: it would build it and then fail to start it. Throws when nothing is left.
    /// </summary>
    private async Task LeaveOutWithoutRuntimeAsync(List<(string Project, string? Framework)> targets, CancellationToken ct)
    {
        var needs = run.Plan.Shards.Where(s => s.Runtime is not null).DistinctBy(s => (s.Project, s.Framework))
            .ToDictionary(s => (s.Project, s.Framework), s => s.Runtime);
        if (needs.Count == 0 || await MissingRuntime.InstalledAsync(remote, ct) is not { } installed)
            return;
        foreach (var target in targets)
            if (installed.Lacks(needs.GetValueOrDefault(target)) is { } reason)
                _notBuilt[target] = reason;
        foreach (var g in _notBuilt.GroupBy(x => x.Value))
        {
            var label = string.Join(", ", g.Select(t => AutoPlan.StemOf(t.Key.Project)).Distinct(StringComparer.Ordinal));
            log($"[{Name}] {label}: {g.Key}");
            events?.Append(new RunEvent { Type = EventTypes.BuildFailed, Host = Name, Project = label, DurationSeconds = 0, Error = g.Key });
        }
        if (_notBuilt.Count == targets.Count)
            throw new InvalidOperationException(string.Join('\n', _notBuilt.Values.Distinct()));
        targets.RemoveAll(_notBuilt.ContainsKey);
    }

    /// <summary>
    /// All test projects in one <c>dotnet build</c>, as building a solution of them would: what they share is looked at once,
    /// and they build next to each other. One by one, ten projects with nothing to do took 45 s. False when that failed; then
    /// building one by one tells which project it is, and the others still run.
    /// </summary>
    private async Task<bool> BuildTogetherAsync(IReadOnlyList<(string Project, string? Framework)> targets, CancellationToken ct)
    {
        const string file = "all-tests.proj";
        var label = Scheduler.Plural(targets.Select(t => t.Project).Distinct(StringComparer.Ordinal).Count(), "test project");
        var sw = Stopwatch.StartNew();
        log($"[{Name}] building {label}");
        events?.Append(new RunEvent { Type = EventTypes.BuildStarted, Host = Name, Project = label });
        string? error = "cancelled";
        try
        {
            var build = await remote.RunJobAsync(run.RunId, $"{Name}.build", WorkDir,
                ["dotnet", "build", $"{Remote.RunDirToken}/{file}", "-c", "Release", .. BuildProperties],
                new Dictionary<string, string> { [file] = AllTestsProject(targets) }, ct);
            error = build.ExitCode == 0 ? null : "not all of them build; one by one to see which";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
            throw;
        }
        finally
        {
            events?.Append(new RunEvent
            {
                Type = error is null ? EventTypes.BuildFinished : EventTypes.BuildFailed, Host = Name, Project = label,
                DurationSeconds = Seconds(sw.Elapsed), Error = error,
            });
        }
        log($"[{Name}] {(error is null ? "built " + label : $"{label}: {error}")} ({sw.Elapsed.TotalSeconds:0} s)");
        return error is null;
    }

    /// <summary>
    /// An MSBuild project that restores and builds the test projects, each for its frameworks. It lies outside the repository, so
    /// the repository's Directory.Build.props does not apply to it; the paths are relative to the directory of the build.
    /// NuGet.targets restores all of them as one, which is how the SDK restores a solution.
    /// </summary>
    public static string AllTestsProject(IEnumerable<(string Project, string? Framework)> targets)
    {
        static string Escape(string s) => string.Concat(s.Select(c => "%*?@$();'".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
        var list = targets.ToList();
        XElement Item(string name, string project, string? framework = null) => new(name,
            new XAttribute("Include", $"$(MSBuildStartupDirectory)/{Escape(project)}"),
            framework is null ? null : new XAttribute("AdditionalProperties", $"TargetFramework={Escape(framework)}"));
        return new XElement("Project", new XAttribute("DefaultTargets", "Build"),
            new XElement("ItemGroup",
                list.Select(t => t.Project).Distinct(StringComparer.Ordinal).Select(p => Item("RestoreGraphProjectInputItems", p)),
                list.Select(t => Item("TestProject", t.Project, t.Framework))),
            new XElement("Import", new XAttribute("Project", "$(MSBuildToolsPath)/NuGet.targets")),
            new XElement("Target", new XAttribute("Name", "Build"),
                new XElement("MSBuild", new XAttribute("Projects", "@(TestProject)"), new XAttribute("BuildInParallel", "true")))).ToString();
    }

    /// <summary>
    /// What <c>dotnet test</c> will run the built projects with: null for VSTest, else each project's test framework, from the
    /// packages its restore resolved.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, TestApp>?> TestAppsAsync(IReadOnlyList<string> projects, CancellationToken ct)
    {
        var globalJson = await remote.RunScriptAsync(remote.NewScript().Var("WORKDIR", WorkDir)
            .Line("""cd "$FLOCK_HOME/$WORKDIR" && if [ -f global.json ]; then cat global.json; fi"""), ct);
        if (!globalJson.Ok || !TestingPlatform.Selected(globalJson.StdOut))
            return null;
        var apps = new Dictionary<string, TestApp>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var script = remote.NewScript().Var("WORKDIR", WorkDir).Var("PROJECT", project).Var("PATTERN", TestingPlatform.PackagePattern).Line("""
                cd "$FLOCK_HOME/$WORKDIR" || exit 1
                ASSETS="$(dotnet msbuild "$PROJECT" -nologo -getProperty:ProjectAssetsFile)" || exit 1
                grep -oE "$PATTERN" "$ASSETS" | sort -u
                """);
            var app = TestingPlatform.Describe((await remote.RunScriptAsync(script, ct)).StdOut.Split('\n'));
            apps[project] = app;
            if (!app.Trx)
                log($"[{Name}] {project} cannot write a TRX file, so its results are read from the console output: its tests are not timed or split, and a failed " +
                    "shard runs again whole. The package Microsoft.Testing.Extensions.TrxReport changes that");
        }
        return apps;
    }

    public async Task<ShardExecution> RunShardAsync(Shard shard, int attempt, CancellationToken ct)
    {
        if (_lease is null)
            throw new InvalidOperationException("host is not prepared");
        if (_notBuilt.TryGetValue((shard.Project, shard.Framework), out var notBuilt))
            return new ShardExecution(1, null, notBuilt) { CannotRunHere = true };

        var job = $"{Name}.{shard.Id}.a{attempt}";
        var trx = attempt == 1 ? $"{shard.Id}.trx" : $"{shard.Id}.attempt{attempt}.trx";
        var app = _testApps?.GetValueOrDefault(shard.Project);
        IReadOnlyList<string> command;
        IReadOnlyDictionary<string, string>? files;
        try
        {
            (command, files) = app is null
                ? ShardCommand(shard, job, trx, run.Plan.Runsettings, run.BaseRunsettings)
                : TestingPlatform.ShardCommand(app, shard, job, trx, run.Plan.Runsettings, run.BaseRunsettings);
        }
        catch (PlanException ex)
        {
            return new ShardExecution(ExitCodes.Usage, null, ex.Message);
        }
        var environment = ShardEnvironment(_envVariables, run.RunId, _shardIndex[shard.Id], attempt, extraEnvironment);
        if (app is { Trx: false }) // its output is read
            environment = new Dictionary<string, string>(environment, StringComparer.Ordinal) { ["DOTNET_CLI_UI_LANGUAGE"] = "en" };

        var result = await remote.RunJobAsync(run.RunId, job, WorkDir, command, files, ct, environment);
        if (result.HostLost)
            throw new HostLostException(result.OutputTail);

        var localTrx = Path.Combine(run.LocalRunDir, Name, trx);
        var fetched = app is { Trx: false }
            ? await ResultsFromConsoleAsync(job, localTrx, ct)
            : await remote.FetchAsync(run.RunId, trx, localTrx, ct);
        if (result.ExitCode != 0 && MissingRuntime.Describe(result.OutputTail) is { } missing && NoResults(fetched ? localTrx : null))
            return new ShardExecution(result.ExitCode, null, missing) { CannotRunHere = true };
        return new ShardExecution(result.ExitCode, fetched ? localTrx : null, result.ExitCode == 0 ? null : result.OutputTail);
    }

    private static bool NoResults(string? trx)
    {
        if (trx is null)
            return true;
        try { return !Trx.Load(trx).Tests.Any(); }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return true; }
    }

    private async Task<bool> ResultsFromConsoleAsync(string job, string localTrx, CancellationToken ct)
    {
        var console = localTrx + ".log";
        if (!await remote.FetchAsync(run.RunId, $"{job}.log", console, ct))
            return false;
        var results = TestingPlatform.TrxFromConsole(await File.ReadAllTextAsync(console, ct));
        File.Delete(console);
        if (results is null)
            return false;
        await File.WriteAllTextAsync(localTrx, results, ct);
        return true;
    }

    /// <summary>
    /// The environment of one shard attempt: the warm environment's variables (when it is up on this host) plus
    /// <c>FLOCK_SHARD_ID</c>, which every attempt gets.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ShardEnvironment(IReadOnlyDictionary<string, string>? envVariables,
        string runId, int shardIndex, int attempt, IReadOnlyDictionary<string, string>? extra = null)
    {
        var env = new Dictionary<string, string>(envVariables ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var (k, v) in extra ?? new Dictionary<string, string>())
            env.TryAdd(k, v);
        env[ShardIds.Variable] = ShardIds.For(runId, shardIndex, attempt);
        return env;
    }

    /// <summary>
    /// The <c>dotnet test</c> invocation for one attempt. The filter travels in a generated runsettings file
    /// (<c>RunConfiguration/TestCaseFilter</c>), never on the command line, because it can exceed the kernel's
    /// per-argument limit.
    /// </summary>
    public static (IReadOnlyList<string> Command, IReadOnlyDictionary<string, string>? Files) ShardCommand(
        Shard shard, string job, string trxFileName, string? planRunsettings, string? baseRunsettings)
    {
        List<string> cmd = ["dotnet", "test", shard.Project, "--no-build", "-c", "Release"];
        if (shard.Framework is not null)
            cmd.AddRange(["-f", shard.Framework]);
        Dictionary<string, string>? files = null;
        if (shard.Filter is not null)
        {
            var name = $"{job}.runsettings";
            files = new Dictionary<string, string> { [name] = RunSettings.WithFilter(baseRunsettings, shard.Filter) };
            cmd.AddRange(["-s", $"{Remote.RunDirToken}/{name}"]);
        }
        else if (planRunsettings is not null)
        {
            cmd.AddRange(["-s", planRunsettings]);
        }

        cmd.AddRange(["--logger", $"trx;LogFileName={trxFileName}", "--results-directory", Remote.RunDirToken]);
        return (cmd, files);
    }

    /// <summary>Deletes the hidden ref and releases the worktree lock. Safe to call on cancel and more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await remote.DrainBackgroundAsync();
            if (_refPushed)
            {
                _refPushed = false;
                if (!await remote.DeleteRefAsync(Repo, run.RunId))
                    log($"[{Name}] warning: could not delete refs/flock/{run.RunId}");
            }
        }
        finally
        {
            if (_lease is not null)
            {
                await _lease.DisposeAsync();
                _lease = null;
            }
        }
    }

    /// <summary>
    /// What MSBuild reports, readable: each error once (it prints them again at the end), at most ten, with paths as they are in
    /// the repository rather than in flock's worktree. Null when no line is an error in MSBuild's format.
    /// </summary>
    public static string? BuildErrors(string output, string workDir)
    {
        var errors = output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains(": error ", StringComparison.Ordinal))
            .Select(l => l.EndsWith(']') && l.LastIndexOf(" [", StringComparison.Ordinal) is > 0 and var project ? l[..project] : l)
            .Select(l => l.IndexOf($"/{workDir}/", StringComparison.Ordinal) is >= 0 and var at ? l[(at + workDir.Length + 2)..] : l)
            .Distinct(StringComparer.Ordinal).ToList();
        if (errors.Count == 0)
            return null;
        return string.Join('\n', errors.Take(10)) + (errors.Count > 10 ? $"\n… and {errors.Count - 10} more errors" : "");
    }

    /// <summary>A failed build in a line or two, from the <see cref="RunEvent.Error"/> of its event.</summary>
    internal static string Summary(string error) =>
        MissingRuntime.Describe(error) ?? (error.Contains(": error ", StringComparison.Ordinal) || error.Count(c => c == '\n') > 2 ? FirstError(error) : error);

    /// <summary>The first compiler or MSBuild error of a build's output, else its last line.</summary>
    internal static string FirstError(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.FirstOrDefault(l => l.Contains(": error ", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "no output";
    }

    private static string Tail(string text, int lines) => string.Join('\n', text.Split('\n').TakeLast(lines));

    private static double Seconds(TimeSpan t) => Math.Round(t.TotalSeconds, 1);
}

/// <summary>Where a run stands, from its events: for the progress line in the terminal.</summary>
public sealed class RunProgress(int total)
{
    /// <summary>60 s; FLOCK_PROGRESS_SECONDS changes it (sandbox scenarios, whose shards are short).</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("FLOCK_PROGRESS_SECONDS"), out var s) && s > 0 ? s : 60);

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _done = new(StringComparer.Ordinal);
    private bool _started;

    public void Observe(RunEvent e)
    {
        if (e.Shard is not { } shard)
            return;
        lock (_gate)
        {
            switch (e.Type)
            {
                case EventTypes.ShardStarted:
                    _running[shard] = e.Host ?? "?";
                    _done.Remove(shard);
                    _started = true;
                    break;
                case EventTypes.ShardFinished:
                case EventTypes.ShardTimedOut:
                    _running.Remove(shard);
                    _done[shard] = e.Type == EventTypes.ShardFinished && e.Outcome == "passed";
                    _started = true;
                    break;
                case EventTypes.ShardRetried:
                case EventTypes.ShardQueued:
                    _done.Remove(shard);
                    break;
            }
        }
    }

    public string Line(TimeSpan elapsed)
    {
        lock (_gate)
        {
            if (!_started)
                return $"progress: preparing (agents, builds, environments), no shard started yet, {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00} so far";
            var failed = _done.Count(d => !d.Value);
            var running = _running.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key} on {r.Value}").ToList();
            return $"progress: {_done.Count} of {total} shards done" + (failed > 0 ? $" ({failed} failed)" : "") +
                   $", {running.Count} running" + (running.Count > 0 ? $" ({string.Join(", ", running.Take(4))}{(running.Count > 4 ? ", …" : "")})" : "") +
                   $", {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00} so far";
        }
    }
}

/// <summary>Turns scheduler callbacks into events.jsonl lines. Never throws into the scheduler.</summary>
public sealed class RunRecorder(IRunEventSink events) : ISchedulerObserver
{
    private const int MaxErrorChars = 4000;
    private readonly Dictionary<string, List<ShardAttempt>> _history = new(StringComparer.Ordinal);

    public void ShardQueued(Shard shard, int attempt) =>
        events.Append(new RunEvent { Type = EventTypes.ShardQueued, Shard = shard.Id, Attempt = attempt });

    public void ShardStarted(Shard shard, int attempt, string host, int slot) =>
        events.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = shard.Id, Attempt = attempt, Host = host, Slot = slot });

    public void ShardFinished(ShardAttempt a, int slot, RetryPlan? retry)
    {
        // Counts are the shard's per-test results over its attempts so far: after a partial retry they still cover
        // the tests that passed in the first attempt.
        ShardResults? results;
        lock (_history)
        {
            if (!_history.TryGetValue(a.Shard.Id, out var attempts))
                _history[a.Shard.Id] = attempts = [];
            attempts.Add(a);
            results = HasReadableTrx(a) ? Results.MergedResults(attempts) : null;
        }

        var error = a.Outcome == AttemptOutcome.Passed || string.IsNullOrWhiteSpace(a.Output) ? null : a.Output.Trim();
        if (error is { Length: > MaxErrorChars })
            error = "…" + error[^MaxErrorChars..];

        var flaky = results?.Flaky.Select(t => t.Name).ToList();
        events.Append(new RunEvent
        {
            Type = a.Outcome == AttemptOutcome.TimedOut ? EventTypes.ShardTimedOut : EventTypes.ShardFinished,
            Shard = a.Shard.Id,
            Attempt = a.Attempt,
            Host = a.Host,
            Slot = slot,
            Outcome = a.Outcome switch
            {
                AttemptOutcome.Passed => "passed",
                AttemptOutcome.Failed => "failed",
                AttemptOutcome.TimedOut => "timedOut",
                AttemptOutcome.HostLost => "hostLost",
                _ => "cancelled",
            },
            Passed = results?.Passed,
            Failed = results?.Failed,
            Skipped = results?.Skipped,
            Flaky = flaky is { Count: > 0 } ? flaky : null,
            RetriedTests = a.RetriedTests,
            DurationSeconds = Math.Round(a.Duration.TotalSeconds, 1),
            ExitCode = a.ExitCode,
            Trx = a.TrxPath,
            Error = error,
        });

        if (retry is not null)
            events.Append(new RunEvent
            {
                Type = EventTypes.ShardRetried, Shard = a.Shard.Id, Attempt = retry.Attempt, Host = a.Host, RetriedTests = retry.Tests,
            });
    }

    private static bool HasReadableTrx(ShardAttempt a)
    {
        if (a.TrxPath is null || !File.Exists(a.TrxPath))
            return false;
        try { Trx.Load(a.TrxPath); return true; }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return false; }
    }

    public void HostDropped(string host, string reason) =>
        events.Append(new RunEvent { Type = EventTypes.HostDropped, Host = host, Reason = reason });
}

public static class TestCommand
{
    public static async Task<int> RunAsync(TestRunOptions o, TextWriter stdout, TextWriter log, CancellationToken ct)
    {
        var quiet = Stopwatch.StartNew();
        void Log(string m)
        {
            log.WriteLine($"{DateTime.Now:HH:mm:ss} {m}");
            quiet.Restart();
        }

        var started = Stopwatch.StartNew();
        string repoRoot;
        try
        {
            repoRoot = await Git.TopLevelAsync(Environment.CurrentDirectory, ct);
        }
        catch (GitException)
        {
            log.WriteLine("flock: not inside a git repository");
            return ExitCodes.Usage;
        }

        var flockDir = Path.Combine(repoRoot, ".flock");
        // Only runs of everything compare with each other.
        var wholeSuite = o.PlanPath is null && o.Frameworks is not { Count: > 0 } && o.Hosts is not { Count: > 0 };
        RunMode mode;
        TestPlan? plan = null;
        IReadOnlyList<HostConfig> hosts = [];
        Fleet.FleetConfig? fleet = null;
        Fleet.FleetTls? fleetTls = null;
        int slots;
        try
        {
            if (o.PlanPath is not null)
                plan = PlanParser.Load(o.PlanPath);
            (mode, var machines) = await ModeSelection.ResolveAsync(o, Log, ct, wholeSuite ? TimingStore.Load(flockDir) : null);
            if (mode == RunMode.Fleet)
            {
                if (o.IncludeBusy)
                    Log("note: --include-busy is for SSH hosts; the fleet places shards by load itself");
                fleet = Fleet.FleetConfig.Load(o.FleetFile);
                fleetTls = Fleet.FleetTls.Load(fleet.TlsDir);
                slots = ModeSelection.FleetSlots(o.FleetFile, o.Hosts is { Count: > 0 } named ? named.ToList() : machines);
            }
            else
            {
                hosts = mode == RunMode.Local && !File.Exists(o.HostsConfigPath ?? Hosts.DefaultPath)
                    ? Hosts.Select([Hosts.ImplicitLocal()], o.Hosts)
                    : Hosts.Select(Hosts.Load(o.HostsConfigPath), o.Hosts);
                if (mode == RunMode.Local)
                    hosts = hosts.Where(h => h.IsLocal).DefaultIfEmpty(Hosts.ImplicitLocal()).ToList();
                slots = hosts.Sum(h => h.Slots);
            }
        }
        catch (Exception ex) when (ex is PlanException or HostsConfigException or Fleet.FleetConfigException or Fleet.FleetCertException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }

        var runId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var localRunDir = Path.Combine(flockDir, "runs", runId);
        Directory.CreateDirectory(localRunDir);
        _ = Task.Run(() => Fleet.Housekeeping.DropOldTrx(Path.Combine(flockDir, "runs"), DateTime.UtcNow), CancellationToken.None);
        // Keep results out of `git status` and out of the next snapshot, whatever the repo's .gitignore says.
        var selfIgnore = Path.Combine(flockDir, ".gitignore");
        if (!File.Exists(selfIgnore))
            await File.WriteAllTextAsync(selfIgnore, "*\n", ct);

        SnapshotResult snapshot;
        SchedulerOptions scheduling;
        string? baseRunsettings = null;
        try
        {
            scheduling = o.Scheduling(RepoSettingsFile.Load(repoRoot));
            snapshot = await Snapshot.CreateAsync(repoRoot, ct);
            Log($"snapshot {snapshot.Commit[..12]} (run {runId})");
            if (plan is null)
            {
                var auto = await AutoPlan.CreateAsync(repoRoot, snapshot.Commit, Log, ct, o.Frameworks, slots);
                plan = auto.Plan;
                Log($"plan: {Scheduler.Plural(plan.Shards.Count, "shard")} from {Scheduler.Plural(plan.Shards.Select(x => x.Project).Distinct().Count(), "test project")}" +
                    (File.Exists(Path.Combine(repoRoot, RepoSettings.FileName)) ? $" ({RepoSettings.FileName})" : ""));
                foreach (var note in auto.Notes)
                    Log($"  {note}");
            }
            if (plan.Runsettings is not null)
            {
                try { baseRunsettings = await Git.RunAsync(repoRoot, ["show", $"{snapshot.Commit}:{plan.Runsettings}"], ct); }
                catch (GitException) { throw new PlanException($"runsettings '{plan.Runsettings}' is not in the working tree"); }
            }
        }
        catch (Exception ex) when (ex is GitException or PlanException)
        {
            log.WriteLine($"flock: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Cancelled;
        }

        // The plan the run used, next to its results; fleet agents read it from here too.
        var planPath = Path.Combine(localRunDir, "plan.json");
        if (o.PlanPath is not null)
            File.Copy(o.PlanPath, planPath, overwrite: true);
        else
            await File.WriteAllTextAsync(planPath, PlanParser.Serialize(plan), ct);

        string? envKey = null, envKeyError = null;
        if (plan.Environment is { } environment)
        {
            try
            {
                envKey = await EnvKey.ComputeAsync(repoRoot, snapshot.Commit, environment.AppHost, ct);
                Log($"environment {environment.AppHost}: envKey {envKey}");
            }
            catch (Exception ex) when (ex is GitException or PlanException)
            {
                envKeyError = ex.Message;
                Log($"warning: no warm environment for this run: {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                return ExitCodes.Cancelled;
            }
        }

        var run = new RunContext(runId, plan, repoRoot, snapshot.Commit, localRunDir, baseRunsettings, envKey, envKeyError);

        // The event log is written for every run, UI or not; nothing below depends on a UI process.
        using var events = RunEventLog.Create(o.StateDir ?? StateDir.Default, runId, repoRoot, plan.RepoName, Log);
        events.Append(new RunEvent
        {
            Type = EventTypes.RunStarted,
            RunId = runId,
            Repo = repoRoot,
            RepoName = plan.RepoName,
            Commit = snapshot.Commit,
            PlanFile = Path.GetFullPath(o.PlanPath ?? planPath),
            ResultsDir = localRunDir,
            Hosts = hosts.Select(h => new RunHostInfo(h.Name, h.Ssh, h.Slots)).ToList(),
            Shards = plan.Shards.Select(s => new RunShardInfo(s.Id, s.Project, s.EstimatedSeconds, s.Framework)).ToList(),
            EnvKey = envKey,
            Mode = fleet is null ? null : "fleet",
        });
        Log($"live view: {UiCommand.RunUrl(runId)} (while `flock ui` runs)");

        // After 60 s without a line: where the run stands, so a long shard does not look like a hang.
        var progress = new RunProgress(plan.Shards.Count);
        TimeSpan? firstShard = null;
        events.Observer = e =>
        {
            if (e.Type == EventTypes.ShardStarted)
                firstShard ??= started.Elapsed;
            progress.Observe(e);
        };
        using var progressStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, RunProgress.QuietFor.TotalSeconds)), progressStop.Token);
                    if (quiet.Elapsed > RunProgress.QuietFor)
                        Log(progress.Line(started.Elapsed));
                }
            }
            catch (Exception) { /* the progress line must never cost the run its bookkeeping */ }
        }, CancellationToken.None);

        var exitCode = ExitCodes.Failed;
        RunSummary? summary = null;
        try
        {
            exitCode = await RunScheduledAsync();
            return exitCode;
        }
        finally
        {
            await progressStop.CancelAsync();
            await progressLoop;
            var state = exitCode switch
            {
                ExitCodes.Passed => RunStates.Passed,
                ExitCodes.Cancelled => RunStates.Cancelled,
                _ => ct.IsCancellationRequested ? RunStates.Cancelled : RunStates.Failed,
            };
            events.Append(new RunEvent
            {
                Type = EventTypes.RunFinished,
                Outcome = state,
                ExitCode = exitCode,
                DurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
                Passed = summary?.Shards.Sum(x => x.Passed),
                Failed = summary?.Shards.Sum(x => x.Failed),
                Skipped = summary?.Shards.Sum(x => x.Skipped),
            });
            events.Finish(state);
        }

        async Task<int> RunScheduledAsync()
        {
            if (fleet is not null)
            {
                await Fleet.FleetUpdate.BeforeRunAsync(fleet, fleetTls!, o.FleetFile, Log, ct);
                var r = await Fleet.FleetRun.ExecuteAsync(run, File.ReadAllText(planPath), events, fleet, fleetTls!, o, scheduling, Log, ct);
                if (r.Schedule is null)
                    return r.ErrorExit ?? ExitCodes.Failed;
                return await SummarizeAsync(r.Schedule, r.Hosts);
            }

            // Probe: reachable and not busy. The local host always joins.
            var hostSummaries = new List<HostSummary>();
            var probes = await Task.WhenAll(hosts.Select(async h =>
            {
                var remote = new Remote(h, h.IsLocal ? o.LocalFlockHome : null);
                if (h.IsLocal)
                    return (remote, joined: true, reason: (string?)null);
                var load = await remote.ProbeAsync(ct);
                if (load is null)
                    return (remote, joined: false, reason: "unreachable");
                var busy = load.LoadAvg1 >= 0.75 * load.Cpus;
                var desc = $"load {load.LoadAvg1:0.00} on {load.Cpus} cpus";
                if (busy && !o.IncludeBusy)
                    return (remote, joined: false, reason: $"busy ({desc})");
                return (remote, joined: true, reason: desc);
            }));
            if (ct.IsCancellationRequested)
                return ExitCodes.Cancelled;

            foreach (var p in probes)
            {
                if (hosts.Count > 1 || !p.remote.Host.IsLocal)
                    Log($"[{p.remote.Name}] {(p.joined ? "joins" : "skipped")}{(p.reason is null ? "" : $": {p.reason}")}");
                events.Append(p.joined
                    ? new RunEvent { Type = EventTypes.HostJoined, Host = p.remote.Name, Slots = p.remote.Host.Slots, Reason = p.reason }
                    : new RunEvent { Type = EventTypes.HostSkipped, Host = p.remote.Name, Reason = p.reason });
                if (!p.joined)
                    hostSummaries.Add(new HostSummary(p.remote.Name, "skipped", p.reason));
            }

            var executors = probes.Where(p => p.joined).Select(p => new RemoteHostExecutor(p.remote, run, Log, events)).ToList();
            if (executors.Count == 0)
            {
                log.WriteLine("flock: no machine can take part in this run");
                return ExitCodes.Failed;
            }

            ScheduleResult schedule;
            try
            {
                var scheduler = new Scheduler(executors, scheduling, Log, new RunRecorder(events));
                schedule = await scheduler.RunAsync(plan.Shards, ct);
            }
            finally
            {
                if (ct.IsCancellationRequested)
                    Log("cancelled; stopping the tests and cleaning up");
                await Task.WhenAll(executors.Select(e => e.DisposeAsync().AsTask()));
            }

            foreach (var h in schedule.Hosts)
                hostSummaries.Add(new HostSummary(h.Name, !h.Prepared ? "dropped" : h.Error is null ? "ran" : "lost", h.Error));
            return await SummarizeAsync(schedule, hostSummaries);
        }

        async Task<int> SummarizeAsync(ScheduleResult schedule, List<HostSummary> hostSummaries)
        {
            if (schedule.Hosts.All(h => !h.Prepared) && !schedule.Cancelled)
                Log(schedule.Hosts.Count == 1 ? "nothing ran" : "no machine could prepare the run, so nothing ran");

            string? hint = null;
            summary = Results.Summarize(runId, snapshot.Commit, plan.Shards, schedule, started.Elapsed, localRunDir, hostSummaries);
            var timings = Results.ClassTimingsFrom(plan.Shards, schedule);
            await File.WriteAllTextAsync(Path.Combine(localRunDir, "class-timings.json"),
                JsonSerializer.Serialize(timings, Results.Json), CancellationToken.None);
            try
            {
                // What the next plan is made from (flock test without --plan).
                var store = TimingStore.Load(flockDir);
                store.Record(plan.Shards, schedule, timings, wholeProjects: o.PlanPath is null);
                if (wholeSuite && summary.Success && firstShard is { } prepared)
                {
                    var name = mode switch { RunMode.Fleet => "fleet", RunMode.Ssh => "ssh", _ => TimingStore.Local };
                    store.RecordRun(name, summary.DurationSeconds, prepared.TotalSeconds, [.. schedule.Attempts.Select(a => a.Host).Distinct(StringComparer.Ordinal)],
                        summary.Shards.Sum(s => s.Passed + s.Failed + s.Skipped), ModeSelection.Configured(name, o.HostsConfigPath, o.FleetFile));
                    if (o.Mode == RunMode.Auto && store.SecondsIn(TimingStore.Local) is null && store.SecondsIn(name) is { } there &&
                        store.EstimateHere(plan.Shards, Hosts.ImplicitLocal().Slots) is { } here && here <= 1.05 * there)
                        hint = $"hint: this machine alone may be as quick, about {here:0} s. flock test --local tries it; once it has, flock test picks the quicker one by itself";
                }
                store.Save(flockDir);
            }
            catch (IOException ex)
            {
                Log($"warning: could not update {Path.Combine(flockDir, TimingStore.FileName)}: {ex.Message}");
            }

            if (o.Json)
            {
                var json = JsonSerializer.Serialize(summary, Results.Json);
                await File.WriteAllTextAsync(Path.Combine(localRunDir, "summary.json"), json, CancellationToken.None);
                await stdout.WriteLineAsync(json);
            }
            else
            {
                Results.PrintTable(summary, stdout);
            }
            if (hint is not null)
                (o.Json ? log : stdout).WriteLine(hint);

            // Every shard as planned would be the same as flock test again (nothing built, say).
            if (!summary.Success && !schedule.Cancelled && Results.RerunPlan(plan, schedule) is { } rerun && !rerun.Shards.SequenceEqual(plan.Shards))
            {
                var rerunPath = Path.Combine(localRunDir, "rerun.json");
                await File.WriteAllTextAsync(rerunPath, PlanParser.Serialize(rerun), CancellationToken.None);
                var whole = rerun.Shards.Count(x => plan.Shards.Any(s => s.Id == x.Id)); // its failed tests alone get an id of their own
                var tests = summary.FailedTests.Select(t => t.FullName).Distinct().Count();
                (o.Json ? log : stdout).WriteLine(
                    $"next: flock test --plan {Path.GetRelativePath(Environment.CurrentDirectory, rerunPath)}   " +
                    $"(runs again only {string.Join(" and ", new[] { tests > 0 ? Scheduler.Plural(tests, "failed test") : null, whole > 0 ? Scheduler.Plural(whole, "unfinished shard") : null }.OfType<string>())})");
            }

            return schedule.Cancelled ? ExitCodes.Cancelled : summary.ExitCode;
        }
    }
}
