using Avalonia.Controls;

namespace ReadyKvm.Linux.Gui;

/// <summary>A question with two answers. Its result is true only for the first; Enter, Esc and closing it mean the second.</summary>
internal partial class ConfirmWindow : Window
{
    public ConfirmWindow()
    {
        InitializeComponent();
    }

    public ConfirmWindow(string title, string text, string goAhead, string notNow)
        : this()
    {
        Heading.Text = title;
        Message.Text = text;
        GoAhead.Content = goAhead;
        GoAhead.Click += (_, _) => Close(true);
        NotNow.Content = notNow;
        NotNow.Click += (_, _) => Close(false);
        Opened += (_, _) => NotNow.Focus();
    }
}
