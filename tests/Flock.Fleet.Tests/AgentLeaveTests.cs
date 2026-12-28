using Flock.Fleet;

namespace Flock.Fleet.Tests;

public sealed class AgentLeaveTests
{
    private static readonly CancellationToken Ending = new(canceled: true);

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task Without_the_store_the_agent_leaves_once_its_own_work_is_done()
    {
        var never = new TaskCompletionSource();
        var work = new TaskCompletionSource();
        var leaving = AgentCommand.LeaveAsync(never.Task, work.Task, _ => Task.FromResult(false), TimeSpan.FromMinutes(1), Ending);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(leaving.IsCompleted); // its jobs are still being killed
        work.SetResult();
        Assert.False(await leaving);
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task With_the_store_or_when_it_is_to_rejoin_it_waits_for_the_silo()
    {
        foreach (var (answers, ending) in new[] { (true, Ending), (false, CancellationToken.None) })
        {
            var silo = new TaskCompletionSource();
            var leaving = AgentCommand.LeaveAsync(silo.Task, Task.CompletedTask, _ => Task.FromResult(answers), TimeSpan.Zero, ending);
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.False(leaving.IsCompleted);
            silo.SetResult();
            Assert.True(await leaving);
        }
    }

    [Fact(Timeout = TestTimeout.Ms)]
    public async Task An_agent_the_store_has_forgotten_notices_but_not_one_whose_store_is_only_away()
    {
        var ct = TestContext.Current.CancellationToken;
        Queue<Func<bool>> answers = new([() => false, () => true, () => throw new IOException("away"), () => true, () => false, () => true, () => true]);
        await AgentCommand.StoreForgotAsync(_ => Task.FromResult(answers.Dequeue()()), TimeSpan.FromMilliseconds(1), ct);
        Assert.Empty(answers);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AgentCommand.StoreForgotAsync(_ => Task.FromResult(true), TimeSpan.FromMinutes(1), Ending));
    }

    [Fact]
    public void A_member_list_without_a_machine_that_counts_as_alive_was_lost()
    {
        string[] both = ["10.0.0.1:11311@5", "10.0.0.2:11311@7"];
        Assert.False(AgentCommand.ListLost(both, both.Append("10.0.0.2:11311@3")));
        Assert.True(AgentCommand.ListLost(both, []));
        // The store lost its data and the other machine died before it could write itself down again.
        Assert.True(AgentCommand.ListLost(both, ["10.0.0.1:11311@5"]));
        Assert.True(AgentCommand.ListLost(both, ["10.0.0.1:11311@5", "10.0.0.2:11311@9"]));
    }
}
