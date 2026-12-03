using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Native;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// The keyboard layout a Wayland desktop hands its apps (an XKB keymap), read with libxkbcommon. It tells what a
/// key types, so a letter is sent to Windows as that letter whatever the layout (Z on a German keyboard, A on a
/// French one). Without libxkbcommon, keys are named by their place, as on a US keyboard.
/// </summary>
internal sealed unsafe class XkbKeymap : IDisposable
{
    private const string Library = "libxkbcommon.so.0";
    private const uint FormatTextV1 = 1;
    private const int MaxKeymapBytes = 4 * 1024 * 1024;

    private static bool _unavailable;
    private IntPtr _context;
    private IntPtr _keymap;

    /// <summary>The layout in use (several can be set up; a shortcut switches between them).</summary>
    public uint Layout { get; set; }

    /// <summary>Reads the keymap the desktop sent (a file descriptor). Takes ownership of <paramref name="fd"/>.</summary>
    public void Load(uint format, int fd, uint size)
    {
        try
        {
            Unload();
            if (format != FormatTextV1 || size == 0 || size > MaxKeymapBytes || _unavailable)
            {
                return;
            }

            var text = new byte[size + 1];
            fixed (byte* bytes = text)
            {
                var read = 0;
                while (read < size)
                {
                    var count = Libc.pread(fd, bytes + read, (nuint)(size - read), read);
                    if (count <= 0)
                    {
                        return;
                    }

                    read += (int)count;
                }

                text[size] = 0; // the keymap is a C string; make sure it ends
                _context = xkb_context_new(0);
                if (_context != IntPtr.Zero)
                {
                    _keymap = xkb_keymap_new_from_string(_context, bytes, FormatTextV1, 0);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _unavailable = true;
            Log.Info("Keyboard layout unknown (libxkbcommon isn't installed): letters are sent as on a US keyboard");
        }
        finally
        {
            Libc.close(fd);
        }
    }

    /// <summary>What a key (Linux key code) types without Shift in the layout in use, or null if unknown.</summary>
    public uint? Keysym(ushort code)
    {
        if (_keymap == IntPtr.Zero)
        {
            return null;
        }

        var key = (uint)code + 8; // XKB key codes are the Linux ones plus 8
        var layouts = xkb_keymap_num_layouts_for_key(_keymap, key);
        if (layouts == 0)
        {
            return null;
        }

        var count = xkb_keymap_key_get_syms_by_level(_keymap, key, Layout % layouts, 0, out var syms);
        return count > 0 && syms != IntPtr.Zero ? (uint)Marshal.ReadInt32(syms) : null;
    }

    public void Dispose() => Unload();

    private void Unload()
    {
        if (_keymap != IntPtr.Zero)
        {
            xkb_keymap_unref(_keymap);
            _keymap = IntPtr.Zero;
        }

        if (_context != IntPtr.Zero)
        {
            xkb_context_unref(_context);
            _context = IntPtr.Zero;
        }
    }

    [DllImport(Library)]
    private static extern IntPtr xkb_context_new(int flags);

    [DllImport(Library)]
    private static extern void xkb_context_unref(IntPtr context);

    [DllImport(Library)]
    private static extern IntPtr xkb_keymap_new_from_string(IntPtr context, byte* text, uint format, int flags);

    [DllImport(Library)]
    private static extern void xkb_keymap_unref(IntPtr keymap);

    [DllImport(Library)]
    private static extern uint xkb_keymap_num_layouts_for_key(IntPtr keymap, uint key);

    [DllImport(Library)]
    private static extern int xkb_keymap_key_get_syms_by_level(IntPtr keymap, uint key, uint layout, uint level, out IntPtr syms);
}
