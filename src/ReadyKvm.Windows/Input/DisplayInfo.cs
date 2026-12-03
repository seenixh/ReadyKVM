using System.Runtime.InteropServices;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Windows.Native;

namespace ReadyKvm.Windows.Input;

/// <summary>Reads this PC's monitor layout in physical pixels (the process is per-monitor DPI aware).</summary>
public static class DisplayInfo
{
    public static IReadOnlyList<ScreenRect> GetMonitors()
    {
        var monitors = new List<(ScreenRect Rect, bool Primary)>();
        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr handle, IntPtr _, ref Win32.RECT _, IntPtr _) =>
        {
            var info = new Win32.MONITORINFOEX { cbSize = Marshal.SizeOf<Win32.MONITORINFOEX>() };
            if (Win32.GetMonitorInfo(handle, ref info))
            {
                var r = info.rcMonitor;
                monitors.Add((new ScreenRect(r.Left, r.Top, r.Right, r.Bottom), (info.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0));
            }

            return true;
        }, IntPtr.Zero);

        if (monitors.Count == 0)
        {
            var x = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            var y = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            var w = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
            var h = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
            return [ScreenRect.FromSize(x, y, w, h)];
        }

        // Primary monitor first: it is where the cursor is parked while controlling another PC.
        return monitors.OrderByDescending(m => m.Primary).Select(m => m.Rect).ToList();
    }

    public static ScreenPoint GetCursorPosition() =>
        Win32.GetCursorPos(out var p) ? new ScreenPoint(p.X, p.Y) : default;

    public static void SetCursorPosition(ScreenPoint point) => Win32.SetCursorPos(point.X, point.Y);

    public static bool IsKeyPhysicallyDown(int vk) => (Win32.GetAsyncKeyState(vk) & 0x8000) != 0;
}
