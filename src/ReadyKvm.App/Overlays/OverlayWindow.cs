using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ReadyKvm.App.Services;

namespace ReadyKvm.App.Overlays;

/// <summary>
/// A borderless, topmost, never-activated tool window placed in physical screen pixels.
/// The background is almost (not fully) transparent so it still receives mouse and drag events.
/// </summary>
public class OverlayWindow : Window
{
    private IntPtr _handle;
    private bool _clickThrough;

    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        Width = 1;
        Height = 1;
        Left = -32000;
        Top = -32000;
    }

    public IntPtr Handle => _handle;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        NativeMethods.SetExtendedStyle(_handle, NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
        ApplyClickThrough();
    }

    /// <summary>When true, mouse input passes through the window to whatever is below it.</summary>
    public bool ClickThrough
    {
        get => _clickThrough;
        set
        {
            _clickThrough = value;
            ApplyClickThrough();
        }
    }

    /// <summary>Shows the window with its top-left corner at (x, y), sized in physical pixels.</summary>
    public void PlacePhysical(int x, int y, int width, int height)
    {
        if (!IsVisible)
        {
            Show();
        }

        NativeMethods.SetWindowPos(_handle, NativeMethods.HWND_TOPMOST, x, y, width, height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    /// <summary>Moves the window without resizing it.</summary>
    public void MovePhysical(int x, int y) =>
        NativeMethods.SetWindowPos(_handle, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOSIZE);

    private void ApplyClickThrough()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        if (_clickThrough)
        {
            NativeMethods.SetExtendedStyle(_handle, NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_LAYERED);
        }
        else
        {
            NativeMethods.SetExtendedStyle(_handle, 0, NativeMethods.WS_EX_TRANSPARENT);
        }
    }
}
