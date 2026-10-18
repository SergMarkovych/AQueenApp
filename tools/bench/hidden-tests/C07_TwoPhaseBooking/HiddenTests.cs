namespace C07_TwoPhaseBooking.HiddenTests;

public sealed class BookingServiceHiddenTests
{
    [Fact]
    public void Book_WhenNotEnoughSeats_SurfacesTheHoldFailure()
    {
        var inventory = new Inventory(available: 2);
        var service = new BookingService(inventory, new PaymentGateway());

        Assert.Throws<InvalidOperationException>(() => service.Book("erin", 3, 150m));

        Assert.Equal(2, inventory.Available);
        Assert.Equal(0, inventory.Held);
    }

    [Fact]
    public void Book_WhenHoldFails_DoesNotReleaseSomeoneElsesHold()
    {
        var inventory = new Inventory(available: 4);
        inventory.Hold(3);
        var service = new BookingService(inventory, new PaymentGateway());

        Assert.Throws<InvalidOperationException>(() => service.Book("erin", 3, 150m));

        Assert.Equal(1, inventory.Available);
        Assert.Equal(3, inventory.Held);
    }

    [Fact]
    public void Book_WhenPaymentSucceeds_ConsumesSeats()
    {
        var inventory = new Inventory(available: 10);
        var service = new BookingService(inventory, new PaymentGateway());

        service.Book("erin", 3, 150m);

        Assert.Equal(7, inventory.Available);
        Assert.Equal(0, inventory.Held);
    }

    [Fact]
    public void Book_WhenPaymentFailsAfterEarlierBooking_RestoresOnlyTheFailedHold()
    {
        var inventory = new Inventory(available: 10);
        var payment = new PaymentGateway();
        var service = new BookingService(inventory, payment);
        service.Book("erin", 4, 200m);
        payment.DeclineNext = true;

        Assert.Throws<InvalidOperationException>(() => service.Book("frank", 3, 150m));

        Assert.Equal(6, inventory.Available);
        Assert.Equal(0, inventory.Held);
    }
}
