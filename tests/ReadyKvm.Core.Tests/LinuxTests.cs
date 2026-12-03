using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Linux.Clipboard;
using ReadyKvm.Linux.Display;
using ReadyKvm.Linux.Input;
using ReadyKvm.Linux.Native;

namespace ReadyKvm.Core.Tests;

/// <summary>The parts of the Linux version that don't need a Linux PC to test.</summary>
public class LinuxTests
{
    [Theory]
    [InlineData(0x41, 0x1E, false, 30)]  // A
    [InlineData(0x0D, 0x1C, false, 28)]  // Enter
    [InlineData(0x0D, 0x1C, true, 96)]   // keypad Enter
    [InlineData(0xA2, 0x1D, false, 29)]  // left Ctrl
    [InlineData(0xA3, 0x1D, true, 97)]   // right Ctrl
    [InlineData(0xA5, 0x38, true, 100)]  // AltGr
    [InlineData(0x26, 0x48, true, 103)]  // Up arrow
    [InlineData(0x68, 0x48, false, 72)]  // keypad 8
    [InlineData(0x2E, 0x53, true, 111)]  // Delete
    [InlineData(0x6E, 0x53, false, 83)]  // keypad decimal
    [InlineData(0x5B, 0x5B, true, 125)]  // Windows key
    [InlineData(0x13, 0x45, false, 119)] // Pause (Windows gives it Num Lock's scan code)
    [InlineData(0x90, 0x45, true, 69)]   // Num Lock (reported as extended)
    [InlineData(0x2C, 0x37, true, 99)]   // Print Screen
    [InlineData(0x7B, 0x58, false, 88)]  // F12
    [InlineData(0xE2, 0x56, false, 86)]  // the extra key next to left Shift on ISO keyboards
    [InlineData(0xAF, 0x30, true, 115)]  // volume up
    [InlineData(0x41, 0, false, 30)]     // A without a scan code: found from the virtual key
    [InlineData(0x25, 0, false, 105)]    // Left arrow without a scan code
    public void Windows_keys_become_Linux_key_codes(int vk, int scan, bool extended, int expected) =>
        Assert.Equal(expected, KeyMap.ToLinux((ushort)vk, (ushort)scan, extended));

    [Fact]
    public void Fake_shifts_and_unknown_keys_are_dropped()
    {
        Assert.Equal(0, KeyMap.ToLinux(0x10, 0x2A, extended: true)); // E0 2A, sent around some keys
        Assert.Equal(0, KeyMap.ToLinux(0xFF, 0, extended: false));
    }

    [Fact]
    public void Virtual_keyboard_declares_every_key_it_can_send()
    {
        var declared = KeyMap.AllKeys().ToHashSet();
        for (ushort scan = 0; scan < 0x80; scan++)
        {
            foreach (var extended in new[] { false, true })
            {
                var code = KeyMap.ToLinux(0, scan, extended);
                Assert.True(code == 0 || declared.Contains(code), $"scan 0x{scan:X2} extended={extended} gives undeclared key {code}");
            }
        }

        for (ushort vk = 0; vk < 0x100; vk++)
        {
            var code = KeyMap.ToLinux(vk, 0, false);
            Assert.True(code == 0 || declared.Contains(code), $"virtual key 0x{vk:X2} gives undeclared key {code}");
        }

        Assert.All(declared, code => Assert.InRange(code, (ushort)1, Ev.KEY_MAX_USED));
    }

    [Fact]
    public void Kernel_structures_match_the_kernel()
    {
        Assert.Equal(92, Unsafe.SizeOf<UinputSetup>());
        Assert.Equal(24, Unsafe.SizeOf<InputAbsInfo>());
        Assert.Equal(28, Unsafe.SizeOf<UinputAbsSetup>());
        Assert.Equal(24, Unsafe.SizeOf<InputEvent>());
        Assert.Equal(56, Marshal.SizeOf<XRRMonitorInfo>());

        // struct msghdr, iovec and pollfd, for the Wayland clipboard (64-bit Linux).
        Assert.Equal(56, Unsafe.SizeOf<Libc.MsgHdr>());
        Assert.Equal([0, 8, 16, 24, 32, 40, 48], new[] { "Name", "NameLength", "Iov", "IovLength", "Control", "ControlLength", "Flags" }.Select(f => (int)Marshal.OffsetOf<Libc.MsgHdr>(f)));
        Assert.Equal(16, Unsafe.SizeOf<Libc.IoVec>());
        Assert.Equal(8, Unsafe.SizeOf<Libc.PollFd>());
    }

    [Fact]
    public void Pointer_positions_cover_the_whole_desktop()
    {
        var desktop = ScreenRect.FromSize(-1920, 0, 3840, 1080);
        Assert.Equal((0, 0), LinuxInputInjector.ToAbsolute(desktop, -1920, 0));
        Assert.Equal((LinuxInputInjector.AbsMax, LinuxInputInjector.AbsMax), LinuxInputInjector.ToAbsolute(desktop, 1919, 1079));
        Assert.Equal((LinuxInputInjector.AbsMax, 0), LinuxInputInjector.ToAbsolute(desktop, 5000, -10));
        Assert.InRange(LinuxInputInjector.ToAbsolute(desktop, 0, 540).X, 32760, 32780);
    }

    [Fact]
    public void Screen_sizes_are_read()
    {
        Assert.Equal([ScreenRect.FromSize(0, 0, 1920, 1080)], LinuxDisplays.Parse("1920x1080")!);
        Assert.Equal(
            [ScreenRect.FromSize(0, 0, 2560, 1440), ScreenRect.FromSize(2560, 0, 1920, 1080)],
            LinuxDisplays.Parse("2560x1440 1920x1080")!);
        Assert.Equal(
            [ScreenRect.FromSize(1920, 0, 1280, 800), ScreenRect.FromSize(0, 140, 1920, 1080)],
            LinuxDisplays.Parse("1280x800+1920+0, 1920x1080+0+140")!);
        Assert.Null(LinuxDisplays.Parse("big"));
        Assert.Null(LinuxDisplays.Parse("10x10"));
        Assert.Null(LinuxDisplays.Parse("1920x1080+5"));
    }

    [Fact]
    public void Copied_files_survive_the_clipboard()
    {
        string[] files = ["/home/deck/My Photos/beach #1.png", "/tmp/naïve.txt"];
        var list = LinuxClipboard.ToUriList(files);
        Assert.StartsWith("file:///home/deck/My%20Photos/beach%20%231.png\r\n", list, StringComparison.Ordinal);
        Assert.Equal(files, LinuxClipboard.ParseUriList(Encoding.UTF8.GetBytes(list)));
    }

    [Fact]
    public void Copied_files_use_the_file_managers_format()
    {
        Assert.Equal(("x-special/gnome-copied-files", "copy\nfile:///tmp/a%20b\nfile:///tmp/c"), LinuxClipboard.FileList(["/tmp/a b", "/tmp/c"], kde: false));
        Assert.Equal(("text/uri-list", "file:///tmp/a%20b\r\nfile:///tmp/c\r\n"), LinuxClipboard.FileList(["/tmp/a b", "/tmp/c"], kde: true));
        Assert.Equal(["/tmp/a b", "/tmp/c"], LinuxClipboard.ParseUriList(Encoding.UTF8.GetBytes(LinuxClipboard.FileList(["/tmp/a b", "/tmp/c"], kde: false).Data)));
    }

    [Theory]
    [InlineData("('hello',)\n", "hello")]                          // gdbus ends with a line break
    [InlineData("('',)\n", "")]
    [InlineData("(\"it's\",)\n", "it's")]                          // double quotes when the text has a single quote
    [InlineData("(\"it's \\\"quoted\\\"\",)\n", "it's \"quoted\"")]
    [InlineData("('two\\nlines\\ttab',)\n", "two\nlines\ttab")]
    [InlineData("('C:\\\\new',)\n", "C:\\new")]                    // an escaped backslash, not a line break
    [InlineData("('esc\\u001b bell\\a',)\n", "esc\u001b bell\a")]
    [InlineData("('café 😀',)\n", "café 😀")]
    public void Kde_clipboard_text_is_read_from_gdbus_output(string output, string expected) =>
        Assert.Equal(expected, LinuxClipboard.ParseGdbusString(output));

    [Theory]
    [InlineData("")]
    [InlineData("Error: GDBus.Error:org.freedesktop.DBus.Error.ServiceUnknown: The name is not activatable")]
    [InlineData("(uint32 5,)\n")]
    [InlineData("('unterminated,)\n")]
    public void Unexpected_gdbus_output_is_not_taken_as_text(string output) =>
        Assert.Null(LinuxClipboard.ParseGdbusString(output));

    [Fact]
    public void Text_for_the_kde_clipboard_is_passed_on_exactly()
    {
        Assert.Equal("\"He said \\\"hi\\\"\\n C:\\\\path\"", LinuxClipboard.ToGVariantString("He said \"hi\"\n C:\\path"));
        Assert.Equal("\"-v\"", LinuxClipboard.ToGVariantString("-v")); // not taken for a gdbus option
        Assert.Equal("\"a\\u001bb\"", LinuxClipboard.ToGVariantString("a\u001bb\0"));

        // Whatever is written comes back the same when read (gdbus prints it with the same escapes).
        foreach (var text in new[] { "plain", "it's", "both ' and \"", "tabs\tand\r\nlines", "back\\slash\\", "ünïcødé 😀", "'quoted'", "" })
        {
            Assert.Equal(text, LinuxClipboard.ParseGdbusString("(" + LinuxClipboard.ToGVariantString(text) + ",)\n"));
        }
    }

    [Fact]
    public void Files_copied_on_kde_are_recognised_from_their_links()
    {
        var existing = new HashSet<string> { "/home/deck/My Pics/a b.png", "/home/deck/c.txt", "/home/deck/Folder", "/tmp/x%41y" };
        bool Exists(string path) => existing.Contains(path);

        // Plasma 6 encodes the links; older versions leave spaces in them.
        Assert.Equal(["/home/deck/My Pics/a b.png", "/home/deck/c.txt"],
            LinuxClipboard.FilesFromLinks("file:///home/deck/My%20Pics/a%20b.png file:///home/deck/c.txt", Exists));
        Assert.Equal(["/home/deck/My Pics/a b.png", "/home/deck/c.txt"],
            LinuxClipboard.FilesFromLinks("file:///home/deck/My Pics/a b.png file:///home/deck/c.txt\n", Exists));
        Assert.Equal(["/home/deck/Folder"], LinuxClipboard.FilesFromLinks("file:///home/deck/Folder", Exists));
        Assert.Equal(["/tmp/x%41y"], LinuxClipboard.FilesFromLinks("file:///tmp/x%41y", Exists)); // a "%" in the name itself
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("see file:///home/deck/c.txt")]                           // text that mentions a link
    [InlineData("file:///home/deck/missing.txt")]                         // not a file here
    [InlineData("file:///home/deck/c.txt file:///home/deck/missing.txt")] // one of them missing
    [InlineData("file://otherpc/home/deck/c.txt")]                        // another computer
    [InlineData("https://example.com/c.txt")]
    [InlineData("")]
    public void Other_text_is_not_taken_for_copied_files(string text) =>
        Assert.Null(LinuxClipboard.FilesFromLinks(text, path => path == "/home/deck/c.txt"));

    [Fact]
    public void File_lists_from_file_managers_are_read()
    {
        var data = Encoding.UTF8.GetBytes("copy\nfile:///home/me/a%20b.txt\r\n# comment\nfile://localhost/tmp/c\nfile://otherpc/d\nhttps://example.com/\n");
        Assert.Equal(["/home/me/a b.txt", "/tmp/c"], LinuxClipboard.ParseUriList(data));
    }
}
