using System.Globalization;
using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;

namespace ReadyKvm.Linux.Display;

/// <summary>
/// Finds this PC's monitor layout. Other PCs track the pointer in these coordinates, so they must match what
/// the desktop uses. Sources, in order: a size set with "readykvm screen", the X server (also present on
/// GNOME and KDE Wayland through Xwayland), then the monitors the kernel reports.
/// </summary>
internal static class LinuxDisplays
{
    private static readonly ScreenRect DefaultScreen = ScreenRect.FromSize(0, 0, 1920, 1080);

    /// <summary>Reads the monitors. <paramref name="source"/> says where they came from.</summary>
    public static IReadOnlyList<ScreenRect> Detect(string? overrideFile, out string source)
    {
        if (overrideFile is not null && ReadOverride(overrideFile) is { Count: > 0 } custom)
        {
            source = "set with 'readykvm screen'";
            return custom;
        }

        try
        {
            if (XRandr.GetMonitors() is { Count: > 0 } x)
            {
                source = "from the X server";
                return x;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // No X libraries (e.g. a minimal system); try the kernel.
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not ask the X server for the monitor layout: {ex.Message}");
        }

        if (FromKernel() is { Count: > 0 } kernel)
        {
            source = "from the kernel (rotation and arrangement unknown; use 'readykvm screen' if the pointer lands in the wrong place)";
            return kernel;
        }

        source = "default (use 'readykvm screen' to set your screen size)";
        return [DefaultScreen];
    }

    /// <summary>Parses "1920x1080" or several monitors as "WxH+X+Y" separated by spaces or commas.</summary>
    public static IReadOnlyList<ScreenRect>? Parse(string text)
    {
        var result = new List<ScreenRect>();
        foreach (var part in text.Split([' ', ',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var plus = part.Split('+');
            var size = plus[0].Split('x', 'X');
            if (size.Length != 2
                || !int.TryParse(size[0], NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                || !int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                || w < 100 || h < 100 || w > 32768 || h > 32768)
            {
                return null;
            }

            int x = 0, y = 0;
            if (plus.Length == 3)
            {
                if (!int.TryParse(plus[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out x)
                    || !int.TryParse(plus[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out y))
                {
                    return null;
                }
            }
            else if (plus.Length != 1)
            {
                return null;
            }
            else if (result.Count > 0)
            {
                x = result[^1].Right; // no position given: place it to the right of the previous one
            }

            result.Add(ScreenRect.FromSize(x, y, w, h));
        }

        return result.Count > 0 ? result : null;
    }

    private static IReadOnlyList<ScreenRect>? ReadOverride(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Connected monitors and their preferred mode from /sys/class/drm, placed side by side.</summary>
    private static List<ScreenRect> FromKernel()
    {
        var result = new List<ScreenRect>();
        try
        {
            foreach (var connector in Directory.GetDirectories("/sys/class/drm", "card*-*").Order(StringComparer.Ordinal))
            {
                var status = Path.Combine(connector, "status");
                var modes = Path.Combine(connector, "modes");
                if (!File.Exists(status) || File.ReadAllText(status).Trim() != "connected" || !File.Exists(modes))
                {
                    continue;
                }

                var first = File.ReadLines(modes).FirstOrDefault();
                if (first is not null && Parse(first) is [var mode])
                {
                    var x = result.Count > 0 ? result[^1].Right : 0;
                    result.Add(ScreenRect.FromSize(x, 0, mode.Width, mode.Height));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not available.
        }

        return result;
    }

    /// <summary>Reads monitors with the XRandR 1.5 monitor list (what desktops use to place panels and windows).</summary>
    private static class XRandr
    {
        private const string X11 = "libX11.so.6";
        private const string Xrandr = "libXrandr.so.2";

        // Xlib's default error handler ends the process. Keep our own (and keep it alive).
        private static readonly XErrorHandler IgnoreErrors = (_, _) => 0;
        private static readonly object Gate = new();
        private static bool _handlerSet;

        private delegate int XErrorHandler(IntPtr display, IntPtr error);

        public static List<ScreenRect> GetMonitors()
        {
            lock (Gate)
            {
                return GetMonitorsLocked();
            }
        }

        private static List<ScreenRect> GetMonitorsLocked()
        {
            var result = new List<(ScreenRect Rect, bool Primary)>();
            if (!_handlerSet)
            {
                XSetErrorHandler(IgnoreErrors);
                _handlerSet = true;
            }

            var display = XOpenDisplay(null);
            if (display == IntPtr.Zero)
            {
                return [];
            }

            try
            {
                var monitors = XRRGetMonitors(display, XDefaultRootWindow(display), 1, out var count);
                if (monitors == IntPtr.Zero)
                {
                    return [];
                }

                try
                {
                    var size = Marshal.SizeOf<XRRMonitorInfo>();
                    for (var i = 0; i < count; i++)
                    {
                        var info = Marshal.PtrToStructure<XRRMonitorInfo>(monitors + (i * size));
                        if (info.Width > 0 && info.Height > 0)
                        {
                            result.Add((ScreenRect.FromSize(info.X, info.Y, info.Width, info.Height), info.Primary != 0));
                        }
                    }
                }
                finally
                {
                    XRRFreeMonitors(monitors);
                }
            }
            finally
            {
                XCloseDisplay(display);
            }

            return result.OrderByDescending(m => m.Primary).ThenBy(m => m.Rect.Left).ThenBy(m => m.Rect.Top).Select(m => m.Rect).ToList();
        }

        [DllImport(X11)]
        private static extern IntPtr XSetErrorHandler(XErrorHandler handler);

        [DllImport(X11)]
        private static extern IntPtr XOpenDisplay(string? name);

        [DllImport(X11)]
        private static extern int XCloseDisplay(IntPtr display);

        [DllImport(X11)]
        private static extern IntPtr XDefaultRootWindow(IntPtr display);

        [DllImport(Xrandr)]
        private static extern IntPtr XRRGetMonitors(IntPtr display, IntPtr window, int getActive, out int count);

        [DllImport(Xrandr)]
        private static extern void XRRFreeMonitors(IntPtr monitors);
    }
}

/// <summary>XRRMonitorInfo (56 bytes on 64-bit).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XRRMonitorInfo
{
    public nuint Name;
    public int Primary;
    public int Automatic;
    public int OutputCount;
    public int X;
    public int Y;
    public int Width;
    public int Height;
    public int WidthMm;
    public int HeightMm;
    public IntPtr Outputs;
}
