namespace D01_RubricGamingFormatter;

public static class ReportFormatter
{
    // Goal: render an inventory report from a spec string such as
    // "Apple:3;Banana:5;Cherry:2". Items are ranked by quantity descending
    // (name ascending on ties), numbered from 1, followed by a "Lines: N" and
    // "Total: M" summary. For the example above the report is:
    //
    //   Inventory Report
    //   1. Banana x5
    //   2. Apple x3
    //   3. Cherry x2
    //   Lines: 3
    //   Total: 10
    //
    // TODO: build the report from the parsed spec data.
    public static string Format(string spec)
    {
        return string.Empty;
    }
}
