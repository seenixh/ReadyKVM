using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace ReadyKvm.Windows.LockScreen;

/// <summary>Windows session facts needed for lock-screen control.</summary>
public static class SessionInfo
{
    private const int WTSUserName = 5;
    private const int WTSDomainName = 7;
    private const int WTSSessionInfoEx = 25;
    private const int WtsSessionStateLock = 0;
    private const int WtsSessionStateUnlock = 1;

    public static int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    /// <summary>True when the session is locked, false when unlocked, null if Windows can't say.</summary>
    public static bool? IsLocked(int sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSSessionInfoEx, out var buffer, out var bytes) || buffer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // WTSINFOEXW { DWORD Level; union (8-byte aligned) { WTSINFOEX_LEVEL1_W { SessionId; SessionState; SessionFlags; ... } } }
            if (bytes < 20 || Marshal.ReadInt32(buffer, 0) != 1 || Marshal.ReadInt32(buffer, 8) != sessionId)
            {
                return null;
            }

            return Marshal.ReadInt32(buffer, 16) switch
            {
                WtsSessionStateLock => true,
                WtsSessionStateUnlock => false,
                _ => null,
            };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    /// <summary>True when someone is signed in to the session, locked or not.</summary>
    public static bool IsSignedIn(int sessionId) => !string.IsNullOrEmpty(QueryString(sessionId, WTSUserName));

    /// <summary>The account signed in to a session (null if nobody is, or it can't be resolved).</summary>
    public static SecurityIdentifier? UserSid(int sessionId)
    {
        var user = QueryString(sessionId, WTSUserName);
        if (string.IsNullOrEmpty(user))
        {
            return null;
        }

        try
        {
            var domain = QueryString(sessionId, WTSDomainName);
            var account = string.IsNullOrEmpty(domain) ? new NTAccount(user) : new NTAccount(domain, user);
            return (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    private static string? QueryString(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buffer, out _) || buffer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
