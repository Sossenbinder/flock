using System.Diagnostics;
using System.Xml.Linq;

namespace Flock;

/// <summary>Everything a host needs to know about the current run.</summary>
public sealed record RunContext(
    string RunId,
    TestPlan Plan,
    string RepoRoot,
    string Commit,
    string LocalRunDir,
    string? BaseRunsettings,
    string? EnvKey = null,
    string? EnvKeyError = null,
    string? Repository = null);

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
    /// <summary>As long as one shard may take.</summary>
    private static readonly TimeSpan WorktreeWait = TimeSpan.FromMinutes(15);

    private LockLease? _lease;
    private bool _refPushed;
    private IReadOnlyDictionary<string, string>? _envVariables;
    /// <summary>By project, when the repository runs its tests on Microsoft.Testing.Platform; null: VSTest.</summary>
    private IReadOnlyDictionary<string, TestApp>? _testApps;
    private readonly Dictionary<(string Project, string? Framework), string> _notBuilt = [];
    /// <summary>What each project's own run settings say, asked once, when its first shard with a filter starts.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Project, string? Framework), Lazy<Task<string?>>> _ownRunsettings = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool>>> _onlyNUnit = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _shardIndex = run.Plan.Shards
        .Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);

    private readonly TaskCompletionSource _runOver = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void RunOver() => _runOver.TrySetResult();
    public bool Waiting { get; private set; }

    public string Name => remote.Name;
    public int Slots => remote.Host.Slots;

    private string Repo => run.Plan.RepoName;
    private string WorkDir => $"{Repo}/wt-{_lease!.Index}";

    /// <summary>Where <c>dotnet</c> runs for a project (<see cref="TestProjectFinder.BelowGlobalJson"/>), and the project's path from there.</summary>
    private (string Dir, string Project) At(string project) =>
        _folders.GetValueOrDefault(project) is { } folder ? ($"{WorkDir}/{folder}", project[(folder.Length + 1)..]) : (WorkDir, project);
    private IReadOnlyDictionary<string, string> _folders = new Dictionary<string, string>();
    private bool _responseFile;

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

        _lease = await WaitForWorktreeAsync(ct);
        log($"[{Name}] runs in its checkout wt-{_lease.Index}");

        if (prepareWorktree is null)
        {
            _refPushed = true; // set first: a push that dies halfway may still have created the ref
            var push = await remote.PushAsync(run.RepoRoot, Repo, run.Commit, run.RunId, ct);
            if (!push.Ok)
                throw new InvalidOperationException($"git push failed: {push.ErrorText}");
        }
        var clock = await WriteWorktreeAsync(anew: false, ct);

        for (var (again, cutOff, incomplete) = (1, 0, false); ;)
        {
            // The warm environment comes up alongside the test build (docs/warm-env.md), from the same checkout.
            using var envCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var envTask = PrepareEnvironmentAsync(envCts.Token);
            var (sound, whole) = (false, false);
            IReadOnlyList<string> gone = [];
            try
            {
                whole = await BuildTestsAsync(ct);
                // What was built after that looks older than what was built before it, and may have been left out of what uses it.
                sound = whole && !clock.WentBackUntil(await remote.ClockAsync(ct));
                if (sound && !incomplete)
                    sound = (gone = OfThisRun(await remote.NotBuiltAgainAsync(WorkDir, ct))).Count == 0;
            }
            finally
            {
                if (!sound)
                {
                    await envCts.CancelAsync();
                    try { await envTask; } catch (OperationCanceledException) { }
                }
            }
            if (sound)
            {
                _envVariables = await envTask;
                if (prepareWorktree is null) // else the agent does it, once it has installed what the tests need
                    await remote.RecordBuiltAsync(WorkDir, ct);
                return true;
            }
            if (!whole && ++cutOff > 6)
                throw new InvalidOperationException("the build is cut off again and again here, so nobody knows what is in it: " + string.Join('\n', _cutOff.Values));
            incomplete |= gone.Count > 0;
            if (whole && gone.Count == 0 && ++again > 4)
                throw new InvalidOperationException("this machine's clock is set back again and again while it builds, so nobody knows what is in the build");
            log(gone.Count > 0 ? $"[{Name}] the last run's tests changed {Scheduler.Plural(gone.Count, "built file")} that this build does not make again ({gone[0].TrimStart('.', '/')}): building everything again"
                : whole ? $"[{Name}] this machine's clock was set back while it built: building everything again"
                : $"[{Name}] that build did not end with an error of the compiler, so it may have left something half done: building again from nothing");
            _notBuilt.Clear();
            clock = await WriteWorktreeAsync(anew: true, ct);
        }
    }

    /// <summary>Without what belongs to projects this run does not build: a run that does will ask again.</summary>
    private List<string> OfThisRun(IEnumerable<string> files)
    {
        var projects = run.Plan.Shards.Select(s => s.Project).Distinct(StringComparer.Ordinal).ToList();
        return [.. files.Where(f => projects.Any(p => f.StartsWith($"./{Path.GetDirectoryName(p)}/".Replace("//", "/"), StringComparison.Ordinal) || f.Contains($"/{AutoPlan.StemOf(p)}/", StringComparison.Ordinal)))];
    }

    /// <summary>Several people may test the same repository at once; who comes third waits for one of the others.</summary>
    private async Task<LockLease> WaitForWorktreeAsync(CancellationToken ct)
    {
        for (var waited = Stopwatch.StartNew(); ;)
        {
            if (await remote.AcquireWorktreeAsync(Repo, WorktreePoolSize, ct) is { } lease)
            {
                Waiting = false;
                return lease;
            }
            if (waited.Elapsed >= WorktreeWait)
                throw new InvalidOperationException($"no free checkout: other runs have held all {WorktreePoolSize} for {(int)WorktreeWait.TotalMinutes} min");
            if (!Waiting)
            {
                var why = $"all {WorktreePoolSize} checkouts here are in use by other runs; waiting for one";
                log($"[{Name}] {why}");
                events?.Append(new RunEvent { Type = EventTypes.HostWaiting, Host = Name, Reason = why });
                Waiting = true;
            }
            if (await Task.WhenAny(_runOver.Task, Task.Delay(TimeSpan.FromSeconds(2), ct)) == _runOver.Task)
                throw new OperationCanceledException("the run is over");
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>The run's files into the worktree. Returns the machine's clock from before.</summary>
    private async Task<Remote.ClockReading> WriteWorktreeAsync(bool anew, CancellationToken ct)
    {
        var (deleted, clock) = await remote.StartWorktreeAsync(WorkDir, anew, ct, repository: run.Repository);
        if (deleted is not null && !anew)
            log($"[{Name}] {deleted}, so everything is built again");
        var written = prepareWorktree is not null ? await prepareWorktree(_lease!.Index, ct) : await remote.CheckoutAsync(Repo, _lease!.Index, run.Commit, ct);
        return written.Ok ? clock : throw new InvalidOperationException($"{(prepareWorktree is not null ? "code transfer" : "checkout")} failed: {written.ErrorText}");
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

    /// <summary>False: a build stopped halfway, and what it left must not be built on. The next call, in a new checkout, goes around it.</summary>
    private async Task<bool> BuildTestsAsync(CancellationToken ct)
    {
        var targets = run.Plan.Shards.Select(s => (s.Project, s.Framework)).Distinct().ToList();
        _folders = await FoldersAsync(ct);
        foreach (var dir in targets.Select(t => At(t.Project).Dir).Distinct(StringComparer.Ordinal))
            if (await MissingRuntime.SdkAsync(remote, dir, ct) is { } noSdk)
                throw new InvalidOperationException(noSdk);
        await LeaveOutWithoutRuntimeAsync(targets, ct);
        foreach (var (target, why) in _cutOff)
            _notBuilt[target] = why;
        targets.RemoveAll(_cutOff.ContainsKey);
        var projects = targets.Select(t => t.Project).ToList();
        // MSBuild reads a Directory.Build.rsp from above the project it builds; the one for all of them lies elsewhere.
        if (targets.Count > 1 && !_responseFile && targets.Select(t => At(t.Project).Dir).Distinct(StringComparer.Ordinal).Count() == 1 && !_oneByOne)
        {
            var (built, unfinished) = await BuildTogetherAsync(targets, ct);
            if (built)
            {
                _testApps = await TestAppsAsync(projects.Distinct(StringComparer.Ordinal).ToList(), ct);
                return true;
            }
            if (unfinished)
            {
                _oneByOne = true;
                return false;
            }
        }
        _oneByOne = false;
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
                build = await remote.RunJobAsync(run.RunId, $"{Name}.build-{i}", At(projects[i]).Dir,
                    ["dotnet", "build", At(projects[i]).Project, "-c", "Release", .. (string[])(targets[i].Framework is { } f ? ["-f", f] : []), .. BuildProperties], files: null, ct, builds: WorkDir);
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
                if (build.Unfinished && i < projects.Count - 1)
                {
                    _cutOff[targets[i]] = _notBuilt[targets[i]];
                    return false;
                }
                continue;
            }
            log($"[{Name}] built {label} ({sw.Elapsed.TotalSeconds:0} s)");
            events?.Append(new RunEvent
            {
                Type = EventTypes.BuildFinished, Host = Name, Project = projects[i], DurationSeconds = Seconds(sw.Elapsed),
            });
        }
        _testApps = await TestAppsAsync(targets.Where(t => !_notBuilt.ContainsKey(t)).Select(t => t.Project).Distinct(StringComparer.Ordinal).ToList(), ct);
        return true;
    }

    /// <summary>Those whose build stopped halfway: everything else is built without them.</summary>
    private readonly Dictionary<(string Project, string? Framework), string> _cutOff = [];
    private bool _oneByOne;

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
    private async Task<(bool Built, bool Unfinished)> BuildTogetherAsync(IReadOnlyList<(string Project, string? Framework)> targets, CancellationToken ct)
    {
        const string file = "all-tests.proj";
        var label = Scheduler.Plural(targets.Select(t => t.Project).Distinct(StringComparer.Ordinal).Count(), "test project");
        var sw = Stopwatch.StartNew();
        log($"[{Name}] building {label}");
        events?.Append(new RunEvent { Type = EventTypes.BuildStarted, Host = Name, Project = label });
        string? error = "cancelled";
        bool unfinished;
        try
        {
            var build = await remote.RunJobAsync(run.RunId, $"{Name}.build", At(targets[0].Project).Dir,
                ["dotnet", "build", $"{Remote.RunDirToken}/{file}", "-c", "Release", .. BuildProperties],
                new Dictionary<string, string> { [file] = AllTestsProject(targets.Select(t => (At(t.Project).Project, t.Framework))) }, ct, builds: WorkDir);
            unfinished = build.Unfinished;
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
        return (error is null, unfinished);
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
        var apps = new Dictionary<string, TestApp>(StringComparer.Ordinal);
        var selected = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var (dir, path) = At(project);
            if (!selected.TryGetValue(dir, out var mtp))
            {
                var globalJson = await remote.RunScriptAsync(remote.NewScript().Var("WORKDIR", dir)
                    .Line("""cd "$FLOCK_HOME/$WORKDIR" && if [ -f global.json ]; then cat global.json; fi"""), ct);
                selected[dir] = mtp = globalJson.Ok && TestingPlatform.Selected(globalJson.StdOut);
            }
            if (!mtp)
                continue;
            var script = remote.NewScript().Var("WORKDIR", dir).Var("PROJECT", path).Var("PATTERN", TestingPlatform.PackagePattern).Line("""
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
        return apps.Count == 0 ? null : apps;
    }

    private async Task<IReadOnlyDictionary<string, string>> FoldersAsync(CancellationToken ct)
    {
        var listed = await remote.RunScriptAsync(remote.NewScript().Var("WORKDIR", WorkDir).Line("""
            cd "$FLOCK_HOME/$WORKDIR" || exit 0
            find . -maxdepth 1 \( -type f -o -type l \) | cut -c3-
            find . -mindepth 2 -name node_modules -prune -o \( -type f -o -type l \) \( -name global.json -o -name Directory.Build.rsp \) -print | cut -c3-
            """), ct);
        if (!listed.Ok)
            throw new InvalidOperationException($"could not look through the checkout: {listed.ErrorText}");
        var files = listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        _responseFile = files.Any(f => f.Split('/')[^1] == "Directory.Build.rsp");
        return run.Plan.Shards.Select(s => s.Project).Distinct(StringComparer.Ordinal).Select(p => (Project: p, Folder: TestProjectFinder.BelowGlobalJson(files, p)))
            .Where(p => p.Folder is not null).ToDictionary(p => p.Project, p => p.Folder!, StringComparer.Ordinal);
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
        bool noTestsFails;
        try
        {
            var settings = run.BaseRunsettings;
            if (run.Plan.Runsettings is null && shard.Filter is not null && app is null) // Microsoft.Testing.Platform does not look at them
                settings = await OwnRunsettingsAsync(shard.Project, shard.Framework, ct);
            noTestsFails = RunSettings.NoTestsFails(settings);
            var here = shard with { Project = At(shard.Project).Project };
            if (shard is { ByClass: true, Filter: { } byClass } && app is null or { Kind: TestAppKind.Runsettings } && await OnlyNUnitAsync(shard.Project, ct))
                here = here with { Filter = RunSettings.ExactClasses(byClass) };
            var planned = run.Plan.Runsettings is { } named ? string.Concat(Enumerable.Repeat("../", At(shard.Project).Dir.Count(c => c == '/') - WorkDir.Count(c => c == '/'))) + named : null;
            (command, files) = app is null
                ? ShardCommand(here, job, trx, planned, settings)
                : TestingPlatform.ShardCommand(app, here, job, trx, planned, settings);
        }
        catch (PlanException ex)
        {
            return new ShardExecution(ExitCodes.Usage, null, ex.Message);
        }
        var environment = ShardEnvironment(_envVariables, run.RunId, _shardIndex[shard.Id], attempt, extraEnvironment);
        if (app is { Trx: false }) // its output is read
            environment = new Dictionary<string, string>(environment, StringComparer.Ordinal) { ["DOTNET_CLI_UI_LANGUAGE"] = "en" };

        var result = await remote.RunJobAsync(run.RunId, job, At(shard.Project).Dir, command, files, ct, environment, ownLanguage: true);
        if (result.HostLost)
            throw new HostLostException(result.OutputTail);

        var localTrx = Path.Combine(run.LocalRunDir, Name, trx);
        var fetched = app is { Trx: false }
            ? await ResultsFromConsoleAsync(job, localTrx, ct)
            : await remote.FetchAsync(run.RunId, trx, localTrx, ct);
        if (result.ExitCode != 0 && MissingRuntime.Describe(result.OutputTail) is { } missing && NoResults(fetched ? localTrx : null))
            return new ShardExecution(result.ExitCode, null, missing) { CannotRunHere = true };
        if (result.ExitCode == 0 && !fetched && (app is null ? await WhyNoResultsAsync(shard, job, localTrx, ct) : NoResultsFile) is { } why)
            return new ShardExecution(0, null, why) { ResultsMissing = true };
        if (result.ExitCode == 0 && Unlisted(localTrx) is > 0 and var unlisted)
            return new ShardExecution(0, localTrx, $"dotnet test ended with exit code 0, but its results file counts {Scheduler.Plural(unlisted, "error")} that it does not name. " +
                "xUnit.net v3 3.2 does this for a theory without data or a test whose arguments do not fit: without a results file (dotnet test) it shows them, and version 4 always does") { ResultsMissing = true };
        var exit = result.ExitCode;
        if (shard.Filter is not null && (exit == ShardExecution.NoTests && app is not null || exit == 0 && app is null && noTestsFails && NoResults(localTrx)))
        {
            // The project's classes in this shard are gone, or skipped. Microsoft.Testing.Platform may write no results then.
            if (!fetched)
                await File.WriteAllTextAsync(localTrx, Trx.Empty, ct);
            return NothingRan(localTrx) ? new ShardExecution(ShardExecution.NoTests, localTrx, null) : new ShardExecution(1, localTrx, result.OutputTail);
        }
        if (exit == ShardExecution.NoTests) // a whole project without tests
            return new ShardExecution(1, fetched ? localTrx : null, ShardExecution.NoTestsFails + "\n" + result.OutputTail);
        return new ShardExecution(exit, fetched || exit == 0 ? localTrx : null, exit == 0 ? null : result.OutputTail);
    }

    /// <summary>Why a shard is no pass although <c>dotnet test</c> ended with 0.</summary>
    public const string NoResultsFile = "dotnet test ended with exit code 0, but there is no results file, so nobody knows which tests ran";

    /// <summary>The same, for a project flock knows the reason of.</summary>
    public const string OldTestingPlatform = NoResultsFile + ". The project runs its tests on Microsoft.Testing.Platform through TestingPlatformDotnetTestSupport, " +
        "which writes none; with the .NET 10 SDK and \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } in global.json, flock can read them";

    /// <summary>The same, for one that names no way to run on VSTest at all: it finds none of its tests, and with some SDKs says nothing.</summary>
    public const string OnlyTestingPlatform = NoResultsFile + ". The project runs its tests on Microsoft.Testing.Platform, and VSTest, which dotnet test uses here, sees none " +
        "of them; choose it with \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } in global.json, or reference Microsoft.NET.Test.Sdk and the framework's VSTest adapter";

    /// <summary>
    /// VSTest writes a results file even when a project has no tests. There is none only when <c>dotnet test</c> did not start it,
    /// because the project is no test project after all in a Release build: MSBuild has to say so, then there are no tests, an empty
    /// file is written, and this returns null. Otherwise: why nobody knows.
    /// </summary>
    private async Task<string?> WhyNoResultsAsync(Shard shard, string job, string localTrx, CancellationToken ct)
    {
        var script = remote.NewScript().Var("WORKDIR", At(shard.Project).Dir).Var("PROJECT", At(shard.Project).Project)
            .Array("MORE", shard.Framework is null ? [] : [$"-p:TargetFramework={shard.Framework}"]).Line("""
            cd "$FLOCK_HOME/$WORKDIR" || exit 1
            dotnet msbuild "$PROJECT" -nologo -p:Configuration=Release ${MORE[@]+"${MORE[@]}"} -getProperty:IsTestProject -getProperty:IsTestingPlatformApplication \
              -getProperty:TestingPlatformDotnetTestSupport
            """);
        var asked = await remote.RunScriptAsync(script, ct);
        bool Says(string property) => TestProjectFinder.Property(asked.StdOut, property).Equals("true", StringComparison.OrdinalIgnoreCase);
        if (!asked.Ok || !asked.StdOut.Contains("\"IsTestProject\"", StringComparison.Ordinal) || Says("IsTestProject"))
            return NoResultsFile;
        // Its tests run through the VSTest target of an SDK before 10, which passes no logger on.
        if (Says("IsTestingPlatformApplication"))
            return Says("TestingPlatformDotnetTestSupport") ? OldTestingPlatform : OnlyTestingPlatform;
        var console = localTrx + ".log";
        if (!await remote.FetchAsync(run.RunId, $"{job}.log", console, ct))
            return NoResultsFile;
        var output = await File.ReadAllTextAsync(console, ct);
        File.Delete(console);
        // "Test run for … (.NETCoreApp,Version=v10.0)", in the user's language.
        if (output.Contains("(.NETCoreApp,Version=", StringComparison.Ordinal) || output.Contains("test files matched", StringComparison.Ordinal))
            return NoResultsFile;
        await File.WriteAllTextAsync(localTrx, Trx.Empty, ct);
        return null;
    }

    /// <summary>Whether NUnit's is the only test adapter among a project's packages. The answer is the same on every machine: the packages are.</summary>
    private async Task<bool> OnlyNUnitAsync(string project, CancellationToken ct)
    {
        var asked = _onlyNUnit.GetOrAdd(project, _ => new(async () =>
        {
            var r = await remote.RunScriptAsync(remote.NewScript().Var("WORKDIR", At(project).Dir).Var("PROJECT", At(project).Project).Line("""
                cd "$FLOCK_HOME/$WORKDIR" || exit 1
                ASSETS="$(dirname -- "$PROJECT")/obj/project.assets.json"
                [ -f "$ASSETS" ] || ASSETS="$(dotnet msbuild "$PROJECT" -nologo -getProperty:ProjectAssetsFile)" || exit 1
                grep -oiE '"([a-z0-9._-]*(TestAdapter|TestSdk|VisualStudio)|TUnit\.Engine|xunit\.v3\.core[a-z0-9.-]*)/[0-9]' "$ASSETS" | tr -d '"' | sed 's|/[0-9]$||' | sort -fu
                """), ct);
            if (!r.Ok)
                throw new PlanException($"could not find out which test framework {project} uses: {Tail(r.ErrorText, 3)}");
            return r.StdOut.Trim().Equals("NUnit3TestAdapter", StringComparison.OrdinalIgnoreCase);
        }));
        try { return await asked.Value.WaitAsync(ct); }
        catch
        {
            _onlyNUnit.TryRemove(project, out _); // a cancelled or failed answer is not kept
            throw;
        }
    }

    /// <summary>
    /// The run settings a project names itself (<c>RunSettingsFilePath</c>, or what <c>dotnet test -s</c> sets, <c>VSTestSetting</c>, which
    /// counts first), or null.
    /// <c>dotnet test</c> uses them by itself, but not next to the settings file that carries a shard's filter: that one has to
    /// contain them, or a project would run with them whole and without them once it is split.
    /// </summary>
    private async Task<string?> OwnRunsettingsAsync(string project, string? framework, CancellationToken ct)
    {
        var asked = _ownRunsettings.GetOrAdd((project, framework), _ => new(async () =>
        {
            var script = remote.NewScript().Var("WORKDIR", At(project).Dir).Var("PROJECT", At(project).Project)
                .Array("MORE", framework is null ? [] : [$"-p:TargetFramework={framework}"]).Line("""
                cd "$FLOCK_HOME/$WORKDIR" || exit 1
                for PROPERTY in VSTestSetting RunSettingsFilePath; do
                  FILE="$(dotnet msbuild "$PROJECT" -nologo -p:Configuration=Release ${MORE[@]+"${MORE[@]}"} "-getProperty:$PROPERTY")" || { echo "$FILE" >&2; exit 1; }
                  [ -z "$FILE" ] || break
                done
                [ -n "$FILE" ] || exit 0
                case "$FILE" in /*) ;; *) FILE="$(dirname -- "$PROJECT")/$FILE" ;; esac
                cat -- "$FILE"
                """);
            var r = await remote.RunScriptAsync(script, ct);
            if (!r.Ok)
                throw new PlanException($"could not read the run settings {project} names (RunSettingsFilePath): {Tail(r.ErrorText, 3)}");
            return string.IsNullOrWhiteSpace(r.StdOut) ? null : r.StdOut;
        }));
        try { return await asked.Value.WaitAsync(ct); }
        catch
        {
            _ownRunsettings.TryRemove((project, framework), out _); // a cancelled or failed answer is not kept
            throw;
        }
    }

    private static int Unlisted(string trx)
    {
        try { return Trx.Load(trx).Unlisted; }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return 0; } // Results says that it cannot be read
    }

    private static bool NothingRan(string trx)
    {
        try { return Trx.Load(trx) is { Passed: 0, Failed: 0, Aborted: false }; }
        catch (Exception ex) when (ex is IOException or FormatException or System.Xml.XmlException) { return false; }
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
