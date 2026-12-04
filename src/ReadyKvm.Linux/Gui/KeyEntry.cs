using Avalonia;
using Avalonia.Controls;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Linux.Gui;

/// <summary>
/// Makes a text box a security key box: what's typed or pasted is shown in upper case with the dashes put in
/// (XXXX-XXXX-XXXX-XXXX), so they never need typing. Set <c>gui:KeyEntry.IsKey="True"</c> on the TextBox.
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
}
