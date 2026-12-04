using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Linux.Gui;

/// <summary>
/// Makes a text box a security key box: what's typed or pasted is shown in upper case with the dashes put in, so
/// they never need typing, and the blanks still to fill are drawn faintly after it (____-____-____-____), so all
/// the dashes show from the start. Set <c>gui:KeyEntry.IsKey="True"</c> on a TextBox with a monospaced font. A box
/// with a placeholder shows the placeholder until something is typed, then the blanks.
/// </summary>
internal sealed class KeyEntry
{
    public static readonly AttachedProperty<bool> IsKeyProperty =
        AvaloniaProperty.RegisterAttached<KeyEntry, TextBox, bool>("IsKey");

    static KeyEntry()
    {
        IsKeyProperty.Changed.AddClassHandler<TextBox>(OnIsKeyChanged);
    }

    private KeyEntry()
    {
    }

    public static bool GetIsKey(TextBox box) => box.GetValue(IsKeyProperty);

    public static void SetIsKey(TextBox box, bool value) => box.SetValue(IsKeyProperty, value);

    private static void OnIsKeyChanged(TextBox box, AvaloniaPropertyChangedEventArgs e)
    {
        box.TextChanged -= Reformat;
        if (e.NewValue is true)
        {
            box.TextChanged += Reformat;
            AdornerLayer.SetAdorner(box, new Blanks(box));
        }
        else if (AdornerLayer.GetAdorner(box) is Blanks)
        {
            AdornerLayer.SetAdorner(box, null);
        }
    }

    private static void Reformat(object? sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender!;
        var (text, caret) = SecurityKey.FormatWhileTyping(box.Text, box.CaretIndex);
        if (text != (box.Text ?? string.Empty))
        {
            box.Text = text; // changes it again, and this time there's nothing to reformat
            box.CaretIndex = caret;
        }
    }

    /// <summary>Draws the blanks still to fill right after the box's text, in the box's font, faintly.</summary>
    internal sealed class Blanks : Avalonia.Controls.Control
    {
        private readonly TextBox _box;

        public Blanks(TextBox box)
        {
            _box = box;
            IsHitTestVisible = false;
            box.TextChanged += (_, _) => InvalidateVisual();
            box.LayoutUpdated += (_, _) => InvalidateVisual(); // scrolled, resized, or shown: only redraws
        }

        /// <summary>What's drawn now (for tests): the blanks after the text, or nothing.</summary>
        public string Shown => _box.IsEffectivelyVisible && !(string.IsNullOrEmpty(_box.Text) && !string.IsNullOrEmpty(_box.PlaceholderText))
            ? SecurityKey.BlanksAfter(_box.Text)
            : string.Empty;

        public override void Render(DrawingContext context)
        {
            var blanks = Shown;
            if (blanks.Length == 0
                || _box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter
                || presenter.TranslatePoint(default, this) is not { } origin)
            {
                return;
            }

            var end = presenter.TextLayout.HitTestTextPosition((_box.Text ?? string.Empty).Length); // where the next letter goes
            var text = new FormattedText(
                blanks,
                CultureInfo.CurrentUICulture,
                _box.FlowDirection,
                new Typeface(_box.FontFamily, _box.FontStyle, _box.FontWeight, _box.FontStretch),
                _box.FontSize,
                _box.Foreground);

            // Inside the text area, so a scrolled or narrow box never draws over its border.
            var inside = new Rect(origin, presenter.Bounds.Size);
            var scroller = presenter.FindAncestorOfType<ScrollViewer>();
            if (scroller is not null && scroller.TranslatePoint(default, this) is { } view)
            {
                inside = new Rect(view, scroller.Bounds.Size);
            }

            using (context.PushClip(inside))
            using (context.PushOpacity(0.4))
            {
                context.DrawText(text, new Point(origin.X + end.X, origin.Y + end.Y + ((end.Height - text.Height) / 2)));
            }
        }
    }
}
