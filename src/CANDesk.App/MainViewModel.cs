using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CANDesk.Core.Dispatch;
using CANDesk.Core.Logging;
using CANDesk.Core.MessageDb;
using CANDesk.Core.Scheduling;
using CANDesk.Hal;
using CANDesk.Hal.Mock;
using CANDesk.App.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.IO;

namespace CANDesk.App;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DeviceConnectionService _connection;
    private readonly ThemeService _themeService;
    private readonly DispatcherTimer _rateTimer;
    private readonly DispatcherTimer _uiFlushTimer;
    private const int MaxPendingUiFrames = 16_384;
    private readonly object _uiQueueGate = new();
    private readonly Queue<CanFrame> _pendingRxFrames = new();
    private readonly Queue<CanFrame> _pendingTxFrames = new();
    private bool _clearBusErrorPending;
    private RxDispatcher _dispatcher;
    private ITxScheduler? _txScheduler;
    private long _rxFrameCount;
    private long _txFrameCount;
    private long _busBitsAccumulated;
    private IReadOnlyList<CanTraceFrame> _importedTraceFrames = [];
    // Some vendor drivers/hardware modes echo a transmitted frame back through the same RX path
    // used for genuine bus traffic (PCAN "receive own messages" style behavior; on Vector this can
    // slip through if the driver delivers the TX echo as a plain RECEIVE_MSG event rather than a
    // distinctly-tagged one). Counting frames armed on TxScheduler.FrameSending — BEFORE SendAsync
    // hands them to the hardware — prevents the race where an echo arrives before FrameSent runs,
    // and handles back-to-back identical frames without overwriting a single dictionary entry.
    private readonly object _echoGate = new();
    private readonly Dictionary<CanFrame, (int Count, DateTime LastSentUtc)> _recentlyTransmitted = new();
    private static readonly TimeSpan EchoSuppressionWindow = TimeSpan.FromMilliseconds(250);
    /// <summary>True while <see cref="LastDeviceError"/> holds a CAN bus TX/RX error (device
    /// <c>ErrorOccurred</c> or TX scheduler <c>ErrorOccurred</c>), as opposed to an unrelated message
    /// (connect failure, DB/trace import failure). Only errors flagged this way are auto-cleared once
    /// traffic flows normally again, so e.g. a "Trace import failed" message isn't wiped out by the
    /// next unrelated RX frame.</summary>
    private volatile bool _busErrorActive;
    public event EventHandler? MessageEditorRequested;
    public event EventHandler? SignalMonitorRequested;
    public MessageMonitorViewModel Monitor { get; } = new();
    public SignalMonitorViewModel SignalMonitor { get; } = new();
    public SignalPlotViewModel SignalPlot { get; } = new();
    public TraceLogViewModel TraceLog { get; } = new();
    public DbcSignalTreeViewModel DbcSignalTree { get; } = new();
    public MessageDbEditorViewModel MessageDbEditor { get; } = new();
    public TransmitPanelViewModel TransmitPanel { get; } = new();
    public BusyOperationTracker Busy { get; } = new();
    [ObservableProperty] private string _status = "Disconnected";
    [ObservableProperty] private string _lastDeviceError = string.Empty;
    [ObservableProperty] private bool _isCapturing = true;
    [ObservableProperty] private bool _isRawMode;
    [ObservableProperty] private bool _isDecodedMode = true;
    [ObservableProperty] private string _signalSearch = string.Empty;
    // Message Monitor (index 1) is the default landing tab; Trace is opt-in via the tab strip.
    [ObservableProperty] private int _selectedCenterTabIndex = 1;
    [ObservableProperty] private int _selectedLeftTabIndex;
    public string CaptureCommandText => IsCapturing ? "Pause" : "Start";
    public DeviceConnectionViewModel Connection { get; }
    // "Opening" briefly disables both buttons so a double-click can't fire overlapping connect
    // attempts; every other status (including BusOff/Faulted) still allows a fresh Connect to recover.
    public bool CanConnect => Status != "Opening" && !Connection.IsDiscovering
        && Connection.SelectedDevice is not null && Connection.SelectedChannel is not null;
    public bool CanDisconnect => Status is "Open" or "BusOff" or "Faulted";
    public string DeviceStatusText => Status == "Open" ? $"Connected: {_connection.CurrentDevice?.ChannelName} - {_connection.CurrentConfiguration?.Nominal}" : "Disconnected";
    public string BusStatusText => Status switch
    {
        "Open" => "Normal (OK)",
        "BusOff" => "Bus-Off",
        "Faulted" => "Device Fault",
        "Opening" => "Opening",
        _ => "Disconnected"
    };
    public Brush BusStatusBrush => Status switch
    {
        "Open" => Brushes.SeaGreen,
        "BusOff" or "Faulted" => Brushes.Firebrick,
        _ => Brushes.SlateGray
    };
    [ObservableProperty] private string _rxRate = "0";
    [ObservableProperty] private string _txRate = "0";
    [ObservableProperty] private double _busLoadPercent;
    public string BusLoadText => $"{BusLoadPercent:0.0}%";
    /// <summary>Pixel width of the status-bar bus-load indicator fill, scaled against the 60px track
    /// drawn in <c>MainWindow.xaml</c>.</summary>
    public double BusLoadBarWidth => Math.Clamp(BusLoadPercent, 0, 100) / 100.0 * 60.0;
    public long DroppedFrameCount => _dispatcher.DroppedFrameCount + (_connection.CurrentDevice?.DroppedFrameCount ?? 0);
    public Brush DroppedFrameBrush => DroppedFrameCount > 0 ? Brushes.Firebrick : Brushes.SlateGray;

    public MainViewModel(DeviceConnectionService connection, DeviceConnectionViewModel connectionViewModel, ThemeService themeService)
    {
        _connection = connection;
        _themeService = themeService;
        Connection = connectionViewModel;
        Connection.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(DeviceConnectionViewModel.SelectedDevice)
                or nameof(DeviceConnectionViewModel.SelectedChannel) or nameof(DeviceConnectionViewModel.IsDiscovering))
            {
                OnPropertyChanged(nameof(CanConnect));
                ConnectCommand.NotifyCanExecuteChanged();
            }
        };
        _dispatcher = CreateDispatcher();
        DbcSignalTree.SendToTransmitRequested += message =>
        {
            TransmitPanel.AddJobFromMessage(message);
            SelectedCenterTabIndex = 2;
        };
        DbcSignalTree.SendSelectedToTransmitRequested += messages =>
        {
            TransmitPanel.AddJobsFromMessages(messages);
            SelectedCenterTabIndex = 2;
        };
        TransmitPanel.SetNodeEmulationProviders(
            () => MessageDbEditor.Nodes.Select(node => node.Name).ToArray(),
            nodeName => MessageDbEditor.GetTransmitMessages(nodeName));
        MessageDbEditor.AttachBusyTracker(Busy);
        MessageDbEditor.NodesChanged += (_, _) => TransmitPanel.RefreshEmulatedNodes();
        MessageDbEditor.DatabaseLoaded += database =>
        {
            Connection.ApplyBusConfiguration(database.BusConfiguration);
            PromptClearTransmitListOnDatabaseLoad();
        };
        _rateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _rateTimer.Tick += (_, _) => UpdateRates();
        _rateTimer.Start();
        // Drains queued RX/TX frames into Monitor/Trace/Plot at ~30 fps on Input priority (FIFO with
        // mouse clicks and window-close messages) instead of posting unbounded per-frame Normal-priority
        // BeginInvoke callbacks that starve input and freeze the UI under high bus load.
        _uiFlushTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(33) };
        _uiFlushTimer.Tick += (_, _) => FlushPendingFramesToUi();
        _uiFlushTimer.Start();
    }

    public bool IsLightTheme => _themeService.CurrentTheme == AppTheme.Light;
    public bool IsDarkTheme => _themeService.CurrentTheme == AppTheme.Dark;

    [RelayCommand]
    private void UseLightTheme() => ApplyTheme(AppTheme.Light);

    [RelayCommand]
    private void UseDarkTheme() => ApplyTheme(AppTheme.Dark);

    private void ApplyTheme(AppTheme theme)
    {
        _themeService.ApplyTheme(theme);
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }
    public async Task AttachCurrentDeviceAsync(CancellationToken cancellationToken = default)
    {
        var device = _connection.CurrentDevice ?? throw new InvalidOperationException("No CAN device is connected.");
        device.StatusChanged += (_, args) => DispatchToUi(() => Status = args.Status.ToString());
        if (_txScheduler is not null)
        {
            // No ConfigureAwait(false) here: this method later sets Status (line ~133), which must
            // run on the UI thread since it fires OnPropertyChanged/command CanExecuteChanged for
            // WPF-bound state. ConfigureAwait(false) drops the captured UI SynchronizationContext
            // for the rest of the method, not just this one await — every subsequent await (and any
            // synchronous code after it, including that Status assignment) would then run on
            // whatever thread pool thread completed this Task, which is exactly what caused
            // "ConnectCommand.NotifyCanExecuteChanged() throws" further downstream.
            await _txScheduler.DisposeAsync();
        }
        var txScheduler = new TxScheduler(device);
        _txScheduler = txScheduler;
        device.ErrorOccurred += (_, args) =>
        {
            if (args.RequiresTxAbort)
            {
                // Abort cyclic scheduling and flush hardware TX mailboxes immediately off the UI
                // thread so an un-ACKed hardware retransmission storm stops without waiting for
                // the dispatcher queue.
                txScheduler.CancelAllCyclic();
            }

            DispatchToUi(() =>
            {
                if (args.RequiresTxAbort && ReferenceEquals(_txScheduler, txScheduler))
                {
                    TransmitPanel.HandleExternalCyclicAbort(args.Message);
                }

                LastDeviceError = $"{args.Kind}: {args.Message}";
                _busErrorActive = true;
            });
        };
        txScheduler.ErrorOccurred += (_, args) => DispatchToUi(() =>
        {
            LastDeviceError = $"TX 0x{args.Frame.Id:X3}: {args.Exception.Message}";
            _busErrorActive = true;
        });
        // Arm echo suppression BEFORE device.SendAsync executes so an immediate driver/loopback
        // echo cannot beat FrameSent and leak into Monitor/Trace as a 0.2ms duplicate RX frame.
        txScheduler.FrameSending += (_, frame) => RecordPendingEcho(frame);
        // One subscription covers every send path (single, cyclic, triggered) so cyclic TX frames
        // are no longer invisible to Trace/Monitor, and TX rate counting doesn't miss them either.
        txScheduler.FrameSent += (_, frame) =>
        {
            Interlocked.Increment(ref _txFrameCount);
            Interlocked.Add(ref _busBitsAccumulated, EstimateFrameBits(frame));
            EnqueueUiTxFrame(frame);
        };
        TransmitPanel.SetScheduler(txScheduler, _connection.CurrentConfiguration?.IsCanFd == true);
        TransmitPanel.SetSendHandler(frame => txScheduler.SendOnceAsync(frame).AsTask());
        Status = device.Status.ToString(); OnPropertyChanged(nameof(DeviceStatusText));
        await _dispatcher.StartAsync(device.ReadFramesAsync(cancellationToken), cancellationToken);
    }
    [RelayCommand] private void ToggleCapture() => IsCapturing = !IsCapturing;

    partial void OnIsCapturingChanged(bool value) => OnPropertyChanged(nameof(CaptureCommandText));

    [RelayCommand]
    private void NewMessageDatabase()
    {
        MessageDbEditor.Clear();
        SelectedLeftTabIndex = 1;
        LastDeviceError = string.Empty;
    }

    [RelayCommand]
    private void ShowMessageDatabase() => SelectedLeftTabIndex = 1;

    [RelayCommand]
    private void OpenMessageEditor() => MessageEditorRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenSignalMonitor() => SignalMonitorRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void UndoMessageEdit()
    {
        SelectedLeftTabIndex = 1;
        MessageDbEditor.UndoCommand.Execute(null);
    }

    [RelayCommand]
    private void RedoMessageEdit()
    {
        SelectedLeftTabIndex = 1;
        MessageDbEditor.RedoCommand.Execute(null);
    }

    [RelayCommand]
    private async Task OpenDatabaseAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "CAN database (*.dbc;*.xml;*.bevcan)|*.dbc;*.xml;*.bevcan|DBC database (*.dbc)|*.dbc|XML database (*.xml)|*.xml|BEVCAN database (*.bevcan)|*.bevcan",
            Title = "Open CAN Database"
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var filePath = dialog.FileName;
        var loaded = false;
        using (Busy.Begin("Loading CAN Database...", Path.GetFileName(filePath)))
        {
            try
            {
                var (database, treeItems) = await Task.Run(async () =>
                {
                    await using var stream = File.OpenRead(filePath);
                    IMessageDatabaseParser parser = Path.GetExtension(filePath).ToLowerInvariant() switch
                    {
                        ".xml" => new CandeskXmlParser(),
                        ".bevcan" => new BevCanParser(),
                        _ => new DbcParser()
                    };
                    var parsed = await parser.ParseAsync(stream).ConfigureAwait(false);
                    var items = DbcSignalTreeViewModel.BuildTreeItems(parsed);
                    return (parsed, items);
                });
                Connection.ApplyBusConfiguration(database.BusConfiguration);
                DbcSignalTree.LoadPrebuilt(treeItems);
                TraceLog.SetDatabase(database);
                Monitor.SetDatabase(database);
                SignalMonitor.SetDatabase(database);
                SignalPlot.SetDatabase(database);
                SelectedLeftTabIndex = 0;
                LastDeviceError = string.Empty;
                loaded = true;
            }
            catch (Exception exception)
            {
                LastDeviceError = $"Database load failed: {exception.Message}";
            }
        }

        if (loaded)
        {
            PromptClearTransmitListOnDatabaseLoad();
        }
    }

    private void PromptClearTransmitListOnDatabaseLoad()
    {
        var count = TransmitPanel.Jobs.Count;
        if (count == 0)
        {
            return;
        }

        var message = $"A new CAN database has been loaded.\n\nDo you want to clear the {count} existing {(count == 1 ? "message" : "messages")} in the Transmit list?";
        var owner = Application.Current?.MainWindow;
        var result = owner is not null
            ? MessageBox.Show(owner, message, "Clear Transmit List", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes)
            : MessageBox.Show(message, "Clear Transmit List", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (result == MessageBoxResult.Yes)
        {
            TransmitPanel.ClearJobs();
        }
    }

    [RelayCommand]
    private async Task ImportTraceAsync()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Vector ASCII (*.asc)|*.asc",
            Title = "Import Trace"
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var filePath = dialog.FileName;
        using var _ = Busy.Begin("Importing Trace...", Path.GetFileName(filePath));
        try
        {
            var (frames, rows, finalSequence) = await Task.Run(async () =>
            {
                await using var stream = File.OpenRead(filePath);
                var parsed = await new AscTraceReader().ReadAsync(stream).ConfigureAwait(false);
                var built = TraceLog.BuildTraceRows(parsed);
                return (parsed, built.Rows, built.FinalSequence);
            });
            _importedTraceFrames = frames;
            TraceLog.LoadPrebuiltRows(rows, finalSequence);
            SelectedCenterTabIndex = 0;
            LastDeviceError = string.Empty;
        }
        catch (Exception exception)
        {
            LastDeviceError = $"Trace import failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ReplayImportedTraceAsync()
    {
        if (_importedTraceFrames.Count == 0)
        {
            LastDeviceError = "Import an ASC trace before replay.";
            return;
        }

        using var _ = Busy.Begin("Starting Trace Replay...", $"{_importedTraceFrames.Count:N0} frames");
        if (_txScheduler is not null)
        {
            await _txScheduler.DisposeAsync();
            _txScheduler = null;
        }

        await _dispatcher.DisposeAsync();
        _dispatcher = CreateDispatcher();

        var imported = _importedTraceFrames;
        var playbackFrames = await Task.Run(() => MockTracePlayback.FromTimestampedFrames(
            imported.Select(frame => (frame.Frame, frame.Timestamp))));
        var device = new MockCanDevice("Imported Trace Playback", MockCanMode.TracePlayback);
        device.SetTracePlayback(playbackFrames);

        try
        {
            await _connection.ConnectDeviceAsync(device, Connection.BuildConfiguration());
            await AttachCurrentDeviceAsync();
            Status = CanDeviceStatus.Open.ToString();
            SelectedCenterTabIndex = 0;
            LastDeviceError = string.Empty;
        }
        catch (Exception exception)
        {
            await device.DisposeAsync();
            LastDeviceError = $"Trace replay failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportTraceAsync()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Vector ASCII (*.asc)|*.asc|CSV file (*.csv)|*.csv",
            FileName = "candesk-trace.asc",
            Title = "Export Trace"
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var filePath = dialog.FileName;
        var exportAsAsc = dialog.FilterIndex == 1 || string.Equals(Path.GetExtension(filePath), ".asc", StringComparison.OrdinalIgnoreCase);
        var snapshot = TraceLog.Frames.ToArray();

        using var _ = Busy.Begin("Exporting Trace...", Path.GetFileName(filePath));
        try
        {
            await Task.Run(async () =>
            {
                await using var stream = File.Create(filePath);
                if (exportAsAsc)
                {
                    var frames = snapshot.Select(frame => new CanTraceFrame(frame.Time, 1, frame.Direction, frame.Frame));
                    await new AscTraceWriter().WriteAsync(frames, stream).ConfigureAwait(false);
                    return;
                }

                await using var writer = new StreamWriter(stream);
                await writer.WriteLineAsync("Index,Timestamp,CanId,Direction,Dlc,Payload,DecodedSummary").ConfigureAwait(false);
                foreach (var frame in snapshot)
                {
                    var line = string.Join(',', frame.Index, frame.Time.ToString("O"), frame.Id, frame.Direction, frame.Dlc, $"\"{frame.Data}\"", $"\"{frame.Summary.Replace("\"", "\"\"", StringComparison.Ordinal)}\"");
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
                }
            });
            LastDeviceError = string.Empty;
        }
        catch (Exception exception)
        {
            LastDeviceError = $"Trace export failed: {exception.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        if (_txScheduler is not null)
        {
            await _txScheduler.DisposeAsync();
            _txScheduler = null;
        }
        TransmitPanel.SetSendHandler(null);
        TransmitPanel.SetScheduler(null);
        // No ConfigureAwait(false): the Status assignment below needs the UI thread (see the same
        // note in AttachCurrentDeviceAsync). This is the exact ConfigureAwait(false) that caused
        // Status to be set from a background thread on Disconnect, which is what made
        // ConnectCommand.NotifyCanExecuteChanged() throw inside OnStatusChanged — WPF command
        // notification/property-changed plumbing is thread-affine to the UI dispatcher.
        await _dispatcher.DisposeAsync();
        _dispatcher = CreateDispatcher();
        await _connection.DisconnectAsync();
        ClearPendingUiFrames();
        Status = CanDeviceStatus.Closed.ToString();
    }

    [RelayCommand]
    private async Task ResetBusAsync()
    {
        var device = _connection.CurrentDevice;
        if (device is null)
        {
            LastDeviceError = "No CAN device is connected.";
            return;
        }

        await device.ResetBusAsync();
        LastDeviceError = string.Empty;
        _busErrorActive = false;
    }
    [RelayCommand] private void ClearTrace()
    {
        TraceLog.Clear();
        Monitor.Clear();
    }
    [RelayCommand(CanExecute = nameof(CanConnect))] private async Task Connect()
    {
        var configuration = Connection.BuildConfiguration();
        var vendor = Connection.SelectedVendor;
        var device = Connection.SelectedDevice;
        var channel = Connection.SelectedChannel;
        if (device is null)
        {
            LastDeviceError = "Connect failed: Select a CAN device first.";
            return;
        }
        if (channel is null)
        {
            LastDeviceError = "Connect failed: Select a CAN channel first.";
            return;
        }

        using var _ = Busy.Begin("Connecting CAN Device...", $"{vendor} — {channel}");
        await _dispatcher.DisposeAsync();
        _dispatcher = CreateDispatcher();
        try
        {
            await Task.Run(() => _connection.ConnectByVendorAsync(vendor, device.DeviceId, channel, configuration));
        }
        catch (Exception exception)
        {
            LastDeviceError = $"Connect failed: {exception.Message}";
            return;
        }

        LastDeviceError = string.Empty;
        _busErrorActive = false;
        await AttachCurrentDeviceAsync();
    }
    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(DeviceStatusText));
        OnPropertyChanged(nameof(BusStatusText));
        OnPropertyChanged(nameof(BusStatusBrush));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanDisconnect));
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }
    private void OnFramesBatched(object? sender, IReadOnlyList<CanFrame> frames)
    {
        List<CanFrame>? genuineRx = null;
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (TryConsumePendingEcho(frame))
            {
                // Our own transmit, echoed back through the RX path — already accounted for via
                // FrameSent above; skip it so it isn't double-counted or shown as an RX direction.
                genuineRx ??= [.. frames.Take(i)];
                continue;
            }

            genuineRx?.Add(frame);
        }

        var rxFrames = genuineRx ?? frames;
        if (rxFrames.Count == 0)
        {
            return;
        }

        // Counted here (off the UI thread, as frames actually arrive) rather than in IsCapturing-gated
        // UI processing below, so RxRate/BusLoad reflect real bus traffic even while capture is paused.
        // Error frames are excluded from RX throughput, bus load, and triggered-TX matching.
        long nonErrorCount = 0;
        long bits = 0;
        foreach (var frame in rxFrames)
        {
            if (frame.Flags.HasFlag(CanFrameFlags.ErrorFrame))
            {
                continue;
            }

            nonErrorCount++;
            bits += EstimateFrameBits(frame);
            _txScheduler?.NotifyReceived(frame);
        }

        if (nonErrorCount > 0)
        {
            Interlocked.Add(ref _rxFrameCount, nonErrorCount);
            Interlocked.Add(ref _busBitsAccumulated, bits);
        }

        EnqueueUiRxFrames(rxFrames);
    }

    private void EnqueueUiTxFrame(in CanFrame frame)
    {
        lock (_uiQueueGate)
        {
            if (_pendingTxFrames.Count >= MaxPendingUiFrames)
            {
                _pendingTxFrames.Dequeue();
            }

            _pendingTxFrames.Enqueue(frame);
        }
    }

    private void EnqueueUiRxFrames(IReadOnlyList<CanFrame> frames)
    {
        lock (_uiQueueGate)
        {
            var overflow = _pendingRxFrames.Count + frames.Count - MaxPendingUiFrames;
            while (overflow-- > 0 && _pendingRxFrames.Count > 0)
            {
                _pendingRxFrames.Dequeue();
            }

            var start = Math.Max(0, frames.Count - MaxPendingUiFrames);
            var sawHealthyFrame = false;
            var sawErrorFrame = false;
            for (var index = start; index < frames.Count; index++)
            {
                var frame = frames[index];
                _pendingRxFrames.Enqueue(frame);
                if (frame.Flags.HasFlag(CanFrameFlags.ErrorFrame))
                {
                    sawErrorFrame = true;
                }
                else
                {
                    sawHealthyFrame = true;
                }
            }

            if (_busErrorActive && sawHealthyFrame && !sawErrorFrame)
            {
                _clearBusErrorPending = true;
            }
        }
    }

    private void ClearPendingUiFrames()
    {
        lock (_uiQueueGate)
        {
            _pendingRxFrames.Clear();
            _pendingTxFrames.Clear();
            _clearBusErrorPending = false;
        }
    }

    private void FlushPendingFramesToUi()
    {
        CanFrame[]? txBatch = null;
        CanFrame[]? rxBatch = null;
        bool clearBusError;

        lock (_uiQueueGate)
        {
            if (_pendingTxFrames.Count > 0)
            {
                txBatch = _pendingTxFrames.ToArray();
                _pendingTxFrames.Clear();
            }

            if (_pendingRxFrames.Count > 0)
            {
                rxBatch = _pendingRxFrames.ToArray();
                _pendingRxFrames.Clear();
            }

            clearBusError = _clearBusErrorPending;
            _clearBusErrorPending = false;
        }

        if (txBatch is null && rxBatch is null)
        {
            return;
        }

        OnPropertyChanged(nameof(DroppedFrameCount));
        OnPropertyChanged(nameof(DroppedFrameBrush));

        if (clearBusError && _busErrorActive)
        {
            LastDeviceError = string.Empty;
            _busErrorActive = false;
        }

        if (txBatch is not null)
        {
            TraceLog.ProcessTransmittedFrames(txBatch);
            Monitor.ProcessTransmittedFrames(txBatch);
            SignalMonitor.ProcessTransmittedFrames(txBatch);
            SignalPlot.ProcessTransmittedFrames(txBatch);
        }

        if (rxBatch is not null && IsCapturing)
        {
            Monitor.ProcessFrames(rxBatch);
            TraceLog.ProcessFrames(rxBatch);
            SignalMonitor.ProcessFrames(rxBatch);
            SignalPlot.ProcessFrames(rxBatch);
        }
    }

    private void UpdateRates()
    {
        RxRate = Interlocked.Exchange(ref _rxFrameCount, 0).ToString();
        TxRate = Interlocked.Exchange(ref _txFrameCount, 0).ToString();

        var bits = Interlocked.Exchange(ref _busBitsAccumulated, 0);
        var bitrateKbps = _connection.CurrentConfiguration?.Nominal.BitrateKbps ?? Connection.SelectedNominalTiming.BitrateKbps;
        BusLoadPercent = bitrateKbps > 0 ? Math.Min(100.0, bits / (bitrateKbps * 1000.0) * 100.0) : 0.0;
        OnPropertyChanged(nameof(DroppedFrameCount));
        OnPropertyChanged(nameof(DroppedFrameBrush));

        // A cyclic TX job with an auto-incrementing counter/CRC byte produces a distinct CanFrame
        // value on every tick, so unmatched entries (no echo arrived, or the vendor doesn't echo at
        // all) would otherwise accumulate here forever over a long capture session.
        PurgeExpiredEchoes(DateTime.UtcNow - EchoSuppressionWindow);
    }

    private void RecordPendingEcho(in CanFrame frame)
    {
        var now = DateTime.UtcNow;
        lock (_echoGate)
        {
            if (_recentlyTransmitted.TryGetValue(frame, out var existing) && now - existing.LastSentUtc <= EchoSuppressionWindow)
            {
                _recentlyTransmitted[frame] = (existing.Count + 1, now);
            }
            else
            {
                _recentlyTransmitted[frame] = (1, now);
            }
        }
    }

    private bool TryConsumePendingEcho(in CanFrame frame)
    {
        var now = DateTime.UtcNow;
        lock (_echoGate)
        {
            if (!_recentlyTransmitted.TryGetValue(frame, out var existing))
            {
                return false;
            }

            if (now - existing.LastSentUtc > EchoSuppressionWindow || existing.Count <= 0)
            {
                _recentlyTransmitted.Remove(frame);
                return false;
            }

            if (existing.Count == 1)
            {
                _recentlyTransmitted.Remove(frame);
            }
            else
            {
                _recentlyTransmitted[frame] = (existing.Count - 1, existing.LastSentUtc);
            }

            return true;
        }
    }

    private void PurgeExpiredEchoes(DateTime cutoff)
    {
        lock (_echoGate)
        {
            if (_recentlyTransmitted.Count == 0)
            {
                return;
            }

            List<CanFrame>? expired = null;
            foreach (var (frame, entry) in _recentlyTransmitted)
            {
                if (entry.LastSentUtc < cutoff)
                {
                    (expired ??= []).Add(frame);
                }
            }

            if (expired is null)
            {
                return;
            }

            foreach (var frame in expired)
            {
                _recentlyTransmitted.Remove(frame);
            }
        }
    }

    /// <summary>Rough on-wire bit-length estimate for bus-load purposes: fixed frame overhead
    /// (SOF/ID/control/CRC/ACK/EOF/IFS, extended IDs costing 20 more ID bits) plus 8 bits per data
    /// byte. Deliberately ignores bit stuffing (~+20% worst case), which real CAN traffic rarely hits
    /// continuously, so this is an approximation rather than an exact wire count.</summary>
    private static int EstimateFrameBits(in CanFrame frame)
    {
        var overheadBits = frame.Flags.HasFlag(CanFrameFlags.Extended) ? 67 : 47;
        return overheadBits + frame.PayloadLength * 8;
    }
    public async ValueTask DisposeAsync()
    {
        _rateTimer.Stop();
        _uiFlushTimer.Stop();
        ClearPendingUiFrames();
        if (_txScheduler is not null)
        {
            await _txScheduler.DisposeAsync().ConfigureAwait(false);
        }
        await _dispatcher.DisposeAsync().ConfigureAwait(false);
    }

    partial void OnBusLoadPercentChanged(double value)
    {
        OnPropertyChanged(nameof(BusLoadText));
        OnPropertyChanged(nameof(BusLoadBarWidth));
    }

    private RxDispatcher CreateDispatcher()
    {
        var dispatcher = new RxDispatcher();
        dispatcher.FramesBatched += OnFramesBatched;
        return dispatcher;
    }

    private static void DispatchToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }
        try
        {
            // Normal, not Background: Background (4) sits below Input/Loaded/Render/DataBind (5-8)
            // in the Dispatcher queue, so under any sustained UI activity (grid virtualization,
            // hover, scrolling) RX frame delivery to Monitor/Trace kept getting starved behind that
            // other work, showing up as visibly laggy/batched updates instead of near-live ones.
            _ = dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
        }
        catch (InvalidOperationException) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
        }
    }
}

public sealed record TraceFrameRow(long Index, DateTime Time, string Id, string Direction, byte Dlc, string Data, string Summary, IReadOnlyList<string> Bytes, CanFrame Frame)
{
    public static TraceFrameRow Empty { get; } = new(0, DateTime.MinValue, "—", "", 0, "", "Select a trace row to inspect its payload and decoded signals.", [], default);
}
