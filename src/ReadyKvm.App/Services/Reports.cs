using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using ReadyKvm.Core;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Windows;
using ReadyKvm.Windows.Updates;
using Forms = System.Windows.Forms;

namespace ReadyKvm.App.Services;

/// <summary>Saves the logs to one file to send, and says where that file is.</summary>
internal static class Reports
{
    /// <summary>The Windows service and the input helper write their logs here: they don't belong to one user.</summary>
    public static string ServiceLogFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Ready KVM", "logs");

    /// <summary>Asks where, and saves the logs there. Null when canceled or it couldn't be saved.</summary>
    public static async Task<string?> SaveAsync(ReadyKvmHost host, string version, string helper)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save Ready KVM's logs",
            Filter = "Text file (*.txt)|*.txt",
            FileName = LogReport.FileName,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog() != true)
        {
            return null;
        }

        var path = dialog.FileName;
        try
        {
            await Task.Run(() => LogReport.Save(path, About(host, version, helper), Sections(host)));
        }
        catch (Exception ex)
        {
            Log.Error("The logs couldn't be saved", ex);
            Say("The logs couldn't be saved", ex.Message, null);
            return null;
        }

        Log.Info("The logs were saved to a file, to send");
        return path;
    }

    /// <summary>A message with an OK button, and Show in folder when it's about a file.</summary>
    public static void Say(string title, string text, string? file)
    {
        var ok = Forms.TaskDialogButton.OK;
        var show = new Forms.TaskDialogButton("Show in folder");
        var page = new Forms.TaskDialogPage
        {
            Caption = "Ready KVM",
            Heading = title,
            Text = text,
            Icon = file is null ? Forms.TaskDialogIcon.Warning : Forms.TaskDialogIcon.Information,
            AllowCancel = true,
            DefaultButton = ok,
        };
        if (file is not null)
        {
            page.Buttons.Add(show);
        }

        page.Buttons.Add(ok);
        if (Show(page) == show)
        {
            ShowInFolder(file!);
        }
    }

    /// <summary>A warning with two buttons; true if the user goes ahead. Enter and Esc don't.</summary>
    public static bool Ask(string title, string text, string goAhead, string notNow)
    {
        var yes = new Forms.TaskDialogButton(goAhead);
        var no = new Forms.TaskDialogButton(notNow);
        var page = new Forms.TaskDialogPage
        {
            Caption = "Ready KVM",
            Heading = title,
            Text = text,
            Icon = Forms.TaskDialogIcon.Warning,
            AllowCancel = true,
            Buttons = { yes, no },
            DefaultButton = no,
        };
        return Show(page) == yes;
    }

    private static Forms.TaskDialogButton Show(Forms.TaskDialogPage page)
    {
        var owner = Application.Current.MainWindow is { IsVisible: true } window ? new WindowInteropHelper(window).Handle : IntPtr.Zero;
        return owner == IntPtr.Zero ? Forms.TaskDialog.ShowDialog(page) : Forms.TaskDialog.ShowDialog(owner, page);
    }

    public static void ShowInFolder(string file) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });

    private static IEnumerable<string> About(ReadyKvmHost host, string version, string helper)
    {
        var kind = ProjectLinks.IsTestCopy ? "a test copy" : ServiceSetup.CanInstallFromHere() ? "installed" : "run from another folder";
        yield return $"Ready KVM {version} ({kind}{(ProjectLinks.IsElevated ? ", running as administrator" : string.Empty)}), {RuntimeInformation.FrameworkDescription}";
        yield return WindowsInfo.Text;
        yield return $"Input helper: {helper}";
        foreach (var line in host.DescribeForReport())
        {
            yield return line;
        }
    }

    private static IEnumerable<LogSection> Sections(ReadyKvmHost host)
    {
        if (Log.FilePath is { } log)
        {
            yield return new LogSection("The app's log (oldest first)", [Log.PreviousPath(log), log]);
        }

        var service = Path.Combine(ServiceLogFolder, "service.log");
        var helper = Path.Combine(ServiceLogFolder, "lockscreen-helper.log");
        yield return new LogSection("The Windows service and the input helper", [Log.PreviousPath(service), service, Log.PreviousPath(helper), helper]);
        yield return new LogSection("The logs of updates the app installed", SetupLogs(host));
    }

    private static IReadOnlyList<string> SetupLogs(ReadyKvmHost host)
    {
        try
        {
            var folder = ProjectLinks.IsTestCopy ? Path.Combine(host.DataDirectory, "Updates") : GitHubUpdates.DefaultDownloadFolder;
            return Directory.Exists(folder) ? Directory.GetFiles(folder, "*.log").OrderBy(File.GetLastWriteTimeUtc).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
