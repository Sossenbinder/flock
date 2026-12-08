namespace Sample.Tests;

// Stand-in for slow integration tests: each one just waits.
public class EmailsTests
{
    [Fact]
    public Task Sends_the_welcome_email() => Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

    [Fact]
    public Task Batches_the_weekly_digest() => Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
}
