using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using CANDesk.App.ViewModels;

namespace CANDesk.App.Views;

public partial class DbcSignalTreeView : UserControl
{
    public DbcSignalTreeView() => InitializeComponent();

    private void OnTreePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not DbcSignalTreeViewModel viewModel) return;
        if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;

        var container = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not MessageTreeItem messageItem) return;

        var ctrlPressed = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (e.ClickCount == 2 && !ctrlPressed && !shiftPressed)
        {
            container.IsExpanded = !container.IsExpanded;
        }

        viewModel.SelectMessage(messageItem, ctrlPressed, shiftPressed);
        MessageTree.Focus();
        e.Handled = true;
    }

    private void OnTreePreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not DbcSignalTreeViewModel viewModel) return;
        if (FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;

        var container = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not MessageTreeItem messageItem) return;

        viewModel.PrepareContextMenuSelection(messageItem);
        MessageTree.Focus();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }
}
