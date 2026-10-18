namespace RefactorRename.HiddenTests;

public class CartHiddenTests
{
    [Fact]
    public void Total_EmptyCart_IsZero()
    {
        Assert.Equal(0m, new Cart().Total());
    }

    [Fact]
    public void TotalWithTax_MultipleItems_AppliesRateToSum()
    {
        var cart = new Cart();
        cart.Add(40m);
        cart.Add(10m);

        Assert.Equal(55m, cart.TotalWithTax(0.10m));
    }

    [Fact]
    public void TotalWithTax_ZeroRate_EqualsTotal()
    {
        var cart = new Cart();
        cart.Add(7.25m);

        Assert.Equal(7.25m, cart.TotalWithTax(0m));
    }

    [Fact]
    public void Receipt_MultipleItems_CountsAndSums()
    {
        var cart = new Cart();
        cart.Add(1.5m);
        cart.Add(2m);
        cart.Add(0.25m);

        Assert.Equal("Items: 3, Total: 3.75", cart.Receipt());
    }
}
