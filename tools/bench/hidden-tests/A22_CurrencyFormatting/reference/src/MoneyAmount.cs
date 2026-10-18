namespace A22_CurrencyFormatting;

public readonly record struct MoneyAmount(long MinorUnits)
{
    public decimal ToMajorUnits() => MinorUnits / 100m;
}
