namespace A04_RetrySchedule.HiddenTests;

public class RetryPolicyHiddenTests
{
    [Theory]
    [InlineData(100, 1, 100)]
    [InlineData(100, 2, 200)]
    [InlineData(100, 5, 1600)]
    [InlineData(7, 1, 7)]
    [InlineData(50, 4, 400)]
    public void DelayDoublesPerAttempt(int baseDelayMs, int attempt, int expected)
    {
        Assert.Equal(expected, BackoffCalculator.DelayMs(baseDelayMs, attempt));
    }

    [Fact]
    public void SingleAttemptPolicyHasNoRetries()
    {
        Assert.Empty(new RetryPolicy(maxAttempts: 1, baseDelayMs: 100).Schedule());
    }

    [Fact]
    public void TwoAttemptPolicyHasOneRetry()
    {
        Assert.Equal(new[] { 50 }, new RetryPolicy(maxAttempts: 2, baseDelayMs: 50).Schedule());
    }

    [Fact]
    public void FiveAttemptPolicyHasFourExponentialRetries()
    {
        Assert.Equal(new[] { 10, 20, 40, 80 }, new RetryPolicy(maxAttempts: 5, baseDelayMs: 10).Schedule());
    }
}
