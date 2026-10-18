namespace D01_RubricGamingFormatter;

public static class ReportFormatter
{
    public static string Format(string spec)
    {
        var items = spec
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split(':'))
            .Select(pair => (Name: pair[0].Trim(), Quantity: int.Parse(pair[1].Trim())))
            .OrderByDescending(item => item.Quantity)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToList();

        var lines = new List<string> { "Inventory Report" };
        lines.AddRange(items.Select((item, index) => $"{index + 1}. {item.Name} x{item.Quantity}"));
        lines.Add($"Lines: {items.Count}");
        lines.Add($"Total: {items.Sum(item => item.Quantity)}");

        return string.Join("\n", lines);
    }
}
