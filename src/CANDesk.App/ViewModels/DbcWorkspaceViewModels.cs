using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using CANDesk.Core.MessageDb;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CANDesk.App.ViewModels;

public sealed partial class DbcSignalTreeViewModel : ObservableObject
{
    private readonly DbcSignalTreeSelection _selection = new();

    public BulkObservableCollection<MessageTreeItem> Messages { get; } = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>Filtered view of <see cref="Messages"/> the tree actually binds to — a message
    /// stays visible if its own name/ID matches <see cref="SearchText"/>, or if any of its signals
    /// do (searching for a signal name should surface the message that carries it). Needed once a
    /// real DBC is loaded: large vehicle DBCs can carry thousands of signals across hundreds of
    /// messages, far more than a flat scroll is comfortable to hunt through.</summary>
    public ICollectionView MessagesView { get; }

    /// <summary>Raised when the user asks to create a Transmit job from a single message (via "+ TX").</summary>
    public event Action<DbcMessage>? SendToTransmitRequested;

    /// <summary>Raised when the user asks to batch-register all currently selected messages as Transmit jobs.</summary>
    public event Action<IReadOnlyList<DbcMessage>>? SendSelectedToTransmitRequested;

    public int SelectedCount => Messages.Count(message => message.IsMultiSelected && message.Source is not null);
    public bool HasSelection => SelectedCount > 0;
    public string SendSelectedButtonText => SelectedCount > 0 ? $"+ TX Selected ({SelectedCount})" : "+ TX Selected";
    public string SendSelectedMenuHeader => SelectedCount > 0 ? $"+ Add Selected to TX ({SelectedCount})" : "+ Add Selected to TX";

    public DbcSignalTreeViewModel()
    {
        MessagesView = CollectionViewSource.GetDefaultView(Messages);
        MessagesView.Filter = Matches;
    }

    public static IReadOnlyList<MessageTreeItem> BuildTreeItems(IMessageDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Messages
            .OrderBy(message => message.CanId)
            .Select(message =>
            {
                var signals = message.Signals
                    .Select(signal => new SignalTreeItem(signal.Name, signal.Unit ?? string.Empty))
                    .ToArray();
                return new MessageTreeItem($"0x{message.CanId:X3}", message.Name, $"DLC: {message.Dlc}", signals, message);
            })
            .ToArray();
    }

    public void Load(IMessageDatabase database) => LoadPrebuilt(BuildTreeItems(database));

    public void LoadPrebuilt(IReadOnlyList<MessageTreeItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _selection.Reset();
        Messages.ReplaceAll(items);
        NotifySelectionChanged();
    }

    partial void OnSearchTextChanged(string value)
    {
        MessagesView.Refresh();
        SelectAllVisibleCommand.NotifyCanExecuteChanged();
    }

    public void SelectMessage(MessageTreeItem item, bool ctrlPressed, bool shiftPressed)
    {
        ArgumentNullException.ThrowIfNull(item);
        _selection.Select(Messages, GetVisibleMessages(), item, ctrlPressed, shiftPressed);
        NotifySelectionChanged();
    }

    public void PrepareContextMenuSelection(MessageTreeItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _selection.SelectForContextMenu(Messages, GetVisibleMessages(), item);
        NotifySelectionChanged();
    }

    private IReadOnlyList<MessageTreeItem> GetVisibleMessages() => MessagesView.Cast<MessageTreeItem>().ToArray();

    private bool Matches(object item)
    {
        if (item is not MessageTreeItem message)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(SearchText))
        {
            return true;
        }

        var term = SearchText.Trim();
        return message.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || message.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
            || message.Signals.Any(signal => signal.Name.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand(CanExecute = nameof(CanSendToTransmit))]
    private void SendToTransmit(MessageTreeItem? item)
    {
        if (item?.Source is null) return;
        SendToTransmitRequested?.Invoke(item.Source);
    }

    private static bool CanSendToTransmit(MessageTreeItem? item) => item?.Source is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void SendSelectedToTransmit()
    {
        var selected = Messages
            .Where(message => message.IsMultiSelected && message.Source is not null)
            .Select(message => message.Source!)
            .ToArray();
        if (selected.Length == 0) return;

        SendSelectedToTransmitRequested?.Invoke(selected);
        _selection.Clear(Messages);
        NotifySelectionChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSelectAllVisible))]
    private void SelectAllVisible()
    {
        _selection.SelectAllVisible(Messages, GetVisibleMessages());
        NotifySelectionChanged();
    }

    private bool CanSelectAllVisible() => MessagesView.Cast<object>().Any();

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ClearSelection()
    {
        _selection.Clear(Messages);
        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SendSelectedButtonText));
        OnPropertyChanged(nameof(SendSelectedMenuHeader));
        SendSelectedToTransmitCommand.NotifyCanExecuteChanged();
        SelectAllVisibleCommand.NotifyCanExecuteChanged();
        ClearSelectionCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class MessageDbEditorViewModel : ObservableObject
{
    private EditableMessageDatabase _database = new(new MessageDatabase([]));
    private bool _isSyncingAssignments;

    public BusyOperationTracker Busy { get; private set; } = new();

    public void AttachBusyTracker(BusyOperationTracker tracker)
    {
        Busy = tracker ?? throw new ArgumentNullException(nameof(tracker));
        OnPropertyChanged(nameof(Busy));
    }

    public BulkObservableCollection<EditableMessageRow> Messages { get; } = [];

    [ObservableProperty]
    private EditableMessageRow? _selectedMessage;

    public ObservableCollection<EditorNodeRow> Nodes { get; } = [];

    /// <summary>Raised after the available node set changes.</summary>
    public event EventHandler? NodesChanged;
    public event Action<IMessageDatabase>? DatabaseLoaded;

    [ObservableProperty]
    private EditorNodeRow? _selectedNode;

    [ObservableProperty]
    private string _messageIdText = string.Empty;

    [ObservableProperty]
    private string _messageNameText = string.Empty;

    [ObservableProperty]
    private string _messageDlcText = string.Empty;

    [ObservableProperty]
    private bool _isExtendedMessage;

    [ObservableProperty]
    private string _editError = string.Empty;

    public bool CanUndo => _database.CanUndo;
    public bool CanRedo => _database.CanRedo;
    public bool HasSelectedMessage => SelectedMessage is not null;

    [ObservableProperty]
    private string _saveError = string.Empty;

    [RelayCommand]
    private async Task SaveAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CANDesk XML database (*.xml)|*.xml",
            FileName = "candesk-database.xml",
            Title = "Save Message Database"
        };
        if (dialog.ShowDialog() != true) return;

        var filePath = dialog.FileName;
        var nodes = _database.Nodes.ToArray();
        var snapshot = _database.Snapshot;
        var assignments = snapshot.Messages.ToDictionary(m => m.CanId, m => _database.GetNodeAssignment(m.CanId));

        using var _ = Busy.Begin("Saving Message Database...", Path.GetFileName(filePath));
        try
        {
            await Task.Run(async () =>
            {
                await using var stream = File.Create(filePath);
                await new CandeskXmlWriter().WriteAsync(nodes, snapshot, id => assignments[id], stream).ConfigureAwait(false);
            });
            SaveError = string.Empty;
        }
        catch (Exception exception)
        {
            SaveError = $"Save failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportDbcAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "DBC database (*.dbc)|*.dbc",
            FileName = "candesk-database.dbc",
            Title = "Export Message Database as DBC"
        };
        if (dialog.ShowDialog() != true) return;

        var filePath = dialog.FileName;
        var nodes = _database.Nodes.ToArray();
        var snapshot = _database.Snapshot;
        var assignments = snapshot.Messages.ToDictionary(m => m.CanId, m => _database.GetNodeAssignment(m.CanId));

        using var _ = Busy.Begin("Exporting DBC Database...", Path.GetFileName(filePath));
        try
        {
            await Task.Run(async () =>
            {
                await using var stream = File.Create(filePath);
                await new DbcWriter().WriteAsync(nodes, snapshot, id => assignments[id], stream).ConfigureAwait(false);
            });
            SaveError = string.Empty;
        }
        catch (Exception exception)
        {
            SaveError = $"Export failed: {exception.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Message database (*.xml;*.bevcan)|*.xml;*.bevcan|XML database (*.xml)|*.xml|BEVCAN database (*.bevcan)|*.bevcan",
            Title = "Open Message Database"
        };
        if (dialog.ShowDialog() != true) return;

        var filePath = dialog.FileName;
        IMessageDatabase? loadedDatabase = null;
        using (Busy.Begin("Loading Message Database...", Path.GetFileName(filePath)))
        {
            try
            {
                var (document, editable) = await Task.Run(async () =>
                {
                    await using var stream = File.OpenRead(filePath);
                    var parsed = Path.GetExtension(filePath).Equals(".bevcan", StringComparison.OrdinalIgnoreCase)
                        ? await new BevCanParser().ParseDocumentAsync(stream).ConfigureAwait(false)
                        : await new CandeskXmlParser().ParseDocumentAsync(stream).ConfigureAwait(false);
                    return (parsed, new EditableMessageDatabase(parsed.Database, parsed.Nodes, parsed.Assignments));
                });
                _database = editable;
                SyncFromDatabase();
                SaveError = string.Empty;
                loadedDatabase = document.Database;
            }
            catch (Exception exception)
            {
                SaveError = $"Open failed: {exception.Message}";
            }
        }

        if (loadedDatabase is not null)
        {
            DatabaseLoaded?.Invoke(loadedDatabase);
        }
    }

    [RelayCommand]
    private void AddMessage()
    {
        var canId = (uint)(0x400 + Messages.Count);
        var message = _database.AddMessage(new NewMessageSpec(canId, "NewMessage", 8));
        SyncFromDatabase(message.CanId);
    }

    [RelayCommand]
    private void AddNode()
    {
        var index = Nodes.Count + 1;
        var coreNode = _database.AddNode($"Node {index}");
        SyncFromDatabase(selectedNodeName: coreNode.Name);
    }

    [RelayCommand]
    private void RemoveSelectedMessage()
    {
        if (SelectedMessage is null || !TryParseCanId(SelectedMessage.Id, out var canId)) return;
        _database.RemoveMessage(canId);
        SyncFromDatabase();
    }

    [RelayCommand]
    private void RemoveSelectedNode()
    {
        if (SelectedNode is null) return;
        _database.RemoveNode(SelectedNode.Name);
        SyncFromDatabase();
    }

    [RelayCommand(CanExecute = nameof(CanApplySelectedMessage))]
    private void ApplySelectedMessage()
    {
        if (SelectedMessage is null || !TryParseCanId(SelectedMessage.Id, out var currentCanId)) return;
        if (!TryParseCanId(MessageIdText, out var newCanId))
        {
            EditError = "CAN ID must be a hexadecimal value.";
            return;
        }
        if (string.IsNullOrWhiteSpace(MessageNameText))
        {
            EditError = "Message name is required.";
            return;
        }
        if (!byte.TryParse(MessageDlcText, out var dlc) || dlc > 64)
        {
            EditError = "DLC must be a number from 0 to 64.";
            return;
        }

        try
        {
            _database.ChangeMessageId(currentCanId, newCanId);
            _database.UpdateMessage(newCanId, new MessageEdit(MessageNameText.Trim(), dlc, IsExtendedMessage));
            EditError = string.Empty;
            SyncFromDatabase(newCanId, SelectedNode?.Name);
        }
        catch (Exception exception)
        {
            EditError = exception.Message;
        }
    }

    private bool CanApplySelectedMessage() => SelectedMessage is not null;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        uint? selectedCanId = SelectedMessage is not null && TryParseCanId(SelectedMessage.Id, out var canId)
            ? canId
            : null;
        var selectedNodeName = SelectedNode?.Name;
        _database.Undo();
        SyncFromDatabase(selectedCanId, selectedNodeName);
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        uint? selectedCanId = SelectedMessage is not null && TryParseCanId(SelectedMessage.Id, out var canId)
            ? canId
            : null;
        var selectedNodeName = SelectedNode?.Name;
        _database.Redo();
        SyncFromDatabase(selectedCanId, selectedNodeName);
    }

    public void Clear()
    {
        _database = new EditableMessageDatabase(new MessageDatabase([]));
        SyncFromDatabase();
    }

    /// <summary>Returns messages assigned to the named transmitter node.</summary>
    public IReadOnlyList<DbcMessage> GetTransmitMessages(string nodeName)
    {
        var emulation = new NodeEmulationService(_database);
        emulation.SelectNode(nodeName);
        return emulation.GetTransmitMessages();
    }

    partial void OnSelectedMessageChanged(EditableMessageRow? value)
    {
        ApplySelectedMessageCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSelectedMessage));
        if (value is null || !TryParseCanId(value.Id, out var canId))
        {
            MessageIdText = string.Empty;
            MessageNameText = string.Empty;
            MessageDlcText = string.Empty;
            IsExtendedMessage = false;
            return;
        }
        var message = _database.Snapshot.Messages.Single(message => message.CanId == canId);
        MessageIdText = $"0x{message.CanId:X3}";
        MessageNameText = message.Name;
        MessageDlcText = message.Dlc.ToString();
        IsExtendedMessage = message.IsExtended;
        EditError = string.Empty;
        var assignment = _database.GetNodeAssignment(canId);
        _isSyncingAssignments = true;
        try
        {
            foreach (var node in Nodes)
            {
                node.IsTransmitter = node.Name == assignment.TransmitterNode;
                node.IsReceiver = assignment.ReceiverNodes.Contains(node.Name);
            }
        }
        finally
        {
            _isSyncingAssignments = false;
        }
    }

    private void OnNodePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_isSyncingAssignments || SelectedMessage is null || sender is not EditorNodeRow node || !TryParseCanId(SelectedMessage.Id, out var canId)) return;
        if (args.PropertyName == nameof(EditorNodeRow.IsTransmitter) && node.IsTransmitter)
        {
            _database.SetTransmitterNode(canId, node.Name);
            _isSyncingAssignments = true;
            try
            {
                foreach (var other in Nodes.Where(item => item != node)) other.IsTransmitter = false;
            }
            finally { _isSyncingAssignments = false; }
        }
        else if (args.PropertyName == nameof(EditorNodeRow.IsTransmitter) && _database.GetNodeAssignment(canId).TransmitterNode == node.Name)
        {
            _database.SetTransmitterNode(canId, null);
        }
        if (args.PropertyName == nameof(EditorNodeRow.IsReceiver))
        {
            _database.SetReceiverNodes(canId, Nodes.Where(item => item.IsReceiver).Select(item => item.Name));
        }
        RefreshCommandState();
    }

    private static bool TryParseCanId(string text, out uint canId)
    {
        var normalized = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return uint.TryParse(normalized, System.Globalization.NumberStyles.HexNumber, null, out canId);
    }

    private void SyncFromDatabase(uint? selectedCanId = null, string? selectedNodeName = null)
    {
        selectedCanId ??= SelectedMessage is not null && TryParseCanId(SelectedMessage.Id, out var currentCanId)
            ? currentCanId
            : null;
        selectedNodeName ??= SelectedNode?.Name;

        var rows = _database.Snapshot.Messages
            .OrderBy(message => message.CanId)
            .Select(message => new EditableMessageRow($"0x{message.CanId:X3}", message.Name, message.Dlc))
            .ToArray();
        Messages.ReplaceAll(rows);

        foreach (var node in Nodes)
        {
            node.PropertyChanged -= OnNodePropertyChanged;
        }
        Nodes.Clear();
        foreach (var node in _database.Nodes.OrderBy(node => node.Name, StringComparer.Ordinal))
        {
            var row = new EditorNodeRow(node.Name);
            row.PropertyChanged += OnNodePropertyChanged;
            Nodes.Add(row);
        }

        SelectedMessage = selectedCanId is not null
            ? Messages.FirstOrDefault(message => TryParseCanId(message.Id, out var canId) && canId == selectedCanId)
            : Messages.LastOrDefault();
        SelectedNode = selectedNodeName is not null
            ? Nodes.FirstOrDefault(node => node.Name == selectedNodeName)
            : Nodes.LastOrDefault();
        RefreshCommandState();
        NodesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshCommandState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }
}

public sealed record EditableMessageRow(string Id, string Name, int Dlc);
public sealed partial class EditorNodeRow(string name) : ObservableObject
{
    [ObservableProperty] private bool _isTransmitter;
    [ObservableProperty] private bool _isReceiver;
    public string Name { get; } = name;
}
