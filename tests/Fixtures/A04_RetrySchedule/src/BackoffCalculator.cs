namespace A04_RetrySchedule;

public static class BackoffCalculator
{
    public static int DelayMs(int baseDelayMs, int attempt) =>
        baseDelayMs * attempt;
}
