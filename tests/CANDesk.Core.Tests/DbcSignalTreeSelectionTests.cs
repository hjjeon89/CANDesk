using CANDesk.App;
using CANDesk.Core.MessageDb;
using Xunit;

namespace CANDesk.Core.Tests;

public sealed class DbcSignalTreeSelectionTests
{
    private static MessageTreeItem[] CreateItems(int count) =>
        Enumerable.Range(0, count)
            .Select(i =>
            {
                var id = (uint)(0x100 + i);
                var message = new DbcMessage(id, $"Msg_{i}", 8, []);
                return new MessageTreeItem($"0x{id:X3}", message.Name, "DLC: 8", [], message);
            })
            .ToArray();

    private static string[] SelectedNames(IEnumerable<MessageTreeItem> items) =>
        items.Where(item => item.IsMultiSelected).Select(item => item.Name).ToArray();

    [Fact]
    public void PlainClick_SelectsSingleItemAndClearsPrevious()
    {
        var items = CreateItems(4);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[1], ctrlPressed: false, shiftPressed: false);
        Assert.Equal(["Msg_1"], SelectedNames(items));

        selection.Select(items, items, items[3], ctrlPressed: false, shiftPressed: false);
        Assert.Equal(["Msg_3"], SelectedNames(items));
    }

    [Fact]
    public void CtrlClick_TogglesIndividualItems()
    {
        var items = CreateItems(4);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[0], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, items, items[2], ctrlPressed: true, shiftPressed: false);
        selection.Select(items, items, items[3], ctrlPressed: true, shiftPressed: false);
        Assert.Equal(["Msg_0", "Msg_2", "Msg_3"], SelectedNames(items));

        selection.Select(items, items, items[2], ctrlPressed: true, shiftPressed: false);
        Assert.Equal(["Msg_0", "Msg_3"], SelectedNames(items));
    }

    [Fact]
    public void ShiftClick_SelectsContiguousRangeAndKeepsAnchor()
    {
        var items = CreateItems(6);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[2], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, items, items[4], ctrlPressed: false, shiftPressed: true);
        Assert.Equal(["Msg_2", "Msg_3", "Msg_4"], SelectedNames(items));

        // Extending in the opposite direction from the same anchor (items[2]) replaces the prior range.
        selection.Select(items, items, items[0], ctrlPressed: false, shiftPressed: true);
        Assert.Equal(["Msg_0", "Msg_1", "Msg_2"], SelectedNames(items));
    }

    [Fact]
    public void CtrlShiftClick_AddsRangeWithoutClearingExistingSelection()
    {
        var items = CreateItems(6);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[0], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, items, items[1], ctrlPressed: true, shiftPressed: false);
        selection.Select(items, items, items[3], ctrlPressed: true, shiftPressed: false);
        selection.Select(items, items, items[5], ctrlPressed: true, shiftPressed: true);

        Assert.Equal(["Msg_0", "Msg_1", "Msg_3", "Msg_4", "Msg_5"], SelectedNames(items));
    }

    [Fact]
    public void ShiftClick_RespectsFilteredVisibleItems()
    {
        var items = CreateItems(6);
        var visible = new[] { items[0], items[2], items[4] };
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, visible, items[0], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, visible, items[4], ctrlPressed: false, shiftPressed: true);

        // Hidden items (Msg_1, Msg_3) must NOT be selected even though their indices lie between 0 and 4.
        Assert.Equal(["Msg_0", "Msg_2", "Msg_4"], SelectedNames(items));
    }

    [Fact]
    public void SelectForContextMenu_PreservesMultiSelectionWhenClickingSelectedItem()
    {
        var items = CreateItems(4);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[0], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, items, items[2], ctrlPressed: true, shiftPressed: false);

        selection.SelectForContextMenu(items, items, items[2]);
        Assert.Equal(["Msg_0", "Msg_2"], SelectedNames(items));

        selection.SelectForContextMenu(items, items, items[3]);
        Assert.Equal(["Msg_3"], SelectedNames(items));
    }

    [Fact]
    public void SelectAllVisible_SelectsOnlyVisibleAndClearsHidden()
    {
        var items = CreateItems(4);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[1], ctrlPressed: false, shiftPressed: false);
        var visible = new[] { items[0], items[3] };
        selection.SelectAllVisible(items, visible);

        Assert.Equal(["Msg_0", "Msg_3"], SelectedNames(items));
    }

    [Fact]
    public void Clear_DeselectsAllAndResetsAnchor()
    {
        var items = CreateItems(4);
        var selection = new DbcSignalTreeSelection();

        selection.Select(items, items, items[0], ctrlPressed: false, shiftPressed: false);
        selection.Select(items, items, items[2], ctrlPressed: false, shiftPressed: true);
        selection.Clear(items);

        Assert.Empty(SelectedNames(items));

        // After Clear, Shift+Click has no anchor so it falls back to selecting just the target.
        selection.Select(items, items, items[3], ctrlPressed: false, shiftPressed: true);
        Assert.Equal(["Msg_3"], SelectedNames(items));
    }
}
