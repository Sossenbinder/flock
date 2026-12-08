namespace Sample.Tests;

// Stand-in for slow integration tests: each one just waits.
public class CatalogTests
{
    [Fact]
    public Task Lists_active_products() => Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    [Fact]
    public Task Hides_archived_products() => Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
}
