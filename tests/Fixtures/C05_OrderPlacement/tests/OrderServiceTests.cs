using C05_OrderPlacement;

namespace C05_OrderPlacement.Tests;

public sealed class OrderServiceTests
{
    [Fact]
    public void PlaceOrder_WhenChargeDeclined_SurfacesErrorAndReleasesStock()
    {
        var inventory = new Inventory(new Dictionary<string, int> { ["widget"] = 5 });
        var payments = new PaymentGateway(declineAll: true);
        var service = new OrderService(inventory, payments);

        // The decline must still surface.
        Assert.Throws<PaymentDeclinedException>(() => service.PlaceOrder("widget", 3, "4111", 30m));

        // The stock reservation must be released — nothing reserved, nothing shipped.
        Assert.Equal(0, inventory.ReservedOf("widget"));
        Assert.Equal(5, inventory.AvailableOf("widget"));
        Assert.False(service.Shipped);
    }
}
