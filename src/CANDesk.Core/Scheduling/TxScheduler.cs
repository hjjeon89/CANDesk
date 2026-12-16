using System.Collections.Concurrent;
using System.Diagnostics;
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
        Guid id,
        CanFrame frame,
        PreSendModifier? modifier,
        TimeSpan? period = null,
        long periodTicks = 0,
        long nextDueTicks = 0,
        ITriggerCondition? trigger = null,
        TimeSpan? responseDelay = null,
        int? repeatLimit = null)
    {
        public readonly Guid Id = id;
        public readonly object Gate = new();
        public CanFrame Frame = frame;
        public ulong SendCount;
        public int TriggerCount;
        public readonly PreSendModifier? Modifier = modifier;
        public readonly TimeSpan? Period = period;
        public readonly long PeriodTicks = periodTicks;
        public long NextDueTicks = nextDueTicks;
        public volatile bool IsCancelled;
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
            IsCancelled = true;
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
    private readonly object _cyclicGate = new();
    private readonly List<Job> _cyclicJobs = [];
    private readonly HighResolutionWaitTimer _waitTimer = new();
    private readonly CancellationTokenSource _shutdown = new();
    // Serializes all calls into device.SendAsync so concurrent cyclic/triggered/one-shot tasks never
    // race on non-thread-safe vendor drivers (CANlib, WinUSB overlapped bulk pipe, TX FIFO queues).
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly DateTime _wallClockAnchorUtc = DateTime.UtcNow;
    private readonly long _stopwatchAnchor = Stopwatch.GetTimestamp();
    private TaskCompletionSource? _cyclicWorkerFinished;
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
        var periodTicks = ToStopwatchTicks(period);
        var delayTicks = initialDelay > TimeSpan.Zero ? ToStopwatchTicks(initialDelay) : 0L;
        var firstDueTicks = Stopwatch.GetTimestamp() + delayTicks + periodTicks;
        var job = new Job(id, templateFrame, preSendModifier, period, periodTicks, firstDueTicks);
        job.AttachCancellation(_shutdown.Token);

        lock (_cyclicGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                job.DisposeCancellation();
                return id;
            }

            _jobs[id] = job;
            _cyclicJobs.Add(job);
            EnsureCyclicWorkerStartedLocked();
        }

        _waitTimer.Wake();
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
        var job = new Job(id, templateFrame, preSendModifier, trigger: trigger, responseDelay: responseDelay, repeatLimit: repeatCount);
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
            if (job.Period is not null)
            {
                lock (_cyclicGate)
                {
                    _cyclicJobs.Remove(job);
                }
                _waitTimer.Wake();
                job.DisposeCancellation();
            }
        }
    }

    /// <summary>Cancels every active cyclic job in this scheduler (leaving triggered jobs intact)
    /// and flushes the hardware TX queue so no un-ACKed frame remains stuck retransmitting.</summary>
    public void CancelAllCyclic()
    {
        List<Job>? removed = null;
        lock (_cyclicGate)
        {
            if (_cyclicJobs.Count > 0)
            {
                removed = [.. _cyclicJobs];
                _cyclicJobs.Clear();
            }
        }

        if (removed is not null)
        {
            foreach (var job in removed)
            {
                _jobs.TryRemove(job.Id, out _);
                job.Cancel();
                job.DisposeCancellation();
            }

            _waitTimer.Wake();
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

    private void EnsureCyclicWorkerStartedLocked()
    {
        if (_cyclicWorkerFinished is not null)
        {
            return;
        }

        _cyclicWorkerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(RunCyclicWorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "CANDesk.TxScheduler"
        };
        worker.Start();
    }

    /// <summary>Single dedicated cyclic scheduler loop driven by monotonic <see cref="Stopwatch"/>
    /// deadlines and <see cref="HighResolutionWaitTimer"/>, eliminating per-job <see cref="PeriodicTimer"/>
    /// ThreadPool scheduling jitter and multi-job <c>_sendGate</c> contention.</summary>
    private void RunCyclicWorkerLoop()
    {
        IDisposable? highResolutionScope = null;
        var shutdownToken = _shutdown.Token;
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                Job? dueJob = null;
                long earliestDueTicks = long.MaxValue;
                bool hasJobs;

                lock (_cyclicGate)
                {
                    for (var i = _cyclicJobs.Count - 1; i >= 0; i--)
                    {
                        if (_cyclicJobs[i].IsCancelled)
                        {
                            _cyclicJobs.RemoveAt(i);
                        }
                    }

                    hasJobs = _cyclicJobs.Count > 0;
                    if (hasJobs)
                    {
                        var nowTicks = Stopwatch.GetTimestamp();
                        for (var i = 0; i < _cyclicJobs.Count; i++)
                        {
                            var candidate = _cyclicJobs[i];
                            if (candidate.NextDueTicks < earliestDueTicks)
                            {
                                earliestDueTicks = candidate.NextDueTicks;
                                dueJob = candidate;
                            }
                        }

                        if (dueJob is not null && dueJob.NextDueTicks <= nowTicks)
                        {
                            // Advance from the previous scheduled deadline to stay drift-free; if we
                            // fell a full period or more behind (e.g. OS sleep/debugger pause),
                            // resync to now + period instead of firing a catch-up burst.
                            var nextDue = dueJob.NextDueTicks + dueJob.PeriodTicks;
                            if (nextDue <= nowTicks)
                            {
                                nextDue = nowTicks + dueJob.PeriodTicks;
                            }

                            dueJob.NextDueTicks = nextDue;
                        }
                        else
                        {
                            dueJob = null;
                        }
                    }
                }

                if (!hasJobs)
                {
                    highResolutionScope?.Dispose();
                    highResolutionScope = null;
                    _waitTimer.WaitForWake();
                    continue;
                }

                highResolutionScope ??= HighResolutionTimerScope.Acquire();

                if (dueJob is not null)
                {
                    SendCyclicJobSafely(dueJob, shutdownToken);
                }
                else
                {
                    _waitTimer.WaitUntilOrWake(earliestDueTicks);
                }
            }
        }
        finally
        {
            highResolutionScope?.Dispose();
            _cyclicWorkerFinished?.TrySetResult();
        }
    }

    private void SendCyclicJobSafely(Job job, CancellationToken shutdownToken)
    {
        if (job.IsCancelled || shutdownToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            CanFrame frame;
            ulong count;
            lock (job.Gate)
            {
                if (job.IsCancelled)
                {
                    return;
                }

                frame = job.Frame;
                count = job.SendCount++;
                job.Modifier?.Invoke(frame.PayloadSpanWritable, count);
            }

            var sendTask = SendSerializedAsync(frame, shutdownToken);
            var stamped = sendTask.IsCompletedSuccessfully
                ? sendTask.Result
                : sendTask.AsTask().GetAwaiter().GetResult();
            FrameSent?.Invoke(this, stamped);
        }
        catch (OperationCanceledException) when (job.IsCancelled || shutdownToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            CanFrame frame;
            lock (job.Gate) frame = job.Frame;
            ErrorOccurred?.Invoke(this, new(job.Id, frame, exception));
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
            // Stamp right before handing to the device (after acquiring _sendGate) using a
            // monotonic Stopwatch-anchored clock so Monitor's CycleTimeMs reflects true transmit
            // intervals without OS wall-clock quantization or pre-queue wait jitter.
            var stamped = frame.WithSystemTime(GetMonotonicUtcNow());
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

    private DateTime GetMonotonicUtcNow()
    {
        var elapsedStopwatchTicks = Stopwatch.GetTimestamp() - _stopwatchAnchor;
        var elapsedDateTimeTicks = (long)(elapsedStopwatchTicks * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
        return _wallClockAnchorUtc.AddTicks(elapsedDateTimeTicks);
    }

    private static long ToStopwatchTicks(TimeSpan duration) =>
        Math.Max(1L, (long)Math.Round(duration.TotalSeconds * Stopwatch.Frequency));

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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();

        Task? workerFinished;
        lock (_cyclicGate)
        {
            foreach (var job in _cyclicJobs)
            {
                job.Cancel();
            }

            _cyclicJobs.Clear();
            workerFinished = _cyclicWorkerFinished?.Task;
        }

        foreach (var id in _jobs.Keys)
        {
            Cancel(id);
        }

        _waitTimer.Wake();

        if (workerFinished is not null)
        {
            try
            {
                await workerFinished.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        _waitTimer.Dispose();
        _shutdown.Dispose();
    }
}
