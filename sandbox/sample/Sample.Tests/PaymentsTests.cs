namespace Sample.Tests;

public class PaymentsTests
{
    [Fact]
    public Task Records_a_refund() => Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

    /// <summary>
    /// Planted failure: the first attempt anywhere fails, any later attempt passes. The marker lives in /shared, a
    /// volume both sandbox hosts mount, so flock's retry (on the other host) sees it. The client deletes it before a run.
    /// </summary>
    [Fact]
    public void Planted_failure_passes_on_retry()
    {
        const string marker = "/shared/planted-failure";
        var host = File.Exists("/etc/flock-sandbox-name") ? File.ReadAllText("/etc/flock-sandbox-name").Trim() : "?";
        if (File.Exists(marker))
            return;
        File.WriteAllText(marker, host);
        Assert.Fail($"Planted failure on {host}: the first attempt fails, the retry passes.");
    }
}
