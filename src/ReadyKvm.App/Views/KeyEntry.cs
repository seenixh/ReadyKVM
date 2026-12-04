using System.Windows;
using System.Windows.Controls;
using ReadyKvm.Core.Security;

namespace ReadyKvm.App.Views;

/// <summary>
/// Makes a text box a security key box: what's typed or pasted is shown in upper case with the dashes put in
/// (XXXX-XXXX-XXXX-XXXX), so they never need typing. Set <c>views:KeyEntry.IsKey="True"</c> on the TextBox.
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
        if (e.NewValue is true)
        {
            box.CharacterCasing = CharacterCasing.Upper;
            box.TextChanged += Reformat;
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
}
