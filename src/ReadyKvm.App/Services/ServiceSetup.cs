using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace ReadyKvm.App.Services;

/// <summary>
/// Registers or removes the input helper service. Used by the installer ("--install-service", on unless it was turned
/// off) and by the switch in Settings.
/// </summary>
internal static class ServiceSetup
{
    public const string ServiceName = "ReadyKVM";
    private const string DisplayName = "Ready KVM input helper";
    private const string Description =
        "Lets your other PCs use this PC's lock screen, UAC prompts and windows running as administrator through Ready KVM.";

    /// <summary>Creates or updates the service so it runs this program file, then starts it. Needs administrator rights.</summary>
    public static int Install()
    {
        var binPath = $"\"{Environment.ProcessPath}\" --service";
        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            return Marshal.GetLastWin32Error();
        }

        try
        {
            var service = OpenService(scm, ServiceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                service = CreateService(scm, ServiceName, DisplayName, ServiceAllAccess, ServiceWin32OwnProcess, ServiceAutoStart,
                    ServiceErrorNormal, binPath, null, IntPtr.Zero, null, null, null);
            }
            else if (!ChangeServiceConfig(service, ServiceNoChange, ServiceAutoStart, ServiceNoChange, binPath, null, IntPtr.Zero, null, null, null, DisplayName))
            {
                CloseServiceHandle(service);
                return Marshal.GetLastWin32Error();
            }

            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error();
            }

            var description = new ServiceDescription { lpDescription = Description };
            ChangeServiceConfig2(service, ServiceConfigDescription, ref description);
            CloseServiceHandle(service);
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        using var controller = new ServiceController(ServiceName);
        if (controller.Status != ServiceControllerStatus.Running)
        {
            controller.Start();
            controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
        }

        return 0;
    }

    /// <summary>Stops and deletes the service. Needs administrator rights.</summary>
    public static int Uninstall()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            if (controller.Status is not ServiceControllerStatus.Stopped)
            {
                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
        }
        catch (InvalidOperationException)
        {
            return 0; // not installed
        }

        var scm = OpenSCManager(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero)
        {
            return Marshal.GetLastWin32Error();
        }

        try
        {
            var service = OpenService(scm, ServiceName, Delete);
            if (service == IntPtr.Zero)
            {
                return 0;
            }

            var ok = DeleteService(service);
            CloseServiceHandle(service);
            return ok ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Adds (and starts) or removes the service from inside the app: runs this program again with administrator rights,
    /// which Windows asks the user for (a "no" throws a Win32Exception with code 1223). Returns its exit code.
    /// </summary>
    public static async Task<int> ChangeAsync(bool install)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Ready KVM's program file wasn't found."))
        {
            Arguments = install ? "--install-service" : "--uninstall-service",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows didn't start it.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    /// <summary>
    /// The service runs this program file as SYSTEM, so it may only be added from a folder that programs without
    /// administrator rights can't change (Program Files, where the installer puts Ready KVM). A copy run from anywhere
    /// else (a download folder, say) can turn the service off but not on.
    /// </summary>
    public static bool CanInstallFromHere() => InstallableHere.Value;

    private static readonly Lazy<bool> InstallableHere = new(() =>
    {
        if (Path.GetDirectoryName(Environment.ProcessPath) is not { } folder)
        {
            return false;
        }

        if (Environment.IsPrivilegedProcess)
        {
            // Can write anywhere: go by where it is instead.
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar;
            return folder.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            // If this app (without administrator rights) can add a file there, so could anything else.
            using var probe = new FileStream(Path.Combine(folder, $".readykvm-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return true;
        }
    });

    /// <summary>True when the service is installed and running.</summary>
    public static bool IsRunning()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            return controller.Status == ServiceControllerStatus.Running;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint Delete = 0x10000;
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAutoStart = 0x2;
    private const uint ServiceErrorNormal = 0x1;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceConfigDescription = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceDescription
    {
        public string lpDescription;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateService(
        IntPtr scm, string name, string displayName, uint access, uint serviceType, uint startType, uint errorControl,
        string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(
        IntPtr service, uint serviceType, uint startType, uint errorControl, string? binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref ServiceDescription info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
