using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Gui.ViewModels;

namespace ReadyKvm.Linux.Gui;

/// <summary>The window's way to the desktop (clipboard, file manager, folder picker) and to systemd.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxDesktop(string dataDir, Func<TopLevel?> window) : IDesktop
{
    public string LogFolder => Path.Combine(dataDir, "logs");

    public string SettingsFolder => dataDir;

    public async Task CopyTextAsync(string text)
    {
        var clipboard = window()?.Clipboard ?? throw new InvalidOperationException("The clipboard isn't available.");
        await clipboard.SetTextAsync(text);
    }

    public void Open(string pathOrUrl)
    {
        var opener = Tools.Find("xdg-open") ?? throw new InvalidOperationException($"Couldn't open {pathOrUrl}: xdg-open isn't installed.");
        var start = new ProcessStartInfo(opener) { UseShellExecute = false };
        start.ArgumentList.Add(pathOrUrl);
        using var process = Process.Start(start);
    }

    public async Task<string?> PickFolderAsync(string? current)
    {
        var storage = window()?.StorageProvider ?? throw new InvalidOperationException("Folders can't be chosen here.");
        var start = current is not null && Directory.Exists(current) ? await storage.TryGetFolderFromPathAsync(current) : null;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Save files from other PCs in",
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public Task<bool> ConfirmAsync(string title, string text, string goAhead, string notNow) =>
        Dispatcher.UIThread.InvokeAsync(() => window() is Window owner
            ? new ConfirmWindow(title, text, goAhead, notNow).ShowDialog<bool>(owner)
            : throw new InvalidOperationException("There's no window to ask in."));

    public async Task<string?> PickSaveFileAsync(string title, string name)
    {
        var storage = window()?.StorageProvider ?? throw new InvalidOperationException("Files can't be saved from here.");
        if (!storage.CanSave)
        {
            // No file dialog on this desktop: next to the user's other files.
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), name);
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = name,
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType("Text file") { Patterns = ["*.txt"], MimeTypes = ["text/plain"] }],
            SuggestedStartLocation = await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Desktop),
        });
        return file?.TryGetLocalPath();
    }

    public Task SaveLogsAsync(string path, IReadOnlyList<string>? service) => Task.Run(() => LinuxReports.Save(dataDir, path, service));

    public async Task<bool?> StartsAtLoginAsync() => await ServiceEnabledAsync() switch
    {
        "enabled" => true,
        "disabled" => false,
        _ => null,
    };

    public async Task SetStartsAtLoginAsync(bool enabled) => await SystemctlAsync(enabled ? "enable" : "disable");

    public async Task StartServiceAsync(bool restart = false)
    {
        if (await ServiceEnabledAsync() is "enabled" or "disabled")
        {
            await SystemctlAsync(restart ? "restart" : "start");
            return;
        }

        if (restart)
        {
            throw new InvalidOperationException("Ready KVM isn't installed as a background service, so it can't be restarted from here.");
        }

        // Not installed as a service: run it in its own session, so it outlives this window.
        var start = new ProcessStartInfo(Tools.Find("setsid") ?? AppInfo.ProgramPath()) { UseShellExecute = false };
        if (start.FileName != AppInfo.ProgramPath())
        {
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add(AppInfo.ProgramPath());
        }

        start.ArgumentList.Add("run");
        using var process = Process.Start(start);
    }

    public IReadOnlyList<string> RecentActivity(int lines) => AppInfo.TailLines(Path.Combine(LogFolder, "readykvm.log"), lines);

    public void Restart()
    {
        var start = new ProcessStartInfo(AppInfo.InstalledProgram() ?? AppInfo.ProgramPath()) { UseShellExecute = false };
        start.ArgumentList.Add("gui");
        start.ArgumentList.Add("--restart");
        Log.Info($"Restarting the window from {start.FileName}");
        using (Process.Start(start))
        {
        }

        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>"enabled", "disabled"... or null when systemd or the service isn't there.</summary>
    private static async Task<string?> ServiceEnabledAsync()
    {
        if (Tools.Find("systemctl") is not { } systemctl)
        {
            return null;
        }

        var result = await Tools.RunAsync(systemctl, ["--user", "is-enabled", AppInfo.ServiceName]);
        var state = result.Output is null ? null : Encoding.UTF8.GetString(result.Output).Trim();
        return state is "enabled" or "disabled" or "static" or "linked" ? state : null;
    }

    private static async Task SystemctlAsync(string verb)
    {
        var systemctl = Tools.Find("systemctl") ?? throw new InvalidOperationException("systemctl isn't available on this PC.");
        var result = await Tools.RunAsync(systemctl, ["--user", verb, AppInfo.ServiceName], timeout: TimeSpan.FromSeconds(20));
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"systemctl --user {verb} {AppInfo.ServiceName} {result.Problem}");
        }
    }
}
