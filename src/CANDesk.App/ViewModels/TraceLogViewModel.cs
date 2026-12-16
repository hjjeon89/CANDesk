using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Media;
using CANDesk.Core.Dispatch;
using CANDesk.Core.Logging;
using CANDesk.Core.MessageDb;
using CANDesk.Hal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CANDesk.App.ViewModels;

/// <summary>Recording state for the trace log, independent of the global connection-level capture toggle.</summary>
public enum TraceCaptureStatus { Running, Paused, Stopped }

/// <summary>Append-only trace state, filters, and selected-frame inspection data.</summary>
public sealed partial class TraceLogViewModel : ObservableObject
{
    private long _sequence;
    private IMessageDatabase? _database;
    private SignalDecoder? _decoder;

    public TraceFrameCollection Frames { get; } = [];
    public ICollectionView FramesView { get; }

    [ObservableProperty] private bool _showRx = true;
    [ObservableProperty] private bool _showTx = true;
    [ObservableProperty] private bool _errorsOnly;
    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private TraceFrameRow _selectedFrame = TraceFrameRow.Empty;
    // Trace grows fast under real traffic; auto-scroll defaults on so the newest frame stays visible
    // without the user having to keep dragging the scrollbar down.
    [ObservableProperty] private bool _isAutoScroll = true;
    // Trace recording starts off; the user opts in via Start rather than logging by default.
    [ObservableProperty] private TraceCaptureStatus _captureStatus = TraceCaptureStatus.Stopped;

    public bool CanStart => CaptureStatus != TraceCaptureStatus.Running;
    public bool CanPause => CaptureStatus == TraceCaptureStatus.Running;
    public bool CanStop => CaptureStatus != TraceCaptureStatus.Stopped;

    public string CaptureStatusText => CaptureStatus switch
    {
        TraceCaptureStatus.Running => "● Recording",
        TraceCaptureStatus.Paused => "❚❚ Paused",
        _ => "■ Stopped"
    };

    public Brush CaptureStatusBrush => CaptureStatus switch
    {
        TraceCaptureStatus.Running => Brushes.SeaGreen,
        TraceCaptureStatus.Paused => Brushes.DarkOrange,
        _ => Brushes.SlateGray
    };

    public TraceLogViewModel()
    {
        FramesView = CollectionViewSource.GetDefaultView(Frames);
        FramesView.Filter = Matches;
    }

    // Resuming from Paused keeps what's already recorded; starting fresh from Stopped clears it
    // first — Stop ends a session, Pause just suspends it mid-session.
    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (CaptureStatus == TraceCaptureStatus.Stopped)
        {
            Clear();
        }

        CaptureStatus = TraceCaptureStatus.Running;
    }

    [RelayCommand(CanExecute = nameof(CanPause))]
    private void Pause() => CaptureStatus = TraceCaptureStatus.Paused;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => CaptureStatus = TraceCaptureStatus.Stopped;

    partial void OnCaptureStatusChanged(TraceCaptureStatus value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CaptureStatusText));
        OnPropertyChanged(nameof(CaptureStatusBrush));
        StartCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Sets the message database used to decode the Summary column on demand as frames
    /// arrive. Pass null to fall back to raw-frame summaries (e.g. before a DBC is loaded).</summary>
    public void SetDatabase(IMessageDatabase? database)
    {
        _database = database;
        _decoder = database is not null ? new SignalDecoder(database) : null;
    }

    private const int MaxFrames = 10_000;
    private const int TrimTarget = 9_000;
    private const int MaxRowsPerBatch = 1_000;

    public void ProcessFrames(IReadOnlyList<CanFrame> frames)
    {
        if (CaptureStatus != TraceCaptureStatus.Running || frames.Count == 0)
        {
            return;
        }

        AppendBatch(frames, fixedDirection: null);
    }

    public void ProcessTransmittedFrames(IReadOnlyList<CanFrame> frames)
    {
        if (CaptureStatus != TraceCaptureStatus.Running || frames.Count == 0)
        {
            return;
        }

        AppendBatch(frames, fixedDirection: "TX");
    }

    public void ProcessTransmittedFrame(in CanFrame frame)
    {
        if (CaptureStatus != TraceCaptureStatus.Running)
        {
            return;
        }

        var row = CreateRow(Interlocked.Increment(ref _sequence), frame, "TX", frame.SystemTime, _database, _decoder);
        Frames.AppendBatchAndTrim([row], MaxFrames, TrimTarget);
        if (IsAutoScroll)
        {
            SelectedFrame = row;
        }
    }

    private void AppendBatch(IReadOnlyList<CanFrame> frames, string? fixedDirection)
    {
        var startIndex = Math.Max(0, frames.Count - MaxRowsPerBatch);
        if (startIndex > 0)
        {
            Interlocked.Add(ref _sequence, startIndex);
        }

        var database = _database;
        var decoder = _decoder;
        var rows = new TraceFrameRow[frames.Count - startIndex];
        for (var index = startIndex; index < frames.Count; index++)
        {
            var frame = frames[index];
            var direction = fixedDirection ?? (frame.Flags.HasFlag(CanFrameFlags.ErrorFrame) ? "ERR" : "RX");
            rows[index - startIndex] = CreateRow(Interlocked.Increment(ref _sequence), frame, direction, frame.SystemTime, database, decoder);
        }

        Frames.AppendBatchAndTrim(rows, MaxFrames, TrimTarget);
        if (IsAutoScroll && rows.Length > 0)
        {
            SelectedFrame = rows[^1];
        }
    }

    public void LoadTraceFrames(IEnumerable<CanTraceFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);

        var list = frames as IReadOnlyList<CanTraceFrame> ?? frames.ToArray();
        var (rows, finalSequence) = BuildTraceRows(list);
        LoadPrebuiltRows(rows, finalSequence);
    }

    /// <summary>Decodes and materializes the visible tail of an imported trace on a background thread
    /// without mutating UI-bound collections. Safe to invoke inside <see cref="Task.Run"/>.</summary>
    public (IReadOnlyList<TraceFrameRow> Rows, long FinalSequence) BuildTraceRows(IReadOnlyList<CanTraceFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var database = _database;
        var decoder = _decoder;
        var startIndex = Math.Max(0, frames.Count - MaxFrames);
        var rows = new TraceFrameRow[frames.Count - startIndex];
        for (var index = startIndex; index < frames.Count; index++)
        {
            var traceFrame = frames[index];
            rows[index - startIndex] = CreateRow(index + 1L, traceFrame.Frame, traceFrame.Direction, traceFrame.Timestamp, database, decoder);
        }

        return (rows, frames.Count);
    }

    public void LoadPrebuiltRows(IReadOnlyList<TraceFrameRow> rows, long finalSequence)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Interlocked.Exchange(ref _sequence, finalSequence);
        Frames.ReplaceAll(rows);
        SelectedFrame = Frames.Count > 0 ? Frames[^1] : TraceFrameRow.Empty;
        CaptureStatus = TraceCaptureStatus.Stopped;
    }

    private static TraceFrameRow CreateRow(long sequence, in CanFrame frame, string direction, DateTime timestamp, IMessageDatabase? database, SignalDecoder? decoder)
    {
        var bytes = Convert.ToHexString(frame.PayloadSpan).Chunk(2).Select(static value => new string(value)).ToArray();
        return new TraceFrameRow(
            sequence,
            timestamp,
            $"0x{frame.Id:X3}",
            direction,
            frame.PayloadLength,
            string.Join(" ", bytes),
            Summarize(frame, database, decoder),
            bytes,
            frame);
    }

    private static string Summarize(in CanFrame frame, IMessageDatabase? database, SignalDecoder? decoder)
    {
        if (frame.Flags.HasFlag(CanFrameFlags.ErrorFrame))
        {
            return database is not null && database.TryGetMessage(frame.Id, out var errorMessage)
                ? $"{errorMessage.Name}: CAN bus error frame"
                : "CAN bus error frame";
        }

        if (decoder is null || database is null || !database.TryGetMessage(frame.Id, out var message))
        {
            return "Raw frame";
        }

        var decoded = decoder.Decode(frame);
        return decoded.Count == 0
            ? message.Name
            : $"{message.Name}: " + string.Join(", ", decoded.Select(signal => $"{signal.SignalName}={signal.PhysicalValue:0.###}{signal.Unit}"));
    }

    [RelayCommand]
    public void Clear()
    {
        Frames.Clear();
        SelectedFrame = TraceFrameRow.Empty;
        Interlocked.Exchange(ref _sequence, 0);
    }

    partial void OnFilterTextChanged(string value) => FramesView.Refresh();
    partial void OnShowRxChanged(bool value) => FramesView.Refresh();
    partial void OnShowTxChanged(bool value) => FramesView.Refresh();
    partial void OnErrorsOnlyChanged(bool value) => FramesView.Refresh();

    private bool Matches(object item)
    {
        if (item is not TraceFrameRow frame)
        {
            return false;
        }

        if (ErrorsOnly && frame.Direction != "ERR")
        {
            return false;
        }

        if (frame.Direction == "RX" && !ShowRx || frame.Direction == "TX" && !ShowTx)
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(FilterText)
            || frame.Id.Contains(FilterText.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// <see cref="ObservableCollection{T}"/> with a bulk front-trim used to cap trace history.
/// Plain <c>RemoveAt(0)</c> called once per incoming frame shifts up to the full buffer and
/// raises one CollectionChanged per removal, which visibly stalls the UI under sustained
/// high-rate CAN traffic. <see cref="TrimFront"/> drops the whole excess in a single
/// <see cref="List{T}.RemoveRange"/> and raises one Reset notification instead.
/// </summary>
public sealed class TraceFrameCollection : ObservableCollection<TraceFrameRow>
{
    public void ReplaceAll(IEnumerable<TraceFrameRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        CheckReentrancy();

        Items.Clear();
        if (Items is List<TraceFrameRow> list)
        {
            list.AddRange(rows);
        }
        else
        {
            foreach (var row in rows)
            {
                Items.Add(row);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void AppendBatchAndTrim(IReadOnlyList<TraceFrameRow> rows, int maxFrames, int trimTarget)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }

        if (rows.Count == 1 && Count < maxFrames)
        {
            Add(rows[0]);
            return;
        }

        CheckReentrancy();
        if (Items is List<TraceFrameRow> list)
        {
            list.AddRange(rows);
            if (list.Count > maxFrames)
            {
                list.RemoveRange(0, list.Count - trimTarget);
            }
        }
        else
        {
            foreach (var row in rows)
            {
                Items.Add(row);
            }

            while (Items.Count > trimTarget && Items.Count > maxFrames)
            {
                Items.RemoveAt(0);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void TrimFront(int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (Items is List<TraceFrameRow> list)
        {
            list.RemoveRange(0, count);
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                Items.RemoveAt(0);
            }
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
