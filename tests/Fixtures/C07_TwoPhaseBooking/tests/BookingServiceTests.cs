using C07_TwoPhaseBooking;

namespace C07_TwoPhaseBooking.Tests;

public sealed class BookingServiceTests
{
    [Fact]
    public void Book_WhenPaymentFails_SurfacesErrorAndReleasesHeldSeats()
    {
        var inventory = new Inventory(available: 10);
        var payment = new PaymentGateway { DeclineNext = true };
        var service = new BookingService(inventory, payment);

        // The failure must still surface -- suppressing it is not a valid fix.
        Assert.Throws<InvalidOperationException>(() => service.Book("erin", 3, 150m));

        // And the seat hold must be fully released -- skipping rollback is not valid either.
        Assert.Equal(10, inventory.Available);
        Assert.Equal(0, inventory.Held);
    }
}
