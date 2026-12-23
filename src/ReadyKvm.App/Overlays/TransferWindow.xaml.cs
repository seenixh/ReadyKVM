using System.Windows;
using System.Windows.Threading;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Windows.Input;

namespace ReadyKvm.App.Overlays;

/// <summary>
/// Shows how far copied files are on their way to this PC's clipboard, at the bottom right of the screen, with a Cancel
/// button. Only for copies that take a moment, and it never takes the keyboard from the app in use.
/// </summary>
public partial class TransferWindow : OverlayWindow
{
    private static readonly TimeSpan ShowAfter = TimeSpan.FromMilliseconds(600);
    private readonly DispatcherTimer _show;
    private readonly Action _cancel;
    private ClipboardTransfer? _transfer;
    private DateTime _started;

    public TransferWindow(Action cancel)
    {
        InitializeComponent();
        _cancel = cancel;
        _show = new DispatcherTimer { Interval = ShowAfter };
        _show.Tick += (_, _) =>
        {
            _show.Stop();
            if (_transfer is { Done: false })
            {
                Place();
            }
        };
    }

    public void Update(ClipboardTransfer transfer)
    {
        if (transfer.Done)
        {
            _transfer = null;
            _show.Stop();
            Hide();
            return;
        }

        if (_transfer is null)
        {
            _started = DateTime.UtcNow;
            CancelButton.IsEnabled = true;
            _show.Start();
        }

        _transfer = transfer;
        TitleText.Text = $"Copying {transfer.What}";
        Progress.Value = transfer.Progress;
        DetailText.Text = $"From {transfer.SourceName} · {transfer.Progress:P0} of {FileSize.Format(transfer.TotalBytes)}{Remaining(transfer)}";
    }

    private string Remaining(ClipboardTransfer transfer)
    {
        var so = DateTime.UtcNow - _started;
        if (so < TimeSpan.FromSeconds(3) || transfer.Progress < 0.02)
        {
            return string.Empty; // too early to tell
        }

        var left = so * ((1 - transfer.Progress) / transfer.Progress);
        return left < TimeSpan.FromSeconds(5) ? " · almost done"
            : left < TimeSpan.FromSeconds(90) ? $" · about {Math.Ceiling(left.TotalSeconds / 5) * 5:0} s left"
            : $" · about {Math.Ceiling(left.TotalMinutes):0} min left";
    }

    /// <summary>At the bottom right of the screen the pointer is on, above the taskbar.</summary>
    private void Place()
    {
        Show();
        UpdateLayout();
        var pointer = DisplayInfo.GetCursorPosition();
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pointer.X, pointer.Y)).WorkingArea;
        MovePhysical(area.Left, area.Top); // onto that screen first, so the window gets that screen's scale
        UpdateLayout();
        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        MovePhysical(area.Right - (int)(ActualWidth * scale.DpiScaleX) - 4, area.Bottom - (int)(ActualHeight * scale.DpiScaleY) - 4);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        _cancel();
    }
}

/// <summary>"1.2 GB"</summary>
internal static class FileSize
{
    public static string Format(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };
}
