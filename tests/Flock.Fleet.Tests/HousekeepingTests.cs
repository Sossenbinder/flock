using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class HousekeepingTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private readonly TempDir _home = new();

    public void Dispose() => _home.Dispose();

    private string Make(int daysOld, string file, string content, params string[] dir)
    {
        var path = _home.Combine(dir);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, file), content);
        File.SetLastWriteTimeUtc(Path.Combine(path, file), Now.AddDays(-daysOld));
        Directory.SetLastWriteTimeUtc(path, Now.AddDays(-daysOld));
        return path;
    }

    private (int, int) Collect() => Housekeeping.Collect(_home.Combine(), _home.Combine("fleet-results"), Now);

    [Fact]
    public void Old_runs_go_and_recent_ones_and_anything_else_stay()
    {
        var old = Make(20, "a.log", "", "runs", "20261201-120000-abc123");
        var oldResults = Make(20, "a.trx", "", "fleet-results", "20261201-120000-abc123");
        var recent = Make(3, "a.log", "", "runs", "20261220-120000-abc123");
        var stillWritten = Make(20, "a.log", "", "runs", "20261202-120000-abc123");
        File.SetLastWriteTimeUtc(Path.Combine(stillWritten, "a.log"), Now);
        var repo = Make(20, "x", "", "NEXT", "wt-0");
        Assert.Equal((1, 0), Collect());
        Assert.False(Directory.Exists(old) || Directory.Exists(oldResults));
        Assert.True(Directory.Exists(recent) && Directory.Exists(stillWritten) && Directory.Exists(repo));
    }

    [Fact]
    public void Old_environment_builds_go_unless_their_AppHost_runs_or_a_run_holds_the_lock()
    {
        var old = Make(20, "env.json", "{}", "NEXT", "env", "0123456789abcdef");
        var alive = Make(20, "apphost.pid", $"{Environment.ProcessId}\n", "NEXT", "env", "1123456789abcdef");
        var dead = Make(20, "apphost.pid", "2147483000\n", "NEXT", "env", "2123456789abcdef");
        var recent = Make(3, "env.json", "{}", "NEXT", "env", "3123456789abcdef");
        File.WriteAllText(_home.Combine("NEXT", "env", ".lock"), "");
        using (new FileStream(_home.Combine("NEXT", "env", ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal((0, 0), Collect());
        Assert.Equal((0, 2), Collect());
        Assert.False(Directory.Exists(old) || Directory.Exists(dead));
        Assert.True(Directory.Exists(alive) && Directory.Exists(recent));
    }

    [Fact]
    public void The_client_drops_the_TRX_files_of_old_runs_and_keeps_their_summaries()
    {
        var old = Make(0, "Tests.trx", "", "r", "20261101-120000-abc123", "agent-1");
        File.WriteAllText(_home.Combine("r", "20261101-120000-abc123", "class-timings.json"), "{}");
        Directory.SetLastWriteTimeUtc(_home.Combine("r", "20261101-120000-abc123"), Now.AddDays(-40));
        var recent = Make(3, "Tests.trx", "", "r", "20261220-120000-abc123");
        Assert.Equal(1, Housekeeping.DropOldTrx(_home.Combine("r"), Now));
        Assert.False(File.Exists(Path.Combine(old, "Tests.trx")));
        Assert.True(File.Exists(_home.Combine("r", "20261101-120000-abc123", "class-timings.json")) && File.Exists(Path.Combine(recent, "Tests.trx")));
        Assert.Equal(0, Housekeeping.DropOldTrx(_home.Combine("nowhere"), Now));
    }
}
