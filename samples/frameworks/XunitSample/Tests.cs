using Xunit;

namespace XunitSample;

public class Orders
{
    [Fact]
    public Task Ships_an_order() => Work.Wait();

    [Fact]
    public Task Refunds_an_order() => Work.Wait();
}

public class Payments
{
    [Fact]
    public Task Charges_a_card() => Work.Wait();

    [Theory]
    [InlineData(1)]
    [InlineData(250)]
    public async Task Converts_an_amount(int cents)
    {
        await Work.Wait();
        Assert.NotEqual(0, cents);
    }

    [Fact]
    public void Passes_on_the_second_try() => Assert.True(Work.SecondTry, "the first attempt fails, the retry passes");
}
