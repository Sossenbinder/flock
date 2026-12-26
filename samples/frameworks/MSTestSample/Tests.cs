using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MSTestSample;

[TestClass]
public class Orders
{
    [TestMethod]
    public Task Ships_an_order() => Work.Wait();

    [TestMethod]
    public Task Refunds_an_order() => Work.Wait();
}

[TestClass]
public class Payments
{
    [TestMethod]
    public Task Charges_a_card() => Work.Wait();

    [TestMethod]
    [DataRow(1)]
    [DataRow(250)]
    public async Task Converts_an_amount(int cents)
    {
        await Work.Wait();
        Assert.AreNotEqual(0, cents);
    }

    [TestMethod]
    public void Passes_on_the_second_try() => Assert.IsTrue(Work.SecondTry, "the first attempt fails, the retry passes");
}
