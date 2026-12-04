using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using ReadyKvm.Core.Layout;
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

    // Moving a PC in the layout: press on it, hold the button, drag it along its row or column to its new place and
    // let go. The tile follows the pointer, drawn above the others.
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

        var pointer = e.GetPosition(LayoutItems);
        if (!drag.Moving)
        {
            var moved = pointer - drag.Start;
            if (Math.Abs(moved.X) + Math.Abs(moved.Y) < DragThreshold)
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
            // Draw it above everything it can pass over: the other PCs, and whatever its shadow reaches (each holder
            // in turn is lifted above its neighbours).
            drag.Container = LayoutItems.ContainerFromItem(drag.Cell);
            for (Visual? holder = drag.Container; holder is not null and not ScrollContentPresenter
                     && !ReferenceEquals(holder, this); holder = holder.GetVisualParent())
            {
                drag.Lifted.Add((holder, holder.ZIndex));
                holder.ZIndex = Math.Max(holder.ZIndex, 1);
            }
        }

        var target = Follow(drag, pointer);
        if (!ReferenceEquals(target, drag.Target))
        {
            drag.Target?.IsDropTarget = false;
            drag.Target = target;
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
        var target = drag.Moving ? Follow(drag, e.GetPosition(LayoutItems)) : null; // where it's let go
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

    /// <summary>Moves the tile along its row or column with the pointer; returns the place it would land on.</summary>
    private LayoutCellItem? Follow(Drag drag, Point pointer)
    {
        var moved = pointer - drag.Start;
        var size = drag.Container?.Bounds.Size ?? default;
        var devices = Devices;
        var position = LayoutDrag.Follow(moved.X, moved.Y, drag.Cell.Row, drag.Cell.Column, devices?.Rows ?? 1, devices?.Columns ?? 1, size.Width, size.Height);
        drag.Tile?.RenderTransform = new TranslateTransform(position.OffsetX, position.OffsetY);
        return position.Row == drag.Cell.Row && position.Column == drag.Cell.Column
            ? null
            : devices?.Cells.FirstOrDefault(c => c.Row == position.Row && c.Column == position.Column);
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

        public Control? Container { get; set; }

        /// <summary>What was lifted to draw the tile on top, and its own place in the drawing order before.</summary>
        public List<(Visual Holder, int ZIndex)> Lifted { get; } = [];

        public LayoutCellItem? Target { get; set; }
    }
}
