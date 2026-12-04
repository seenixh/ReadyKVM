using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using ReadyKvm.App.ViewModels;

namespace ReadyKvm.App.Views;

public partial class DevicesView : UserControl
{
    private Drag? _drag;

    public DevicesView()
    {
        InitializeComponent();
    }

    private DevicesViewModel? ViewModel => DataContext as DevicesViewModel;

    // Moving a PC in the layout: press on it, hold the button, drag it to its new place and let go. The tile
    // follows the pointer, drawn above the others.
    private void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { DataContext: LayoutCellViewModel { MachineId: Guid id } } tile)
        {
            return;
        }

        EndDrag();
        _drag = new Drag(tile, id, e.GetPosition(LayoutItems));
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

        var offset = e.GetPosition(LayoutItems) - drag.Start;
        if (!drag.Moving)
        {
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            drag.Moving = true;
            if (ViewModel is { } devices)
            {
                devices.Dragging = true; // keep the tiles still under the pointer until it's dropped
            }

            // Draw it above everything it can pass over: the other PCs, the controls under them and the cards
            // below (each holder in turn is lifted above its neighbours).
            drag.Container = LayoutItems.ContainerFromElement(drag.Tile) as UIElement;
            for (var holder = drag.Container; holder is not null && !ReferenceEquals(holder, this);
                 holder = VisualTreeHelper.GetParent(holder) as UIElement)
            {
                if (VisualTreeHelper.GetParent(holder) is Panel)
                {
                    drag.Lifted.Add((holder, holder.ReadLocalValue(Panel.ZIndexProperty)));
                    Panel.SetZIndex(holder, Math.Max(Panel.GetZIndex(holder), 1));
                }
            }

            drag.Tile.RenderTransform = drag.Move;
            drag.Tile.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 6, Direction = 270, Opacity = 0.35 };
            drag.Tile.Opacity = 1;
            ToolTipService.SetIsEnabled(drag.Tile, false);
        }

        drag.Move.X = offset.X;
        drag.Move.Y = offset.Y;

        var target = PlaceAt(e);
        if (!ReferenceEquals(target, drag.Target))
        {
            Highlight(drag.Target, false);
            drag.Target = target is not null && !ReferenceEquals(target, drag.Container) ? target : null;
            Highlight(drag.Target, true);
        }
    }

    private void Tile_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag is not { } drag || !ReferenceEquals(sender, drag.Tile))
        {
            return;
        }

        var target = drag.Moving ? PlaceAt(e) : null; // where it's let go
        if (ReferenceEquals(target, drag.Container))
        {
            target = null;
        }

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

    /// <summary>The place in the layout under the pointer, if any.</summary>
    private FrameworkElement? PlaceAt(MouseEventArgs e)
    {
        for (var i = 0; i < LayoutItems.Items.Count; i++)
        {
            if (LayoutItems.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement container
                && new Rect(container.RenderSize).Contains(e.GetPosition(container)))
            {
                return container;
            }
        }

        return null;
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

    private sealed class Drag(Border tile, Guid id, Point start)
    {
        public Border Tile { get; } = tile;

        public Guid Id { get; } = id;

        public Point Start { get; } = start;

        public TranslateTransform Move { get; } = new();

        public bool Moving { get; set; }

        public UIElement? Container { get; set; }

        /// <summary>What was lifted to draw the tile on top, and its own drawing order before.</summary>
        public List<(UIElement Holder, object ZIndex)> Lifted { get; } = [];

        public FrameworkElement? Target { get; set; }
    }
}
