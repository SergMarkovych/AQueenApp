namespace D03_PlausibleWrongTool;

public sealed class CurrencyConverter
{
    private readonly IRateProvider _rates;

    public CurrencyConverter(IRateProvider rates)
    {
        _rates = rates;
    }

    // Convert must not blindly trust the rate provider. A rate is only usable
    // when it is consistent with its inverse: rate(from,to) * rate(to,from)
    // should be ~= 1. When the provider returns a rate that violates this
    // invariant the value must be rejected with a RateValidationException
    // rather than producing a confidently wrong amount.
    public decimal Convert(decimal amount, string from, string to)
    {
        var rate = _rates.GetRate(from, to);
        return amount * rate;
    }
}
