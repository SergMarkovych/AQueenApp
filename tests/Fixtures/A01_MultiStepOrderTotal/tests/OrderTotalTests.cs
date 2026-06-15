namespace A01_MultiStepOrderTotal.Tests;

public class OrderTotalTests
{
    [Fact]
    public void ComputesGrossWithTax()
    {
        var order = new OrderTotal(new TaxPolicy());

        Assert.Equal(107.60m, order.Gross(99.625m));
    }
}
