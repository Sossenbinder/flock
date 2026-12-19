using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class PendingCancelTests
{
    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_cancel_the_grain_refused_is_sent_again_until_it_is_taken()
    {
        var log = new List<string>();
        var calls = new List<string>();
        var fail = true;
        Task Cancel(string reason)
        {
            calls.Add(reason);
            return fail ? Task.FromException(new TimeoutException("coordinator moving")) : Task.CompletedTask;
        }
        var cancel = new PendingCancel(TimeSpan.FromMinutes(2));

        Assert.True(await cancel.TrySendAsync(Cancel, log.Add)); // nothing requested: nothing sent
        Assert.Empty(calls);

        cancel.Request("cancelled by the client");
        cancel.Request("no agent left"); // the first reason counts
        Assert.True(await cancel.TrySendAsync(Cancel, log.Add));
        Assert.False(cancel.Sent);
        Assert.True(await cancel.TrySendAsync(Cancel, log.Add));
        fail = false;
        Assert.True(await cancel.TrySendAsync(Cancel, log.Add));
        Assert.True(cancel.Sent);
        Assert.True(await cancel.TrySendAsync(Cancel, log.Add)); // sent once taken, never again

        Assert.Equal(Enumerable.Repeat("cancelled by the client", 3), calls);
        Assert.Single(log); // the warning once, not per retry
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task A_cancel_that_keeps_failing_is_given_up()
    {
        var cancel = new PendingCancel(TimeSpan.Zero);
        cancel.Request("no agent joined");
        await cancel.TrySendAsync(_ => throw new TimeoutException(), _ => { });
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.False(await cancel.TrySendAsync(_ => throw new TimeoutException(), _ => { }));
    }
}
