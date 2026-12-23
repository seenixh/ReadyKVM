using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Updates;

namespace ReadyKvm.Linux.Gui.ViewModels;

internal abstract class ViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Every property changed (after new status arrives).</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

/// <summary>A button's action. It can't run twice at once, and a failure is shown rather than lost.</summary>
internal sealed class Command : ICommand
{
    private readonly Func<Task> _run;
    private readonly Func<bool>? _canRun;
    private bool _running;

    public Command(Func<Task> run, Func<bool>? canRun = null)
    {
        _run = run;
        _canRun = canRun;
    }

    public Command(Action run, Func<bool>? canRun = null)
        : this(() =>
        {
            run();
            return Task.CompletedTask;
        }, canRun)
    {
    }

    public event EventHandler? CanExecuteChanged;

    /// <summary>Where a failure's message goes (the window shows it).</summary>
    public Action<string>? OnFailed { get; init; }

    public bool CanExecute(object? parameter) => !_running && (_canRun?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _running = true;
        Refresh();
        try
        {
            await _run();
        }
        catch (Exception ex)
        {
            Log.Warn($"Window: {ex.Message}");
            OnFailed?.Invoke(ex.Message);
        }
        finally
        {
            _running = false;
            Refresh();
        }
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>The way to the background service.</summary>
internal interface IServiceLink
{
    /// <summary>The service's answer, or null if it isn't running.</summary>
    Task<ControlResponse?> SendAsync(ControlRequest request);
}

internal sealed class SocketServiceLink(string socketPath) : IServiceLink
{
    public async Task<ControlResponse?> SendAsync(ControlRequest request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await ControlClient.SendAsync(socketPath, request, timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException)
        {
            return null;
        }
    }
}

/// <summary>What the window needs from the desktop and the system.</summary>
internal interface IDesktop
{
    Task CopyTextAsync(string text);

    /// <summary>Opens a folder in the file manager, or a link in the browser.</summary>
    void Open(string pathOrUrl);

    Task<string?> PickFolderAsync(string? current);

    /// <summary>Asks where to save a text file; null if canceled.</summary>
    Task<string?> PickSaveFileAsync(string title, string name);

    /// <summary>Asks in a window of its own whether to go ahead.</summary>
    Task<bool> ConfirmAsync(string title, string text, string goAhead, string notNow);

    /// <summary>Saves the logs to one file. <paramref name="service"/>: what the service says about itself, if it runs.</summary>
    Task SaveLogsAsync(string path, IReadOnlyList<string>? service);

    /// <summary>Whether the background service starts at login; null if it isn't installed.</summary>
    Task<bool?> StartsAtLoginAsync();

    Task SetStartsAtLoginAsync(bool enabled);

    /// <summary>Starts the background service (or restarts it).</summary>
    Task StartServiceAsync(bool restart = false);

    /// <summary>The last lines of the service's log.</summary>
    IReadOnlyList<string> RecentActivity(int lines);

    string LogFolder { get; }

    /// <summary>Where the settings are.</summary>
    string SettingsFolder { get; }

    /// <summary>Starts the (just updated) window again and closes this one.</summary>
    void Restart();
}

/// <summary>Ready KVM's updates (see <see cref="Updates.LinuxUpdater"/>).</summary>
internal interface IUpdates
{
    string CurrentVersion { get; }

    /// <summary>When it was last checked, and the version that's skipped.</summary>
    UpdateMemory Memory { get; }

    Task<UpdateInfo?> CheckAsync(CancellationToken ct);

    /// <summary>Don't remind about this version (null: about none).</summary>
    void Skip(string? version);

    /// <summary>How the update went that this window was opened after: said once.</summary>
    (bool Installed, string Text)? TakeOutcome();

    /// <param name="goAhead">Asked once the update is downloaded: whether to install it now.</param>
    Task InstallAsync(UpdateInfo update, IProgress<UpdateProgress> status, Func<Task<bool>>? goAhead, CancellationToken ct);
}

/// <summary>What the updater is doing. <paramref name="Fraction"/>: how far it is, from 0 to 1, if that's known.</summary>
internal readonly record struct UpdateProgress(string Text, double? Fraction = null, bool CanCancel = false);

/// <summary>The update is downloaded, but the user doesn't want it installed right now.</summary>
internal sealed class UpdateNotNowException() : Exception(UpdateWarning.Downloaded);
