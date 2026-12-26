namespace TUnitSample;

public class Orders
{
    [Test]
    public Task Ships_an_order() => Work.Wait();

    [Test]
    public Task Refunds_an_order() => Work.Wait();
}

public class Payments
{
    [Test]
    public Task Charges_a_card() => Work.Wait();

    [Test]
    [Arguments(1)]
    [Arguments(250)]
    public async Task Converts_an_amount(int cents)
    {
        await Work.Wait();
        await Assert.That(cents).IsNotEqualTo(0);
    }

    [Test]
    public async Task Passes_on_the_second_try() => await Assert.That(Work.SecondTry).IsTrue().Because("the first attempt fails, the retry passes");
}
