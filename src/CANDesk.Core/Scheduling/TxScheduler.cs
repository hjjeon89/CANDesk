using System.Collections.Concurrent;
using CANDesk.Hal;

namespace CANDesk.Core.Scheduling;

public delegate void PreSendModifier(Span<byte> payload, ulong sendCount);

public interface ITriggerCondition
{
    bool IsSatisfied(in CanFrame receivedFrame);
}

public interface ITxScheduler : IAsyncDisposable
{
    event EventHandler<TxSchedulerErrorEventArgs>? ErrorOccurred;

    /// <summary>Raised immediately before a frame is handed to the device, so listeners such as
    /// TX-echo suppressors can arm before the driver's RX loop can observe the echoed frame.</summary>
    event EventHandler<CanFrame>? FrameSending
    {
        add { }
        remove { }
    }

    /// <summary>Raised after a frame is successfully handed to the device — for single sends,
    /// cyclic jobs, and triggered jobs alike — so callers can observe actual bus TX traffic
    /// (trace/monitor mirroring, TX rate counting) from one place regardless of send path.</summary>
    event EventHandler<CanFrame>? FrameSent;

    Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, PreSendModifier? preSendModifier = null);

    Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, TimeSpan initialDelay, PreSendModifier? preSendModifier = null)
        => ScheduleCyclic(templateFrame, period, preSendModifier);

    Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, PreSendModifier? preSendModifier = null);
    Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, TimeSpan responseDelay, int? repeatCount = null, PreSendModifier? preSendModifier = null);
    ValueTask SendOnceAsync(CanFrame frame, CancellationToken cancellationToken = default);
    void NotifyReceived(in CanFrame frame);
    void Cancel(Guid jobId);
    void CancelAllCyclic() { }
    void FlushHardwareTxQueue() { }
    void UpdatePayload(Guid jobId, ReadOnlySpan<byte> newData);
}

public sealed class TxSchedulerErrorEventArgs(Guid jobId, CanFrame frame, Exception exception) : EventArgs
{
    public Guid JobId { get; } = jobId;
    public CanFrame Frame { get; } = frame;
    public Exception Exception { get; } = exception;
}

public sealed class TxScheduler(ICanDevice device) : ITxScheduler
{
    private sealed class Job(
        CanFrame frame,
        PreSendModifier? modifier,
        TimeSpan? period = null,
        TimeSpan initialDelay = default,
        ITriggerCondition? trigger = null,
        TimeSpan? responseDelay = null,
        int? repeatLimit = null)
    {
        public readonly object Gate = new();
        public CanFrame Frame = frame;
        public ulong SendCount;
        public int TriggerCount;
        public readonly PreSendModifier? Modifier = modifier;
        public readonly TimeSpan? Period = period;
        public readonly TimeSpan InitialDelay = initialDelay;
        public readonly ITriggerCondition? Trigger = trigger;
        public readonly TimeSpan ResponseDelay = responseDelay ?? TimeSpan.Zero;
        public readonly int? RepeatLimit = repeatLimit;
        private CancellationTokenSource? _cancellation;
        private bool _cancellationDisposed;

        public CancellationToken AttachCancellation(CancellationToken parentToken)
        {
            lock (Gate)
            {
                _cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
                return _cancellation.Token;
            }
        }

        public CancellationToken Token
        {
            get
            {
                lock (Gate)
                {
                    return _cancellation is not null && !_cancellationDisposed ? _cancellation.Token : CancellationToken.None;
                }
            }
        }

        public void Cancel()
        {
            lock (Gate)
            {
                if (!_cancellationDisposed)
                {
                    _cancellation?.Cancel();
                }
            }
        }

        public void DisposeCancellation()
        {
            lock (Gate)
            {
                if (_cancellationDisposed) return;
                _cancellationDisposed = true;
                _cancellation?.Dispose();
                _cancellation = null;
            }
        }
    }

    private readonly ConcurrentDictionary<Guid, Job> _jobs = new();
    private readonly CancellationTokenSource _shutdown = new();
    // Serializes all calls into device.SendAsync so concurrent cyclic/triggered/one-shot tasks never
    // race on non-thread-safe vendor drivers (CANlib, WinUSB overlapped bulk pipe, TX FIFO queues).
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _disposeState;
    private DateTime _txDiagWindowStartUtc;
    private int _txDiagCountInWindow;
    private uint _txDiagLastId;

    public event EventHandler<TxSchedulerErrorEventArgs>? ErrorOccurred;
    public event EventHandler<CanFrame>? FrameSending;
    public event EventHandler<CanFrame>? FrameSent;

    public Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, PreSendModifier? preSendModifier = null)
        => ScheduleCyclic(templateFrame, period, TimeSpan.Zero, preSendModifier);

    public Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, TimeSpan initialDelay, PreSendModifier? preSendModifier = null)
    {
        if (period <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(period));
        }

        if (initialDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay));
        }

        var id = Guid.NewGuid();
        var job = new Job(templateFrame, preSendModifier, period, initialDelay);
        var token = job.AttachCancellation(_shutdown.Token);
        _jobs[id] = job;
        _ = RunCyclicAsync(id, job, token);
        return id;
    }

    public Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, PreSendModifier? preSendModifier = null)
        => ScheduleTriggered(templateFrame, trigger, TimeSpan.Zero, repeatCount: null, preSendModifier);

    public Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, TimeSpan responseDelay, int? repeatCount = null, PreSendModifier? preSendModifier = null)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        if (responseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(responseDelay));
        }

        if (repeatCount is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(repeatCount));
        }

        var id = Guid.NewGuid();
        var job = new Job(templateFrame, preSendModifier, trigger: trigger, responseDelay: responseDelay, repeatLimit: repeatCount);
        job.AttachCancellation(_shutdown.Token);
        _jobs[id] = job;
        return id;
    }

    public async ValueTask SendOnceAsync(CanFrame frame, CancellationToken cancellationToken = default)
    {
        var stamped = await SendSerializedAsync(frame, cancellationToken).ConfigureAwait(false);
        FrameSent?.Invoke(this, stamped);
    }

    public void NotifyReceived(in CanFrame frame)
    {
        var received = frame;
        foreach (var pair in _jobs.Where(pair => pair.Value.Trigger?.IsSatisfied(received) == true))
        {
            if (!TryClaimTrigger(pair.Key, pair.Value))
            {
                continue;
            }

            var token = pair.Value.Token;
            _ = SendTriggeredJobSafelyAsync(pair.Key, pair.Value, token == CancellationToken.None ? _shutdown.Token : token);
        }
    }

    private bool TryClaimTrigger(Guid jobId, Job job)
    {
        lock (job.Gate)
        {
            if (job.RepeatLimit is not null && job.TriggerCount >= job.RepeatLimit.Value)
            {
                return false;
            }

            job.TriggerCount++;
            return true;
        }
    }

    public void Cancel(Guid jobId)
    {
        if (_jobs.TryRemove(jobId, out var job))
        {
            job.Cancel();
        }
    }

    /// <summary>Cancels every active cyclic job in this scheduler (leaving triggered jobs intact)
    /// and flushes the hardware TX queue so no un-ACKed frame remains stuck retransmitting.</summary>
    public void CancelAllCyclic()
    {
        foreach (var pair in _jobs)
        {
            if (pair.Value.Period is not null && _jobs.TryRemove(pair.Key, out var job))
            {
                job.Cancel();
            }
        }

        FlushHardwareTxQueue();
    }

    public void FlushHardwareTxQueue()
    {
        _ = FlushHardwareTxQueueSafelyAsync();
    }

    private async Task FlushHardwareTxQueueSafelyAsync()
    {
        try
        {
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await device.FlushTransmitQueueAsync().ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch
        {
            // Best-effort hardware TX flush on stop; device may already be closing.
        }
    }

    public void UpdatePayload(Guid jobId, ReadOnlySpan<byte> newData)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
        {
            throw new KeyNotFoundException($"TX job '{jobId}' was not found.");
        }

        lock (job.Gate)
        {
            job.Frame = job.Frame.WithPayload(newData);
        }
    }

    private async Task RunCyclicAsync(Guid id, Job job, CancellationToken ct)
    {
        using var highResolutionScope = HighResolutionTimerScope.Acquire();
        try
        {
            if (job.InitialDelay > TimeSpan.Zero)
            {
                await Task.Delay(job.InitialDelay, ct).ConfigureAwait(false);
            }

            using var timer = new PeriodicTimer(job.Period!.Value);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await SendJobSafelyAsync(id, job, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            _jobs.TryRemove(id, out _);
            job.DisposeCancellation();
        }
    }

    private async Task SendJobAsync(Job job, CancellationToken ct)
    {
        CanFrame frame;
        ulong count;
        lock (job.Gate)
        {
            frame = job.Frame;
            count = job.SendCount++;
            job.Modifier?.Invoke(frame.PayloadSpanWritable, count);
        }

        var stamped = await SendSerializedAsync(frame, ct).ConfigureAwait(false);
        FrameSent?.Invoke(this, stamped);
    }

    private async ValueTask<CanFrame> SendSerializedAsync(CanFrame frame, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Stamp right before handing to the device (after acquiring _sendGate) so Monitor's
            // CycleTimeMs reflects actual transmit timing rather than pre-queue wait time, and
            // arm FrameSending listeners before SendAsync so driver TX echoes cannot beat registration.
            var stamped = frame.WithSystemTime(DateTime.UtcNow);
            FrameSending?.Invoke(this, stamped);
            await device.SendAsync(stamped, ct).ConfigureAwait(false);
            RecordTxDiag(stamped);
            return stamped;
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private void RecordTxDiag(in CanFrame frame)
    {
        var now = DateTime.UtcNow;
        if (_txDiagWindowStartUtc == default)
        {
            _txDiagWindowStartUtc = now;
        }

        _txDiagCountInWindow++;
        _txDiagLastId = frame.Id;

        if (now - _txDiagWindowStartUtc >= TimeSpan.FromSeconds(1))
        {
            if (_txDiagCountInWindow >= 100)
            {
                BusDiagnosticsLog.Write("TxSchedulerBurst",
                    $"count={_txDiagCountInWindow}/s activeJobs={_jobs.Count} lastId=0x{_txDiagLastId:X3} flags={frame.Flags}");
            }

            _txDiagWindowStartUtc = now;
            _txDiagCountInWindow = 0;
        }
    }

    private async Task SendJobSafelyAsync(Guid jobId, Job job, CancellationToken ct)
    {
        try { await SendJobAsync(job, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            CanFrame frame;
            lock (job.Gate) frame = job.Frame;
            ErrorOccurred?.Invoke(this, new(jobId, frame, exception));
        }
    }

    private async Task SendTriggeredJobSafelyAsync(Guid jobId, Job job, CancellationToken ct)
    {
        try
        {
            if (job.ResponseDelay > TimeSpan.Zero)
            {
                await Task.Delay(job.ResponseDelay, ct).ConfigureAwait(false);
            }

            await SendJobAsync(job, ct).ConfigureAwait(false);
            if (job.RepeatLimit is not null && Volatile.Read(ref job.TriggerCount) >= job.RepeatLimit.Value)
            {
                _jobs.TryRemove(jobId, out _);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            CanFrame frame;
            lock (job.Gate) frame = job.Frame;
            ErrorOccurred?.Invoke(this, new(jobId, frame, exception));
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _shutdown.Cancel();
        foreach (var id in _jobs.Keys)
        {
            Cancel(id);
        }

        _shutdown.Dispose();

        return ValueTask.CompletedTask;
    }
}
