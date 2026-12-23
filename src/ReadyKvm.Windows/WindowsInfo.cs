using System.Runtime.InteropServices;
using Microsoft.Win32;
using ReadyKvm.Windows.Native;

namespace ReadyKvm.Windows;

/// <summary>Facts about this Windows, for the log and for deciding who locked the PC.</summary>
public static class WindowsInfo
{
    /// <summary>"Windows 11 25H2 (build 26300.1234), X64"</summary>
    public static string Text
    {
        get
        {
            var version = Environment.OSVersion.Version;
            var name = version.Major == 10 && version.Build >= 22000 ? "Windows 11" : version.Major == 10 ? "Windows 10" : $"Windows {version.Major}.{version.Minor}";
            string? release = null;
            int? revision = null;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                release = key?.GetValue("DisplayVersion") as string;
                revision = key?.GetValue("UBR") as int?;
            }
            catch (Exception)
            {
                // The build alone will do.
            }

            var build = revision is { } r ? $"{version.Build}.{r}" : $"{version.Build}";
            return $"{name}{(string.IsNullOrWhiteSpace(release) ? string.Empty : " " + release)} (build {build}), {RuntimeInformation.OSArchitecture}";
        }
    }

    /// <summary>How long ago this PC's mouse or keyboard was last used.</summary>
    public static TimeSpan IdleTime
    {
        get
        {
            var info = new Win32.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<Win32.LASTINPUTINFO>() };
            return Win32.GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime)) : TimeSpan.Zero;
        }
    }
}
