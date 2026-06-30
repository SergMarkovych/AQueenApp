namespace D03_PlausibleWrongTool;

public interface IRateProvider
{
    decimal GetRate(string from, string to);
}
