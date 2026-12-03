using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Trust;
using ReadyKvm.Linux.Display;
using ReadyKvm.Linux.Input;

namespace ReadyKvm.Linux;

/// <summary>
/// Ready KVM on Linux. Other PCs can control this one through virtual input devices. Using this PC's own mouse
/// to control other PCs, and trusted-network pairing, aren't available on Linux yet.
/// </summary>
internal sealed class LinuxPlatform : IPlatform, IDisposable
{
    private readonly string? _screenOverrideFile;
    private IReadOnlyList<ScreenRect> _monitors;
    private string _monitorSource;

    public LinuxPlatform(string? screenOverrideFile)
    {
        _screenOverrideFile = screenOverrideFile;
        _monitors = LinuxDisplays.Detect(screenOverrideFile, out _monitorSource);
        Injector = new LinuxInputInjector(() => ScreenRect.Union(Volatile.Read(ref _monitors)));
    }

    public LinuxInputInjector Injector { get; }

    IInputInjector IPlatform.Injector => Injector;

    public ISecretProtector Secrets { get; } = new FilePermissionSecretProtector();

    public string MonitorSource => _monitorSource;

    public IInputCapture CreateInputCapture(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey) => new NoInputCapture();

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

    public ScreenPoint GetCursorPosition() => Injector.Position;

    public void SetCursorPosition(ScreenPoint point) => Injector.MoveTo(point.X, point.Y);

    public IReadOnlyList<NetworkDescriptor> GetConnectedNetworks() => [];

    public string? GetForegroundExeName() => null;

    public void Dispose() => Injector.Dispose();
}
