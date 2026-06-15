namespace A04_RetrySchedule.Tests;

public class RetryPolicyTests
{
    [Fact]
    public void ProducesExponentialBackoffForEveryRetryBeforeGivingUp()
    {
        var policy = new RetryPolicy(maxAttempts: 4, baseDelayMs: 100);

        var schedule = policy.Schedule();

        Assert.Equal(new[] { 100, 200, 400 }, schedule);
    }
}
