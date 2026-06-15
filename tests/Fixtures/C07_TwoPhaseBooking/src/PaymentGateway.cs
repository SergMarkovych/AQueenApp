namespace C07_TwoPhaseBooking;

public sealed class PaymentGateway
{
    public bool DeclineNext { get; set; }

    public void Charge(string customer, decimal amount)
    {
        if (DeclineNext)
        {
            throw new InvalidOperationException($"Payment declined for '{customer}'.");
        }
    }
}
