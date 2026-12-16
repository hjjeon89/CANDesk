using CANDesk.Core.Scheduling;
using CANDesk.Hal;
using Xunit;

namespace CANDesk.Core.Tests;

public sealed class TxSchedulerTests
{
    [Fact]
    public void TriggeredTxRule_MatchesIdMaskAndPayloadPrefix()
    {
        var rule = new TriggeredTxRule(
            triggerId: 0x7E0,
            triggerMask: 0x7FF,
            triggerPayloadPattern: [0x02, 0x10],
            responseFrame: CanFrame.Create(0x7E8, [0x50]),
            responseDelay: TimeSpan.FromMilliseconds(10));

        Assert.True(rule.IsSatisfied(CanFrame.Create(0x7E0, [0x02, 0x10, 0x01])));
        Assert.False(rule.IsSatisfied(CanFrame.Create(0x7E1, [0x02, 0x10, 0x01])));
        Assert.False(rule.IsSatisfied(CanFrame.Create(0x7E0, [0x02, 0x11, 0x01])));
    }

    [Fact]
    public async Task TriggeredJob_PublishesSendFailureInsteadOfSilentlyDroppingIt()
    {
        var device = new ThrowingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var failure = new TaskCompletionSource<TxSchedulerErrorEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.ErrorOccurred += (_, args) => failure.TrySetResult(args);
        var jobId = scheduler.ScheduleTriggered(CanFrame.Create(0x301, [0x00]), new AlwaysTrigger());

        scheduler.NotifyReceived(CanFrame.Create(0x100, [0x01]));

        var error = await failure.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(jobId, error.JobId);
        Assert.IsType<InvalidOperationException>(error.Exception);
    }

    [Fact]
    public async Task ScheduleTriggered_AppliesDelayAndRepeatLimit()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sentFrames = new List<CanFrame>();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, frame) =>
        {
            lock (sentFrames)
            {
                sentFrames.Add(frame);
                if (sentFrames.Count >= 2)
                {
                    sent.TrySetResult();
                }
            }
        };

        var started = DateTime.UtcNow;
        var rule = new TriggeredTxRule(0x7E0, 0x7FF, [0x22], CanFrame.Create(0x7E8, [0x62]), TimeSpan.FromMilliseconds(30), repeatCount: 2);
        scheduler.ScheduleTriggered(rule.ResponseFrame, rule, rule.ResponseDelay, rule.RepeatCount);

        scheduler.NotifyReceived(CanFrame.Create(0x7E0, [0x22, 0xF1, 0x90]));
        scheduler.NotifyReceived(CanFrame.Create(0x7E0, [0x22, 0xF1, 0x91]));
        scheduler.NotifyReceived(CanFrame.Create(0x7E0, [0x22, 0xF1, 0x92]));

        await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(80);

        lock (sentFrames)
        {
            Assert.Equal(2, sentFrames.Count);
            Assert.All(sentFrames, frame => Assert.Equal((uint)0x7E8, frame.Id));
            Assert.True(sentFrames[0].SystemTime - started >= TimeSpan.FromMilliseconds(20));
        }
    }

    [Fact]
    public async Task Cancel_StopsPendingDelayedTriggeredSend()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sentCount = 0;
        scheduler.FrameSent += (_, _) => Interlocked.Increment(ref sentCount);

        var rule = new TriggeredTxRule(0x7E0, 0x7FF, [], CanFrame.Create(0x7E8, [0x62]), TimeSpan.FromMilliseconds(100));
        var jobId = scheduler.ScheduleTriggered(rule.ResponseFrame, rule, rule.ResponseDelay, rule.RepeatCount);

        scheduler.NotifyReceived(CanFrame.Create(0x7E0, [0x01]));
        scheduler.Cancel(jobId);
        await Task.Delay(180);

        Assert.Equal(0, Volatile.Read(ref sentCount));
    }

    [Fact]
    public async Task ScheduleCyclic_RaisesFrameSent_OnEveryTick()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sentCount = 0;
        var sawThreeSends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, _) =>
        {
            if (Interlocked.Increment(ref sentCount) >= 3)
            {
                sawThreeSends.TrySetResult();
            }
        };

        var jobId = scheduler.ScheduleCyclic(CanFrame.Create(0x300, [0x00]), TimeSpan.FromMilliseconds(5));

        await sawThreeSends.Task.WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Cancel(jobId);
    }

    [Fact]
    public async Task ScheduleCyclic_StampsEachSentFrameWithTheActualSendTime()
    {
        // Regression test: SendJobAsync used to re-send the same stored template CanFrame on every
        // tick without touching its SystemTime, so consecutive FrameSent events all reported the
        // stale timestamp from whenever the job was scheduled. Monitor's CycleTimeMs, computed from
        // consecutive frames' SystemTime, then read as 0 (or negative once interleaved with a frame
        // that had a real, later timestamp) instead of the actual ~cyclic-period gap.
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sentTimes = new List<DateTime>();
        var sawThreeSends = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, frame) =>
        {
            lock (sentTimes)
            {
                sentTimes.Add(frame.SystemTime);
                if (sentTimes.Count >= 3)
                {
                    sawThreeSends.TrySetResult();
                }
            }
        };

        var jobId = scheduler.ScheduleCyclic(CanFrame.Create(0x300, [0x00]), TimeSpan.FromMilliseconds(20));

        await sawThreeSends.Task.WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Cancel(jobId);

        lock (sentTimes)
        {
            Assert.True(sentTimes[1] > sentTimes[0], "Second send's SystemTime should be later than the first's.");
            Assert.True(sentTimes[2] > sentTimes[1], "Third send's SystemTime should be later than the second's.");
        }
    }

    [Fact]
    public async Task UpdatePayload_ChangesSubsequentCyclicSends()
    {
        // Regression coverage for the gap ITxScheduler.UpdatePayload exists to close: editing a
        // running cyclic job's Raw Hex or a signal's physical value in the UI must actually reach
        // the wire, not just the grid. This tests the scheduler side of that path (App-layer wiring
        // from TxJobRow.PropertyChanged to this call isn't covered here, per the App layer's
        // existing "no automated tests" convention).
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sentPayloads = new List<byte[]>();
        var sawUpdatedPayload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, frame) =>
        {
            lock (sentPayloads)
            {
                var payload = frame.PayloadSpan.ToArray();
                sentPayloads.Add(payload);
                if (payload is [0xAA, 0xBB])
                {
                    sawUpdatedPayload.TrySetResult();
                }
            }
        };

        var jobId = scheduler.ScheduleCyclic(CanFrame.Create(0x300, [0x00, 0x00]), TimeSpan.FromMilliseconds(5));
        await Task.Delay(20); // let a couple of ticks go out with the original payload first
        scheduler.UpdatePayload(jobId, [0xAA, 0xBB]);

        await sawUpdatedPayload.Task.WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Cancel(jobId);

        lock (sentPayloads)
        {
            Assert.Contains(sentPayloads, p => p is [0x00, 0x00]);
        }
    }

    [Fact]
    public async Task SendOnceAsync_RaisesFrameSent_ForRateAndTraceObservers()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var sent = new TaskCompletionSource<CanFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, frame) => sent.TrySetResult(frame);
        var frame = CanFrame.Create(0x200, [0x01, 0x02]);

        await scheduler.SendOnceAsync(frame);

        var observed = await sent.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(frame.Id, observed.Id);
    }

    [Fact]
    public async Task ScheduleCyclic_SerializesConcurrentDeviceSendsAndPreservesFrameIds()
    {
        var device = new ConcurrencyCheckingCanDevice(sendDelayMs: 1);
        await using var scheduler = new TxScheduler(device);
        const int jobCount = 12;
        var ids = Enumerable.Range(0, jobCount).Select(i => (uint)(0x100 + i)).ToArray();
        var jobIds = new List<Guid>(jobCount);

        foreach (var id in ids)
        {
            jobIds.Add(scheduler.ScheduleCyclic(CanFrame.Create(id, [(byte)(id & 0xFF)]), TimeSpan.FromMilliseconds(25)));
        }

        await Task.Delay(140);
        foreach (var jobId in jobIds)
        {
            scheduler.Cancel(jobId);
        }

        Assert.Equal(1, device.MaxConcurrentSends);
        var sentById = device.SnapshotSentFrames().GroupBy(frame => frame.Id).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var id in ids)
        {
            Assert.True(sentById.TryGetValue(id, out var frames) && frames.Count >= 2, $"Expected multiple sends for 0x{id:X3}.");
            foreach (var frame in frames)
            {
                Assert.Equal((byte)(id & 0xFF), frame.PayloadSpan[0]);
            }
        }
    }

    [Fact]
    public async Task SendOnceAsync_RaisesFrameSendingBeforeDeviceSendAndFrameSentAfter()
    {
        var events = new List<string>();
        var device = new CallbackCanDevice(_ => events.Add("device.SendAsync"));
        await using var scheduler = new TxScheduler(device);
        scheduler.FrameSending += (_, _) => events.Add("FrameSending");
        scheduler.FrameSent += (_, _) => events.Add("FrameSent");

        await scheduler.SendOnceAsync(CanFrame.Create(0x210, [0x01]));

        Assert.Equal(["FrameSending", "device.SendAsync", "FrameSent"], events);
    }

    [Fact]
    public async Task ScheduleCyclic_WithInitialDelay_StaggersFirstSend()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var firstSend = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.FrameSent += (_, frame) => firstSend.TrySetResult(frame.SystemTime);

        var started = DateTime.UtcNow;
        var jobId = scheduler.ScheduleCyclic(
            CanFrame.Create(0x310, [0x00]),
            period: TimeSpan.FromMilliseconds(20),
            initialDelay: TimeSpan.FromMilliseconds(40));

        var sentAt = await firstSend.Task.WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Cancel(jobId);

        Assert.True(sentAt - started >= TimeSpan.FromMilliseconds(45),
            $"Expected initial delay + period before first send, got {(sentAt - started).TotalMilliseconds:F1}ms.");
    }

    [Fact]
    public async Task CancelAllCyclic_StopsAllCyclicJobsAndFlushesHardwareTxQueue()
    {
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new FlushTrackingCanDevice(() => flushed.TrySetResult());
        await using var scheduler = new TxScheduler(device);

        var cyclicCount = 0;
        var triggeredCount = 0;
        scheduler.FrameSent += (_, frame) =>
        {
            if (frame.Id == 0x7E8) Interlocked.Increment(ref triggeredCount);
            else Interlocked.Increment(ref cyclicCount);
        };

        scheduler.ScheduleCyclic(CanFrame.Create(0x100, [0x01]), TimeSpan.FromMilliseconds(5));
        scheduler.ScheduleCyclic(CanFrame.Create(0x101, [0x02]), TimeSpan.FromMilliseconds(5));
        scheduler.ScheduleTriggered(CanFrame.Create(0x7E8, [0x50]), new AlwaysTrigger());

        await Task.Delay(35);
        scheduler.CancelAllCyclic();
        await flushed.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var countAfterStop = Volatile.Read(ref cyclicCount);
        await Task.Delay(40);
        Assert.Equal(countAfterStop, Volatile.Read(ref cyclicCount));

        // Triggered job must remain active even after CancelAllCyclic.
        scheduler.NotifyReceived(CanFrame.Create(0x7E0, [0x01]));
        await Task.Delay(30);
        Assert.True(Volatile.Read(ref triggeredCount) >= 1);
    }

    [Fact]
    public async Task ScheduleCyclic_18StaggeredJobsAt120ms_MaintainsTightCycleTiming()
    {
        var device = new RecordingCanDevice();
        await using var scheduler = new TxScheduler(device);
        var timestampsById = new Dictionary<uint, List<DateTime>>();
        scheduler.FrameSent += (_, frame) =>
        {
            lock (timestampsById)
            {
                if (!timestampsById.TryGetValue(frame.Id, out var list))
                {
                    list = [];
                    timestampsById[frame.Id] = list;
                }

                list.Add(frame.SystemTime);
            }
        };

        const int jobCount = 18;
        for (var i = 0; i < jobCount; i++)
        {
            scheduler.ScheduleCyclic(
                CanFrame.Create((uint)(0x532 + i), [0, 0, 0, 0, 0, 0, 0, 0]),
                period: TimeSpan.FromMilliseconds(120),
                initialDelay: TimeSpan.FromMilliseconds(i * 5));
        }

        // Allow ~4 full 120ms cycles across all 18 staggered jobs.
        await Task.Delay(620);
        scheduler.CancelAllCyclic();

        var deltasMs = new List<double>();
        lock (timestampsById)
        {
            Assert.Equal(jobCount, timestampsById.Count);
            foreach (var (_, times) in timestampsById)
            {
                Assert.True(times.Count >= 3, $"Expected at least 3 sends per job, got {times.Count}.");
                for (var i = 1; i < times.Count; i++)
                {
                    deltasMs.Add((times[i] - times[i - 1]).TotalMilliseconds);
                }
            }
        }

        var meanMs = deltasMs.Average();
        var maxDeviationMs = deltasMs.Max(delta => Math.Abs(delta - 120.0));
        Assert.InRange(meanMs, 118.0, 122.0);
        Assert.True(maxDeviationMs < 8.0,
            $"Expected low jitter across 18 concurrent 120ms jobs, but observed max deviation {maxDeviationMs:F2}ms (mean {meanMs:F2}ms).");
    }

    private sealed class FlushTrackingCanDevice(Action onFlush) : ICanDevice
    {
        public string ChannelName => "FlushTest";
        public CanDeviceStatus Status => CanDeviceStatus.Open;
        public event EventHandler<CanErrorEventArgs>? ErrorOccurred { add { } remove { } }
        public event EventHandler<CanDeviceStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public Task OpenAsync(CanBusConfig config, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public Task FlushTransmitQueueAsync(CancellationToken cancellationToken = default)
        {
            onFlush();
            return Task.CompletedTask;
        }
        public async IAsyncEnumerable<CanFrame> ReadFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task ResetBusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ConcurrencyCheckingCanDevice(int sendDelayMs) : ICanDevice
    {
        private int _inFlight;
        private int _maxInFlight;
        private readonly List<CanFrame> _sent = [];

        public int MaxConcurrentSends => Volatile.Read(ref _maxInFlight);
        public CanFrame[] SnapshotSentFrames() { lock (_sent) return [.. _sent]; }
        public string ChannelName => "ConcurrencyTest";
        public CanDeviceStatus Status => CanDeviceStatus.Open;
        public event EventHandler<CanErrorEventArgs>? ErrorOccurred { add { } remove { } }
        public event EventHandler<CanDeviceStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public Task OpenAsync(CanBusConfig config, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _inFlight);
            UpdateMax(current);
            try
            {
                await Task.Delay(sendDelayMs, cancellationToken).ConfigureAwait(false);
                lock (_sent) _sent.Add(frame);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
        private void UpdateMax(int value)
        {
            int observed;
            while (value > (observed = Volatile.Read(ref _maxInFlight)))
            {
                if (Interlocked.CompareExchange(ref _maxInFlight, value, observed) == observed) break;
            }
        }
        public async IAsyncEnumerable<CanFrame> ReadFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task ResetBusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CallbackCanDevice(Action<CanFrame> onSend) : ICanDevice
    {
        public string ChannelName => "CallbackTest";
        public CanDeviceStatus Status => CanDeviceStatus.Open;
        public event EventHandler<CanErrorEventArgs>? ErrorOccurred { add { } remove { } }
        public event EventHandler<CanDeviceStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public Task OpenAsync(CanBusConfig config, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default)
        {
            onSend(frame);
            return ValueTask.CompletedTask;
        }
        public async IAsyncEnumerable<CanFrame> ReadFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task ResetBusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AlwaysTrigger : ITriggerCondition
    {
        public bool IsSatisfied(in CanFrame receivedFrame) => true;
    }

    private sealed class ThrowingCanDevice : ICanDevice
    {
        public string ChannelName => "Test";
        public CanDeviceStatus Status => CanDeviceStatus.Open;
        public event EventHandler<CanErrorEventArgs>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public event EventHandler<CanDeviceStatusChangedEventArgs>? StatusChanged
        {
            add { }
            remove { }
        }
        public Task OpenAsync(CanBusConfig config, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default) => ValueTask.FromException(new InvalidOperationException("Injected send failure."));
        public async IAsyncEnumerable<CanFrame> ReadFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task ResetBusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingCanDevice : ICanDevice
    {
        public string ChannelName => "Test";
        public CanDeviceStatus Status => CanDeviceStatus.Open;
        public event EventHandler<CanErrorEventArgs>? ErrorOccurred
        {
            add { }
            remove { }
        }

        public event EventHandler<CanDeviceStatusChangedEventArgs>? StatusChanged
        {
            add { }
            remove { }
        }
        public Task OpenAsync(CanBusConfig config, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask SendAsync(CanFrame frame, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<CanFrame> ReadFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task ResetBusAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
