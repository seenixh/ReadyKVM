using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace ReadyKvm.Linux.Gui;

internal partial class GuiApp : Application
{
    /// <summary>Makes the window once Avalonia is ready (not set when tests draw the pages).</summary>
    public static Func<Window>? CreateMainWindow { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && CreateMainWindow is { } create)
        {
            desktop.MainWindow = create();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
