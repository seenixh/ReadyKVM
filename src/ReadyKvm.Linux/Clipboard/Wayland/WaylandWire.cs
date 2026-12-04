using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using ReadyKvm.Linux.Native;

namespace ReadyKvm.Linux.Clipboard;

/// <summary>
/// One request in the Wayland wire format: the object's id, then the message size (bytes, header included) in the
/// high 16 bits and the opcode in the low 16 bits, then the arguments. Numbers are 32-bit (in the computer's own
/// byte order, little-endian on every PC Ready KVM runs on); a string is its length with the closing NUL, then
/// its UTF-8 bytes and that NUL, padded to a multiple of 4. File descriptors travel beside the bytes.
/// </summary>
internal sealed class WaylandRequest(uint objectId, ushort opcode)
{
    /// <summary>The largest message libwayland accepts.</summary>
    public const int MaxSize = 4096;

    private readonly MemoryStream _body = new();
    private readonly List<int> _fds = [];

    public uint ObjectId { get; } = objectId;

    public ushort Opcode { get; } = opcode;

    public IReadOnlyList<int> Fds => _fds;

    public WaylandRequest Uint(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        _body.Write(bytes);
        return this;
    }

    public WaylandRequest Int(int value) => Uint(unchecked((uint)value));

    public WaylandRequest String(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Uint((uint)bytes.Length + 1);
        _body.Write(bytes);
        _body.Write(new byte[Pad(bytes.Length + 1) - bytes.Length]); // the NUL, then padding
        return this;
    }

    public WaylandRequest Fd(int fd)
    {
        _fds.Add(fd);
        return this;
    }

    public byte[] ToBytes()
    {
        var size = 8 + (int)_body.Length;
        if (size > MaxSize)
        {
            throw new InvalidOperationException($"Wayland message too long ({size} bytes)");
        }

        var bytes = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, ObjectId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), ((uint)size << 16) | Opcode);
        _body.GetBuffer().AsSpan(0, (int)_body.Length).CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    internal static int Pad(int length) => (length + 3) & ~3;
}

/// <summary>Reads the arguments of one Wayland event (the part after the 8-byte header).</summary>
internal ref struct WaylandArgs
{
    private ReadOnlySpan<byte> _rest;

    public WaylandArgs(ReadOnlySpan<byte> body)
    {
        _rest = body;
    }

    public uint Uint()
    {
        if (_rest.Length < 4)
        {
            throw new InvalidDataException("Wayland event too short");
        }

        var value = BinaryPrimitives.ReadUInt32LittleEndian(_rest);
        _rest = _rest[4..];
        return value;
    }

    public int Int() => unchecked((int)Uint());

    /// <summary>A fixed-point number (24 bits of whole number, 8 of fraction).</summary>
    public double Fixed() => Int() / 256.0;

    /// <summary>An array argument: its length, then its bytes, padded to a multiple of 4.</summary>
    public ReadOnlySpan<byte> Array()
    {
        var length = (int)Uint();
        var padded = WaylandRequest.Pad(length);
        if (length < 0 || padded > _rest.Length)
        {
            throw new InvalidDataException("bad array in a Wayland event");
        }

        var value = _rest[..length];
        _rest = _rest[padded..];
        return value;
    }

    /// <summary>A string argument, or null for a null string.</summary>
    public string? String()
    {
        var length = (int)Uint();
        if (length == 0)
        {
            return null;
        }

        var padded = WaylandRequest.Pad(length);
        if (length < 0 || padded > _rest.Length || _rest[length - 1] != 0)
        {
            throw new InvalidDataException("bad string in a Wayland event");
        }

        var value = Encoding.UTF8.GetString(_rest[..(length - 1)]);
        _rest = _rest[padded..];
        return value;
    }
}

/// <summary>The connection to the desktop (a Unix socket that can carry file descriptors).</summary>
internal interface IWaylandSocket : IDisposable
{
    void Send(ReadOnlySpan<byte> data, ReadOnlySpan<int> fds);

    /// <summary>Waits for bytes (and any file descriptors sent with them). 0 means the desktop closed the connection.</summary>
    int Receive(Span<byte> buffer, List<int> fds);

    /// <summary>Makes a waiting <see cref="Receive"/> return 0.</summary>
    void Shutdown();
}

/// <summary>The pipes clipboard data goes through.</summary>
internal interface IPipes
{
    (int Read, int Write) Create();

    /// <summary>Everything written until the other end closes, or null if it's more than <paramref name="maxBytes"/>.</summary>
    byte[]? ReadAll(int fd, int maxBytes, TimeSpan timeout);

    void WriteAll(int fd, byte[] data, TimeSpan timeout);

    void Close(int fd);
}

internal sealed unsafe class UnixWaylandSocket : IWaylandSocket
{
    private const int ControlBytes = 256; // room for 28 file descriptors, as many as libwayland sends at once

    private readonly int _fd;
    private int _closed;

    private UnixWaylandSocket(int fd)
    {
        _fd = fd;
    }

    /// <summary>
    /// A connection that's already open (the EI connection the input capture portal hands over). Takes ownership.
    /// The other end may have made it non-blocking; reads here wait on their own thread, so it's made blocking.
    /// </summary>
    public static UnixWaylandSocket FromFd(int fd)
    {
        var flags = Libc.fcntl(fd, Libc.F_GETFL, 0);
        if (flags >= 0 && (flags & Libc.O_NONBLOCK) != 0 && Libc.fcntl(fd, Libc.F_SETFL, flags & ~Libc.O_NONBLOCK) < 0)
        {
            var error = Libc.Error("setting up the input connection");
            Libc.close(fd);
            throw error;
        }

        return new UnixWaylandSocket(fd);
    }

    public static UnixWaylandSocket Connect(string path)
    {
        var name = Encoding.UTF8.GetBytes(path);
        if (name.Length > 107)
        {
            throw new IOException($"the path of the desktop's socket is too long: {path}");
        }

        var fd = Libc.socket(Libc.AF_UNIX, Libc.SOCK_STREAM | Libc.SOCK_CLOEXEC, 0);
        if (fd < 0)
        {
            throw Libc.Error("socket");
        }

        // struct sockaddr_un: the address family, then the path with a closing NUL.
        var address = stackalloc byte[110];
        new Span<byte>(address, 110).Clear();
        *(ushort*)address = Libc.AF_UNIX;
        name.CopyTo(new Span<byte>(address + 2, 108));
        if (Libc.connect(fd, address, (uint)(2 + name.Length + 1)) != 0)
        {
            var error = Libc.Error($"connecting to {path}");
            Libc.close(fd);
            throw error;
        }

        return new UnixWaylandSocket(fd);
    }

    public void Send(ReadOnlySpan<byte> data, ReadOnlySpan<int> fds)
    {
        var controlLength = fds.Length == 0 ? 0 : 16 + ((fds.Length * 4 + 7) & ~7);
        var control = stackalloc byte[Math.Max(controlLength, 1)];
        if (fds.Length > 0)
        {
            // struct cmsghdr: length (with the header), level, type, then the descriptors.
            new Span<byte>(control, controlLength).Clear();
            *(nuint*)control = (nuint)(16 + fds.Length * 4);
            *(int*)(control + 8) = Libc.SOL_SOCKET;
            *(int*)(control + 12) = Libc.SCM_RIGHTS;
            fds.CopyTo(new Span<int>(control + 16, fds.Length));
        }

        fixed (byte* bytes = data)
        {
            var iov = new Libc.IoVec();
            var message = new Libc.MsgHdr { Iov = &iov, IovLength = 1 };
            if (controlLength > 0)
            {
                message.Control = control;
                message.ControlLength = (nuint)controlLength;
            }

            var sent = 0;
            while (sent < data.Length)
            {
                iov.Base = bytes + sent;
                iov.Length = (nuint)(data.Length - sent);
                var count = Libc.sendmsg(_fd, &message, Libc.MSG_NOSIGNAL);
                if (count < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Libc.EINTR)
                    {
                        continue;
                    }

                    throw Libc.Error("sending to the desktop");
                }

                sent += (int)count;
                message.Control = null; // the descriptors went with the first part
                message.ControlLength = 0;
            }
        }
    }

    public int Receive(Span<byte> buffer, List<int> fds)
    {
        var control = stackalloc byte[ControlBytes];
        fixed (byte* bytes = buffer)
        {
            var iov = new Libc.IoVec { Base = bytes, Length = (nuint)buffer.Length };
            var message = new Libc.MsgHdr { Iov = &iov, IovLength = 1, Control = control, ControlLength = ControlBytes };
            nint count;
            while ((count = Libc.recvmsg(_fd, &message, Libc.MSG_CMSG_CLOEXEC)) < 0)
            {
                if (Marshal.GetLastPInvokeError() != Libc.EINTR)
                {
                    if (Volatile.Read(ref _closed) != 0)
                    {
                        return 0;
                    }

                    throw Libc.Error("reading from the desktop");
                }
            }

            var length = (int)message.ControlLength;
            var offset = 0;
            while (offset + 16 <= length)
            {
                var header = control + offset;
                var size = (int)*(nuint*)header;
                if (size < 16 || offset + size > length)
                {
                    break;
                }

                if (*(int*)(header + 8) == Libc.SOL_SOCKET && *(int*)(header + 12) == Libc.SCM_RIGHTS)
                {
                    for (var i = 16; i + 4 <= size; i += 4)
                    {
                        fds.Add(*(int*)(header + i));
                    }
                }

                offset += (size + 7) & ~7;
            }

            if ((message.Flags & Libc.MSG_CTRUNC) != 0)
            {
                throw new IOException("the desktop sent more files at once than expected");
            }

            return (int)count;
        }
    }

    public void Shutdown()
    {
        Volatile.Write(ref _closed, 1);
        Libc.shutdown(_fd, Libc.SHUT_RDWR);
    }

    public void Dispose()
    {
        Shutdown();
        Libc.close(_fd);
    }

}

internal sealed unsafe class UnixPipes : IPipes
{
    public static readonly UnixPipes Instance = new();

    public (int Read, int Write) Create()
    {
        var fds = stackalloc int[2];
        if (Libc.pipe2(fds, Libc.O_CLOEXEC) != 0)
        {
            throw Libc.Error("making a pipe");
        }

        return (fds[0], fds[1]);
    }

    public byte[]? ReadAll(int fd, int maxBytes, TimeSpan timeout)
    {
        using var result = new MemoryStream();
        var buffer = new byte[64 * 1024];
        fixed (byte* bytes = buffer)
        {
            while (true)
            {
                if (!Wait(fd, Libc.POLLIN, timeout))
                {
                    throw new TimeoutException("the app it was copied in didn't hand it over in time");
                }

                var count = Libc.read(fd, bytes, (nuint)buffer.Length);
                if (count < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno is Libc.EINTR or Libc.EAGAIN)
                    {
                        continue;
                    }

                    throw new IOException($"reading the clipboard failed: {Libc.Describe(errno)}");
                }

                if (count == 0)
                {
                    return result.ToArray();
                }

                if (result.Length + count > maxBytes)
                {
                    return null;
                }

                result.Write(buffer, 0, (int)count);
            }
        }
    }

    public void WriteAll(int fd, byte[] data, TimeSpan timeout)
    {
        // The pipe belongs to the app pasting: don't let one that stops reading hold this thread for ever.
        var flags = Libc.fcntl(fd, Libc.F_GETFL, 0);
        if (flags >= 0)
        {
            Libc.fcntl(fd, Libc.F_SETFL, flags | Libc.O_NONBLOCK);
        }

        fixed (byte* bytes = data)
        {
            var written = 0;
            while (written < data.Length)
            {
                var count = Libc.write(fd, bytes + written, (nuint)(data.Length - written));
                if (count >= 0)
                {
                    written += (int)count;
                    continue;
                }

                var errno = Marshal.GetLastPInvokeError();
                if (errno == Libc.EINTR)
                {
                    continue;
                }

                if (errno == Libc.EAGAIN)
                {
                    if (!Wait(fd, Libc.POLLOUT, timeout))
                    {
                        throw new TimeoutException("the app pasting stopped reading");
                    }

                    continue;
                }

                throw new IOException(Libc.Describe(errno));
            }
        }
    }

    public void Close(int fd) => Libc.close(fd);

    /// <summary>Waits until the pipe can be read or written (or the other end closed it). False on timeout.</summary>
    private static bool Wait(int fd, short events, TimeSpan timeout)
    {
        var poll = new Libc.PollFd { Fd = fd, Events = events };
        while (true)
        {
            var count = Libc.poll(&poll, 1, (int)timeout.TotalMilliseconds);
            if (count >= 0)
            {
                return count > 0;
            }

            if (Marshal.GetLastPInvokeError() != Libc.EINTR)
            {
                throw Libc.Error("waiting for the clipboard");
            }
        }
    }
}
