using System.Collections.Concurrent;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using Tmds.DBus.Protocol;

namespace ReadyKvm.Linux.Input.Capture;

/// <summary>
/// This PC's mouse and keyboard on GNOME (and other Wayland desktops without layer-shell), through the desktop's
/// input capture portal. Ready KVM asks for a "pointer barrier" along each screen edge that leads to another PC.
/// When the pointer pushes against one, GNOME hands the mouse and keyboard to Ready KVM (they then arrive over an
/// EI connection, <see cref="EiReceiver"/>) and the engine decides whether the pointer moves on. If it doesn't,
/// they go straight back; if it does, they go back when the pointer returns, with the pointer put where the engine
/// says. GNOME asks the user once whether Ready KVM may do this.
/// </summary>
internal sealed class PortalCapture : ICaptureBackend
{
    public const uint KeyboardCapability = 1, PointerCapability = 2;

    public const string NoPortalMessage =
        "GNOME's input capture isn't available (it needs GNOME 45 or later and the xdg-desktop-portal-gnome package). " +
        "On an older GNOME, choose \"GNOME on Xorg\" when you log in";

    public const string DeniedMessage =
        "GNOME wasn't allowed to share the mouse and keyboard. To be asked again, turn \"Control other PCs\" off and on in Settings";

    public const string AskingMessage =
        "GNOME is asking whether Ready KVM may use the mouse and keyboard at the screen's edges: answer its question";

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReenableDelay = TimeSpan.FromSeconds(1);

    private readonly CaptureCore _core;
    private readonly CaptureContext _context;
    private readonly Func<IInputCapturePortal> _open;
    private readonly Func<string?> _loadToken;
    private readonly Action<string> _saveToken;
    private readonly Action<int> _closeFd;
    private readonly BlockingCollection<Action> _commands = [];
    private readonly CancellationTokenSource _cancel = new();
    private readonly ManualResetEventSlim _retry = new();
    private readonly XkbKeymap _keymap = new();
    private readonly object _startGate = new();
    private Thread? _thread;
    private volatile bool _disposed;
    private volatile bool _wanted;
    private volatile string? _problem;
    private IInputCapturePortal? _portal;

    // The rest belongs to the capture's thread.
    private EiReceiver? _ei;
    private int _generation;
    private PortalZones _zones = new([], 0);
    private List<Barrier> _barriers = [];
    private List<PortalBarrier> _applied = [];
    private bool _portalEnabled; // as far as Ready KVM knows: GNOME turns it off on its own when the screens change
    private string? _refused; // the edges GNOME refused last, to say so once
    private bool _barriersDirty;
    private DateTime _reenableAt = DateTime.MaxValue;
    private bool _captured;
    private uint _activationId;
    private string? _ended;

    public PortalCapture(
        CaptureCore core,
        CaptureContext context,
        Func<IInputCapturePortal> open,
        Func<string?>? loadToken = null,
        Action<string>? saveToken = null,
        Action<int>? closeFd = null,
        string name = "GNOME")
    {
        _core = core;
        _context = context;
        _open = open;
        _loadToken = loadToken ?? (() => null);
        _saveToken = saveToken ?? (_ => { });
        _closeFd = closeFd ?? (fd => Native.Libc.close(fd));
        Name = name;
    }

    public string Name { get; }

    public string? Problem => _problem;

    /// <summary>The barriers set now, for messages and tests.</summary>
    public IReadOnlyList<PortalBarrier> Barriers => Volatile.Read(ref _applied);

    /// <summary>True if the desktop is GNOME (XDG_CURRENT_DESKTOP).</summary>
    public static bool IsGnome() =>
        (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? string.Empty)
            .Split(':')
            .Any(d => d.Equals("GNOME", StringComparison.OrdinalIgnoreCase));

    /// <summary>Where the token that spares the user GNOME's question next time is kept.</summary>
    public static string TokenFile => Path.Combine(AppInfo.DataDirectory(), "gnome-input-capture.token");

    public static string? LoadToken()
    {
        try
        {
            return File.Exists(TokenFile) ? File.ReadAllText(TokenFile).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static void SaveToken(string token)
    {
        try
        {
            File.WriteAllText(TokenFile, token);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(TokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"GNOME: couldn't remember that sharing the mouse is allowed: {ex.Message}");
        }
    }

    /// <summary>
    /// The barriers for the edges that lead to other PCs: along each screen edge with no screen beyond it, clear of
    /// the corners when switching there is blocked. Ids count from 1.
    /// </summary>
    internal static List<Barrier> PlaceBarriers(IReadOnlyList<ScreenRect> zones, IEnumerable<Edge> edges, bool blockCorners, int corner = EdgeStrips.CornerMargin)
    {
        var barriers = new List<Barrier>();
        var wanted = edges.Distinct().Order().ToList();
        foreach (var zone in zones)
        {
            foreach (var edge in wanted)
            {
                if (!EdgeStrips.IsOuter(zones, zone, edge))
                {
                    continue;
                }

                var length = edge is Edge.Top or Edge.Bottom ? zone.Width : zone.Height;
                var margin = EdgeStrips.Margin(length, blockCorners, corner);
                var id = (uint)barriers.Count + 1;
                var position = edge switch
                {
                    Edge.Left => new PortalBarrier(id, zone.Left, zone.Top + margin, zone.Left, zone.Bottom - 1 - margin),
                    Edge.Right => new PortalBarrier(id, zone.Right, zone.Top + margin, zone.Right, zone.Bottom - 1 - margin),
                    Edge.Top => new PortalBarrier(id, zone.Left + margin, zone.Top, zone.Right - 1 - margin, zone.Top),
                    _ => new PortalBarrier(id, zone.Left + margin, zone.Bottom, zone.Right - 1 - margin, zone.Bottom),
                };
                barriers.Add(new Barrier(position, zone, edge));
            }
        }

        return barriers;
    }

    public void Start()
    {
        _wanted = true;
        _retry.Set(); // asked again after a "no"
        lock (_startGate)
        {
            if (_thread is null && !_disposed)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "GNOME input capture" };
                _thread.Start();
            }
        }

        Post(() => _barriersDirty = true);
    }

    public void Stop()
    {
        _wanted = false;
        Post(() =>
        {
            if (_captured && _core.Mode == CaptureMode.Free)
            {
                ReleaseCapture(null);
            }

            _barriersDirty = true;
        });
    }

    public void RequestHold() => Post(() =>
    {
        if (_core.Mode == CaptureMode.Held && !_captured)
        {
            // GNOME only hands the mouse over at a barrier; there's no asking for it.
            LostHold("the pointer isn't at an edge GNOME watches");
        }
    });

    public void RequestRelease() => Post(() =>
    {
        if (_core.FinishRelease() is not { } target)
        {
            return; // it went to another PC again
        }

        if (_captured)
        {
            ReleaseCapture(ToDesktop(target)); // GNOME puts the pointer there
        }
        else
        {
            _context.InjectMove(target);
        }
    });

    public void MovePointer(ScreenPoint point) => _context.InjectMove(point);

    public void Refresh() => Post(() => _barriersDirty = true);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancel.Cancel();
        if (_thread is { IsAlive: true } thread && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(3));
        }

        // If the thread is stuck in a call, ending the session is what gives the mouse and keyboard back.
        Interlocked.Exchange(ref _portal, null)?.Dispose();
        _keymap.Dispose();
    }

    // ---- the capture's thread -----------------------------------------------------------------------------------

    private void Run()
    {
        while (!_disposed)
        {
            var waitForUser = false;
            try
            {
                Open();
                Loop();
            }
            catch (PortalUnavailableException ex) when (!_disposed)
            {
                _problem = ex.Message;
                Log.Warn($"This PC's mouse and keyboard can't control other PCs: {ex.Message}");
                return; // the desktop won't start offering it
            }
            catch (Exception ex) when ((ex is PortalDeniedException or SessionEndedException) && !_disposed)
            {
                _problem = ex.Message;
                Log.Warn($"This PC's mouse and keyboard can't control other PCs: {ex.Message}");
                waitForUser = true; // asking again on our own would nag
            }
            catch (Exception ex)
            {
                if (_disposed)
                {
                    return; // shutting down: whatever was going on doesn't matter
                }

                _problem = $"the connection to {Name} ended ({ex.Message})";
                Log.Warn($"{Name} input capture: {ex.Message}");
            }
            finally
            {
                Close();
            }

            if (waitForUser)
            {
                WaitHandle.WaitAny([_retry.WaitHandle, _cancel.Token.WaitHandle]);
            }
            else
            {
                _cancel.Token.WaitHandle.WaitOne(RetryDelay);
            }
        }
    }

    private void Open()
    {
        _retry.Reset();
        _ended = null;
        var generation = ++_generation;
        var portal = _open();
        Volatile.Write(ref _portal, portal);
        portal.Signal += signal => Post(() =>
        {
            if (generation == _generation)
            {
                OnSignal(signal);
            }
        });
        portal.Connect();

        _problem = AskingMessage;
        var session = portal.CreateSession(KeyboardCapability | PointerCapability, _loadToken(), _cancel.Token);
        if ((session.Capabilities & PointerCapability) == 0)
        {
            throw new PortalDeniedException(DeniedMessage);
        }

        if (!string.IsNullOrEmpty(session.RestoreToken))
        {
            _saveToken(session.RestoreToken);
        }

        _ei = new EiReceiver(portal.ConnectToEis(), new EiSink(this, generation), closeFd: _closeFd);
        _ei.Start();
        _zones = portal.GetZones();
        _problem = null;
        _barriersDirty = true;
        Log.Info($"{Name}: input capture is ready (screens: {string.Join(", ", _zones.Zones)})");
    }

    private void Loop()
    {
        while (true)
        {
            if (_ended is { } reason)
            {
                throw new SessionEndedException(reason);
            }

            if (DateTime.UtcNow >= _reenableAt)
            {
                _reenableAt = DateTime.MaxValue;
                _barriersDirty = true;
            }

            if (_barriersDirty && !_captured)
            {
                _barriersDirty = false;
                ApplyBarriers();
            }

            var wait = _reenableAt == DateTime.MaxValue ? Timeout.InfiniteTimeSpan : (_reenableAt - DateTime.UtcNow) switch
            {
                var left when left < TimeSpan.Zero => TimeSpan.Zero,
                var left => left,
            };
            if (_commands.TryTake(out var command, (int)Math.Min(wait.TotalMilliseconds, int.MaxValue), _cancel.Token))
            {
                command();
            }
        }
    }

    private void Close()
    {
        _generation++;
        var held = _captured || _core.Mode != CaptureMode.Free;
        _captured = false;
        _portalEnabled = false;
        _refused = null;
        _barriers = [];
        Volatile.Write(ref _applied, []);
        _zones = new PortalZones([], 0);
        _reenableAt = DateTime.MaxValue;
        _ei?.Dispose();
        _ei = null;
        Interlocked.Exchange(ref _portal, null)?.Dispose();
        if (held)
        {
            LostHold("the connection to GNOME ended");
        }
    }

    private void Post(Action command)
    {
        if (!_disposed)
        {
            _commands.Add(command);
        }
    }

    // ---- barriers -----------------------------------------------------------------------------------------------

    private void ApplyBarriers()
    {
        if (_portal is not { } portal)
        {
            return;
        }

        try
        {
            var wanted = _wanted ? PlaceBarriers(_zones.Zones, _context.LinkedEdges(), _context.BlockCorners(), _context.CornerPixels()) : [];
            if (wanted.Count == 0)
            {
                if (_portalEnabled)
                {
                    DisableQuietly(portal);
                }

                _barriers = [];
                Volatile.Write(ref _applied, []);
                _refused = null;
                return;
            }

            var positions = wanted.Select(b => b.Position).ToList();
            if (!positions.SequenceEqual(_applied))
            {
                // GNOME only takes barriers while capturing is off, and doesn't turn it off for them (the portal's
                // documentation says setting barriers does). Until they're set, nothing counts as set.
                if (_portalEnabled)
                {
                    DisableQuietly(portal);
                }

                Volatile.Write(ref _applied, []);
                var failed = portal.SetPointerBarriers(positions, _zones.ZoneSet);
                _barriers = wanted.Where(b => !failed.Contains(b.Position.Id)).ToList();
                if (failed.Count > 0)
                {
                    var refused = Describe(wanted.Where(b => failed.Contains(b.Position.Id)));
                    if (refused != _refused)
                    {
                        Log.Warn($"{Name} refused {failed.Count} of the screen edges that lead to other PCs: {refused} (its own log may say why)");
                        _refused = refused;
                    }
                }
                else
                {
                    _refused = null;
                    Log.Info($"{Name}: watching {Describe(_barriers)}");
                }

                if (_barriers.Count == 0)
                {
                    // Nothing to watch: ask again in a while (whatever stopped it may have passed).
                    _problem = $"{Name} refused the screen edges that lead to other PCs";
                    _reenableAt = DateTime.UtcNow + RetryDelay;
                    return;
                }

                Volatile.Write(ref _applied, positions);
                _problem = null;
            }

            if (!_portalEnabled)
            {
                // Counted as on before asking: if the answer goes astray, it's turned off before trying again.
                _portalEnabled = true;
                portal.Enable();
            }
        }
        catch (Exception ex) when (ex is DBusExceptionBase or IOException or TimeoutException or InvalidOperationException)
        {
            Log.Warn($"{Name}: setting up the screen edges failed: {ex.Message}");
            Volatile.Write(ref _applied, []);
            _reenableAt = DateTime.UtcNow + RetryDelay;
        }
    }

    /// <summary>Turns capturing off, if GNOME hasn't already (it does when the screens change, without saying so).</summary>
    private void DisableQuietly(IInputCapturePortal portal)
    {
        _portalEnabled = false;
        try
        {
            portal.Disable();
        }
        catch (Exception ex) when (ex is DBusExceptionBase or IOException or TimeoutException or InvalidOperationException)
        {
            // Already off.
        }
    }

    /// <summary>"the right edge (1280,0 to 1280,799)", for the log.</summary>
    private static string Describe(IEnumerable<Barrier> barriers) => string.Join(", ", barriers.Select(b =>
        $"the {b.Edge.ToString().ToLowerInvariant()} edge ({b.Position.X1},{b.Position.Y1} to {b.Position.X2},{b.Position.Y2})"));

    // ---- what the portal says -----------------------------------------------------------------------------------

    private void OnSignal(PortalSignal signal)
    {
        switch (signal)
        {
            case PortalActivated activated:
                OnActivated(activated);
                break;

            case PortalDeactivated deactivated when _captured && deactivated.ActivationId == _activationId:
                _captured = false;
                LostHold("GNOME took the mouse and keyboard back");
                _barriersDirty = true;
                break;

            case PortalDisabled:
                _portalEnabled = false;
                if (_captured)
                {
                    _captured = false;
                    LostHold("GNOME stopped sharing the mouse and keyboard");
                }

                _reenableAt = DateTime.UtcNow + ReenableDelay; // capturing is off until enabled again
                break;

            case PortalZonesChanged:
                if (_portal is { } portal)
                {
                    _zones = portal.GetZones();
                    Volatile.Write(ref _applied, []);
                    _barriersDirty = true;
                    Log.Info($"{Name}: the screens changed ({string.Join(", ", _zones.Zones)})");
                }

                break;

            case PortalClosed closed:
                _ended = $"{Name} stopped sharing the mouse and keyboard ({closed.Reason}). To share them again, turn \"Control other PCs\" off and on in Settings";
                break;
        }
    }

    /// <summary>The pointer pushed against a barrier, and Ready KVM has the mouse and keyboard: does it move on?</summary>
    private void OnActivated(PortalActivated activated)
    {
        _captured = true;
        _activationId = activated.ActivationId;
        if (!_wanted || FindBarrier(activated) is not { } barrier)
        {
            ReleaseCapture(null);
            return;
        }

        // The spot on the edge (GNOME reports where the pointer would have gone, past it).
        var p = barrier.Position;
        var x = double.IsNaN(activated.X) ? (p.X1 + p.X2) / 2.0 : Math.Clamp(activated.X, p.X1, p.X2);
        var y = double.IsNaN(activated.Y) ? (p.Y1 + p.Y2) / 2.0 : Math.Clamp(activated.Y, p.Y1, p.Y2);
        var zone = barrier.Zone;
        (x, y) = barrier.Edge switch
        {
            Edge.Left => ((double)zone.Left, y),
            Edge.Right => (zone.Right - 1, y),
            Edge.Top => (x, (double)zone.Top),
            _ => (x, zone.Bottom - 1),
        };
        var along = barrier.Edge is Edge.Top or Edge.Bottom ? x - zone.Left : y - zone.Top;
        var onEdge = EdgeStrips.ToScreen(_zones.Zones, zone, barrier.Edge, along, 0, _context.Monitors());
        if (_core.EdgePush(onEdge, barrier.Edge) && _core.Mode == CaptureMode.Held)
        {
            return; // on another PC now: keep the mouse and keyboard
        }

        ReleaseCapture((Math.Floor(x), Math.Floor(y))); // not this time: back where it was
    }

    private Barrier? FindBarrier(PortalActivated activated)
    {
        if (_barriers.Count == 0)
        {
            return null;
        }

        if (activated.BarrierId is > 0 and var id && _barriers.FirstOrDefault(b => b.Position.Id == id) is { } known)
        {
            return known;
        }

        if (double.IsNaN(activated.X) || double.IsNaN(activated.Y))
        {
            return _barriers[0];
        }

        // Not said: the nearest one.
        return _barriers.MinBy(b =>
        {
            var p = b.Position;
            var dx = Math.Max(Math.Max(p.X1 - activated.X, 0), activated.X - p.X2);
            var dy = Math.Max(Math.Max(p.Y1 - activated.Y, 0), activated.Y - p.Y2);
            return (dx * dx) + (dy * dy);
        });
    }

    /// <summary>Gives the mouse and keyboard back to GNOME, with the pointer at <paramref name="cursor"/>.</summary>
    private void ReleaseCapture((double X, double Y)? cursor)
    {
        if (!_captured || _portal is not { } portal)
        {
            return;
        }

        _captured = false;
        _core.StopRepeat();
        _barriersDirty = true; // anything put off meanwhile
        try
        {
            portal.Release(_activationId, cursor);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or IOException or TimeoutException or InvalidOperationException)
        {
            Log.Warn($"{Name}: giving the mouse back failed ({ex.Message}); stopping capture for a moment");

            // Disabling ends capturing too; if even that fails, ending the session does (the thread starts again).
            portal.Disable();
            _portalEnabled = false;
            _reenableAt = DateTime.UtcNow + ReenableDelay;
        }
    }

    /// <summary>The mouse and keyboard couldn't be taken, or GNOME took them back: the pointer is here after all.</summary>
    private void LostHold(string reason)
    {
        _core.StopRepeat();
        if (_core.Mode == CaptureMode.Free)
        {
            return;
        }

        _core.HoldFailed();
        Log.Warn($"{Name}: the pointer stays on this PC: {reason}");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                _context.HoldLost();
            }
            catch (Exception ex)
            {
                Log.Warn($"Bringing the pointer back failed: {ex.Message}");
            }
        });
    }

    /// <summary>A spot in Ready KVM's coordinates, in GNOME's.</summary>
    private (double X, double Y) ToDesktop(ScreenPoint point) => EdgeStrips.ToDesktop(_zones.Zones, point, _context.Monitors());

    internal sealed record Barrier(PortalBarrier Position, ScreenRect Zone, Edge Edge);

    private sealed class SessionEndedException(string message) : Exception(message);

    /// <summary>The captured mouse and keyboard, on the EI connection's thread. They only count while on another PC.</summary>
    private sealed class EiSink(PortalCapture owner, int generation) : IEiSink
    {
        private bool Holding => owner._core.Mode == CaptureMode.Held;

        public void Motion(double dx, double dy) => owner._core.RelativeMove(dx, dy);

        public void Button(uint code, bool down)
        {
            if (Holding && WaylandCapture.ToButton(code) is { } button)
            {
                owner._core.Button(button, down);
            }
        }

        public void Scroll(int x120, int y120)
        {
            if (!Holding)
            {
                return;
            }

            // EI counts down and right as positive; Windows counts up and right.
            if (y120 != 0)
            {
                owner._core.Wheel(-y120, horizontal: false);
            }

            if (x120 != 0)
            {
                owner._core.Wheel(x120, horizontal: true);
            }
        }

        public void Key(ushort code, bool down)
        {
            if (Holding)
            {
                owner._core.Key(code, down, owner._keymap.Keysym(code));
            }
        }

        public void Keymap(int fd, uint size) => owner._keymap.Load(EiReceiver.KeymapXkb, fd, size);

        public void Group(uint group) => owner._keymap.Layout = group;

        public void Ended(string reason) => owner.Post(() =>
        {
            if (generation == owner._generation)
            {
                owner._ended = $"{owner.Name} ended the input connection ({reason}). To share the mouse and keyboard again, turn \"Control other PCs\" off and on in Settings";
            }
        });
    }
}
