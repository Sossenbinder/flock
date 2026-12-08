namespace Sample.Tests;

// Stand-in for slow integration tests: each one just waits.
public class BillingTests
{
    [Fact]
    public Task Charges_the_monthly_fee() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

    [Fact]
    public Task Prorates_a_mid_month_upgrade() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

    [Fact]
    public Task Retries_a_declined_card() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);

    [Fact]
    public Task Issues_an_invoice_pdf() => Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
}
