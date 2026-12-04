using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using ReadyKvm.App.ViewModels;
using ReadyKvm.Core.Layout;

namespace ReadyKvm.App.Views;

public partial class DevicesView : UserControl
{
    /// <summary>A tile's own background (see DevicesView.xaml): see-through, as Windows 11 cards are.</summary>
    private const string TileBackground = "CardBackgroundFillColorSecondaryBrush";

    /// <summary>A dragged tile's background: solid, so the PCs it passes over don't show through it.</summary>
    private const string DraggedTileBackground = "SolidBackgroundFillColorQuarternaryBrush";

    private Drag? _drag;

    public DevicesView()
    {
        InitializeComponent();
    }

    private DevicesViewModel? ViewModel => DataContext as DevicesViewModel;

    // Moving a PC in the layout: press on it, hold the button, drag it along its row or column to its new place and
    // let go. The tile follows the pointer, drawn above the others.
    private void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: LayoutCellViewModel { MachineId: Guid id } cell } tile)
        {
            return;
        }

        EndDrag();
        _drag = new Drag(tile, cell, id, e.GetPosition(LayoutItems));
        tile.CaptureMouse();
        e.Handled = true;
    }

    private void Tile_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Tile))
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(); // the button was let go somewhere this window didn't hear about
            return;
        }

        var pointer = e.GetPosition(LayoutItems);
        if (!drag.Moving)
        {
            var moved = pointer - drag.Start;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            Lift(drag);
        }

        var target = Follow(drag, pointer);
        if (!ReferenceEquals(target, drag.Target))
        {
            Highlight(drag.Target, false);
            drag.Target = target;
            Highlight(drag.Target, true);
        }
    }

    private void Tile_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Tile))
        {
            return;
        }

        var target = drag.Moving ? Follow(drag, e.GetPosition(LayoutItems)) : null; // where it's let go
        EndDrag();
        e.Handled = true;
        if (target is { DataContext: LayoutCellViewModel place })
        {
            ViewModel?.MoveMachine(drag.Id, place.Row, place.Column);
        }
    }

    private void Tile_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_drag is { } drag && ReferenceEquals(sender, drag.Tile))
        {
            EndDrag();
        }
    }

    /// <summary>Picks the tile up: drawn solid, with a shadow, above everything it can pass over.</summary>
    private void Lift(Drag drag)
    {
        drag.Moving = true;
        if (ViewModel is { } devices)
        {
            devices.Dragging = true; // keep the tiles still under the pointer until it's dropped
        }

        // Each holder in turn is lifted above its neighbours: the place above the other PCs, the grid above what's
        // under it, and so on. (A Viewbox holds the grid through a plain visual, so walk visuals, not elements.)
        drag.Container = LayoutItems.ContainerFromElement(drag.Tile) as FrameworkElement;
        for (DependencyObject? holder = drag.Container; holder is not null && !ReferenceEquals(holder, this);
             holder = VisualTreeHelper.GetParent(holder))
        {
            if (holder is UIElement element && VisualTreeHelper.GetParent(element) is Panel)
            {
                drag.Lifted.Add((element, element.ReadLocalValue(Panel.ZIndexProperty)));
                Panel.SetZIndex(element, Math.Max(Panel.GetZIndex(element), 1));
            }
        }

        drag.Tile.RenderTransform = drag.Move;
        drag.Tile.SetResourceReference(Border.BackgroundProperty, DraggedTileBackground);
        drag.Tile.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 6, Direction = 270, Opacity = 0.35 };
        drag.Tile.Opacity = 1; // an offline PC's tile is faded: not while it's held
        ToolTipService.SetIsEnabled(drag.Tile, false);
    }

    /// <summary>Moves the tile along its row or column with the pointer; returns the place it would land on.</summary>
    private FrameworkElement? Follow(Drag drag, Point pointer)
    {
        var moved = pointer - drag.Start;
        var size = drag.Container?.RenderSize ?? default;
        var columns = Math.Max(ViewModel?.Columns ?? 1, 1);
        var position = LayoutDrag.Follow(moved.X, moved.Y, drag.Cell.Row, drag.Cell.Column, ViewModel?.Rows ?? 1, columns, size.Width, size.Height);
        drag.Move.X = position.OffsetX;
        drag.Move.Y = position.OffsetY;
        if (position.Row == drag.Cell.Row && position.Column == drag.Cell.Column)
        {
            return null;
        }

        return LayoutItems.ItemContainerGenerator.ContainerFromIndex((position.Row * columns) + position.Column) is FrameworkElement place
            && place.DataContext is LayoutCellViewModel cell && cell.Row == position.Row && cell.Column == position.Column
            ? place
            : null;
    }

    /// <summary>Shows or hides the outline of where the dragged PC lands.</summary>
    private static void Highlight(FrameworkElement? place, bool on)
    {
        if (place is not null && VisualTreeHelper.GetChildrenCount(place) > 0 && VisualTreeHelper.GetChild(place, 0) is Panel cell
            && cell.Children.OfType<FrameworkElement>().FirstOrDefault(c => c.Name == "DropSpot") is { } spot)
        {
            spot.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Puts the dragged tile back in its place (a drop then moves it there for real).</summary>
    private void EndDrag()
    {
        if (_drag is not { } drag)
        {
            return;
        }

        _drag = null;
        drag.Tile.ClearValue(RenderTransformProperty);
        drag.Tile.SetResourceReference(Border.BackgroundProperty, TileBackground);
        drag.Tile.ClearValue(EffectProperty);
        drag.Tile.ClearValue(OpacityProperty);
        drag.Tile.ClearValue(ToolTipService.IsEnabledProperty);
        foreach (var (holder, zIndex) in drag.Lifted)
        {
            if (zIndex == DependencyProperty.UnsetValue)
            {
                holder.ClearValue(Panel.ZIndexProperty);
            }
            else
            {
                holder.SetValue(Panel.ZIndexProperty, zIndex);
            }
        }

        Highlight(drag.Target, false);
        if (drag.Tile.IsMouseCaptured)
        {
            drag.Tile.ReleaseMouseCapture();
        }

        if (drag.Moving && ViewModel is { } devices)
        {
            devices.Dragging = false;
        }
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

    private sealed class Drag(Border tile, LayoutCellViewModel cell, Guid id, Point start)
    {
        public Border Tile { get; } = tile;

        public LayoutCellViewModel Cell { get; } = cell;

        public Guid Id { get; } = id;

        public Point Start { get; } = start;

        public TranslateTransform Move { get; } = new();

        public bool Moving { get; set; }

        public FrameworkElement? Container { get; set; }

        public FrameworkElement? Target { get; set; }

        /// <summary>What was lifted to draw the tile on top, and its own drawing order before.</summary>
        public List<(UIElement Holder, object ZIndex)> Lifted { get; } = [];
    }
}
