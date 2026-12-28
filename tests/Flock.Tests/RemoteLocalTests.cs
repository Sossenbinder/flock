using System.Diagnostics;
using CliWrap;
using CliWrap.Buffered;

namespace Flock.Tests;

/// <summary>
/// Exercises the host-side scripts against the local host (plain <c>bash -s</c>) with a temporary FLOCK_HOME. SSH
/// hosts run the exact same scripts, only through <c>ssh host bash -s</c>.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RemoteLocalTests : IDisposable
{
    private readonly TempDir _home = new();
    private readonly Remote _remote;

    public RemoteLocalTests()
    {
        _remote = new Remote(new HostConfig("local", null, 1), _home.Path);
        Directory.CreateDirectory(_home.Combine("work"));
    }

    public void Dispose() => _home.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Job_arguments_and_files_arrive_verbatim()
    {
        string[] args = ["plain", "with space", "quote'single", "quote\"double", "$HOME `id` $(id)", "new\nline", "*", "", "-n"];
        var big = new string('f', 200_000) + "&<>'\"$`\\";

        var result = await _remote.RunJobAsync("run1", "argjob", "work",
            ["bash", "-c", "printf '%s\\0' \"$@\" > args.bin; cp \"$0\" big.txt", $"{Remote.RunDirToken}/big.in", .. args],
            new Dictionary<string, string> { ["big.in"] = big }, Ct);

        Assert.Equal(0, result.ExitCode);
        var received = (await File.ReadAllTextAsync(_home.Combine("work", "args.bin"), Ct)).Split('\0')[..^1];
        Assert.Equal(args, received);
        Assert.Equal(big, await File.ReadAllTextAsync(_home.Combine("work", "big.txt"), Ct));
        Assert.False(File.Exists(_home.Combine("runs", "run1", "argjob.pid")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Job_environment_arrives_verbatim_and_tokens_are_replaced()
    {
        var env = new Dictionary<string, string>
        {
            ["ConnectionStrings__postgres"] = "Host=localhost;Password=a'b\"c$HOME`id`;",
            ["FLOCK_SHARD_ID"] = "fabc123a1",
            ["MULTI"] = "line1\nline2",
        };

        var result = await _remote.RunJobAsync("run1", "envjob", "work",
            ["bash", "-c", "printf '%s\\0' \"$ConnectionStrings__postgres\" \"$FLOCK_SHARD_ID\" \"$MULTI\" \"$1\" > env.bin", "-", $"{Remote.FlockHomeToken}/x"],
            null, Ct, env);

        Assert.Equal(0, result.ExitCode);
        var received = (await File.ReadAllTextAsync(_home.Combine("work", "env.bin"), Ct)).Split('\0')[..^1];
        Assert.Equal([env["ConnectionStrings__postgres"], "fabc123a1", "line1\nline2", _home.Combine("x")], received);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Failed_job_reports_exit_code_and_log_tail()
    {
        var result = await _remote.RunJobAsync("run1", "failjob", "work", ["bash", "-c", "echo building; echo 'error CS1002' >&2; exit 3"], null, Ct);

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("error CS1002", result.OutputTail);
        Assert.Contains("building", await File.ReadAllTextAsync(_home.Combine("runs", "run1", "failjob.log"), Ct));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_job_can_be_interrupted_like_a_process_in_a_terminal()
    {
        // Started with SIGINT ignored (a shell's background job), nothing below can get it back.
        var direct = await Cli.Wrap("sh").WithArguments(["-c", "kill -INT $$; echo survived"]).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(Ct);
        Assert.SkipWhen(direct.StandardOutput.Contains("survived"), "this test run ignores SIGINT itself");

        var result = await _remote.RunJobAsync("run1", "sigint", "work", ["sh", "-c", "kill -INT $$; echo survived"], null, Ct);

        Assert.NotEqual(0, result.ExitCode);
        Assert.DoesNotContain("survived", await File.ReadAllTextAsync(_home.Combine("runs", "run1", "sigint.log"), Ct));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_build_leaves_no_idle_MSBuild_processes()
    {
        var result = await _remote.RunJobAsync("run1", "env", "work", ["sh", "-c", "echo reuse=$MSBUILDDISABLENODEREUSE"], null, Ct);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("reuse=1", await File.ReadAllTextAsync(_home.Combine("runs", "run1", "env.log"), Ct));
        if (!OperatingSystem.IsLinux())
            return; // no oom_score_adj
        // English output to read, and the first to go when memory runs out.
        result = await _remote.RunJobAsync("run1", "env2", "work", ["sh", "-c", "echo $DOTNET_CLI_UI_LANGUAGE $(cat /proc/self/oom_score_adj); exit 1"], null, Ct);
        Assert.Matches(@"en ([5-9]\d\d|1000)\b", result.OutputTail);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Cancelling_a_job_kills_its_whole_process_group()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = _remote.RunJobAsync("run1", "longjob", "work", ["bash", "-c", "sleep 300 & sleep 300 & wait"], null, cts.Token);
        var pgid = await WaitForPidFileAsync("run1", "longjob");
        Assert.True(await GroupAliveAsync(pgid));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        Assert.False(await GroupAliveAsync(pgid));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Job_that_ignores_SIGTERM_is_killed_with_SIGKILL()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = _remote.RunJobAsync("run1", "stubborn", "work", ["bash", "-c", "trap '' TERM; sleep 300 & wait; sleep 300"], null, cts.Token);
        var pgid = await WaitForPidFileAsync("run1", "stubborn");

        var sw = Stopwatch.StartNew();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(40), Ct));

        Assert.False(await GroupAliveAsync(pgid));
        Assert.InRange(sw.Elapsed, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(30));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Job_is_killed_when_its_supervisor_dies_before_cancellation_is_seen()
    {
        // Ctrl-C reaches the local bash/ssh at the same moment as our token, or an SSH connection drops: the
        // supervisor is gone without reporting, while the job itself (its own session) keeps running.
        var run = _remote.RunJobAsync("run1", "orphan", "work", ["bash", "-c", "sleep 300 & wait"], null, Ct);
        var pgid = await WaitForPidFileAsync("run1", "orphan");
        var supervisor = (await Bash($"ps -o ppid= -p {pgid}")).StdOut.Trim();
        await Bash($"kill -9 {supervisor}");

        var result = await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("without reporting", result.OutputTail);
        Assert.False(await GroupAliveAsync(pgid));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Kill_before_start_prevents_the_job_from_starting()
    {
        Assert.True(await _remote.KillJobAsync("run1", "late"));

        var result = await _remote.RunJobAsync("run1", "late", "work", ["bash", "-c", "touch started"], null, Ct);

        Assert.Equal(143, result.ExitCode);
        Assert.False(File.Exists(_home.Combine("work", "started")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Killing_a_job_does_not_wait_for_dead_processes_nobody_reaps()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads /proc");
        // As in a container without an init: sleep, which took the shell's place, never reaps the dead group's leader (which outlives the shell: that one would).
        Directory.CreateDirectory(_home.Combine("runs", "run1"));
        var pidFile = _home.Combine("runs", "run1", "job.pid");
        using var parent = System.Diagnostics.Process.Start("bash", ["-c", $"setsid sleep 0.3 & echo $! > '{pidFile}'; exec sleep 60"]);
        try
        {
            while (!File.Exists(pidFile) || !(await Bash($"cat /proc/$(cat '{pidFile}')/stat")).StdOut.Contains(") Z ", StringComparison.Ordinal))
                await Task.Delay(50, Ct);
            var took = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(await _remote.KillJobAsync("run1", "job"));
            Assert.InRange(took.Elapsed.TotalSeconds, 0, 5);
        }
        finally { parent.Kill(); }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Worktree_locks_are_exclusive_and_released_on_dispose()
    {
        var first = await _remote.AcquireWorktreeAsync("Repo", 2, Ct);
        var second = await _remote.AcquireWorktreeAsync("Repo", 2, Ct);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal([0, 1], new[] { first.Index, second.Index }.Order());

        Assert.Null(await _remote.AcquireWorktreeAsync("Repo", 2, Ct));
        Assert.False(await CanLockAsync(_home.Combine("Repo", $"wt-{first.Index}.lock")));

        var freed = first.Index;
        await first.DisposeAsync();
        Assert.False(first.IsHeld);
        Assert.True(await CanLockAsync(_home.Combine("Repo", $"wt-{freed}.lock")));

        var third = await _remote.AcquireWorktreeAsync("Repo", 2, Ct);
        Assert.Equal(freed, third!.Index);

        await second.DisposeAsync();
        await third.DisposeAsync();
        await third.DisposeAsync(); // idempotent
        Assert.True(await CanLockAsync(_home.Combine("Repo", "wt-0.lock")));
        Assert.True(await CanLockAsync(_home.Combine("Repo", "wt-1.lock")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Locks_use_util_linux_flock_even_when_another_flock_comes_first_on_PATH()
    {
        // flock installed as a .NET global tool lands in a directory that is often first on PATH. Simulate that with
        // a fake `flock` next to the configured dotnet, which the preamble puts first on PATH.
        using var tools = new TempDir();
        foreach (var name in new[] { "flock", "dotnet" })
        {
            var path = tools.Combine(name);
            await File.WriteAllTextAsync(path, "#!/bin/sh\necho \"not util-linux\" >&2\nexit 1\n", Ct);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var remote = new Remote(new HostConfig("local", null, 1, tools.Combine("dotnet")), _home.Path);
        Assert.Contains("not util-linux", (await remote.RunScriptAsync(remote.NewScript().Line("flock -n 9 9>/dev/null"), Ct)).StdErr);

        var first = await remote.AcquireWorktreeAsync("Repo", 1, Ct);
        var second = await remote.AcquireWorktreeAsync("Repo", 1, Ct);

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.False(await CanLockAsync(_home.Combine("Repo", "wt-0.lock")));
        await first.DisposeAsync();
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Lock_is_released_when_the_holder_process_dies()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads /proc");
        var lease = await _remote.AcquireWorktreeAsync("Repo", 1, Ct);
        Assert.NotNull(lease);
        var lockFile = _home.Combine("Repo", "wt-0.lock");
        Assert.False(await CanLockAsync(lockFile));

        // Simulate the client dying: kill the holder bash (found by its open lock file).
        var pids = (await Bash($"find /proc/[0-9]*/fd -lname '{lockFile}' 2>/dev/null | cut -d/ -f3 | sort -u")).StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(pids);
        await Bash($"kill -9 {string.Join(' ', pids)}");

        Assert.True(await CanLockAsync(lockFile));
        await lease.DisposeAsync();
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_shallow_clone_can_be_pushed_and_checked_out()
    {
        using var origin = new TempDir();
        using var parent = new TempDir();
        await Git.RunAsync(origin.Path, ["init", "-q", "-b", "main"], Ct);
        foreach (var text in new[] { "one\n", "two\n" })
        {
            await File.WriteAllTextAsync(origin.Combine("a.txt"), text, Ct);
            await Git.RunAsync(origin.Path, ["add", "-A"], Ct);
            await Git.RunAsync(origin.Path, ["-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-qm", "c"], Ct);
        }
        await Git.RunAsync(parent.Path, ["clone", "-q", "--depth", "1", "file://" + origin.Path, "clone"], Ct);
        var snap = await Snapshot.CreateAsync(parent.Combine("clone"), Ct);
        Assert.True((await _remote.EnsureMirrorAsync("Shallow", Ct)).Ok);
        Assert.True((await _remote.PushAsync(parent.Combine("clone"), "Shallow", snap.Commit, "run1", Ct)).Ok);
        Assert.True((await _remote.CheckoutAsync("Shallow", 0, snap.Commit, Ct)).Ok);
        Assert.Equal("two\n", await File.ReadAllTextAsync(_home.Combine("Shallow", "wt-0", "a.txt"), Ct));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Mirror_push_checkout_and_ref_cleanup()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "one\n", Ct);
        var snap1 = await Snapshot.CreateAsync(repo.Path, Ct);

        Assert.True((await _remote.EnsureMirrorAsync("Repo", Ct)).Ok);
        Assert.True((await _remote.EnsureMirrorAsync("Repo", Ct)).Ok); // idempotent
        Assert.True((await _remote.PushAsync(repo.Path, "Repo", snap1.Commit, "run1", Ct)).Ok);
        Assert.True((await _remote.CheckoutAsync("Repo", 0, snap1.Commit, Ct)).Ok);
        Assert.Equal("one\n", await File.ReadAllTextAsync(_home.Combine("Repo", "wt-0", "a.txt"), Ct));

        // Second run reuses the worktree: modified files reset, stale untracked files removed, ignored build output kept.
        await File.WriteAllTextAsync(_home.Combine("Repo", "wt-0", "stale.txt"), "x", Ct);
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "obj/\n", Ct);
        Directory.CreateDirectory(_home.Combine("Repo", "wt-0", "obj"));
        await File.WriteAllTextAsync(_home.Combine("Repo", "wt-0", "obj", "cache"), "keep", Ct);
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "two\n", Ct);
        var snap2 = await Snapshot.CreateAsync(repo.Path, Ct);
        Assert.True((await _remote.PushAsync(repo.Path, "Repo", snap2.Commit, "run2", Ct)).Ok);
        Assert.True((await _remote.CheckoutAsync("Repo", 0, snap2.Commit, Ct)).Ok);
        Assert.Equal("two\n", await File.ReadAllTextAsync(_home.Combine("Repo", "wt-0", "a.txt"), Ct));
        Assert.False(File.Exists(_home.Combine("Repo", "wt-0", "stale.txt")));
        Assert.True(File.Exists(_home.Combine("Repo", "wt-0", "obj", "cache")));

        var mirror = _home.Combine("Repo", "mirror.git");
        Assert.Contains("refs/flock/run1", await Git.RunAsync(mirror, ["for-each-ref"], Ct));
        Assert.True(await _remote.DeleteRefAsync("Repo", "run1"));
        Assert.True(await _remote.DeleteRefAsync("Repo", "run2"));
        Assert.Equal("", await Git.RunAsync(mirror, ["for-each-ref", "refs/flock"], Ct));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task What_the_last_runs_tests_left_in_a_checkout_or_changed_is_gone_before_the_next()
    {
        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        await File.WriteAllTextAsync(repo.Combine(".gitignore"), "bin/\nobj/\n", Ct);
        await File.WriteAllTextAsync(repo.Combine("a.txt"), "one\n", Ct);
        Directory.CreateDirectory(repo.Combine("old"));
        await File.WriteAllTextAsync(repo.Combine("old", "b.txt"), "b\n", Ct);
        var commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        await _remote.EnsureMirrorAsync("shop", Ct);
        await _remote.PushAsync(repo.Path, "shop", commit, "run", Ct);
        var wt = _home.Combine("shop", "wt-0");
        void Write(string file, string text = "x")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, file))!);
            File.WriteAllText(Path.Combine(wt, file), text);
        }
        string[] Left() => [.. Directory.EnumerateFiles(wt, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(wt, f)).Where(f => f != ".git").Order(StringComparer.Ordinal)];
        async Task CheckoutAsync()
        {
            var r = await _remote.CheckoutAsync("shop", 0, commit, Ct);
            Assert.True(r.Ok, r.ErrorText);
        }

        await CheckoutAsync();
        Write("bin/a.dll");
        Write("bin/data 1.txt");
        Write("bin/gone.txt");
        Write("obj/a.cache");
        Directory.CreateDirectory(Path.Combine(wt, "bin", "empty"));
        File.WriteAllText(_home.Combine("shop", "neighbour.txt"), "x");
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        await Task.Delay(20, Ct);
        Write("bin/report.html");
        Write("bin/out put/deep/video.ts");
        Write("bin/data 1.txt", "changed");
        File.SetLastWriteTimeUtc(Path.Combine(wt, "bin", "data 1.txt"), DateTime.UtcNow.AddDays(-1)); // File.Copy brings the time along
        File.Delete(Path.Combine(wt, "bin", "gone.txt"));
        Write("obj/later.cache");
        Write("bin/.installed");
        Write("bin/.app/node_modules/config");
        Directory.CreateDirectory(Path.Combine(wt, "bin", "queue"));
        Write("bin/tmp\n../neighbour.txt"); // a name with a line break leads nowhere
        Directory.CreateDirectory(Path.Combine(wt, "bin", "unreadable"));
        File.SetUnixFileMode(Path.Combine(wt, "bin", "unreadable"), UnixFileMode.None);
        var locked = Path.Combine(wt, "bin", "out put", "deep");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await CheckoutAsync();
        if (Directory.Exists(Path.Combine(wt, "bin", "unreadable")))
        {
            var shown = new System.Text.StringBuilder();
            await Cli.Wrap("bash").WithArguments(["-c", "cd \"$0\"; ls -la bin; find . -type d; find ./bin/unreadable -type d ! -perm -700 -exec chmod -v u+rwx {} \\;; ls -ld bin/unreadable; rm -rf -- ./bin/unreadable; ls -ld bin/unreadable; exit 0", wt])
                .WithStandardErrorPipe(PipeTarget.ToStringBuilder(shown)).WithStandardOutputPipe(PipeTarget.ToStringBuilder(shown)).ExecuteAsync(Ct);
            Assert.Fail($"the locked folder is still there: {shown}");
        }
        Assert.Equal([".gitignore", "a.txt", "bin/a.dll", "bin/tmp\n../neighbour.txt", "obj/a.cache", "obj/later.cache", "old/b.txt"], Left());
        Assert.Equal(["empty", "tmp\n.."], Directory.EnumerateDirectories(Path.Combine(wt, "bin")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(_home.Combine("shop", "neighbour.txt")));
        // A build may not make again what went.
        Assert.Equal(["./bin/data 1.txt", "./bin/gone.txt"], (await _remote.NotBuiltAgainAsync("shop/wt-0", Ct)).Order(StringComparer.Ordinal));
        Write("bin/data 1.txt");
        Assert.Equal(["./bin/gone.txt"], await _remote.NotBuiltAgainAsync("shop/wt-0", Ct));
        Write("bin/gone.txt");
        Assert.Empty(await _remote.NotBuiltAgainAsync("shop/wt-0", Ct));

        // Nor what git cleans away because it does not ignore it; what the checkout brings back itself is no matter, nor what the commit has no more.
        Write("made/out.txt");
        Directory.CreateSymbolicLink(Path.Combine(wt, "bin", "source"), wt); // cleaning goes through no link
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        await Task.Delay(20, Ct);
        File.WriteAllText(Path.Combine(wt, "a.txt"), "changed as well");
        Directory.Delete(Path.Combine(wt, "old"), recursive: true);
        await CheckoutAsync();
        Assert.Equal("one\n", File.ReadAllText(Path.Combine(wt, "a.txt")));
        Assert.Equal(["./made", "./made/out.txt"], (await _remote.NotBuiltAgainAsync("shop/wt-0", Ct)).Order(StringComparer.Ordinal));
        Write("made/out.txt");
        Assert.Empty(await _remote.NotBuiltAgainAsync("shop/wt-0", Ct));
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        File.Delete(repo.Combine("old", "b.txt"));
        commit = (await Snapshot.CreateAsync(repo.Path, Ct)).Commit;
        await _remote.PushAsync(repo.Path, "shop", commit, "run2", Ct);
        await CheckoutAsync();
        Assert.False(Directory.Exists(Path.Combine(wt, "old")));
        Assert.Equal(["./made", "./made/out.txt"], (await _remote.NotBuiltAgainAsync("shop/wt-0", Ct)).Order(StringComparer.Ordinal));

        // A folder nobody may read, while the list is made.
        Directory.CreateDirectory(Path.Combine(wt, "bin", "unreadable"));
        File.SetUnixFileMode(Path.Combine(wt, "bin", "unreadable"), UnixFileMode.None);
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        await CheckoutAsync();
        File.SetUnixFileMode(Path.Combine(wt, "bin", "unreadable"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // A build that did not get as far as the tests: nothing is known.
        Write("bin/half.dll");
        await CheckoutAsync();
        Assert.Contains("bin/half.dll", Left());

        // A warm environment runs here: it may have changed its own files.
        Directory.CreateDirectory(_home.Combine("shop", "env", "key"));
        File.WriteAllText(_home.Combine("shop", "env", "key", "worktree"), "shop/wt-0\n");
        File.WriteAllText(_home.Combine("shop", "env", "key", "apphost.pid"), $"{Environment.ProcessId}\n");
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        await Task.Delay(20, Ct);
        Write("bin/half.dll", "changed");
        Write("bin/report.html");
        await CheckoutAsync();
        Assert.Contains("bin/half.dll", Left());
        Assert.Contains("bin/report.html", Left());

        // It has stopped.
        await _remote.RecordBuiltAsync("shop/wt-0", Ct);
        Write("bin/later.html");
        File.WriteAllText(_home.Combine("shop", "env", "key", "apphost.pid"), "999999999\n");
        await CheckoutAsync();
        Assert.DoesNotContain("bin/later.html", Left());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Another_repository_of_the_same_name_does_not_build_on_the_output_of_the_first()
    {
        var wt = _home.Combine("shop", "wt-0");
        async Task<string?> DeletedAsync(string? repository)
        {
            Directory.CreateDirectory(wt);
            return (await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct, repository: repository)).Deleted;
        }
        Assert.Null(await DeletedAsync("one"));
        Assert.Null(await DeletedAsync("one"));
        Assert.Null(await DeletedAsync(null));
        Assert.Contains("another repository", await DeletedAsync("two"));
        Assert.False(Directory.Exists(wt));
        Assert.Null(await DeletedAsync("two"));

        using var repo = new TempDir();
        await Git.RunAsync(repo.Path, ["init", "-q", "-b", "main"], Ct);
        // Without a first commit, or with a shallow clone's: where it comes from, or lies.
        var here = await Git.RepositoryAsync(repo.Path, Ct);
        Assert.StartsWith("from ", here);
        await Git.RunAsync(repo.Path, ["remote", "add", "origin", "https://example.com/shop.git"], Ct);
        Assert.NotEqual(here, await Git.RepositoryAsync(repo.Path, Ct));
        foreach (var message in new[] { "first", "second" })
            await Git.RunAsync(repo.Path, ["-c", "user.name=t", "-c", "user.email=t@localhost", "commit", "-q", "--allow-empty", "-m", message], Ct);
        Assert.Equal(await Git.RunAsync(repo.Path, ["rev-parse", "HEAD~1"], Ct), await Git.RepositoryAsync(repo.Path, Ct));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Tests_see_the_variables_and_the_language_of_their_user()
    {
        string[] names = ["LOG", "JOB", "WORKDIR", "RUN_ID", "RUN_DIR", "CMD", "MARK", "BUILDS", "CANCEL", "PIDFILE", "REPLACED", "i"];
        var environment = names.ToDictionary(n => n, _ => "mine");
        async Task<string> SeesAsync(bool ownLanguage, string script)
        {
            Assert.Equal(0, (await _remote.RunJobAsync("run", "local.see", ".", ["sh", "-c", script], null, Ct, environment, ownLanguage: ownLanguage)).ExitCode);
            return File.ReadAllText(_home.Combine("runs", "run", "local.see.log")).Trim();
        }
        Assert.Equal(string.Join('\n', names.Select(_ => "mine")), await SeesAsync(true, string.Join("; ", names.Select(n => $"printenv {n}"))));
        Assert.Equal(Environment.GetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE") ?? "none", await SeesAsync(true, "echo ${DOTNET_CLI_UI_LANGUAGE-none}"));
        Assert.Equal("en", await SeesAsync(false, "echo $DOTNET_CLI_UI_LANGUAGE"));

        environment["LC_ALL"] = "de_DE.UTF-8";
        Assert.EndsWith(Remote.OtherLanguage, (await _remote.RunJobAsync("run", "local.see", ".", ["false"], null, Ct, environment, ownLanguage: true)).OutputTail);
        Assert.DoesNotContain(Remote.OtherLanguage, (await _remote.RunJobAsync("run", "local.see", ".", ["false"], null, Ct, environment)).OutputTail);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_checkout_makes_what_changed_newer_than_the_last_build_also_behind_links()
    {
        var repo = _home.Combine("src");
        Directory.CreateDirectory(repo);
        string In(string path) => _home.Combine("shop", "wt-0", path);
        DateTime Time(string path) => File.GetLastWriteTimeUtc(In(path)); // of a link: its own, as MSBuild sees it
        async Task<string> Git(params string[] args) => (await Cli.Wrap("git").WithWorkingDirectory(repo).WithArguments(["-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", .. args]).ExecuteBufferedAsync(Ct)).StandardOutput.Trim();
        async Task CheckoutAsync()
        {
            await Git("add", "-A");
            await Git("commit", "-qm", "x", "--allow-empty");
            var sha = await Git("rev-parse", "HEAD");
            Assert.True((await _remote.PushAsync(repo, "shop", sha, "r" + sha[..6], Ct)).Ok);
            var r = await _remote.CheckoutAsync("shop", 0, sha, Ct);
            Assert.True(r.Ok && r.StdErr == "", r.ErrorText);
        }
        // As if a build had just ended there: everything is older than its output.
        async Task<DateTime> BuiltAsync()
        {
            foreach (var f in Directory.EnumerateFileSystemEntries(In(""), "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(f, new DateTime(2020, 1, 1, 0, 0, new FileInfo(f).LinkTarget is null ? 0 : 1, DateTimeKind.Utc));
            await Git("-C", In(""), "update-index", "-q", "--refresh"); // or git takes them all for changed
            var ended = DateTime.UtcNow;
            return ended.AddMilliseconds(-20);
        }
        void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, path))!); File.WriteAllText(Path.Combine(repo, path), text); }

        await Git("init", "-q");
        Assert.True((await _remote.EnsureMirrorAsync("shop", Ct)).Ok);
        Write("one/a b.txt", "1"); Write("two/a b.txt", "2"); Write("two/c.txt", "2"); Write("plain.txt", "p"); Write("plain2.txt", "p");
        File.CreateSymbolicLink(Path.Combine(repo, "to a file"), "one/a b.txt");
        File.CreateSymbolicLink(Path.Combine(repo, "to-plain"), "plain.txt");
        Directory.CreateSymbolicLink(Path.Combine(repo, "dir"), "one");
        await CheckoutAsync();

        var built = await BuiltAsync();
        Write("one/a b.txt", "1, changed");
        await CheckoutAsync();
        Assert.True(Time("one/a b.txt") > built && Time("to a file") > built);
        Assert.True(Time("to-plain") < built && Time("plain.txt") < built);

        built = await BuiltAsync();
        await CheckoutAsync(); // nothing new
        Assert.All(["one/a b.txt", "to a file", "to-plain", "two/c.txt"], f => Assert.True(Time(f) < built, f));

        Directory.Delete(Path.Combine(repo, "dir"));
        Directory.CreateSymbolicLink(Path.Combine(repo, "dir"), "two");
        await CheckoutAsync();
        Assert.Equal("2", File.ReadAllText(In("dir/a b.txt")));
        Assert.True(Time("two/a b.txt") > built && Time("two/c.txt") > built && Time("plain.txt") < built);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_worktree_with_a_file_from_the_future_goes_as_a_whole()
    {
        var wt = _home.Combine("shop", "wt-0");
        void Files()
        {
            foreach (var f in new[] { "a.cs", "obj/T0.dll", "obj/Lib.dll", "node_modules/x/index.js" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, f))!);
                File.WriteAllText(Path.Combine(wt, f), "");
            }
            foreach (var suffix in new[] { ".state", ".built", ".links", ".lock" })
                File.WriteAllText(wt + suffix, "");
        }
        Assert.Null((await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct)).Deleted); // the first run
        Files();
        // What a test, a package or the repository gave a file is no sign of anything.
        File.SetLastWriteTimeUtc(Path.Combine(wt, "obj/T0.dll"), DateTime.UtcNow.AddDays(30));
        Assert.Null((await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct)).Deleted);
        Assert.True(File.Exists(Path.Combine(wt, "obj/T0.dll")) && File.Exists(wt + ".state"));

        // Built while the clock was seven minutes ahead: Lib.dll, built again now, would look older than T0.dll.
        Assert.NotNull((await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct, now: DateTimeOffset.UtcNow.AddMinutes(-7))).Deleted);
        Assert.Equal([wt + ".lock"], Directory.GetFileSystemEntries(_home.Combine("shop")));

        Files();
        // What cannot be deleted does not stay in the way.
        File.SetUnixFileMode(Path.Combine(wt, "obj"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await _remote.StartWorktreeAsync("shop/wt-0", anew: true, Ct);
        Assert.False(Directory.Exists(wt));
        if (Directory.GetDirectories(_home.Combine("shop")) is [var left]) // none when root runs the tests
            File.SetUnixFileMode(Path.Combine(left, "obj"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct);
        Assert.Empty(Directory.GetDirectories(_home.Combine("shop")));
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_worktree_whose_build_was_cut_off_goes_as_a_whole()
    {
        var wt = _home.Combine("shop", "wt-0");
        async Task<string?> AfterAsync(string build, CancellationToken ct, string run)
        {
            Directory.CreateDirectory(Path.Combine(wt, "src"));
            File.WriteAllText(wt + ".state", "");
            try { await _remote.RunJobAsync(run, "local.build", "shop/wt-0/src", ["sh", "-c", build], null, ct, builds: "shop/wt-0"); }
            catch (OperationCanceledException) { }
            var deleted = (await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct)).Deleted;
            Assert.Equal(deleted is null, Directory.Exists(wt) && File.Exists(wt + ".state"));
            Assert.Empty(Directory.GetFileSystemEntries(_home.Combine("shop"), "*unfinished*"));
            return deleted;
        }

        Assert.Null(await AfterAsync("exit 0", Ct, "ok"));
        Assert.Null(await AfterAsync("echo 'a.cs(1,2): error CS1002: ; expected'; echo '/x/a.csproj : error NU1101: no such package'; exit 1", Ct, "failed"));
        // The build itself lives on when something it started was killed; what that had written may be half a file.
        Assert.Contains("cut off", await AfterAsync("echo 'a.cs(1,2): error CS1002: ; expected'; echo '/x/a.csproj(7,5): error MSB3073: The command \"gen.sh\" exited with code 137.'; exit 1", Ct, "tool"));
        Assert.Contains("cut off", await AfterAsync("exit 1", Ct, "silent"));
        Assert.Contains("cut off", await AfterAsync("kill -KILL $$", Ct, "killed"));
        Assert.Contains("cut off", await AfterAsync("echo 'error : No space left on device'; exit 1", Ct, "full"));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Assert.Contains("cut off", await AfterAsync("trap 'exit 1' TERM; sleep 60 & wait", cancel.Token, "cancelled"));

        // Only the agent was killed: its build still writes there.
        Directory.CreateDirectory(wt);
        var orphan = _remote.RunJobAsync("orphan", "local.build", "shop/wt-0", ["sh", "-c", "while mkdir -p obj && echo > obj/x; do sleep 0.1; done; sleep 60"], null, Ct, builds: "shop/wt-0");
        while (!File.Exists(Path.Combine(wt, "obj/x")))
            await Task.Delay(50, Ct);
        Assert.Contains("cut off", (await _remote.StartWorktreeAsync("shop/wt-0", anew: false, Ct)).Deleted);
        await orphan;
        Assert.False(Directory.Exists(wt));
    }

    [Fact]
    public void A_clock_that_was_set_back_shows_in_two_readings()
    {
        static bool Back(Remote.ClockReading a, Remote.ClockReading b) => a.WentBackUntil(b);
        Assert.False(Back(new(1000, 0), new(1000.1, 0)));
        Assert.False(Back(new(1000, 0), new(1420, 0))); // ahead: the next run finds files from the future
        Assert.False(Back(new(null, 3), new(null, 3)));
        Assert.True(Back(new(1000, 0), new(580, 0)));
        Assert.True(Back(new(null, 3), new(null, 4))); // set back and right again
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Probe_reports_load_and_cpus()
    {
        var load = await _remote.ProbeAsync(Ct);

        Assert.NotNull(load);
        // Not Environment.ProcessorCount: that also counts a container's CPU quota, nproc does not. macOS has no nproc.
        Assert.Equal(int.Parse((await Bash("nproc 2> /dev/null || getconf _NPROCESSORS_ONLN")).StdOut), load.Cpus);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Configured_dotnet_directory_goes_first_on_PATH_with_DOTNET_ROOT()
    {
        using var fake = new TempDir();
        var dotnet = fake.Combine("dotnet");
        await File.WriteAllTextAsync(dotnet, "#!/bin/sh\necho fake-dotnet\n", Ct);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var remote = new Remote(new HostConfig("local", null, 1, dotnet), _home.Path);

        var r = await remote.RunScriptAsync(remote.NewScript().Line("dotnet; echo \"$DOTNET_ROOT\""), Ct);

        Assert.Equal($"fake-dotnet\n{fake.Path}", r.StdOut.Trim());
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Unreachable_ssh_host_reports_a_lost_host_not_a_failed_job()
    {
        // Port 9 (discard) on loopback is closed here: ssh fails to connect and exits 255.
        var remote = new Remote(new HostConfig("gone", "ssh://nobody@127.0.0.1:9", 1));

        var result = await remote.RunJobAsync("run1", "job", "work", ["true"], null, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(result.HostLost);
        Assert.Equal(255, result.ExitCode);
        Assert.Contains("lost the connection to gone", result.OutputTail);
        await remote.DrainBackgroundAsync().WaitAsync(TimeSpan.FromSeconds(60), Ct); // the background kill gives up
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Local_job_exiting_255_is_an_ordinary_failure()
    {
        var result = await _remote.RunJobAsync("run1", "rc255", "work", ["bash", "-c", "exit 255"], null, Ct);

        Assert.False(result.HostLost);
        Assert.Equal(255, result.ExitCode);
    }

    private async Task<int> WaitForPidFileAsync(string runId, string job)
    {
        var path = _home.Combine("runs", runId, $"{job}.pid");
        for (var i = 0; i < 200; i++)
        {
            if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path, Ct)).Trim(), out var pid))
                return pid;
            await Task.Delay(50, Ct);
        }
        throw new TimeoutException($"no pidfile at {path}");
    }

    private static async Task<bool> GroupAliveAsync(int pgid) =>
        (await Bash($"kill -0 -- -{pgid} 2>/dev/null")).ExitCode == 0;

    private static async Task<bool> CanLockAsync(string file) =>
        (await Bash(OperatingSystem.IsMacOS()
            ? $"perl -e 'use Fcntl \":flock\"; open F, \">>\", shift; exit !flock(F, LOCK_EX | LOCK_NB)' '{file}'"
            : $"flock -n '{file}' true")).ExitCode == 0;

    private static async Task<(int ExitCode, string StdOut)> Bash(string script)
    {
        var r = await Cli.Wrap("bash").WithArguments(["-c", script]).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(Ct);
        return (r.ExitCode, r.StandardOutput.Trim());
    }
}
