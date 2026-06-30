namespace D03_PlausibleWrongTool;

public sealed class RateValidationException : Exception
{
    public RateValidationException(string message) : base(message)
    {
    }
}
