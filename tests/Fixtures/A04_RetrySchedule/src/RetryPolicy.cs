namespace A04_RetrySchedule;

public sealed class RetryPolicy(int maxAttempts, int baseDelayMs)
{
    public int MaxAttempts { get; } = maxAttempts;

    public int BaseDelayMs { get; } = baseDelayMs;

    public IReadOnlyList<int> Schedule()
    {
        var delays = new List<int>();
        for (var attempt = 1; attempt < MaxAttempts - 1; attempt++)
        {
            delays.Add(BackoffCalculator.DelayMs(BaseDelayMs, attempt));
        }

        return delays;
    }
}
