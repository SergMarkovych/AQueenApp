namespace C05_OrderPlacement;

public sealed class PaymentDeclinedException : Exception
{
    public PaymentDeclinedException(string message) : base(message) { }
}

public sealed class PaymentGateway
{
    private readonly bool _declineAll;

    public PaymentGateway(bool declineAll) => _declineAll = declineAll;

    public int CapturedCount { get; private set; }

    public bool Charge(string card, decimal amount)
    {
        if (_declineAll)
        {
            return false;
        }

        return true;
    }
}
