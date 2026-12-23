using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Trust;
using ReadyKvm.Linux.Display;
using ReadyKvm.Linux.Input;
using ReadyKvm.Linux.Input.Capture;

namespace ReadyKvm.Linux;

/// <summary>
/// Ready KVM on Linux. Other PCs control this one through virtual input devices; this PC's own mouse and keyboard
/// control other PCs through <see cref="LinuxInputCapture"/>. Trusted-network pairing isn't available on Linux yet.
/// </summary>
internal sealed class LinuxPlatform : IPlatform, IDisposable
{
    private readonly string? _screenOverrideFile;
    private IReadOnlyList<ScreenRect> _monitors;
    private string _monitorSource;

    public LinuxPlatform(string? screenOverrideFile)
    {
        _screenOverrideFile = screenOverrideFile;
        X11Native.InitThreads(); // the X11 capture reads the mouse on its own thread
        _monitors = LinuxDisplays.Detect(screenOverrideFile, out _monitorSource);
        Injector = new LinuxInputInjector(() => ScreenRect.Union(Volatile.Read(ref _monitors)));
        Injector.Moved += point => Capture?.Core.NoteInjectorMove(point);
    }

    public LinuxInputInjector Injector { get; }

    IInputInjector IPlatform.Injector => Injector;

    public ISecretProtector Secrets { get; } = new FilePermissionSecretProtector();

    public string MonitorSource => _monitorSource;

    /// <summary>This PC's own mouse and keyboard, once the engine has asked for them.</summary>
    public LinuxInputCapture? Capture { get; private set; }

    public IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey)
    {
        var context = new CaptureContext
        {
            Monitors = GetMonitors,
            InjectMove = point => Injector.MoveTo(point.X, point.Y),
        };
        Capture?.Dispose();
        Capture = LinuxInputCapture.Create(onMouse, onKey, context);
        return Capture;
    }

    public IReadOnlyList<ScreenRect> GetMonitors() => Volatile.Read(ref _monitors);

    /// <summary>Reads the monitor layout again. Returns true if it changed.</summary>
    public bool RefreshMonitors()
    {
        var monitors = LinuxDisplays.Detect(_screenOverrideFile, out var source);
        var changed = !monitors.SequenceEqual(Volatile.Read(ref _monitors));
        Volatile.Write(ref _monitors, monitors);
        if (changed || source != _monitorSource)
        {
            _monitorSource = source;
            Log.Info($"Screen layout {source}: {string.Join(", ", monitors)}");
        }

        return changed;
    }

    public ScreenPoint GetCursorPosition() => Capture?.Core.Position ?? Injector.Position;

    public void SetCursorPosition(ScreenPoint point)
    {
        if (Capture is { } capture)
        {
            capture.SetPosition(point);
        }
        else
        {
            Injector.MoveTo(point.X, point.Y);
        }
    }

    public IReadOnlyList<NetworkDescriptor> GetConnectedNetworks() => [];

    public string? GetForegroundExeName() => null;

    /// <summary>
    /// Asks the system to lock this user's desktop session (the service isn't part of one itself). Not every desktop has a
    /// lock screen: SteamOS' Gaming Mode doesn't.
    /// </summary>
    public bool LockScreen()
    {
        if (Tools.Find("loginctl") is not { } loginctl)
        {
            return false;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var (_, session) = Tools.Run(loginctl, "show-user", Environment.UserName, "--property=Display", "--value");
                var (code, _) = session.Length == 0 ? (-1, string.Empty) : Tools.Run(loginctl, "lock-session", session);
                if (code != 0)
                {
                    Log.Info("This PC's desktop session couldn't be locked");
                }
            }
            catch (Exception ex)
            {
                Log.Error("Locking this PC failed", ex);
            }
        });
        return true;
    }

    public void Dispose()
    {
        Capture?.Dispose();
        Injector.Dispose();
    }
}
