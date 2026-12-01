using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ReadyKvm.App.ViewModels;

namespace ReadyKvm.App.Views;

public partial class DevicesView : UserControl
{
    private const string DragFormat = "ReadyKvmMachine";
    private Point _dragStart;

    public DevicesView()
    {
        InitializeComponent();
    }

    private DevicesViewModel? ViewModel => DataContext as DevicesViewModel;

    private void Tile_MouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(this);

    private void Tile_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || sender is not FrameworkElement { DataContext: LayoutCellViewModel { MachineId: Guid id } } element)
        {
            return;
        }

        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        DragDrop.DoDragDrop(element, new DataObject(DragFormat, id.ToString()), DragDropEffects.Move);
    }

    private void Cell_DragOver(object sender, DragEventArgs e)
    {
        var ok = e.Data.GetDataPresent(DragFormat);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        if (ok && sender is Panel panel)
        {
            panel.SetResourceReference(Panel.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        }

        e.Handled = true;
    }

    private void Cell_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Panel panel)
        {
            panel.Background = Brushes.Transparent;
        }
    }

    private void Cell_Drop(object sender, DragEventArgs e)
    {
        if (sender is Panel panel)
        {
            panel.Background = Brushes.Transparent;
        }

        if (e.Data.GetData(DragFormat) is string text
            && Guid.TryParse(text, out var id)
            && sender is FrameworkElement { DataContext: LayoutCellViewModel cell })
        {
            ViewModel?.MoveMachine(id, cell.Row, cell.Column);
        }

        e.Handled = true;
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.DataContext = button.DataContext;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }
}
