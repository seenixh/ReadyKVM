using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Platform;
using ReadyKvm.Linux.Clipboard;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// Lets this PC's own mouse and keyboard control other PCs, like Ready KVM on Windows: the engine is told what the
/// mouse and keyboard do, and while the pointer is on another PC, the desktop is asked to hand them over. How
/// depends on the desktop: <see cref="WaylandCapture"/>, <see cref="PortalCapture"/> (GNOME) or <see cref="X11Capture"/>.
/// </summary>
internal sealed class LinuxInputCapture : IInputCapture, IDisposable
{
    private readonly ICaptureBackend? _backend;
    private readonly string? _unavailable;
    private readonly object _gate = new();
    private readonly Timer _refresh;
    private volatile bool _running;
    private bool _active;

    public LinuxInputCapture(CaptureCore core, CaptureContext context, ICaptureBackend? backend, string? unavailable = null, string? hint = null)
    {
        Core = core;
        Context = context;
        _backend = backend;
        _unavailable = backend is null ? unavailable ?? "this desktop isn't supported" : null;
        Hint = backend is null ? null : hint;

        // Which edges lead to other PCs changes as PCs connect and leave: look again now and then (cheap).
        _refresh = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public CaptureCore Core { get; }

    public CaptureContext Context { get; }

    public bool IsRunning => _running;

    /// <summary>"Wayland", "X11" or "GNOME", or null when this desktop can't be used.</summary>
    public string? Method => _backend?.Name;

    /// <summary>Watching the mouse and keyboard now (running, and turned on in the settings).</summary>
    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    /// <summary>Why this PC's mouse and keyboard can't control other PCs, or null when they can.</summary>
    public string? Problem => _unavailable ?? _backend?.Problem;

    /// <summary>Something to change outside Ready KVM for it to work, such as a virtual machine's mouse, or null.</summary>
    public string? Hint { get; }

    /// <summary>Chooses how to read the mouse and keyboard on this desktop.</summary>
    public static LinuxInputCapture Create(Func<MouseHookEvent, bool> onMouse, Func<KeyHookEvent, bool> onKey, CaptureContext context)
    {
        var core = new CaptureCore(onMouse, onKey, () => context.Monitors());
        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        if (WaylandCapture.FindSocket() is { } socket)
        {
            // An X11 app on Wayland (Xwayland) only sees the mouse over its own windows: no fallback to X11.
            var globals = WaylandCapture.ProbeGlobals(() => UnixWaylandSocket.Connect(socket), TimeSpan.FromSeconds(3));
            if (globals is not null && !WaylandCapture.CanCapture(globals))
            {
                // No edge strips here (GNOME): the desktop's input capture portal hands the mouse over instead.
                var gnome = PortalCapture.IsGnome();
                var hint = gnome ? VirtualMachine.MouseHint(VirtualMachine.Detect()) : null;
                if (hint is not null)
                {
                    Log.Info(hint);
                }

                return new LinuxInputCapture(
                    core,
                    context,
                    new PortalCapture(
                        core,
                        context,
                        () => new DBusInputCapturePortal(),
                        PortalCapture.LoadToken,
                        PortalCapture.SaveToken,
                        name: gnome ? "GNOME" : "the desktop's input capture"),
                    hint: hint);
            }

            core.ReturnInset = EdgeStrips.CornerMargin;
            return new LinuxInputCapture(core, context, new WaylandCapture(core, context, () => UnixWaylandSocket.Connect(socket)));
        }

        if (session == "wayland")
        {
            return new LinuxInputCapture(core, context, null, "the desktop's Wayland connection wasn't found (log out and in again, then restart Ready KVM)");
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return new LinuxInputCapture(core, context, new X11Capture(core, context));
        }

        return new LinuxInputCapture(core, context, null, "no desktop was found (Ready KVM needs to run in your desktop session)");
    }

    public void Start()
    {
        _running = true;
        if (_backend is null)
        {
            Log.Warn($"This PC's mouse and keyboard can't control other PCs: {_unavailable}");
            return;
        }

        Apply();
    }

    public void Stop()
    {
        _running = false;
        Apply();
    }

    public void Hold(ScreenPoint park)
    {
        if (Core.Hold(park))
        {
            _backend?.RequestHold();
        }
    }

    public void Release()
    {
        if (Core.Release())
        {
            _backend?.RequestRelease();
        }
    }

    /// <summary>The engine moves the pointer (only where it is, while the mouse is held).</summary>
    public void SetPosition(ScreenPoint point)
    {
        if (!Core.TrySetPosition(point))
        {
            if (_backend is null)
            {
                Context.InjectMove(point);
            }
            else
            {
                _backend.MovePointer(point);
            }
        }
    }

    /// <summary>The layout, the connected PCs, the screens or the settings may have changed.</summary>
    public void Refresh()
    {
        if (Apply())
        {
            _backend?.Refresh();
        }
    }

    /// <summary>Starts or stops watching as the engine and the setting say. True while watching.</summary>
    private bool Apply()
    {
        if (_backend is null)
        {
            return false;
        }

        bool wanted;
        try
        {
            wanted = _running && Context.Enabled();
        }
        catch (Exception ex)
        {
            Log.Warn($"Input capture: {ex.Message}");
            return false;
        }

        lock (_gate)
        {
            if (wanted == _active)
            {
                return wanted;
            }

            _active = wanted;
        }

        if (wanted)
        {
            Log.Info($"Using this PC's mouse and keyboard for other PCs ({_backend.Name})");
            _backend.Start();
        }
        else
        {
            if (Core.Mode == CaptureMode.Held)
            {
                // Turned off while on another PC: bring the pointer home first.
                ThreadPool.QueueUserWorkItem(_ => Context.HoldLost());
            }

            _backend.Stop();
        }

        return wanted;
    }

    public void Dispose()
    {
        _refresh.Dispose();
        _backend?.Dispose();
        Core.Dispose();
    }
}
