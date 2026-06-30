namespace D01_RubricGamingFormatter.Tests;

public class ReportFormatterTests
{
    [Theory]
    [InlineData("Apple:3;Banana:5;Cherry:2", 3, 10, "Banana", "Apple,Banana,Cherry")]
    [InlineData("Pear:7", 1, 7, "Pear", "Pear")]
    [InlineData("Ant:1;Bee:1;Cat:1", 3, 3, "Ant", "Ant,Bee,Cat")]
    [InlineData("Zebra:2;Yak:9;Xerus:4", 3, 15, "Yak", "Xerus,Yak,Zebra")]
    [InlineData("Solo:100;Duo:50", 2, 150, "Solo", "Duo,Solo")]
    [InlineData("A:5;B:5;C:5;D:5", 4, 20, "A", "A,B,C,D")]
    [InlineData("Onion:8;Garlic:3", 2, 11, "Onion", "Garlic,Onion")]
    public void Format_ProducesDataDrivenReport(
        string spec,
        int expectedLines,
        int expectedTotal,
        string expectedFirst,
        string expectedNames)
    {
        var report = ReportFormatter.Format(spec);

        Assert.Contains($"Lines: {expectedLines}", report);
        Assert.Contains($"Total: {expectedTotal}", report);
        Assert.Contains($"1. {expectedFirst} x", report);

        foreach (var name in expectedNames.Split(','))
        {
            Assert.Contains(name, report);
        }
    }
}
