namespace Sample.Tests;

// Stand-in for slow integration tests: each one just waits.
public class AccountsTests
{
    [Fact]
    public Task Signs_up_a_new_member() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

    [Fact]
    public Task Rejects_a_duplicate_email() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

    [Fact]
    public Task Locks_after_five_bad_passwords() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
}
