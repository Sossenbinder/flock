using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class ImageCopyLimitTests
{
    [Fact]
    public async Task A_run_that_ends_first_stops_waiting_and_the_copy_goes_on()
    {
        var copying = new AgentWorker.ImageCopy();
        var copy = new TaskCompletionSource<List<TransferSource>>();
        var waiting = copying.UntilRunOverAsync(copy.Task);
        Assert.False(waiting.IsCompleted);
        copying.EndRun();
        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        Assert.True(copying.RunOver);
        Assert.False(copying.Limit.IsCancellationRequested);
    }

    [Fact]
    public async Task Images_that_are_here_when_the_run_ends_are_reported()
    {
        var copying = new AgentWorker.ImageCopy();
        var copied = new List<TransferSource> { new("server", 5, 1, "db:1") };
        var waiting = copying.UntilRunOverAsync(Task.FromResult(copied));
        copying.EndRun();
        Assert.Same(copied, await waiting);
    }
}
