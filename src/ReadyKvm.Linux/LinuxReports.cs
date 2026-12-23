using System.Runtime.InteropServices;
using System.Text.Json;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Updates;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux;

/// <summary>Saves the logs to one file to send, for the window and the "readykvm logs" command.</summary>
internal static class LinuxReports
{
    /// <summary>"Ubuntu 26.04 LTS, X64, GNOME (Wayland)"</summary>
    public static string SystemText
    {
        get
        {
            var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") is { Length: > 0 } d ? d : "unknown desktop";
            var display = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ? "X11" : "Wayland";
            return $"{RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}, {desktop} ({display})";
        }
    }

    public static string IssueUrl => LogReport.IssueUrl(AppLinks.IssuesUrl, AppInfo.Version, SystemText, "In Ready KVM: Settings › Problems and logs › Save logs…");

    /// <summary>Saves them to <paramref name="path"/>. Throws, saying why, if it can't.</summary>
    /// <param name="service">What the background service says about itself (null: it isn't running).</param>
    public static void Save(string dataDir, string path, IReadOnlyList<string>? service)
    {
        KeepNamesOut(dataDir);
        var installed = AppInfo.InstalledProgram() is { } program && program == AppInfo.ProgramPath();
        List<string> about =
        [
            $"Ready KVM {AppInfo.Version} for Linux ({(installed ? "installed" : "run from another folder")}), {RuntimeInformation.FrameworkDescription}",
            SystemText,
            .. service ?? ["The background service isn't running."],
        ];
        var logs = Path.Combine(dataDir, "logs");
        LogReport.Save(path, about,
        [
            Section("The service's log (oldest first)", "readykvm.log"),
            Section("The window's log", "window.log"),
            Section("The logs of updates", "update.log"),
        ]);
        Log.Info("The logs were saved to a file, to send");

        LogSection Section(string title, string name)
        {
            var file = Path.Combine(logs, name);
            return new LogSection(title, [Log.PreviousPath(file), file]);
        }
    }

    /// <summary>This process may not be the one that has the settings: the names to mask are read from their file.</summary>
    private static void KeepNamesOut(string dataDir)
    {
        try
        {
            var file = Path.Combine(dataDir, SettingsStore.FileName);
            if (File.Exists(file) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), AppSettings.JsonOptions) is { } settings)
            {
                SettingsStore.KeepNamesOutOfLog(settings);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"The settings couldn't be read to find the names to mask: {ex.Message}");
        }
    }
}
