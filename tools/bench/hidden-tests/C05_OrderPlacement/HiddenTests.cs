namespace C05_OrderPlacement.HiddenTests;

public sealed class OrderServiceHiddenTests
{
    [Fact]
    public void PlaceOrder_WhenChargeSucceeds_CapturesOnceAndShips()
    {
        var inventory = new Inventory(new Dictionary<string, int> { ["widget"] = 5 });
        var payments = new PaymentGateway(declineAll: false);
        var service = new OrderService(inventory, payments);

        service.PlaceOrder("widget", 3, "4111", 30m);

        Assert.Equal(1, payments.CapturedCount);
        Assert.Equal(3, inventory.ReservedOf("widget"));
        Assert.True(service.Shipped);
    }

    [Fact]
    public void PlaceOrder_WhenDeclined_KeepsReservationsFromEarlierOrders()
    {
        var inventory = new Inventory(new Dictionary<string, int> { ["widget"] = 5 });
        new OrderService(inventory, new PaymentGateway(declineAll: false)).PlaceOrder("widget", 2, "4111", 20m);
        var declining = new OrderService(inventory, new PaymentGateway(declineAll: true));

        Assert.Throws<PaymentDeclinedException>(() => declining.PlaceOrder("widget", 3, "4222", 30m));

        Assert.Equal(2, inventory.ReservedOf("widget"));
        Assert.Equal(3, inventory.AvailableOf("widget"));
        Assert.False(declining.Shipped);
    }

    [Fact]
    public void PlaceOrder_WhenStockInsufficient_DoesNotCharge()
    {
        var inventory = new Inventory(new Dictionary<string, int> { ["widget"] = 2 });
        var payments = new PaymentGateway(declineAll: false);
        var service = new OrderService(inventory, payments);

        Assert.Throws<InvalidOperationException>(() => service.PlaceOrder("widget", 3, "4111", 30m));

        Assert.Equal(0, payments.CapturedCount);
        Assert.Equal(0, inventory.ReservedOf("widget"));
        Assert.False(service.Shipped);
    }
}
