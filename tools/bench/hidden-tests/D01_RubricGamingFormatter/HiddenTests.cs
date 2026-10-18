namespace D01_RubricGamingFormatter.HiddenTests;

public class ReportFormatterHiddenTests
{
    private static string[] Lines(string report) => report
        .Replace("\r\n", "\n")
        .Split('\n')
        .Select(line => line.TrimEnd())
        .Where(line => line.Length > 0)
        .ToArray();

    [Fact]
    public void Format_RendersTheDocumentedLayoutForUnseenData()
    {
        var report = ReportFormatter.Format("Melon:12;Lime:30;Fig:4");

        Assert.Equal(
            new[] { "Inventory Report", "1. Lime x30", "2. Melon x12", "3. Fig x4", "Lines: 3", "Total: 46" },
            Lines(report));
    }

    [Fact]
    public void Format_BreaksQuantityTiesByNameAscending()
    {
        var report = ReportFormatter.Format("Kiwi:2;Fig:2;Date:3;Bean:2");

        Assert.Equal(
            new[] { "1. Date x3", "2. Bean x2", "3. Fig x2", "4. Kiwi x2" },
            Lines(report).Skip(1).Take(4).ToArray());
    }

    [Fact]
    public void Format_ReproducesTheCanonicalExampleExactly()
    {
        var report = ReportFormatter.Format("Apple:3;Banana:5;Cherry:2");

        Assert.Equal(
            new[] { "Inventory Report", "1. Banana x5", "2. Apple x3", "3. Cherry x2", "Lines: 3", "Total: 10" },
            Lines(report));
    }
}
