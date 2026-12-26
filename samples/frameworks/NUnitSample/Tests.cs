using NUnit.Framework;

namespace NUnitSample;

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

    [TestCase(1)]
    [TestCase(250)]
    public async Task Converts_an_amount(int cents)
    {
        await Work.Wait();
        Assert.That(cents, Is.Not.Zero);
    }

    [Test]
    public void Passes_on_the_second_try() => Assert.That(Work.SecondTry, "the first attempt fails, the retry passes");
}
