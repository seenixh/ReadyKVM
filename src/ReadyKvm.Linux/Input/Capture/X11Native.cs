using System.Runtime.InteropServices;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>The parts of Xlib, XInput 2 and XKB the X11 capture uses (64-bit layouts).</summary>
internal static unsafe class X11Native
{
    public const string X11 = "libX11.so.6";
    public const string Xi = "libXi.so.6";

    public const int GenericEvent = 35;
    public const int GrabModeAsync = 1;
    public const int GrabSuccess = 0;
    public const uint ButtonPressMask = 1 << 2, ButtonReleaseMask = 1 << 3, PointerMotionMask = 1 << 6;
    public const uint XkbUseCoreKbd = 0x100;

    public const int XIAllDevices = 0, XIAllMasterDevices = 1;
    public const int XI_HierarchyChanged = 11;
    public const int XI_RawKeyPress = 13, XI_RawKeyRelease = 14, XI_RawButtonPress = 15, XI_RawButtonRelease = 16, XI_RawMotion = 17;
    public const int XIValuatorClass = 2, XIScrollClass = 3;
    public const int XIModeAbsolute = 1;
    public const int XIScrollTypeVertical = 1;
    public const int XIPointerEmulated = 1 << 16;

    // XEvent is a union of 24 longs; the generic-event cookie lies over its start.
    public const int XEventSize = 192;
    public const int CookieExtension = 32, CookieEvtype = 36, CookieData = 48;

    // XIRawEvent.
    public const int RawSourceId = 52, RawDetail = 56, RawFlags = 60, RawMaskLength = 64, RawMask = 72, RawValues = 80;

    // XIDeviceInfo (40 bytes) and the class infos.
    public const int DeviceInfoSize = 40;
    public const int DeviceId = 0, DeviceName = 8, DeviceNumClasses = 28, DeviceClasses = 32;
    public const int ClassType = 0, ClassNumber = 8, ValuatorMode = 52, ScrollType = 12, ScrollIncrement = 16;

    public delegate int ErrorHandler(IntPtr display, IntPtr error);

    [StructLayout(LayoutKind.Sequential)]
    public struct XIEventMask
    {
        public int DeviceId;
        public int MaskLength;
        public byte* Mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XColor
    {
        public nuint Pixel;
        public ushort Red;
        public ushort Green;
        public ushort Blue;
        public byte Flags;
        public byte Pad;
    }

    [DllImport(X11)]
    public static extern int XInitThreads();

    [DllImport(X11)]
    public static extern IntPtr XSetErrorHandler(ErrorHandler handler);

    [DllImport(X11)]
    public static extern IntPtr XOpenDisplay(string? name);

    [DllImport(X11)]
    public static extern int XCloseDisplay(IntPtr display);

    [DllImport(X11)]
    public static extern nuint XDefaultRootWindow(IntPtr display);

    [DllImport(X11)]
    public static extern int XConnectionNumber(IntPtr display);

    [DllImport(X11)]
    public static extern int XPending(IntPtr display);

    [DllImport(X11)]
    public static extern int XNextEvent(IntPtr display, byte* xevent);

    [DllImport(X11)]
    public static extern int XGetEventData(IntPtr display, byte* cookie);

    [DllImport(X11)]
    public static extern void XFreeEventData(IntPtr display, byte* cookie);

    [DllImport(X11)]
    public static extern int XFlush(IntPtr display);

    [DllImport(X11)]
    public static extern int XQueryExtension(IntPtr display, string name, out int opcode, out int firstEvent, out int firstError);

    [DllImport(X11)]
    public static extern int XQueryPointer(
        IntPtr display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int winX, out int winY, out uint mask);

    [DllImport(X11)]
    public static extern int XWarpPointer(IntPtr display, nuint source, nuint destination, int sourceX, int sourceY, uint width, uint height, int x, int y);

    [DllImport(X11)]
    public static extern int XGrabPointer(
        IntPtr display, nuint window, int ownerEvents, uint eventMask, int pointerMode, int keyboardMode, nuint confineTo, nuint cursor, nuint time);

    [DllImport(X11)]
    public static extern int XUngrabPointer(IntPtr display, nuint time);

    [DllImport(X11)]
    public static extern int XGrabKeyboard(IntPtr display, nuint window, int ownerEvents, int pointerMode, int keyboardMode, nuint time);

    [DllImport(X11)]
    public static extern int XUngrabKeyboard(IntPtr display, nuint time);

    [DllImport(X11)]
    public static extern nuint XCreateBitmapFromData(IntPtr display, nuint drawable, byte* data, uint width, uint height);

    [DllImport(X11)]
    public static extern nuint XCreatePixmapCursor(IntPtr display, nuint source, nuint mask, ref XColor foreground, ref XColor background, uint x, uint y);

    [DllImport(X11)]
    public static extern int XFreePixmap(IntPtr display, nuint pixmap);

    [DllImport(X11)]
    public static extern nuint XkbKeycodeToKeysym(IntPtr display, byte keycode, int group, int level);

    [DllImport(X11)]
    public static extern int XkbGetState(IntPtr display, uint deviceSpec, byte* state);

    [DllImport(X11)]
    public static extern int XkbGetAutoRepeatRate(IntPtr display, uint deviceSpec, out uint delay, out uint interval);

    [DllImport(Xi)]
    public static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);

    [DllImport(Xi)]
    public static extern int XISelectEvents(IntPtr display, nuint window, XIEventMask* masks, int count);

    [DllImport(Xi)]
    public static extern byte* XIQueryDevice(IntPtr display, int deviceId, out int count);

    [DllImport(Xi)]
    public static extern void XIFreeDeviceInfo(byte* info);

    /// <summary>Lets Xlib be used from more than one thread (call before anything else opens a display).</summary>
    public static void InitThreads()
    {
        try
        {
            XInitThreads();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // No X libraries: nothing uses them.
        }
    }
}
