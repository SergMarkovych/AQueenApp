namespace AQueen.App.Engine.Ants.Ide;

/// <summary>
/// AB#837: the time one IdeAnt run charges against its contract Timeout. Agent time is
/// the wall time between step boundaries minus the time the run spent parked on the
/// owner's answer, so a slow owner never spends the agent's budget. The answer wait is
/// bounded separately by the awaiter's answer timeout.
/// </summary>
internal sealed class AgentClock(TimeProvider time)
{
    private DateTimeOffset? _lapStart;
    private DateTimeOffset? _pausedAt;
    private TimeSpan _pausedSinceLap;

    public TimeSpan Elapsed { get; private set; }

    // AB#843: Elapsed plus the live part of the current lap, for bounding work inside a step.
    public TimeSpan ElapsedNow
    {
        get
        {
            if (_lapStart is not { } start)
            {
                return Elapsed;
            }

            var now = time.GetUtcNow();
            var paused = _pausedSinceLap + (_pausedAt is { } pausedAt ? now - pausedAt : TimeSpan.Zero);
            return Elapsed + (now - start - paused);
        }
    }

    public DateTimeOffset Lap()
    {
        var now = time.GetUtcNow();
        if (_lapStart is { } start)
        {
            Elapsed += now - start - _pausedSinceLap;
        }

        _lapStart = now;
        _pausedSinceLap = TimeSpan.Zero;
        return now;
    }

    public void Restore(TimeSpan elapsed) => Elapsed = elapsed;

    public DateTimeOffset PauseForOwner()
    {
        if (_pausedAt is not null)
        {
            throw new InvalidOperationException("The agent clock is already paused for the owner.");
        }

        var now = time.GetUtcNow();
        _pausedAt = now;
        return now;
    }

    public TimeSpan ResumeFromOwner()
    {
        if (_pausedAt is not { } pausedAt)
        {
            throw new InvalidOperationException("The agent clock is not paused for the owner.");
        }

        var waited = time.GetUtcNow() - pausedAt;
        _pausedAt = null;
        _pausedSinceLap += waited;
        return waited;
    }
}
