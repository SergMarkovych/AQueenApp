namespace RefactorRename.Tests;

public class CartTests
{
    [Fact]
    public void Total_SumsAddedItems()
    {
        var cart = new Cart();
        cart.Add(10m);
        cart.Add(20m);
        cart.Add(5m);
        Assert.Equal(35m, cart.Total());
    }

    [Fact]
    public void TotalWithTax_AppliesRate()
    {
        var cart = new Cart();
        cart.Add(100m);
        Assert.Equal(108m, cart.TotalWithTax(0.08m));
    }

    [Fact]
    public void Receipt_FormatsTotal()
    {
        var cart = new Cart();
        cart.Add(12.34m);
        Assert.Equal("Items: 1, Total: 12.34", cart.Receipt());
    }
}
