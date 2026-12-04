using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ReadyKvm.Core.Security;

namespace ReadyKvm.App.Views;

/// <summary>
/// Makes a text box a security key box: what's typed or pasted is shown in upper case with the dashes put in, so
/// they never need typing, and the blanks still to fill are drawn faintly after it (____-____-____-____), so all
/// the dashes show from the start. Set <c>views:KeyEntry.IsKey="True"</c> on a TextBox with a monospaced font.
/// </summary>
public static class KeyEntry
{
    public static readonly DependencyProperty IsKeyProperty = DependencyProperty.RegisterAttached(
        "IsKey", typeof(bool), typeof(KeyEntry), new PropertyMetadata(false, OnIsKeyChanged));

    public static bool GetIsKey(DependencyObject element) => (bool)element.GetValue(IsKeyProperty);

    public static void SetIsKey(DependencyObject element, bool value) => element.SetValue(IsKeyProperty, value);

    private static void OnIsKeyChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not TextBox box)
        {
            return;
        }

        box.TextChanged -= Reformat;
        box.Loaded -= ShowBlanks;
        if (e.NewValue is true)
        {
            box.CharacterCasing = CharacterCasing.Upper;
            box.TextChanged += Reformat;
            box.Loaded += ShowBlanks;
            if (box.IsLoaded)
            {
                ShowBlanks(box, new RoutedEventArgs());
            }
        }
    }

    private static void Reformat(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        var (text, caret) = SecurityKey.FormatWhileTyping(box.Text, box.CaretIndex);
        if (text != box.Text)
        {
            box.Text = text; // changes it again, and this time there's nothing to reformat
            box.CaretIndex = caret;
        }
    }

    /// <summary>Puts the blanks on the box (once: loading again, say after switching pages, keeps them).</summary>
    private static void ShowBlanks(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (AdornerLayer.GetAdornerLayer(box) is not { } layer)
        {
            return;
        }

        if (layer.GetAdorners(box)?.OfType<BlanksAdorner>().Any() != true)
        {
            layer.Add(new BlanksAdorner(box));
        }
    }

    /// <summary>Draws the blanks still to fill right after the box's text, in the box's font, faintly.</summary>
    private sealed class BlanksAdorner : Adorner
    {
        private readonly TextBox _box;

        public BlanksAdorner(TextBox box)
            : base(box)
        {
            _box = box;
            IsHitTestVisible = false;
            box.TextChanged += (_, _) => InvalidateVisual();
            box.SizeChanged += (_, _) => InvalidateVisual();
            box.IsVisibleChanged += (_, _) => InvalidateVisual();
            box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => InvalidateVisual()));
        }

        protected override void OnRender(DrawingContext drawing)
        {
            var blanks = SecurityKey.BlanksAfter(_box.Text);
            if (blanks.Length == 0 || !_box.IsVisible)
            {
                return;
            }

            var end = _box.GetRectFromCharacterIndex(_box.Text.Length); // where the next letter goes
            if (end.IsEmpty)
            {
                return; // not laid out yet: drawn again once it is
            }

            var brush = _box.Foreground.Clone();
            brush.Opacity = 0.4;
            var text = new FormattedText(
                blanks,
                CultureInfo.CurrentUICulture,
                _box.FlowDirection,
                new Typeface(_box.FontFamily, _box.FontStyle, _box.FontWeight, _box.FontStretch),
                _box.FontSize,
                brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            // Inside the box's border, so a scrolled or narrow box never draws over it.
            var inside = new Rect(
                _box.BorderThickness.Left,
                _box.BorderThickness.Top,
                Math.Max(0, _box.ActualWidth - _box.BorderThickness.Left - _box.BorderThickness.Right - _box.Padding.Right),
                Math.Max(0, _box.ActualHeight - _box.BorderThickness.Top - _box.BorderThickness.Bottom));
            drawing.PushClip(new RectangleGeometry(inside));
            drawing.DrawText(text, new Point(end.Left, end.Top + ((end.Height - text.Height) / 2)));
            drawing.Pop();
        }
    }
}
