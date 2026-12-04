using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using ReadyKvm.Linux.Gui.ViewModels;

namespace ReadyKvm.Linux.Gui.Pages;

// ReadyKvm.Linux.Control (the control socket) would hide Avalonia's Control here.
using Control = Avalonia.Controls.Control;

internal partial class DevicesPage : UserControl
{
    /// <summary>How far the pointer moves (in pixels) before a press on a PC becomes a drag.</summary>
    private const double DragThreshold = 5;

    private Drag? _drag;

    public DevicesPage()
    {
        InitializeComponent();
    }

    private DevicesViewModel? Devices => DataContext as DevicesViewModel;

    // Moving a PC in the layout: press on it, hold the button, drag it to its new place and let go. The tile
    // follows the pointer, drawn above the others.
    private void Place_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control place || place.DataContext is not LayoutCellItem { HasMachine: true } cell
            || !e.GetCurrentPoint(place).Properties.IsLeftButtonPressed)
        {
            return;
        }

        EndDrag();
        _drag = new Drag(place, cell, e.GetPosition(LayoutItems));
        e.Pointer.Capture(place);
        e.Handled = true;
    }

    private void Place_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Place))
        {
            return;
        }

        var offset = e.GetPosition(LayoutItems) - drag.Start;
        if (!drag.Moving)
        {
            if (Math.Abs(offset.X) + Math.Abs(offset.Y) < DragThreshold)
            {
                return;
            }

            drag.Moving = true;
            if (Devices is { } devices)
            {
                devices.Dragging = true; // keep the places still under the pointer until it's dropped
            }

            drag.Tile = drag.Place.GetVisualChildren().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("tile"));
            drag.Tile?.Classes.Add("dragging");
            // Draw it above everything it can pass over: the other PCs, the controls under them and the cards
            // below (each holder in turn is lifted above its neighbours).
            for (Visual? holder = LayoutItems.ContainerFromItem(drag.Cell); holder is not null and not ScrollContentPresenter
                     && !ReferenceEquals(holder, this); holder = holder.GetVisualParent())
            {
                drag.Lifted.Add((holder, holder.ZIndex));
                holder.ZIndex = Math.Max(holder.ZIndex, 1);
            }
        }

        drag.Tile?.RenderTransform = new TranslateTransform(offset.X, offset.Y);

        var target = CellAt(e);
        if (!ReferenceEquals(target, drag.Target))
        {
            drag.Target?.IsDropTarget = false;
            drag.Target = target is not null && !ReferenceEquals(target, drag.Cell) ? target : null;
            drag.Target?.IsDropTarget = true;
        }
    }

    private async void Place_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Place))
        {
            return;
        }

        var devices = Devices;
        var target = drag.Moving ? CellAt(e) : null; // where it's let go
        if (ReferenceEquals(target, drag.Cell))
        {
            target = null;
        }

        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
        if (devices is null)
        {
            return;
        }

        if (target is not null && drag.Cell.Id is { } id)
        {
            await devices.MoveAsync(id, target.Row, target.Column);
        }
    }

    private void Place_CaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_drag is { } drag && ReferenceEquals(sender, drag.Place))
        {
            EndDrag();
        }
    }

    /// <summary>The place in the layout under the pointer, if any.</summary>
    private LayoutCellItem? CellAt(PointerEventArgs e)
    {
        for (var i = 0; i < LayoutItems.ItemCount; i++)
        {
            if (LayoutItems.ContainerFromIndex(i) is { } container
                && new Rect(container.Bounds.Size).Contains(e.GetPosition(container))
                && container.DataContext is LayoutCellItem cell)
            {
                return cell;
            }
        }

        return null;
    }

    /// <summary>Puts the dragged tile back where it was.</summary>
    private void EndDrag()
    {
        if (_drag is not { } drag)
        {
            return;
        }

        _drag = null;
        if (drag.Tile is not null)
        {
            drag.Tile.RenderTransform = null;
            drag.Tile.Classes.Remove("dragging");
        }

        foreach (var (holder, zIndex) in drag.Lifted)
        {
            holder.ZIndex = zIndex;
        }

        drag.Target?.IsDropTarget = false;
        if (drag.Moving && Devices is { } devices)
        {
            devices.Dragging = false;
        }
    }

    private sealed class Drag(Control place, LayoutCellItem cell, Point start)
    {
        public Control Place { get; } = place;

        public LayoutCellItem Cell { get; } = cell;

        public Point Start { get; } = start;

        public bool Moving { get; set; }

        public Border? Tile { get; set; }

        /// <summary>What was lifted to draw the tile on top, and its own place in the drawing order before.</summary>
        public List<(Visual Holder, int ZIndex)> Lifted { get; } = [];

        public LayoutCellItem? Target { get; set; }
    }
}
