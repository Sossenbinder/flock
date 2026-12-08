namespace Sample.Tests;

// Stand-in for slow integration tests: each one just waits.
public class DeliveryTests
{
    [Fact]
    public Task Books_a_courier_slot() => Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);

    [Fact]
    public Task Reschedules_a_missed_delivery() => Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);

    [Fact]
    public Task Tracks_a_parcel_end_to_end() => Task.Delay(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
}
