namespace ReadyKvm.Core.Input;

/// <summary>
/// A mouse event from this PC's own mouse. <see cref="Message"/> is one of <see cref="InputMessages"/>, and
/// <see cref="MouseData"/> carries the wheel delta (high word) or X button (high word), as on Windows.
/// </summary>
public readonly record struct MouseHookEvent(int Message, int X, int Y, uint MouseData, bool Injected, IntPtr ExtraInfo);

/// <summary>A keyboard event from this PC's own keyboard (Windows virtual-key and scan codes).</summary>
public readonly record struct KeyHookEvent(int Message, ushort VirtualKey, ushort ScanCode, bool Extended, bool Up, bool Injected, IntPtr ExtraInfo);

/// <summary>Event kinds for <see cref="MouseHookEvent"/> and <see cref="KeyHookEvent"/> (the Windows message numbers).</summary>
public static class InputMessages
{
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_XBUTTONDOWN = 0x020B;
    public const int WM_XBUTTONUP = 0x020C;
    public const int WM_MOUSEHWHEEL = 0x020E;
}

/// <summary>Tag carried by input Ready KVM injects itself, so its own input capture can ignore it.</summary>
public static class InputSignature
{
    public static readonly IntPtr Value = new(0x474C4944); // "GLID"
}
