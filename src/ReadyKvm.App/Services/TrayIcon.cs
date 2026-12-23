using System.Diagnostics;
using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace ReadyKvm.App.Services;

/// <summary>Notification-area icon with a quick menu. Ready KVM keeps running here when its window is closed.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _pauseItem;
    private readonly Forms.ToolStripMenuItem _statusItem;
    private string? _balloonPath;
    private Action? _balloonAction;

    public TrayIcon(Action open, Action<bool> setPaused, Action returnHome, Action lockAll, Action exit)
    {
        var menu = new Forms.ContextMenuStrip();
        _statusItem = new Forms.ToolStripMenuItem("Ready KVM") { Enabled = false };
        var openItem = new Forms.ToolStripMenuItem("Open Ready KVM", null, (_, _) => open());
        openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
        var homeItem = new Forms.ToolStripMenuItem("Bring pointer back to this PC", null, (_, _) => returnHome());
        var lockItem = new Forms.ToolStripMenuItem("Lock all PCs", null, (_, _) => lockAll());
        _pauseItem = new Forms.ToolStripMenuItem("Pause sharing on this PC") { CheckOnClick = true };
        _pauseItem.Click += (_, _) => setPaused(_pauseItem.Checked);
        var exitItem = new Forms.ToolStripMenuItem("Exit", null, (_, _) => exit());

        menu.Items.AddRange([_statusItem, new Forms.ToolStripSeparator(), openItem, homeItem, _pauseItem, lockItem, new Forms.ToolStripSeparator(), exitItem]);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Ready KVM",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                open();
            }
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonAction is { } action)
            {
                action();
            }
            else if (_balloonPath is { } path && (Directory.Exists(path) || File.Exists(path)))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                open();
            }
        };
    }

    public void SetStatus(string status, bool paused)
    {
        var text = $"Ready KVM · {status}";
        _icon.Text = text.Length > 127 ? text[..127] : text;
        _statusItem.Text = status;
        _pauseItem.Checked = paused;
    }

    /// <param name="openPath">Folder or file to open when the notification is clicked.</param>
    /// <param name="onClick">Or something else to do when it is clicked.</param>
    public void ShowNotification(string title, string message, string? openPath, Action? onClick = null)
    {
        _balloonPath = openPath;
        _balloonAction = onClick;
        _icon.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/readykvm.ico"));
        using var stream = resource!.Stream;
        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }
}
