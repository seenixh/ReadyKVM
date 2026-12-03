using System.ServiceProcess;
using ReadyKvm.App.Services;
using ReadyKvm.Windows.LockScreen;

namespace ReadyKvm.App;

/// <summary>
/// One program, several roles:
///   (no switch)            the Ready KVM app
///   --service              the Windows service (started by Windows as SYSTEM)
///   --secure-agent         the lock-screen helper (started by the service while the PC is locked)
///   --install-service      register and start the service (run by the installer, elevated)
///   --uninstall-service    stop and remove the service (run by the installer, elevated)
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--service"))
        {
            ServiceBase.Run(new LockScreenService());
            return 0;
        }

        if (args.Contains("--secure-agent"))
        {
            return LockScreenAgent.Run();
        }

        if (args.Contains("--install-service"))
        {
            return ServiceSetup.Install();
        }

        if (args.Contains("--uninstall-service"))
        {
            return ServiceSetup.Uninstall();
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
