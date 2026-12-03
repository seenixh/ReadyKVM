using System.Runtime.InteropServices;

namespace ReadyKvm.Linux.Native;

internal static unsafe class Libc
{
    public const int O_WRONLY = 0x1;
    public const int O_NONBLOCK = 0x800;
    public const int O_CLOEXEC = 0x80000;

    public const int ENOENT = 2;
    public const int EACCES = 13;
    public const int ENODEV = 19;
    public const int EPERM = 1;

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

    public static string Describe(int errno) => errno switch
    {
        ENOENT => "it doesn't exist",
        EACCES or EPERM => "permission denied",
        ENODEV => "no such device",
        _ => $"error {errno}",
    };
}
