using CANDesk.App;
using CANDesk.App.ViewModels;
using CANDesk.Core.MessageDb;
using CANDesk.Core.Scheduling;
using CANDesk.Hal;
using Xunit;

namespace CANDesk.Core.Tests;

public sealed class TransmitPanelViewModelTests
{
    private static DbcMessage CreateMessage(uint id, string name, int periodMs = 0, bool isExtended = false) =>
        new(id, name, 8, [new DbcSignal("Sig", 0, 8, ByteOrder.Intel, false)], isExtended)
        {
            PeriodMs = periodMs
        };

    [Fact]
    public void AddJobsFromMessages_AddsUniqueAndSkipsExistingDuplicates()
    {
        var vm = new TransmitPanelViewModel();
        vm.AddJobFromMessage(CreateMessage(0x100, "Existing", periodMs: 20));
        // Also verify case/prefix-insensitive hex matching on manually edited IDs.
        vm.Jobs.Add(new("101", "ManualNoPrefix", "0", "8", "00 00 00 00 00 00 00 00", false, false, false));

        var batch = new[]
        {
            CreateMessage(0x100, "Existing"),
            CreateMessage(0x101, "DuplicateOfManual"),
            CreateMessage(0x102, "NewOne", periodMs: 50),
            CreateMessage(0x102, "DuplicateInBatch", periodMs: 50),
            CreateMessage(0x100, "ExtendedSameId", periodMs: 100, isExtended: true)
        };

        var (added, skipped) = vm.AddJobsFromMessages(batch);

        Assert.Equal(2, added);
        Assert.Equal(3, skipped);
        Assert.Equal(4, vm.Jobs.Count);
        Assert.Contains(vm.Jobs, j => j.Name == "NewOne" && j.Period == "50");
        Assert.Contains(vm.Jobs, j => j.Name == "ExtendedSameId" && j.IsExtended);
        Assert.Empty(vm.LastSendError);
        Assert.Contains("Added 2", vm.StatusMessage);
        Assert.Contains("3 duplicate", vm.StatusMessage);
    }

    [Fact]
    public void AddJobsFromMessages_AllDuplicates_ReportsStatusAndAddsNone()
    {
        var vm = new TransmitPanelViewModel();
        vm.AddJobFromMessage(CreateMessage(0x200, "A"));

        var (added, skipped) = vm.AddJobsFromMessages([CreateMessage(0x200, "A")]);

        Assert.Equal(0, added);
        Assert.Equal(1, skipped);
        Assert.Single(vm.Jobs);
        Assert.Contains("already in Transmit", vm.StatusMessage);
    }

    [Fact]
    public void StartAllCyclic_StartsOnlyPositivePeriodsAndSkipsZeroOrBlank()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var jobZero = vm.AddJobFromMessage(CreateMessage(0x100, "ZeroPeriod", periodMs: 0));
        var jobBlank = vm.AddJobFromMessage(CreateMessage(0x101, "BlankPeriod", periodMs: 0));
        jobBlank.Period = "   ";
        var jobZeroMs = vm.AddJobFromMessage(CreateMessage(0x102, "ZeroMs", periodMs: 0));
        jobZeroMs.Period = "0 ms";
        var jobValid1 = vm.AddJobFromMessage(CreateMessage(0x200, "Cycle20", periodMs: 20));
        var jobValid2 = vm.AddJobFromMessage(CreateMessage(0x201, "Cycle50Ms", periodMs: 0));
        jobValid2.Period = "50 ms";

        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
        Assert.False(vm.StopAllCyclicCommand.CanExecute(null));

        vm.StartAllCyclicCommand.Execute(null);

        Assert.False(jobZero.IsEnabled);
        Assert.False(jobBlank.IsEnabled);
        Assert.False(jobZeroMs.IsEnabled);
        Assert.True(jobValid1.IsEnabled);
        Assert.True(jobValid2.IsEnabled);
        Assert.Equal(2, scheduler.ScheduledCyclic.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(20), scheduler.ScheduledCyclic[0].Period);
        Assert.Equal(TimeSpan.FromMilliseconds(50), scheduler.ScheduledCyclic[1].Period);
        Assert.Empty(vm.LastSendError);
        Assert.Contains("Started cyclic TX for 2 jobs", vm.StatusMessage);
        Assert.Contains("3 skipped", vm.StatusMessage);
        Assert.False(vm.StartAllCyclicCommand.CanExecute(null));
        Assert.True(vm.StopAllCyclicCommand.CanExecute(null));
    }

    [Fact]
    public void StartAllCyclic_LeavesAlreadyRunningJobsUntouched()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var job1 = vm.AddJobFromMessage(CreateMessage(0x100, "First", periodMs: 20));
        var job2 = vm.AddJobFromMessage(CreateMessage(0x101, "Second", periodMs: 100));

        vm.ToggleCyclicCommand.Execute(job1);
        Assert.Single(scheduler.ScheduledCyclic);
        var originalId = scheduler.ScheduledCyclic[0].JobId;

        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
        vm.StartAllCyclicCommand.Execute(null);

        Assert.Equal(2, scheduler.ScheduledCyclic.Count);
        Assert.DoesNotContain(originalId, scheduler.CancelledJobIds);
        Assert.True(job1.IsEnabled);
        Assert.True(job2.IsEnabled);
    }

    [Fact]
    public void StopAllCyclic_CancelsAllRunningJobsAndResetsEnabledState()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var job1 = vm.AddJobFromMessage(CreateMessage(0x100, "First", periodMs: 20));
        var job2 = vm.AddJobFromMessage(CreateMessage(0x101, "Second", periodMs: 100));
        var job3 = vm.AddJobFromMessage(CreateMessage(0x102, "NoPeriod", periodMs: 0));

        vm.StartAllCyclicCommand.Execute(null);
        vm.StopAllCyclicCommand.Execute(null);

        Assert.False(job1.IsEnabled);
        Assert.False(job2.IsEnabled);
        Assert.False(job3.IsEnabled);
        Assert.Equal(2, scheduler.CancelledJobIds.Count);
        Assert.Equal(1, scheduler.CancelAllCyclicCallCount);
        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
        Assert.False(vm.StopAllCyclicCommand.CanExecute(null));
        Assert.Contains("Stopped cyclic TX for 2 jobs", vm.StatusMessage);
    }

    [Fact]
    public void StartAllCyclic_CanExecuteReactsToPeriodEdits()
    {
        var vm = new TransmitPanelViewModel();
        var job = vm.AddJobFromMessage(CreateMessage(0x100, "Editable", periodMs: 0));

        Assert.False(vm.StartAllCyclicCommand.CanExecute(null));

        job.Period = "25";
        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));

        job.Period = "0";
        Assert.False(vm.StartAllCyclicCommand.CanExecute(null));
    }

    [Fact]
    public void StartAllCyclic_WithoutConnectedDevice_SetsErrorAndLeavesDisabled()
    {
        var vm = new TransmitPanelViewModel();
        var job = vm.AddJobFromMessage(CreateMessage(0x100, "Pending", periodMs: 50));

        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
        vm.StartAllCyclicCommand.Execute(null);

        Assert.False(job.IsEnabled);
        Assert.Contains("Connect a CAN device", vm.LastSendError);
        Assert.True(vm.HasLastSendError);
    }

    [Fact]
    public void StartAllCyclic_WithInvalidJob_StartsValidJobsAndReportsFailure()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var validJob = vm.AddJobFromMessage(CreateMessage(0x100, "Valid", periodMs: 20));
        var badPeriodJob = vm.AddJobFromMessage(CreateMessage(0x101, "BadPeriod", periodMs: 0));
        badPeriodJob.Period = "-10";
        var badHexJob = vm.AddJobFromMessage(CreateMessage(0x102, "BadPayload", periodMs: 20));
        badHexJob.Payload = "ZZ";

        vm.StartAllCyclicCommand.Execute(null);

        Assert.True(validJob.IsEnabled);
        Assert.False(badPeriodJob.IsEnabled);
        Assert.False(badHexJob.IsEnabled);
        Assert.Single(scheduler.ScheduledCyclic);
        Assert.Contains("0x101", vm.LastSendError);
        Assert.Contains("0x102", vm.LastSendError);
    }

    [Fact]
    public void SetSchedulerNull_ResetsRunningJobFlagsAndUpdatesBatchCommands()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var job = vm.AddJobFromMessage(CreateMessage(0x100, "Running", periodMs: 20));
        vm.StartAllCyclicCommand.Execute(null);
        Assert.True(job.IsEnabled);
        Assert.True(vm.StopAllCyclicCommand.CanExecute(null));

        vm.SetScheduler(null);

        Assert.False(job.IsEnabled);
        Assert.False(vm.StopAllCyclicCommand.CanExecute(null));
        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
    }

    [Fact]
    public void AddJobFromMessage_DefaultsSignalsCollapsed_AndExpandCollapseAllUpdatesAllSignalJobs()
    {
        var vm = new TransmitPanelViewModel();
        var job1 = vm.AddJobFromMessage(CreateMessage(0x100, "MsgA"));
        var job2 = vm.AddJobFromMessage(CreateMessage(0x101, "MsgB"));
        vm.AddJobCommand.Execute(null); // freeform job with 0 signals
        var freeform = vm.Jobs[^1];

        Assert.False(job1.IsSignalsExpanded);
        Assert.False(job2.IsSignalsExpanded);
        Assert.False(freeform.IsSignalsExpanded);
        Assert.True(vm.ExpandAllSignalsCommand.CanExecute(null));
        Assert.False(vm.CollapseAllSignalsCommand.CanExecute(null));

        vm.ExpandAllSignalsCommand.Execute(null);
        Assert.True(job1.IsSignalsExpanded);
        Assert.True(job2.IsSignalsExpanded);
        Assert.False(freeform.IsSignalsExpanded);
        Assert.False(vm.ExpandAllSignalsCommand.CanExecute(null));
        Assert.True(vm.CollapseAllSignalsCommand.CanExecute(null));

        job1.IsSignalsExpanded = false;
        Assert.True(vm.ExpandAllSignalsCommand.CanExecute(null));
        Assert.True(vm.CollapseAllSignalsCommand.CanExecute(null));

        vm.CollapseAllSignalsCommand.Execute(null);
        Assert.False(job1.IsSignalsExpanded);
        Assert.False(job2.IsSignalsExpanded);
        Assert.True(vm.ExpandAllSignalsCommand.CanExecute(null));
        Assert.False(vm.CollapseAllSignalsCommand.CanExecute(null));
    }

    [Fact]
    public void StartAllCyclic_StaggersMultipleJobsSoTheyDoNotBurstSimultaneously()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        vm.AddJobFromMessage(CreateMessage(0x100, "A", periodMs: 120));
        vm.AddJobFromMessage(CreateMessage(0x101, "B", periodMs: 120));
        vm.AddJobFromMessage(CreateMessage(0x102, "C", periodMs: 120));

        vm.StartAllCyclicCommand.Execute(null);

        Assert.Equal(3, scheduler.ScheduledCyclic.Count);
        Assert.Equal(TimeSpan.Zero, scheduler.ScheduledCyclic[0].InitialDelay);
        Assert.True(scheduler.ScheduledCyclic[1].InitialDelay > TimeSpan.Zero);
        Assert.True(scheduler.ScheduledCyclic[2].InitialDelay > scheduler.ScheduledCyclic[1].InitialDelay);
    }

    [Fact]
    public void HandleExternalCyclicAbort_ClearsRunningJobsUpdatesCommandsAndSurfacesReason()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        var job1 = vm.AddJobFromMessage(CreateMessage(0x532, "BMS_532", periodMs: 120));
        var job2 = vm.AddJobFromMessage(CreateMessage(0x533, "BMS_533", periodMs: 120));
        vm.StartAllCyclicCommand.Execute(null);
        Assert.True(job1.IsEnabled);
        Assert.True(job2.IsEnabled);
        Assert.True(vm.StopAllCyclicCommand.CanExecute(null));

        const string reason = "CAN bus error storm on 0x532 (no ACK).";
        vm.HandleExternalCyclicAbort(reason);

        Assert.False(job1.IsEnabled);
        Assert.False(job2.IsEnabled);
        Assert.False(vm.StopAllCyclicCommand.CanExecute(null));
        Assert.True(vm.StartAllCyclicCommand.CanExecute(null));
        Assert.Equal(reason, vm.LastSendError);
        Assert.Empty(vm.StatusMessage);
        Assert.True(vm.HasLastSendError);
    }

    [Fact]
    public void ClearJobs_StopsActiveCyclicAndTriggeredJobsAndEmptiesList()
    {
        var scheduler = new RecordingTxScheduler();
        var vm = new TransmitPanelViewModel();
        vm.SetScheduler(scheduler);

        Assert.False(vm.ClearJobsCommand.CanExecute(null));

        var job1 = vm.AddJobFromMessage(CreateMessage(0x532, "BMS_532", periodMs: 120));
        var job2 = vm.AddJobFromMessage(CreateMessage(0x533, "BMS_533", periodMs: 120));
        Assert.True(vm.ClearJobsCommand.CanExecute(null));

        vm.StartAllCyclicCommand.Execute(null);
        vm.ToggleTriggeredCommand.Execute(job2);
        Assert.True(job1.IsEnabled);
        Assert.True(job2.IsEnabled);
        Assert.True(job2.IsTriggered);

        vm.ClearJobsCommand.Execute(null);

        Assert.Empty(vm.Jobs);
        Assert.False(job1.IsEnabled);
        Assert.False(job2.IsEnabled);
        Assert.False(job2.IsTriggered);
        Assert.Equal(3, scheduler.CancelledJobIds.Count); // 2 cyclic + 1 triggered
        Assert.Equal(1, scheduler.CancelAllCyclicCallCount);
        Assert.False(vm.ClearJobsCommand.CanExecute(null));
        Assert.False(vm.StartAllCyclicCommand.CanExecute(null));
        Assert.False(vm.StopAllCyclicCommand.CanExecute(null));
        Assert.Contains("Cleared 2 TX messages", vm.StatusMessage);
        Assert.Empty(vm.LastSendError);
    }

    private sealed class RecordingTxScheduler : ITxScheduler
    {
        public List<(Guid JobId, CanFrame Frame, TimeSpan Period, TimeSpan InitialDelay)> ScheduledCyclic { get; } = [];
        public List<Guid> CancelledJobIds { get; } = [];
        public int CancelAllCyclicCallCount { get; private set; }
        public int FlushCallCount { get; private set; }

        public event EventHandler<TxSchedulerErrorEventArgs>? ErrorOccurred { add { } remove { } }
        public event EventHandler<CanFrame>? FrameSent { add { } remove { } }

        public Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, PreSendModifier? preSendModifier = null)
            => ScheduleCyclic(templateFrame, period, TimeSpan.Zero, preSendModifier);

        public Guid ScheduleCyclic(CanFrame templateFrame, TimeSpan period, TimeSpan initialDelay, PreSendModifier? preSendModifier = null)
        {
            var id = Guid.NewGuid();
            ScheduledCyclic.Add((id, templateFrame, period, initialDelay));
            return id;
        }

        public Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, PreSendModifier? preSendModifier = null)
            => Guid.NewGuid();

        public Guid ScheduleTriggered(CanFrame templateFrame, ITriggerCondition trigger, TimeSpan responseDelay, int? repeatCount = null, PreSendModifier? preSendModifier = null)
            => Guid.NewGuid();

        public ValueTask SendOnceAsync(CanFrame frame, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public void NotifyReceived(in CanFrame frame) { }
        public void Cancel(Guid jobId) => CancelledJobIds.Add(jobId);
        public void CancelAllCyclic() => CancelAllCyclicCallCount++;
        public void FlushHardwareTxQueue() => FlushCallCount++;
        public void UpdatePayload(Guid jobId, ReadOnlySpan<byte> newData) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
