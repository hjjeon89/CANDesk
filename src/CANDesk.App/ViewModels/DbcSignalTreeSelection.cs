using CANDesk.Core.MessageDb;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CANDesk.App;

public sealed partial class MessageTreeItem(
    string id,
    string name,
    string meta,
    IReadOnlyList<SignalTreeItem> signals,
    DbcMessage? source = null) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Meta { get; } = meta;
    public IReadOnlyList<SignalTreeItem> Signals { get; } = signals;
    public DbcMessage? Source { get; } = source;

    [ObservableProperty]
    private bool _isMultiSelected;
}

public sealed record SignalTreeItem(string Name, string Value);

/// <summary>
/// Manages Explorer-style Ctrl/Shift multi-selection state over <see cref="MessageTreeItem"/> rows,
/// decoupled from WPF's single-selection <c>TreeView</c> so selection rules can be unit-tested
/// directly without a visual tree.
/// </summary>
public sealed class DbcSignalTreeSelection
{
    private MessageTreeItem? _anchor;

    public void Select(
        IReadOnlyList<MessageTreeItem> allItems,
        IReadOnlyList<MessageTreeItem> visibleItems,
        MessageTreeItem target,
        bool ctrlPressed,
        bool shiftPressed)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ArgumentNullException.ThrowIfNull(visibleItems);
        ArgumentNullException.ThrowIfNull(target);

        if (shiftPressed && _anchor is not null)
        {
            var anchorIndex = IndexOf(visibleItems, _anchor);
            var targetIndex = IndexOf(visibleItems, target);
            if (anchorIndex >= 0 && targetIndex >= 0)
            {
                if (!ctrlPressed)
                {
                    ClearFlags(allItems);
                }

                var start = Math.Min(anchorIndex, targetIndex);
                var end = Math.Max(anchorIndex, targetIndex);
                for (var index = start; index <= end; index++)
                {
                    visibleItems[index].IsMultiSelected = true;
                }

                return;
            }
        }

        if (ctrlPressed)
        {
            target.IsMultiSelected = !target.IsMultiSelected;
            _anchor = target;
            return;
        }

        ClearFlags(allItems);
        target.IsMultiSelected = true;
        _anchor = target;
    }

    /// <summary>Preserves an existing multi-selection when right-clicking one of its items;
    /// otherwise switches selection to the right-clicked item before the context menu opens.</summary>
    public void SelectForContextMenu(
        IReadOnlyList<MessageTreeItem> allItems,
        IReadOnlyList<MessageTreeItem> visibleItems,
        MessageTreeItem target)
    {
        if (target.IsMultiSelected)
        {
            return;
        }

        Select(allItems, visibleItems, target, ctrlPressed: false, shiftPressed: false);
    }

    public void SelectAllVisible(IReadOnlyList<MessageTreeItem> allItems, IReadOnlyList<MessageTreeItem> visibleItems)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ArgumentNullException.ThrowIfNull(visibleItems);

        ClearFlags(allItems);
        foreach (var item in visibleItems)
        {
            item.IsMultiSelected = true;
        }

        _anchor = visibleItems.Count > 0 ? visibleItems[0] : null;
    }

    public void Clear(IReadOnlyList<MessageTreeItem> allItems)
    {
        ArgumentNullException.ThrowIfNull(allItems);
        ClearFlags(allItems);
        _anchor = null;
    }

    public void Reset() => _anchor = null;

    private static void ClearFlags(IReadOnlyList<MessageTreeItem> items)
    {
        foreach (var item in items)
        {
            item.IsMultiSelected = false;
        }
    }

    private static int IndexOf(IReadOnlyList<MessageTreeItem> items, MessageTreeItem target)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (ReferenceEquals(items[index], target))
            {
                return index;
            }
        }

        return -1;
    }
}
