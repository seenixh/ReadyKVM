using System.Net.Sockets;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Linux.Control;
using ReadyKvm.Linux.Gui.ViewModels;
using ReadyKvm.Linux.Updates;

namespace ReadyKvm.Linux.Gui;

/// <summary>
/// "readykvm gui": opens the window. Only one window opens: starting it again brings the open one to the front.
/// The window is only a view of the background service, which does the work whether or not it's open.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class GuiLauncher
{
    private const string LockName = "window.lock";
    private const string SocketName = "window.sock";

    public static int Run(string dataDir, string[] args)
    {
        // After an update, the new window waits for the old one to close.
        var restarting = args.Contains("--restart");
        using var windowLock = TakeLock(dataDir, restarting ? TimeSpan.FromSeconds(20) : TimeSpan.Zero);
        if (windowLock is null)
        {
            if (!AskOpenWindowToShow(dataDir))
            {
                Console.Error.WriteLine("Ready KVM's window is already open.");
            }

            return 0;
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            Console.Error.WriteLine("Ready KVM's window needs the desktop (an X11 or XWayland display). Open it from your app menu, "
                + "or use 'readykvm status' in a terminal.");
            return 1;
        }

        Log.Initialize(Path.Combine(dataDir, "logs"), "window.log");
        CrashGuard.Install();
        Log.Info($"Ready KVM {AppInfo.Version} window opening on {LinuxReports.SystemText}");

        MainWindow? window = null;
        var model = new MainViewModel(
            new SocketServiceLink(ControlProtocol.SocketPath(dataDir)),
            new LinuxDesktop(dataDir, () => window),
            new LinuxUpdater(dataDir));
        GuiApp.CreateMainWindow = () => window = new MainWindow(model);

        using var showRequests = ListenForShowRequests(dataDir, () => Dispatcher.UIThread.Post(() =>
        {
            if (window is null)
            {
                return;
            }

            window.Show();
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
        }));

        try
        {
            return Build().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            Log.Info("Window closed");
            Log.Flush(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Avalonia, set up the way the window uses it.</summary>
    public static AppBuilder Build() => AppBuilder.Configure<GuiApp>()
        .UsePlatformDetect()
        .With(new X11PlatformOptions { WmClass = "readykvm" }) // matches StartupWMClass in readykvm.desktop
        .WithInterFont()
        .LogToTrace();

    private static FileStream? TakeLock(string dataDir, TimeSpan wait)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return new FileStream(Path.Combine(dataDir, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(250);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>The open window listens here; a connection asks it to come to the front.</summary>
    private static Socket? ListenForShowRequests(string dataDir, Action show)
    {
        var path = Path.Combine(dataDir, SocketName);
        ControlChannel.TryDelete(path);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(4);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Window: another start can't bring this window forward: {ex.Message}");
            listener.Dispose();
            return null;
        }

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var client = await listener.AcceptAsync();
                    show();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }
            }
        });
        return listener;
    }

    private static bool AskOpenWindowToShow(string dataDir)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(Path.Combine(dataDir, SocketName)));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
