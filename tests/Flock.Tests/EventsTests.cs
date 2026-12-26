using System.Text;
using System.Text.Json;

namespace Flock.Tests;

public sealed class EventsTests : IDisposable
{
    private readonly TempDir _state = new();

    public void Dispose() => _state.Dispose();

    private static RunEvent Started(string runId) => new()
    {
        Type = EventTypes.RunStarted,
        RunId = runId,
        Repo = "/home/u/Shop",
        RepoName = "Shop",
        Commit = "0ba1ddbf4390aa",
        PlanFile = "/home/u/plan.json",
        Hosts = [new RunHostInfo("desktop", "u@10.0.0.2", 2), new RunHostInfo("local", null, 1)],
        Shards = [new RunShardInfo("A-shard-1", "src/A/A.csproj", 12.5), new RunShardInfo("B", "src/B/B.csproj", null)],
    };

    [Fact]
    public void Events_and_meta_round_trip()
    {
        RunEvent[] written =
        [
            Started("r1"),
            new() { Type = EventTypes.HostJoined, Host = "local", Slots = 1 },
            new() { Type = EventTypes.HostSkipped, Host = "desktop", Reason = "unreachable" },
            new() { Type = EventTypes.ShardStarted, Shard = "B", Attempt = 1, Host = "local", Slot = 0 },
            new()
            {
                Type = EventTypes.ShardFinished, Shard = "B", Attempt = 1, Host = "local", Slot = 0, Outcome = "failed",
                Passed = 3, Failed = 1, Skipped = 1, DurationSeconds = 9.5, ExitCode = 1, Trx = "/x/B.trx", Error = "boom\n\"quoted\" ü",
            },
            new() { Type = EventTypes.RunFinished, Outcome = "failed", ExitCode = 1, DurationSeconds = 12 },
        ];

        using (var log = RunEventLog.Create(_state.Path, "r1", "/home/u/Shop", "Shop"))
        {
            foreach (var e in written)
                log.Append(e);
            log.Finish(RunStates.Failed);
        }

        var path = _state.Combine("runs", "r1", "events.jsonl");
        var read = EventFileReader.ReadAll(path);
        Assert.Equal(written.Length, read.Count);
        for (var i = 0; i < written.Length; i++)
            Assert.Equal(JsonSerializer.Serialize(written[i], EventJson.Options), JsonSerializer.Serialize(read[i], EventJson.Options));
        Assert.Equal(["desktop", "local"], read[0].Hosts!.Select(h => h.Name));
        Assert.Null(read[0].Shards![1].EstimatedSeconds);

        // One JSON object per line, camelCase, nulls left out.
        var firstLine = File.ReadLines(path).First();
        Assert.StartsWith("{\"type\":\"runStarted\"", firstLine);
        Assert.DoesNotContain("\"slot\"", firstLine);

        var meta = new RunStore(_state.Path).ReadMeta("r1")!;
        Assert.Equal(("r1", "Shop", "0ba1ddbf4390aa", RunStates.Failed, Environment.ProcessId), (meta.RunId, meta.RepoName, meta.Commit, meta.State, meta.Pid));
        Assert.NotNull(meta.FinishedAt);
    }

    [Fact]
    public void Reader_waits_for_a_partly_written_last_line_and_skips_malformed_lines()
    {
        var path = _state.Combine("events.jsonl");
        var first = JsonSerializer.Serialize(Started("r1"), EventJson.Options);
        var second = JsonSerializer.Serialize(new RunEvent { Type = EventTypes.ShardQueued, Shard = "Ä-shard", Attempt = 1 }, EventJson.Options);
        var secondBytes = Encoding.UTF8.GetBytes(second + "\n");
        var cut = second.IndexOf('Ä') + 1; // split inside the two-byte UTF-8 sequence of Ä

        File.WriteAllText(path, first + "\n");
        AppendBytes(path, secondBytes[..cut]);

        var reader = new EventFileReader(path);
        var batch1 = reader.ReadNew();
        Assert.Equal([1], batch1.Select(x => x.Line));
        Assert.Equal(EventTypes.RunStarted, batch1[0].Event.Type);
        Assert.Empty(reader.ReadNew());
        Assert.Single(EventFileReader.ReadAll(path)); // a fresh reader ignores the partial line too

        AppendBytes(path, secondBytes[cut..]);
        File.AppendAllText(path, "{not json\n\n" + "{\"type\":\"shardStarted\",\"shard\":\"Ä-shard\"");

        var batch2 = reader.ReadNew();
        var e = Assert.Single(batch2);
        Assert.Equal((2, "Ä-shard", 1), (e.Line, e.Event.Shard, e.Event.Attempt));
        Assert.Equal(second, e.Json);

        File.AppendAllText(path, ",\"attempt\":1}\n");
        var batch3 = reader.ReadNew();
        Assert.Equal([5], batch3.Select(x => x.Line)); // line 3 malformed, line 4 blank
        Assert.Equal(3, EventFileReader.ReadAll(path).Count);
    }

    [Fact]
    public void A_shard_stopped_with_its_run_did_not_fail()
    {
        using (var log = RunEventLog.Create(_state.Path, "stopped", "/r", "R"))
        {
            log.Append(Started("stopped"));
            log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "A", Attempt = 1, Host = "local", Slot = 0, Outcome = "failed" });
            log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "B", Attempt = 1, Host = "local", Slot = 0, Outcome = "cancelled" });
            log.Finish(RunStates.Cancelled);
        }
        var store = new RunStore(_state.Path);
        Assert.Equal((0, 1, 0), store.List().Recent.Where(r => r.RunId == "stopped").Select(r => (r.ShardsPassed, r.ShardsFailed, r.ShardsRunning)).Single());
        var digest = new RunHistory(store).Runs().Single(r => r.RunId == "stopped");
        Assert.Equal(1, digest.ShardsFailed);
        Assert.Equal(["A"], digest.FailedShards);
    }

    [Fact]
    public void Store_lists_active_runs_and_recent_ones_and_marks_dead_runs_interrupted()
    {
        var now = DateTimeOffset.Now;
        WriteRun("old-passed", now.AddMinutes(-30), RunStates.Passed, Environment.ProcessId);
        WriteRun("live", now.AddMinutes(-1), RunStates.Running, Environment.ProcessId);
        WriteRun("dead", now.AddMinutes(-10), RunStates.Running, pid: 999_999_999);
        for (var i = 0; i < 22; i++)
            WriteRun($"bulk-{i:00}", now.AddHours(-2).AddMinutes(i), RunStates.Failed, Environment.ProcessId);

        using (var log = RunEventLog.Create(_state.Path, "progress", "/r", "R"))
        {
            log.Append(Started("progress"));
            log.Append(new RunEvent { Type = EventTypes.ShardStarted, Shard = "A-shard-1", Attempt = 1, Host = "local", Slot = 0 });
            log.Append(new RunEvent { Type = EventTypes.ShardFinished, Shard = "B", Attempt = 1, Host = "local", Slot = 0, Outcome = "failed" });
            log.Append(new RunEvent { Type = EventTypes.ShardRetried, Shard = "B", Attempt = 2 });
        }

        var (active, recent) = new RunStore(_state.Path).List();

        Assert.Equal(["progress", "live"], active.Select(r => r.RunId));
        var progress = active[0];
        Assert.Equal((2, 0, 0, 1), (progress.ShardsTotal, progress.ShardsPassed, progress.ShardsFailed, progress.ShardsRunning));
        Assert.Equal(20, recent.Count);
        Assert.Equal(["dead", "old-passed"], recent.Take(2).Select(r => r.RunId));
        Assert.Equal(RunStates.Interrupted, recent[0].State);
        Assert.Equal(RunStates.Passed, recent[1].State);
    }

    [Fact]
    public void Recorder_writes_counts_from_the_trx_and_a_retry()
    {
        var trx = _state.Combine("s1.trx");
        File.Copy(TestPaths.TestData("sample.trx"), trx);
        var shard = new Shard("s1", "src/A/A.csproj", "X=1", 5);
        using var log = RunEventLog.Create(_state.Path, "r1", "/r", "R");
        var recorder = new RunRecorder(log);

        recorder.ShardFinished(new ShardAttempt(shard, "local", 1, AttemptOutcome.Failed, TimeSpan.FromSeconds(9.04), 1, trx, "exit 1"), 1, new RetryPlan(2, null));
        recorder.ShardFinished(new ShardAttempt(shard, "desk", 2, AttemptOutcome.TimedOut, TimeSpan.FromSeconds(900), null, null, "timed out after 900 s"), 0, null);

        var events = EventFileReader.ReadAll(log.EventsPath);
        Assert.Equal([EventTypes.ShardFinished, EventTypes.ShardRetried, EventTypes.ShardTimedOut], events.Select(e => e.Type));
        var finished = events[0];
        Assert.Equal(("failed", 3, 1, 1, 9.0, 1, trx, 1), (finished.Outcome, finished.Passed, finished.Failed, finished.Skipped, finished.DurationSeconds, finished.ExitCode, finished.Trx, finished.Slot));
        Assert.Equal(("s1", 2, "local"), (events[1].Shard, events[1].Attempt, events[1].Host));
        Assert.Equal(("timedOut", null, "timed out after 900 s"), (events[2].Outcome, events[2].Passed, events[2].Error));
    }

    [Fact]
    public void Run_ids_that_could_escape_the_state_directory_are_rejected()
    {
        Assert.False(StateDir.IsValidRunId("../etc"));
        Assert.False(StateDir.IsValidRunId(".hidden"));
        Assert.False(StateDir.IsValidRunId("a/b"));
        Assert.True(StateDir.IsValidRunId("20261208-215454-4f2c1a"));
        Assert.Null(new RunStore(_state.Path).ReadMeta(".."));
    }

    private void WriteRun(string runId, DateTimeOffset started, string state, int pid)
    {
        var dir = Directory.CreateDirectory(_state.Combine("runs", runId)).FullName;
        File.WriteAllText(Path.Combine(dir, "meta.json"),
            JsonSerializer.Serialize(new RunMeta(runId, "/r", "R", "abc", started, state, pid), EventJson.Options));
        File.WriteAllText(Path.Combine(dir, "events.jsonl"), "");
    }

    private static void AppendBytes(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.Append);
        fs.Write(bytes);
    }
}
