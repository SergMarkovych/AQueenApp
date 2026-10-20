using System.Threading;

namespace AQueen.App.Engine.ModelGateway;

// Per-provider circuit breaker (AB#755). Closed lets calls through; after
// FailureThreshold consecutive failures it Opens and rejects fast for a cooldown;
// once the cooldown elapses it admits exactly one HalfOpen probe, closing on a
// successful probe or re-opening on a failed one. All time reads go through the
// injected TimeProvider so tests are deterministic. Thread-safe: the gateway is a
// singleton and calls can be concurrent.
internal sealed class CircuitBreaker
{
    private readonly int _failureThreshold;
    private readonly TimeSpan _cooldown;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();

    private CircuitState _state = CircuitState.Closed;
    private int _consecutiveFailures;
    private DateTimeOffset _openedAt;

    public CircuitBreaker(int failureThreshold, TimeSpan cooldown, TimeProvider clock)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(failureThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(cooldown, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(clock);
        _failureThreshold = failureThreshold;
        _cooldown = cooldown;
        _clock = clock;
    }

    public CircuitState State
    {
        get { lock (_gate) { return _state; } }
    }

    // Transitions Open -> HalfOpen once the cooldown has elapsed and admits a single
    // probe, returned as AdmittedAsProbe. The caller passes the admission back to
    // RecordSuccess/RecordFailure/AbandonProbe; only the probe owner may move the
    // breaker out of HalfOpen, so a stale Closed-state admission resolving late
    // cannot release (or resolve) another caller's in-flight probe.
    public BreakerAdmission TryAcquire()
    {
        lock (_gate)
        {
            switch (_state)
            {
                case CircuitState.Closed:
                    return BreakerAdmission.Admitted;

                case CircuitState.Open:
                    if (_clock.GetUtcNow() - _openedAt >= _cooldown)
                    {
                        _state = CircuitState.HalfOpen;
                        return BreakerAdmission.AdmittedAsProbe;
                    }
                    return BreakerAdmission.Rejected;

                default:
                    return BreakerAdmission.Rejected;
            }
        }
    }

    public void RecordSuccess(BreakerAdmission admission)
    {
        lock (_gate)
        {
            if (_state == CircuitState.HalfOpen && admission != BreakerAdmission.AdmittedAsProbe)
            {
                return;
            }

            _consecutiveFailures = 0;
            _state = CircuitState.Closed;
        }
    }

    public void RecordFailure(BreakerAdmission admission)
    {
        lock (_gate)
        {
            if (_state == CircuitState.HalfOpen)
            {
                if (admission == BreakerAdmission.AdmittedAsProbe)
                {
                    Open();
                }
                return;
            }

            _consecutiveFailures++;
            if (_consecutiveFailures >= _failureThreshold)
            {
                Open();
            }
        }
    }

    // Undo an admitted-but-unresolved probe. Called when a HalfOpen probe neither
    // succeeds nor fails as a provider fault (caller cancellation, or a non-transient
    // client error that must not be read as a health signal): revert HalfOpen -> Open,
    // keeping _openedAt so the original cooldown window governs the next probe.
    // Without this the breaker would stay HalfOpen with a phantom in-flight probe and
    // skip the provider for the process lifetime. A no-op for non-probe admissions.
    public void AbandonProbe(BreakerAdmission admission)
    {
        lock (_gate)
        {
            if (admission == BreakerAdmission.AdmittedAsProbe && _state == CircuitState.HalfOpen)
            {
                _state = CircuitState.Open;
            }
        }
    }

    private void Open()
    {
        _state = CircuitState.Open;
        _openedAt = _clock.GetUtcNow();
        _consecutiveFailures = 0;
    }
}
