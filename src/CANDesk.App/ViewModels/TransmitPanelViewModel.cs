using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using CANDesk.Core.MessageDb;
using CANDesk.Core.Scheduling;
using CANDesk.Hal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CANDesk.App.ViewModels;

public enum PeriodParseResult
{
    Unset,
    Valid,
    Invalid
}

public sealed partial class TransmitPanelViewModel : ObservableObject
{
    private const uint StandardIdMax = 0x7FF;
    private const uint ExtendedIdMax = 0x1FFF_FFFF;

    private Func<CanFrame, Task>? _sendFrameAsync;
    private ITxScheduler? _scheduler;
    private readonly Dictionary<TxJobRow, Guid> _cyclicJobIds = [];
    private readonly Dictionary<TxJobRow, Guid> _triggeredJobIds = [];
    private readonly HashSet<TxJobRow> _trackedJobs = [];
    private Func<IReadOnlyList<string>>? _nodeNamesProvider;
    private Func<string, IReadOnlyList<DbcMessage>>? _nodeMessagesProvider;

    public ObservableCollection<TxJobRow> Jobs { get; } = [];
    public ObservableCollection<string> EmulatedNodes { get; } = [];

    [ObservableProperty]
    private string? _selectedEmulatedNode;

    [ObservableProperty]
    private string _lastSendError = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _useCanFd;

    public bool HasLastSendError => !string.IsNullOrEmpty(LastSendError);

    public string DisplayStatusText => HasLastSendError ? LastSendError : StatusMessage;

    partial void OnLastSendErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasLastSendError));
        OnPropertyChanged(nameof(DisplayStatusText));
    }

    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(DisplayStatusText));

    public TransmitPanelViewModel()
    {
        Jobs.CollectionChanged += OnJobsCollectionChanged;
    }

    private void OnJobsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tracked in _trackedJobs)
            {
                tracked.PropertyChanged -= OnJobPropertyChanged;
            }
            _trackedJobs.Clear();

            foreach (var jobId in _cyclicJobIds.Values) _scheduler?.Cancel(jobId);
            foreach (var jobId in _triggeredJobIds.Values) _scheduler?.Cancel(jobId);
            _cyclicJobIds.Clear();
            _triggeredJobIds.Clear();

            foreach (var job in Jobs)
            {
                if (_trackedJobs.Add(job))
                {
                    job.PropertyChanged += OnJobPropertyChanged;
                }
            }
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (TxJobRow job in e.OldItems)
                {
                    if (_trackedJobs.Remove(job))
                    {
                        job.PropertyChanged -= OnJobPropertyChanged;
                    }
                }
            }

            if (e.NewItems is not null)
            {
                foreach (TxJobRow job in e.NewItems)
                {
                    if (_trackedJobs.Add(job))
                    {
                        job.PropertyChanged += OnJobPropertyChanged;
                    }
                }
            }
        }

        RefreshCyclicBatchCommandState();
        RefreshSignalExpandCommandState();
        RefreshClearCommandState();
    }

    /// <summary>Pushes a Raw-Hex or signal-value edit into the running cyclic job so it actually
    /// changes what's on the bus, instead of only updating the grid. <see cref="TxJobRow.Payload"/>
    /// is the single point both edit paths (typing hex directly, or <see cref="TxSignalEditRow"/>
    /// re-encoding a physical value) funnel through, so one subscription covers both.</summary>
    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TxJobRow job)
        {
            return;
        }

        if (e.PropertyName is nameof(TxJobRow.Period) or nameof(TxJobRow.IsEnabled))
        {
            RefreshCyclicBatchCommandState();
            return;
        }

        if (e.PropertyName == nameof(TxJobRow.IsSignalsExpanded))
        {
            RefreshSignalExpandCommandState();
            return;
        }

        if (e.PropertyName != nameof(TxJobRow.Payload))
        {
            return;
        }

        if (!_cyclicJobIds.ContainsKey(job) && !_triggeredJobIds.ContainsKey(job))
        {
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(job.Payload.Replace(" ", string.Empty, StringComparison.Ordinal));
        }
        catch (FormatException)
        {
            return; // mid-edit invalid hex (odd digit count, stray character); next valid edit pushes through
        }

        try
        {
            if (_cyclicJobIds.TryGetValue(job, out var cyclicJobId))
            {
                _scheduler?.UpdatePayload(cyclicJobId, bytes);
            }

            if (_triggeredJobIds.TryGetValue(job, out var triggeredJobId))
            {
                _scheduler?.UpdatePayload(triggeredJobId, bytes);
            }
        }
        catch (KeyNotFoundException)
        {
            // The job was cancelled concurrently (e.g. Stop clicked right as this fired); nothing to update.
        }
    }

    [RelayCommand]
    private void AddJob() => Jobs.Add(new("0x000", "New TX Job", "0", "8", "00 00 00 00 00 00 00 00", false, false, false));

    /// <summary>Stops every active cyclic and triggered job, flushes the hardware TX queue if
    /// cyclic traffic was running, and removes all entries from <see cref="Jobs"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanClearJobs))]
    public void ClearJobs()
    {
        if (Jobs.Count == 0)
        {
            return;
        }

        var clearedCount = Jobs.Count;
        var hadActiveCyclic = _cyclicJobIds.Count > 0;
        foreach (var (job, jobId) in _cyclicJobIds.ToArray())
        {
            _scheduler?.Cancel(jobId);
            job.IsEnabled = false;
        }

        foreach (var (job, jobId) in _triggeredJobIds.ToArray())
        {
            _scheduler?.Cancel(jobId);
            job.IsTriggered = false;
        }

        _cyclicJobIds.Clear();
        _triggeredJobIds.Clear();
        if (hadActiveCyclic)
        {
            _scheduler?.CancelAllCyclic();
        }

        Jobs.Clear();
        LastSendError = string.Empty;
        StatusMessage = $"Cleared {clearedCount} TX {(clearedCount == 1 ? "message" : "messages")}.";
        BusDiagnosticsLog.Write("TxPanel", $"ClearJobs cleared={clearedCount} hadActiveCyclic={hadActiveCyclic}");
        RefreshCyclicBatchCommandState();
        RefreshSignalExpandCommandState();
        RefreshClearCommandState();
    }

    private bool CanClearJobs() => Jobs.Count > 0;

    [RelayCommand]
    private void RemoveJob(TxJobRow? job)
    {
        if (job is null) return;

        if (_cyclicJobIds.Remove(job, out var cyclicJobId)) _scheduler?.Cancel(cyclicJobId);
        if (_triggeredJobIds.Remove(job, out var triggeredJobId)) _scheduler?.Cancel(triggeredJobId);
        job.IsEnabled = false;
        job.IsTriggered = false;
        Jobs.Remove(job);
    }

    public void SetNodeEmulationProviders(
        Func<IReadOnlyList<string>> nodeNamesProvider,
        Func<string, IReadOnlyList<DbcMessage>> nodeMessagesProvider)
    {
        _nodeNamesProvider = nodeNamesProvider;
        _nodeMessagesProvider = nodeMessagesProvider;
        RefreshEmulatedNodes();
    }

    public void RefreshEmulatedNodes()
    {
        var previousSelection = SelectedEmulatedNode;
        EmulatedNodes.Clear();
        if (_nodeNamesProvider is not null)
        {
            foreach (var name in _nodeNamesProvider())
            {
                EmulatedNodes.Add(name);
            }
        }
        SelectedEmulatedNode = previousSelection is not null && EmulatedNodes.Contains(previousSelection)
            ? previousSelection
            : EmulatedNodes.FirstOrDefault();
        AddEmulatedNodeJobsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanAddEmulatedNodeJobs))]
    private void AddEmulatedNodeJobs()
    {
        if (SelectedEmulatedNode is null || _nodeMessagesProvider is null)
        {
            return;
        }

        AddJobsFromMessages(_nodeMessagesProvider(SelectedEmulatedNode));
    }

    private bool CanAddEmulatedNodeJobs() => SelectedEmulatedNode is not null && _nodeMessagesProvider is not null;

    partial void OnSelectedEmulatedNodeChanged(string? value) => AddEmulatedNodeJobsCommand.NotifyCanExecuteChanged();

    /// <summary>Creates a TX job from a DBC message with one editable field per signal, so
    /// payload bytes can be set by physical value instead of typing raw hex.</summary>
    public TxJobRow AddJobFromMessage(DbcMessage message)
    {
        var zeroPayload = string.Join(' ', Enumerable.Repeat("00", message.Dlc));
        var job = new TxJobRow($"0x{message.CanId:X3}", message.Name, message.PeriodMs.ToString(), message.Dlc.ToString(), zeroPayload, false, false, false, message.IsExtended)
        {
            Message = message
        };
        foreach (var signal in message.Signals)
        {
            job.Signals.Add(new TxSignalEditRow(job, signal, signal.Offset));
        }
        Jobs.Add(job);
        BusDiagnosticsLog.Write("TxPanel", $"AddJobFromMessage id={job.Id} name={job.Name} period={job.Period} dlc={job.Dlc} ext={job.IsExtended} totalJobs={Jobs.Count}");
        return job;
    }

    /// <summary>Batch-registers DBC messages as TX jobs, skipping any message whose CAN ID and
    /// frame type (standard/extended) is already present in <see cref="Jobs"/>.</summary>
    public (int AddedCount, int SkippedCount) AddJobsFromMessages(IEnumerable<DbcMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var existingKeys = new HashSet<(uint CanId, bool IsExtended)>();
        foreach (var existing in Jobs)
        {
            if (TryParseCanId(existing.Id, out var existingId))
            {
                var isExtended = existing.IsExtended || existingId > StandardIdMax;
                existingKeys.Add((existingId, isExtended));
            }
        }

        var addedCount = 0;
        var skippedCount = 0;
        foreach (var message in messages)
        {
            var isExtended = message.IsExtended || message.CanId > StandardIdMax;
            if (!existingKeys.Add((message.CanId, isExtended)))
            {
                skippedCount++;
                continue;
            }

            AddJobFromMessage(message);
            addedCount++;
        }

        LastSendError = string.Empty;
        StatusMessage = (addedCount, skippedCount) switch
        {
            (0, 0) => string.Empty,
            (0, > 0) => $"All {skippedCount} selected {(skippedCount == 1 ? "message is" : "messages are")} already in Transmit.",
            (> 0, 0) => $"Added {addedCount} TX {(addedCount == 1 ? "message" : "messages")}.",
            _ => $"Added {addedCount} TX {(addedCount == 1 ? "message" : "messages")} ({skippedCount} duplicate {(skippedCount == 1 ? "ID" : "IDs")} skipped)."
        };

        BusDiagnosticsLog.Write("TxPanel", $"AddJobsFromMessages added={addedCount} skipped={skippedCount} totalJobs={Jobs.Count}");
        return (addedCount, skippedCount);
    }

    public void SetSendHandler(Func<CanFrame, Task>? sendFrameAsync) => _sendFrameAsync = sendFrameAsync;

    public void SetScheduler(ITxScheduler? scheduler, bool useCanFd = false)
    {
        foreach (var jobId in _cyclicJobIds.Values)
        {
            _scheduler?.Cancel(jobId);
        }
        foreach (var jobId in _triggeredJobIds.Values)
        {
            _scheduler?.Cancel(jobId);
        }
        foreach (var job in _cyclicJobIds.Keys)
        {
            job.IsEnabled = false;
        }
        foreach (var job in _triggeredJobIds.Keys)
        {
            job.IsTriggered = false;
        }
        _cyclicJobIds.Clear();
        _triggeredJobIds.Clear();
        _scheduler = scheduler;
        UseCanFd = useCanFd;
        RefreshCyclicBatchCommandState();
        RefreshSignalExpandCommandState();
        RefreshClearCommandState();
    }

    [RelayCommand]
    private async Task SendNowAsync(TxJobRow? job)
    {
        if (job is null)
        {
            return;
        }

        if (_sendFrameAsync is null)
        {
            StatusMessage = string.Empty;
            LastSendError = "Connect a CAN device before sending.";
            return;
        }

        try
        {
            await _sendFrameAsync(CreateFrame(job));
            LastSendError = string.Empty;
        }
        catch (Exception exception)
        {
            StatusMessage = string.Empty;
            LastSendError = exception.Message;
        }
    }

    [RelayCommand]
    private void ToggleCyclic(TxJobRow? job)
    {
        if (job is null) return;
        if (_cyclicJobIds.Remove(job, out var jobId))
        {
            _scheduler?.Cancel(jobId);
            if (_cyclicJobIds.Count == 0)
            {
                _scheduler?.FlushHardwareTxQueue();
            }
            job.IsEnabled = false;
            LastSendError = string.Empty;
            StatusMessage = string.Empty;
            RefreshCyclicBatchCommandState();
            return;
        }
        if (_scheduler is null)
        {
            StatusMessage = string.Empty;
            LastSendError = "Connect a CAN device before scheduling cyclic transmission.";
            return;
        }
        try
        {
            if (TryParsePeriod(job.Period, out var milliseconds) != PeriodParseResult.Valid)
                throw new InvalidOperationException("A cyclic TX job requires a positive period in milliseconds.");
            var modifier = E2EProfile1.CreateModifier(job.AutoCounter, job.E2eCrc);
            var scheduledId = _scheduler.ScheduleCyclic(CreateFrame(job), TimeSpan.FromMilliseconds(milliseconds), modifier);
            _cyclicJobIds.Add(job, scheduledId);
            BusDiagnosticsLog.Write("TxPanel", $"ToggleCyclic START id={job.Id} periodMs={milliseconds} ext={job.IsExtended} jobId={scheduledId:N}");
            job.IsEnabled = true;
            LastSendError = string.Empty;
            StatusMessage = string.Empty;
            RefreshCyclicBatchCommandState();
        }
        catch (Exception exception)
        {
            StatusMessage = string.Empty;
            LastSendError = exception.Message;
        }
    }

    /// <summary>Starts cyclic transmission for all non-running TX jobs that have a valid positive
    /// period. Jobs with 0 or blank period are automatically skipped; already-running cyclic jobs
    /// continue uninterrupted. Multiple jobs started together are phase-staggered across a small
    /// offset window so they do not burst into the hardware TX queue at the exact same instant.</summary>
    [RelayCommand(CanExecute = nameof(CanStartAllCyclic))]
    private void StartAllCyclic()
    {
        if (_scheduler is null)
        {
            StatusMessage = string.Empty;
            LastSendError = "Connect a CAN device before scheduling cyclic transmission.";
            return;
        }

        var candidates = new List<(TxJobRow Job, double PeriodMs)>();
        var skippedUnsetCount = 0;
        var failedIds = new List<string>();
        string? firstFailureReason = null;

        foreach (var job in Jobs)
        {
            if (_cyclicJobIds.ContainsKey(job))
            {
                continue;
            }

            var periodResult = TryParsePeriod(job.Period, out var milliseconds);
            if (periodResult == PeriodParseResult.Unset)
            {
                skippedUnsetCount++;
                continue;
            }

            if (periodResult == PeriodParseResult.Invalid)
            {
                failedIds.Add(job.Id);
                firstFailureReason ??= "Invalid cycle period.";
                continue;
            }

            candidates.Add((job, milliseconds));
        }

        var staggerStepMs = candidates.Count > 1
            ? Math.Min(5.0, candidates.Min(entry => entry.PeriodMs) / candidates.Count)
            : 0.0;

        var startedCount = 0;
        for (var index = 0; index < candidates.Count; index++)
        {
            var (job, milliseconds) = candidates[index];
            try
            {
                var modifier = E2EProfile1.CreateModifier(job.AutoCounter, job.E2eCrc);
                var initialDelay = staggerStepMs > 0
                    ? TimeSpan.FromMilliseconds(index * staggerStepMs)
                    : TimeSpan.Zero;
                var scheduledId = _scheduler.ScheduleCyclic(
                    CreateFrame(job),
                    TimeSpan.FromMilliseconds(milliseconds),
                    initialDelay,
                    modifier);
                _cyclicJobIds.Add(job, scheduledId);
                BusDiagnosticsLog.Write("TxPanel", $"StartAllCyclic[{index}] id={job.Id} periodMs={milliseconds} delayMs={initialDelay.TotalMilliseconds:F2} ext={job.IsExtended} jobId={scheduledId:N}");
                job.IsEnabled = true;
                startedCount++;
            }
            catch (Exception exception)
            {
                failedIds.Add(job.Id);
                firstFailureReason ??= exception.Message;
            }
        }

        RefreshCyclicBatchCommandState();

        if (failedIds.Count > 0)
        {
            StatusMessage = string.Empty;
            LastSendError = startedCount > 0
                ? $"Started {startedCount} cyclic {(startedCount == 1 ? "job" : "jobs")}, but {failedIds.Count} failed ({string.Join(", ", failedIds)}): {firstFailureReason}"
                : $"Failed to start cyclic TX ({string.Join(", ", failedIds)}): {firstFailureReason}";
            return;
        }

        LastSendError = string.Empty;
        StatusMessage = (startedCount, skippedUnsetCount) switch
        {
            (0, > 0) => $"No cyclic jobs started ({skippedUnsetCount} skipped: no period set).",
            (> 0, 0) => $"Started cyclic TX for {startedCount} {(startedCount == 1 ? "job" : "jobs")}.",
            (> 0, > 0) => $"Started cyclic TX for {startedCount} {(startedCount == 1 ? "job" : "jobs")} ({skippedUnsetCount} skipped: no period set).",
            _ => string.Empty
        };
    }

    private bool CanStartAllCyclic() =>
        Jobs.Any(job => !_cyclicJobIds.ContainsKey(job) && TryParsePeriod(job.Period, out _) == PeriodParseResult.Valid);

    /// <summary>Stops every currently running cyclic TX job and flushes the hardware TX queue.</summary>
    [RelayCommand(CanExecute = nameof(CanStopAllCyclic))]
    private void StopAllCyclic()
    {
        var stoppedCount = _cyclicJobIds.Count;
        foreach (var (job, jobId) in _cyclicJobIds.ToArray())
        {
            _scheduler?.Cancel(jobId);
            job.IsEnabled = false;
        }

        _cyclicJobIds.Clear();
        BusDiagnosticsLog.Write("TxPanel", $"StopAllCyclic stopped={stoppedCount}");
        _scheduler?.CancelAllCyclic();
        RefreshCyclicBatchCommandState();
        LastSendError = string.Empty;
        StatusMessage = stoppedCount > 0
            ? $"Stopped cyclic TX for {stoppedCount} {(stoppedCount == 1 ? "job" : "jobs")}."
            : string.Empty;
    }

    private bool CanStopAllCyclic() => _cyclicJobIds.Count > 0;

    /// <summary>Synchronizes UI state after cyclic TX was aborted externally (for example, when
    /// the CAN device detected a sustained No-ACK / hardware retransmission error storm and
    /// cancelled all cyclic jobs immediately on the background path).</summary>
    public void HandleExternalCyclicAbort(string reason)
    {
        var stoppedCount = _cyclicJobIds.Count;
        foreach (var job in _cyclicJobIds.Keys.ToArray())
        {
            job.IsEnabled = false;
        }

        _cyclicJobIds.Clear();
        RefreshCyclicBatchCommandState();
        StatusMessage = string.Empty;
        LastSendError = reason;
        BusDiagnosticsLog.Write("TxPanel", $"ExternalCyclicAbort stopped={stoppedCount} reason={reason}");
    }

    [RelayCommand(CanExecute = nameof(CanExpandAllSignals))]
    private void ExpandAllSignals()
    {
        foreach (var job in Jobs)
        {
            if (job.Signals.Count > 0)
            {
                job.IsSignalsExpanded = true;
            }
        }
        RefreshSignalExpandCommandState();
    }

    private bool CanExpandAllSignals() => Jobs.Any(job => job.Signals.Count > 0 && !job.IsSignalsExpanded);

    [RelayCommand(CanExecute = nameof(CanCollapseAllSignals))]
    private void CollapseAllSignals()
    {
        foreach (var job in Jobs)
        {
            if (job.Signals.Count > 0)
            {
                job.IsSignalsExpanded = false;
            }
        }
        RefreshSignalExpandCommandState();
    }

    private bool CanCollapseAllSignals() => Jobs.Any(job => job.Signals.Count > 0 && job.IsSignalsExpanded);

    private void RefreshCyclicBatchCommandState()
    {
        StartAllCyclicCommand.NotifyCanExecuteChanged();
        StopAllCyclicCommand.NotifyCanExecuteChanged();
    }

    private void RefreshSignalExpandCommandState()
    {
        ExpandAllSignalsCommand.NotifyCanExecuteChanged();
        CollapseAllSignalsCommand.NotifyCanExecuteChanged();
    }

    private void RefreshClearCommandState() => ClearJobsCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void ToggleTriggered(TxJobRow? job)
    {
        if (job is null) return;
        if (_triggeredJobIds.Remove(job, out var jobId))
        {
            _scheduler?.Cancel(jobId);
            job.IsTriggered = false;
            LastSendError = string.Empty;
            return;
        }
        if (_scheduler is null)
        {
            StatusMessage = string.Empty;
            LastSendError = "Connect a CAN device before scheduling triggered transmission.";
            return;
        }
        try
        {
            var triggerId = ParseCanId(job.TriggerId);
            var triggerMask = ParseCanId(job.TriggerMask);
            var pattern = ParsePayload(job.TriggerPayloadPattern);
            var delay = ParseDelay(job.ResponseDelayMs);
            var repeatCount = ParseRepeatCount(job.RepeatCountText);
            var modifier = E2EProfile1.CreateModifier(job.AutoCounter, job.E2eCrc);
            var rule = new TriggeredTxRule(triggerId, triggerMask, pattern, CreateFrame(job), delay, repeatCount);
            _triggeredJobIds.Add(job, _scheduler.ScheduleTriggered(rule.ResponseFrame, rule, rule.ResponseDelay, rule.RepeatCount, modifier));
            job.IsTriggered = true;
            LastSendError = string.Empty;
        }
        catch (Exception exception)
        {
            StatusMessage = string.Empty;
            LastSendError = exception.Message;
        }
    }

    internal static PeriodParseResult TryParsePeriod(string? text, out double milliseconds)
    {
        milliseconds = 0;
        var periodText = (text ?? string.Empty).Replace("ms", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        if (string.IsNullOrEmpty(periodText))
        {
            return PeriodParseResult.Unset;
        }

        if (!double.TryParse(periodText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.TryParse(periodText, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
        {
            return PeriodParseResult.Invalid;
        }

        if (!double.IsFinite(parsed) || parsed < 0)
        {
            return PeriodParseResult.Invalid;
        }

        if (parsed == 0)
        {
            return PeriodParseResult.Unset;
        }

        milliseconds = parsed;
        return PeriodParseResult.Valid;
    }

    private CanFrame CreateFrame(TxJobRow job)
    {
        var id = ParseCanId(job.Id);
        if (id > ExtendedIdMax)
        {
            throw new InvalidOperationException($"CAN ID 0x{id:X} exceeds the 29-bit extended ID range (max 0x{ExtendedIdMax:X}).");
        }

        // A standard (11-bit) frame can't carry an ID above 0x7FF, so an ID that large only ever
        // makes sense as extended — auto-promote rather than silently sending it as (invalid)
        // standard, and reflect the correction back into the "Ext" checkbox so the UI doesn't show
        // a stale unchecked state for a frame that actually went out extended.
        if (id > StandardIdMax && !job.IsExtended)
        {
            job.IsExtended = true;
        }

        var flags = job.IsExtended ? CanFrameFlags.Extended : CanFrameFlags.None;
        if (UseCanFd && job.IsFd)
        {
            flags |= CanFrameFlags.Fd;
            if (job.BitRateSwitch) flags |= CanFrameFlags.BitRateSwitch;
        }
        var payload = ParsePayload(job.Payload);
        if (!flags.HasFlag(CanFrameFlags.Fd) && payload.Length > 8)
            throw new InvalidOperationException("Payloads longer than 8 bytes require FD on a CAN FD connection.");
        return CanFrame.Create(id, payload, flags);
    }

    private static bool TryParseCanId(string? text, out uint canId)
    {
        canId = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var idText = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        return uint.TryParse(idText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out canId);
    }

    private static uint ParseCanId(string text)
    {
        var trimmed = text.Trim();
        var idText = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        return Convert.ToUInt32(idText, 16);
    }

    private static byte[] ParsePayload(string text)
    {
        var payloadText = text.Replace(" ", string.Empty, StringComparison.Ordinal);
        return string.IsNullOrWhiteSpace(payloadText) ? [] : Convert.FromHexString(payloadText);
    }

    private static TimeSpan ParseDelay(string text)
    {
        if (!double.TryParse(text.Replace("ms", string.Empty, StringComparison.OrdinalIgnoreCase).Trim(), out var milliseconds) || milliseconds < 0)
        {
            throw new InvalidOperationException("Response delay must be zero or a positive millisecond value.");
        }

        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static int? ParseRepeatCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!int.TryParse(text.Trim(), out var repeatCount) || repeatCount <= 0)
        {
            throw new InvalidOperationException("Repeat count must be blank or a positive integer.");
        }

        return repeatCount;
    }
}
