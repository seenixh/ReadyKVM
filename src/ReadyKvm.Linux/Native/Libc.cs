using System.Runtime.InteropServices;

namespace ReadyKvm.Linux.Native;

internal static unsafe class Libc
{
    public const int O_WRONLY = 0x1;
    public const int O_NONBLOCK = 0x800;
    public const int O_CLOEXEC = 0x80000;

    public const int EPERM = 1;
    public const int ENOENT = 2;
    public const int EINTR = 4;
    public const int EAGAIN = 11;
    public const int EACCES = 13;
    public const int ENODEV = 19;
    public const int EPIPE = 32;
    public const int ECONNREFUSED = 111;

    public const int AF_UNIX = 1;
    public const int SOCK_STREAM = 1;
    public const int SOCK_CLOEXEC = 0x80000;
    public const int SOL_SOCKET = 1;
    public const int SCM_RIGHTS = 1;
    public const int SHUT_RDWR = 2;
    public const int MSG_CTRUNC = 0x8;
    public const int MSG_NOSIGNAL = 0x4000;
    public const int MSG_CMSG_CLOEXEC = 0x40000000;

    public const short POLLIN = 0x1;
    public const short POLLOUT = 0x4;

    public const int F_GETFL = 3;
    public const int F_SETFL = 4;

    [DllImport("libc", SetLastError = true)]
    public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int close(int fd);

    // ioctl is variadic in C; on x86-64 and arm64 Linux, passing the argument as a full register is safe.
    [DllImport("libc", SetLastError = true)]
    public static extern int ioctl(int fd, nuint request, nint arg);

    [DllImport("libc", SetLastError = true)]
    public static extern int ioctl(int fd, nuint request, void* arg);

    [DllImport("libc", SetLastError = true)]
    public static extern nint write(int fd, void* buffer, nuint count);

    [DllImport("libc", SetLastError = true)]
    public static extern nint read(int fd, void* buffer, nuint count);

    [DllImport("libc", SetLastError = true)]
    public static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    public static extern int connect(int fd, void* address, uint addressLength);

    [DllImport("libc", SetLastError = true)]
    public static extern nint sendmsg(int fd, MsgHdr* message, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern nint recvmsg(int fd, MsgHdr* message, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int shutdown(int fd, int how);

    [DllImport("libc", SetLastError = true)]
    public static extern int pipe2(int* fds, int flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int poll(PollFd* fds, nuint count, int timeoutMs);

    // Variadic in C, like ioctl: an int in a full register is safe on x86-64 and arm64 Linux.
    [DllImport("libc", SetLastError = true)]
    public static extern int fcntl(int fd, int command, int arg);

    [DllImport("libc")]
    public static extern uint getuid();

    public const uint MFD_CLOEXEC = 0x1;

    /// <summary>A file that lives in memory only (for pictures shared with the desktop).</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int memfd_create([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);

    [DllImport("libc", SetLastError = true)]
    public static extern int ftruncate(int fd, long length);

    [DllImport("libc", SetLastError = true)]
    public static extern nint pread(int fd, void* buffer, nuint count, long offset);

    public static string Describe(int errno) => errno switch
    {
        ENOENT => "it doesn't exist",
        EACCES or EPERM => "permission denied",
        ENODEV => "no such device",
        EPIPE => "the other side stopped reading",
        ECONNREFUSED => "nothing is listening there",
        _ => $"error {errno}",
    };

    /// <summary>An exception for the error the last call reported.</summary>
    public static IOException Error(string what)
    {
        var errno = Marshal.GetLastPInvokeError();
        return new IOException($"{what} failed: {Describe(errno)}");
    }

    /// <summary>struct iovec.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IoVec
    {
        public void* Base;
        public nuint Length;
    }

    /// <summary>struct msghdr (glibc layout on 64-bit Linux; musl's is the same size and order).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MsgHdr
    {
        public void* Name;
        public uint NameLength;
        public IoVec* Iov;
        public nuint IovLength;
        public void* Control;
        public nuint ControlLength;
        public int Flags;
    }

    /// <summary>struct pollfd.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Returned;
    }
}
