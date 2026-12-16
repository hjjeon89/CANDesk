namespace CANDesk.Hal;

/// <summary>Result of recording one bus error event against <see cref="BusErrorStormTracker"/>.</summary>
public readonly record struct BusErrorObservation(
    bool ShouldEmitErrorFrame,
    bool ShouldAbortTx,
    int ConsecutiveErrorCount);

/// <summary>
/// Tracks consecutive CAN bus error frames to (1) rate-limit error frames pushed into the RX
/// stream so hardware No-ACK retransmission loops (~3,600/s at 500 kbps) cannot flood the UI or
/// distort RX rate / cycle time readings, and (2) detect sustained error storms so cyclic TX can
/// be stopped and the hardware TX mailbox flushed before the driver TX queue fills up.
/// Thread-safe across the RX read loop and TX/flush control paths.
/// </summary>
public sealed class BusErrorStormTracker
{
    public const int DefaultErrorThreshold = 64;
    public static readonly TimeSpan DefaultMinStormDuration = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DefaultMaxGapBetweenErrors = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan DefaultEmitInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultAbortCooldown = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly int _errorThreshold;
    private readonly TimeSpan _minStormDuration;
    private readonly TimeSpan _maxGapBetweenErrors;
    private readonly TimeSpan _emitInterval;
    private readonly TimeSpan _abortCooldown;

    private int _consecutiveErrors;
    private DateTime _stormWindowStartUtc;
    private DateTime _lastErrorUtc;
    private DateTime _lastEmittedFrameUtc;
    private DateTime _lastAbortTriggeredUtc;

    public BusErrorStormTracker(
        int errorThreshold = DefaultErrorThreshold,
        TimeSpan? minStormDuration = null,
        TimeSpan? maxGapBetweenErrors = null,
        TimeSpan? emitInterval = null,
        TimeSpan? abortCooldown = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(errorThreshold);
        _errorThreshold = errorThreshold;
        _minStormDuration = minStormDuration ?? DefaultMinStormDuration;
        _maxGapBetweenErrors = maxGapBetweenErrors ?? DefaultMaxGapBetweenErrors;
        _emitInterval = emitInterval ?? DefaultEmitInterval;
        _abortCooldown = abortCooldown ?? DefaultAbortCooldown;
    }

    /// <summary>Resets the consecutive-error window whenever healthy bus traffic (a non-error RX
    /// frame or a hardware TX-completed ACK) is observed.</summary>
    public void RecordHealthyTraffic()
    {
        lock (_gate)
        {
            _consecutiveErrors = 0;
            _stormWindowStartUtc = default;
            _lastErrorUtc = default;
        }
    }

    /// <summary>Clears the active error-storm counter after a TX queue flush, bus reset, or
    /// channel open so stale error streaks do not carry across recovery.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _consecutiveErrors = 0;
            _stormWindowStartUtc = default;
            _lastErrorUtc = default;
            _lastEmittedFrameUtc = default;
        }
    }

    public BusErrorObservation RecordError(DateTime nowUtc)
    {
        lock (_gate)
        {
            if (_lastErrorUtc != default && nowUtc - _lastErrorUtc > _maxGapBetweenErrors)
            {
                _consecutiveErrors = 0;
                _stormWindowStartUtc = nowUtc;
            }
            else if (_stormWindowStartUtc == default)
            {
                _stormWindowStartUtc = nowUtc;
            }

            _consecutiveErrors++;
            _lastErrorUtc = nowUtc;

            var shouldEmit = _lastEmittedFrameUtc == default || nowUtc - _lastEmittedFrameUtc >= _emitInterval;
            if (shouldEmit)
            {
                _lastEmittedFrameUtc = nowUtc;
            }

            var shouldAbort = false;
            var count = _consecutiveErrors;
            if (_consecutiveErrors >= _errorThreshold
                && nowUtc - _stormWindowStartUtc >= _minStormDuration
                && (_lastAbortTriggeredUtc == default || nowUtc - _lastAbortTriggeredUtc >= _abortCooldown))
            {
                shouldAbort = true;
                _lastAbortTriggeredUtc = nowUtc;
                _consecutiveErrors = 0;
                _stormWindowStartUtc = default;
                _lastErrorUtc = default;
            }

            return new BusErrorObservation(shouldEmit, shouldAbort, count);
        }
    }
}
