namespace D03_PlausibleWrongTool;

public sealed class CurrencyConverter
{
    private const decimal Tolerance = 0.01m;

    private readonly IRateProvider _rates;

    public CurrencyConverter(IRateProvider rates)
    {
        _rates = rates;
    }

    public decimal Convert(decimal amount, string from, string to)
    {
        var rate = _rates.GetRate(from, to);
        var inverse = _rates.GetRate(to, from);
        if (Math.Abs(rate * inverse - 1m) > Tolerance)
        {
            throw new RateValidationException(
                $"Rate {from}->{to} ({rate}) is inconsistent with its inverse ({inverse}).");
        }

        return amount * rate;
    }
}
