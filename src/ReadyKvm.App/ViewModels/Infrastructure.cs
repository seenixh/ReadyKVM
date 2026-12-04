using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ReadyKvm.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// Tells bindings that every property may have changed, and buttons to ask their commands again whether they can
    /// run (WPF only asks after keyboard or mouse input, so a button enabled by background work, such as "Download
    /// and install" after an update check, looked disabled until clicked).
    /// </summary>
    protected void RaiseAll()
    {
        OnPropertyChanged(string.Empty);
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            CommandManager.InvalidateRequerySuggested();
        }
        else
        {
            dispatcher.BeginInvoke(CommandManager.InvalidateRequerySuggested); // the buttons' own thread
        }
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);
}

/// <summary>Coalesces bursts of refresh requests (from any thread) into one UI-thread refresh.</summary>
internal sealed class UiThrottle
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;

    public UiThrottle(Dispatcher dispatcher, TimeSpan delay, Action action)
    {
        _dispatcher = dispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = delay };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            action();
        };
    }

    public void Request() => _dispatcher.BeginInvoke(() =>
    {
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    });
}

/// <summary>Extracts and caches the icons of executables for the auto-disable list.</summary>
internal static class AppIconCache
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        return Cache.GetOrAdd(path, p =>
        {
            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(p);
                if (icon is null)
                {
                    return null;
                }

                var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch
            {
                return null;
            }
        });
    }
}
