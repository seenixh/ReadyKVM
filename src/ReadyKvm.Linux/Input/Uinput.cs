using System.Runtime.InteropServices;
using System.Text;
using ReadyKvm.Linux.Native;

namespace ReadyKvm.Linux.Input;

/// <summary>Linux input event codes (linux/input-event-codes.h) used by Ready KVM.</summary>
internal static class Ev
{
    public const ushort EV_SYN = 0x00, EV_KEY = 0x01, EV_REL = 0x02, EV_ABS = 0x03;
    public const ushort SYN_REPORT = 0;
    public const ushort REL_HWHEEL = 0x06, REL_WHEEL = 0x08, REL_WHEEL_HI_RES = 0x0b, REL_HWHEEL_HI_RES = 0x0c;
    public const ushort ABS_X = 0x00, ABS_Y = 0x01;
    public const ushort BTN_LEFT = 0x110, BTN_RIGHT = 0x111, BTN_MIDDLE = 0x112, BTN_SIDE = 0x113, BTN_EXTRA = 0x114;
    public const ushort BUS_VIRTUAL = 0x06;

    /// <summary>Highest keyboard key Ready KVM can produce (KEY_MICMUTE).</summary>
    public const ushort KEY_MAX_USED = 248;
}

[StructLayout(LayoutKind.Sequential)]
internal struct InputId
{
    public ushort BusType;
    public ushort Vendor;
    public ushort Product;
    public ushort Version;
}

/// <summary>struct uinput_setup (92 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct UinputSetup
{
    public InputId Id;
    public fixed byte Name[80];
    public uint FfEffectsMax;
}

/// <summary>struct input_absinfo (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InputAbsInfo
{
    public int Value;
    public int Minimum;
    public int Maximum;
    public int Fuzz;
    public int Flat;
    public int Resolution;
}

/// <summary>struct uinput_abs_setup (28 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UinputAbsSetup
{
    public ushort Code;
    public InputAbsInfo AbsInfo;
}

/// <summary>struct input_event on 64-bit Linux (24 bytes). The kernel stamps the time itself.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct InputEvent
{
    public long TimeSec;
    public long TimeUsec;
    public ushort Type;
    public ushort Code;
    public int Value;
}

/// <summary>The device could not be created; <see cref="Exception.Message"/> says why and what to do.</summary>
internal sealed class UinputUnavailableException(string message) : Exception(message);

/// <summary>A virtual input device created through /dev/uinput. The desktop sees it like a real mouse or keyboard.</summary>
internal sealed unsafe class UinputDevice : IDisposable
{
    public const string DevicePath = "/dev/uinput";

    // _IOW('U', n, size) = (1 << 30) | (size << 16) | ('U' << 8) | n
    private const nuint UI_DEV_CREATE = 0x5501;
    private const nuint UI_DEV_DESTROY = 0x5502;
    private const nuint UI_DEV_SETUP = 0x405c5503;
    private const nuint UI_ABS_SETUP = 0x401c5504;
    private const nuint UI_SET_EVBIT = 0x40045564;
    private const nuint UI_SET_KEYBIT = 0x40045565;
    private const nuint UI_SET_RELBIT = 0x40045566;
    private const nuint UI_SET_ABSBIT = 0x40045567;

    private readonly object _gate = new();
    private int _fd;

    private UinputDevice(int fd, string name)
    {
        _fd = fd;
        Name = name;
    }

    public string Name { get; }

    /// <summary>Checks whether this user may create virtual input devices.</summary>
    public static string? CheckAccess()
    {
        var fd = Libc.open(DevicePath, Libc.O_WRONLY | Libc.O_NONBLOCK | Libc.O_CLOEXEC);
        if (fd < 0)
        {
            return ExplainOpenError(Marshal.GetLastPInvokeError());
        }

        Libc.close(fd);
        return null;
    }

    public static UinputDevice Create(string name, ushort product, IEnumerable<ushort> keys, IEnumerable<ushort> relAxes, IEnumerable<(ushort Code, int Max)> absAxes)
    {
        var fd = Libc.open(DevicePath, Libc.O_WRONLY | Libc.O_NONBLOCK | Libc.O_CLOEXEC);
        if (fd < 0)
        {
            throw new UinputUnavailableException(ExplainOpenError(Marshal.GetLastPInvokeError()));
        }

        try
        {
            Set(fd, UI_SET_EVBIT, Ev.EV_SYN);
            var keyList = keys.ToList();
            if (keyList.Count > 0)
            {
                Set(fd, UI_SET_EVBIT, Ev.EV_KEY);
                foreach (var key in keyList)
                {
                    Set(fd, UI_SET_KEYBIT, key);
                }
            }

            var relList = relAxes.ToList();
            if (relList.Count > 0)
            {
                Set(fd, UI_SET_EVBIT, Ev.EV_REL);
                foreach (var rel in relList)
                {
                    Set(fd, UI_SET_RELBIT, rel);
                }
            }

            var absList = absAxes.ToList();
            if (absList.Count > 0)
            {
                Set(fd, UI_SET_EVBIT, Ev.EV_ABS);
                foreach (var abs in absList)
                {
                    Set(fd, UI_SET_ABSBIT, abs.Code);
                }
            }

            var setup = new UinputSetup
            {
                Id = new InputId { BusType = Ev.BUS_VIRTUAL, Vendor = 0x5244, Product = product, Version = 1 },
            };
            var bytes = Encoding.ASCII.GetBytes(name);
            for (var i = 0; i < Math.Min(bytes.Length, 79); i++)
            {
                setup.Name[i] = bytes[i];
            }

            Check(Libc.ioctl(fd, UI_DEV_SETUP, &setup), "set up the device");
            foreach (var abs in absList)
            {
                var absSetup = new UinputAbsSetup { Code = abs.Code, AbsInfo = new InputAbsInfo { Minimum = 0, Maximum = abs.Max } };
                Check(Libc.ioctl(fd, UI_ABS_SETUP, &absSetup), "set up an axis");
            }

            Check(Libc.ioctl(fd, UI_DEV_CREATE, 0), "create the device");
            return new UinputDevice(fd, name);
        }
        catch
        {
            Libc.close(fd);
            throw;
        }
    }

    /// <summary>Sends events followed by a SYN_REPORT, as one unit.</summary>
    public void Send(ReadOnlySpan<(ushort Type, ushort Code, int Value)> events)
    {
        Span<InputEvent> buffer = stackalloc InputEvent[events.Length + 1];
        for (var i = 0; i < events.Length; i++)
        {
            buffer[i] = new InputEvent { Type = events[i].Type, Code = events[i].Code, Value = events[i].Value };
        }

        buffer[events.Length] = new InputEvent { Type = Ev.EV_SYN, Code = Ev.SYN_REPORT, Value = 0 };
        lock (_gate)
        {
            if (_fd < 0)
            {
                return;
            }

            fixed (InputEvent* p = buffer)
            {
                // A full queue (EAGAIN) only drops this event; nothing to retry.
                Libc.write(_fd, p, (nuint)(buffer.Length * sizeof(InputEvent)));
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_fd < 0)
            {
                return;
            }

            Libc.ioctl(_fd, UI_DEV_DESTROY, 0);
            Libc.close(_fd);
            _fd = -1;
        }
    }

    private static void Set(int fd, nuint request, int value) => Check(Libc.ioctl(fd, request, value), "configure the device");

    private static void Check(int result, string action)
    {
        if (result < 0)
        {
            throw new UinputUnavailableException($"Couldn't {action} ({Libc.Describe(Marshal.GetLastPInvokeError())}).");
        }
    }

    private static string ExplainOpenError(int errno) => errno switch
    {
        Libc.EACCES or Libc.EPERM =>
            $"This user isn't allowed to use {DevicePath}, so other PCs can't move the mouse or type here. " +
            "Run the Ready KVM installer again (install.sh), which adds the permission, then log out and back in.",
        Libc.ENOENT or Libc.ENODEV =>
            $"{DevicePath} is missing. Load the uinput kernel module (sudo modprobe uinput) and try again.",
        _ => $"Couldn't open {DevicePath} ({Libc.Describe(errno)}).",
    };
}
