using CANDesk.Hal;
using Xunit;

namespace CANDesk.Core.Tests;

public sealed class BusErrorStormTrackerTests
{
    [Fact]
    public void RecordError_RateLimitsEmittedFramesAndAbortsSustainedNoAckStorm()
    {
        var tracker = new BusErrorStormTracker();
        var start = new DateTime(2026, 12, 16, 5, 41, 18, DateTimeKind.Utc);
        var emittedCount = 0;
        var abortCount = 0;
        var firstAbortAtMs = -1.0;

        // Simulate 500 kbps No-ACK hardware auto-retransmission (~0.276 ms / frame for 1.5 s).
        for (var i = 0; i < 5400; i++)
        {
            var elapsedMs = i * 0.276;
            var observation = tracker.RecordError(start.AddMilliseconds(elapsedMs));
            if (observation.ShouldEmitErrorFrame)
            {
                emittedCount++;
            }

            if (observation.ShouldAbortTx)
            {
                abortCount++;
                if (firstAbortAtMs < 0)
                {
                    firstAbortAtMs = elapsedMs;
                }
            }
        }

        // Emitted error frames stay capped at ~1/sec (2 over 1.5s) instead of flooding 3,600+/sec.
        Assert.Equal(2, emittedCount);
        // Storm is detected right around the 250ms minimum window and does not spam duplicates inside cooldown.
        Assert.InRange(firstAbortAtMs, 249.0, 260.0);
        Assert.InRange(abortCount, 1, 2);
    }

    [Fact]
    public void RecordHealthyTraffic_ClearsStreakAndPreventsFalseStormAbort()
    {
        var tracker = new BusErrorStormTracker();
        var now = new DateTime(2026, 12, 16, 5, 41, 18, DateTimeKind.Utc);

        for (var round = 0; round < 20; round++)
        {
            // Short burst of 10 errors followed by healthy RX / TX_COMPLETED ACK.
            for (var i = 0; i < 10; i++)
            {
                now = now.AddMilliseconds(1);
                var obs = tracker.RecordError(now);
                Assert.False(obs.ShouldAbortTx);
            }

            now = now.AddMilliseconds(1);
            tracker.RecordHealthyTraffic();
        }
    }

    [Fact]
    public void RecordError_SporadicLowRateErrorsDoNotTriggerStormAbort()
    {
        var tracker = new BusErrorStormTracker();
        var now = new DateTime(2026, 12, 16, 5, 41, 18, DateTimeKind.Utc);

        // 100 sporadic errors spaced 200ms apart (> maxGapBetweenErrors = 100ms).
        for (var i = 0; i < 100; i++)
        {
            now = now.AddMilliseconds(200);
            var obs = tracker.RecordError(now);
            Assert.False(obs.ShouldAbortTx);
        }
    }

    [Fact]
    public void Reset_AllowsFreshErrorFrameEmissionAfterRecovery()
    {
        var tracker = new BusErrorStormTracker();
        var now = new DateTime(2026, 12, 16, 5, 41, 18, DateTimeKind.Utc);

        Assert.True(tracker.RecordError(now).ShouldEmitErrorFrame);
        Assert.False(tracker.RecordError(now.AddMilliseconds(10)).ShouldEmitErrorFrame);

        tracker.Reset();

        Assert.True(tracker.RecordError(now.AddMilliseconds(20)).ShouldEmitErrorFrame);
    }
}
