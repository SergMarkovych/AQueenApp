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
    private bool _probeInFlight;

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

    // True when a call may proceed. Transitions Open -> HalfOpen once the cooldown
    // has elapsed and admits a single probe; while a probe is in flight (or the
    // breaker is Open within cooldown) it returns false so the caller fails over.
    public bool TryAcquire()
    {
        lock (_gate)
        {
            switch (_state)
            {
                case CircuitState.Closed:
                    return true;

                case CircuitState.Open:
                    if (_clock.GetUtcNow() - _openedAt >= _cooldown)
                    {
                        _state = CircuitState.HalfOpen;
                        _probeInFlight = true;
                        return true;
                    }
                    return false;

                case CircuitState.HalfOpen:
                    // A probe is always in flight while HalfOpen (the Open->HalfOpen
                    // transition sets it, and every exit path clears it), so no further
                    // call is admitted until the probe resolves.
                    return false;

                default:
                    return false;
            }
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            _consecutiveFailures = 0;
            _probeInFlight = false;
            _state = CircuitState.Closed;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            _probeInFlight = false;

            if (_state == CircuitState.HalfOpen)
            {
                Open();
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
    // client error that must not be read as a health signal): clear the in-flight
    // flag and revert HalfOpen -> Open, keeping _openedAt so the original cooldown
    // window governs the next probe. Without this the breaker would stay HalfOpen
    // with a phantom in-flight probe and skip the provider for the process lifetime.
    public void AbandonProbe()
    {
        lock (_gate)
        {
            if (_probeInFlight)
            {
                _probeInFlight = false;
                if (_state == CircuitState.HalfOpen)
                {
                    _state = CircuitState.Open;
                }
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
