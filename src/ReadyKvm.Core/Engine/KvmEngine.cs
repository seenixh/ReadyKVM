using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Geometry;
using ReadyKvm.Core.Input;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Transfer;

namespace ReadyKvm.Core.Engine;

/// <summary>
/// The keyboard/mouse switching brain.
/// <para>
/// As the <b>controller</b> (the PC whose physical mouse/keyboard is used) it watches the local pointer.
/// When the pointer is pushed off an edge that has a neighbouring PC in the layout, local input is
/// swallowed and forwarded instead; the remote pointer position is tracked here, so this PC also decides
/// when the pointer moves on to the next PC or comes back.
/// </para>
/// <para>
/// As a <b>controlled</b> PC it replays input it receives (through the platform's injector), and hands
/// control back if someone touches its own mouse or keyboard.
/// </para>
/// <para>
/// Every key/button press remembers which PC received it, so the matching release always goes to the
/// same PC even if the pointer moved in between (no stuck keys).
/// </para>
/// </summary>
public sealed class KvmEngine : IDisposable
{
    private const long SwitchDebounceMs = 120;
    private const int HomeInset = 48;

    /// <summary>After entering a PC, the pointer must move this far in before it can leave through the same edge...</summary>
    private const int EntryGuardPixels = 32;

    /// <summary>
    /// ...or this long must pass. Long enough that a hand wobble right after crossing doesn't bounce the pointer
    /// straight back, short enough that pushing back on purpose gets through.
    /// </summary>
    private const long EntryGuardMs = 400;

    /// <summary>
    /// Edge resistance: how far the mouse must be pushed against the edge, or how long. Whichever comes first is enough,
    /// so a push that goes on always gets through, however slow it is.
    /// </summary>
    private const int LightPushPixels = 16, FirmPushPixels = 60;
    private const long LightPushMs = 120, FirmPushMs = 350;

    /// <summary>Pushes against the same edge with less than this between them are one push.</summary>
    private const long PushGapMs = 500;

    /// <summary>A push towards a sleeping PC wakes it when it's this far and this long: more than bumping into the edge.</summary>
    private const int WakePushPixels = 150;
    private const long WakePushMs = 400;

    /// <summary>The user hears this often that the same PC is being woken.</summary>
    private const long WakeNoticeMs = 60_000;

    /// <summary>Holding the pointer at an edge with a PC beyond it counts as once within this time...</summary>
    private const long HeldAtEdgeLogMs = 10_000;

    /// <summary>...and the log says the same reason this often, with how many times it was.</summary>
    private static readonly TimeSpan HeldAtEdgeRepeat = TimeSpan.FromMinutes(30);

    /// <summary>Physical movement needed (within a short window) before a controlled PC takes control back.</summary>
    private const int ReclaimMovePixels = 16;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(400);
    private static readonly Guid Swallowed = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private const ushort VkControl = 0x11, VkMenu = 0x12, VkLControl = 0xA2, VkRControl = 0xA3, VkLMenu = 0xA4, VkRMenu = 0xA5;
    private const ushort VkHome = 0x24, VkF1 = 0x70, VkF4 = 0x73, VkP = 0x50;

    private readonly object _gate = new();
    private readonly Guid _localId;
    private readonly PeerManager _peers;
    private readonly FileTransferService _files;
    private readonly IUiBridge _ui;
    private readonly Func<MachineLayout> _layout;
    private readonly Func<AppSettings> _settings;
    private readonly string _stagingRoot;
    private readonly IPlatform _platform;
    private readonly IInputInjector _injector;
    private readonly IInputCapture _hook;
    private readonly Dictionary<ushort, Guid> _keyOwner = new();
    private readonly Dictionary<MouseButton, Guid> _buttonOwner = new();

    private IReadOnlyList<ScreenRect> _localMonitors = Array.Empty<ScreenRect>();
    private ScreenPoint _parkPoint;
    private ScreenPoint _lastLocal;
    private Edge? _entryEdge;
    private bool _pointerHidden;
    private long _lastPhysicalMoveTicks;
    private int _physicalMoveAccumulated;
    private ScreenPoint _homePoint;
    private Guid _active;
    private ScreenPoint _remotePos;
    private Guid _controlledBy;
    private bool _suspended;
    private string? _suspendReason;
    private long _lastSwitchTicks;
    private Edge? _pushEdge;
    private Guid _pushOn;
    private long _pushStartTicks;
    private long _pushLastTicks;
    private int _pushPixels;
    private Guid _wokenPc;
    private long _wokenTicks;
    private long _wokenCallTicks;
    private string? _heldAtEdgeReason;
    private long _heldAtEdgeTicks;
    private bool _ctrlDown;
    private bool _altDown;
    private Guid _dragOutId;
    private IncomingDrag? _incoming;

    public KvmEngine(
        Guid localId,
        PeerManager peers,
        FileTransferService files,
        IUiBridge ui,
        Func<MachineLayout> layout,
        Func<AppSettings> settings,
        string stagingRoot,
        IPlatform platform)
    {
        _localId = localId;
        _active = localId;
        _peers = peers;
        _files = files;
        _ui = ui;
        _layout = layout;
        _settings = settings;
        _stagingRoot = stagingRoot;
        _platform = platform;
        _injector = platform.Injector;
        _hook = platform.CreateInputCapture(OnMouse, OnKey);
    }

    /// <summary>Active machine, controlled-by or paused state changed.</summary>
    public event Action? StateChanged;

    /// <summary>The pointer arrived on this PC (from a remote PC, or because this PC got control back).</summary>
    public event Action? CursorArrived;

    /// <summary>The pause hotkey was pressed.</summary>
    public event Action? PauseToggleRequested;

    /// <summary>What a PC in the layout is called that isn't connected or on the network (null if that isn't known).</summary>
    public Func<Guid, string?> LayoutName { get; init; } = _ => null;

    /// <summary>The PC currently receiving this PC's keyboard and mouse (this PC's own id when local).</summary>
    public Guid ActiveMachine
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    /// <summary>The PC currently controlling this one, or <see cref="Guid.Empty"/>.</summary>
    public Guid ControlledBy
    {
        get
        {
            lock (_gate)
            {
                return _controlledBy;
            }
        }
    }

    public bool IsSuspended
    {
        get
        {
            lock (_gate)
            {
                return _suspended;
            }
        }
    }

    /// <summary>The pointer is on this PC (either used locally or driven by another PC).</summary>
    public bool IsCursorHere => ActiveMachine == _localId;

    /// <summary>Files dragged from another PC are on their way here, or being dropped.</summary>
    public bool IsReceivingDrag
    {
        get
        {
            lock (_gate)
            {
                return _incoming is { IsDone: false };
            }
        }
    }

    public IReadOnlyList<ScreenRect> LocalMonitors
    {
        get
        {
            lock (_gate)
            {
                return _localMonitors;
            }
        }
    }

    /// <summary>
    /// The edges of this PC's screen that lead to another PC right now (in the layout, connected and not paused).
    /// Where the system can't watch the whole screen (Wayland), only these edges are watched.
    /// </summary>
    public IReadOnlyList<Edge> LinkedEdges()
    {
        lock (_gate)
        {
            if (_suspended)
            {
                return [];
            }

            var layout = _layout();
            return Enum.GetValues<Edge>()
                .Where(edge => layout.Neighbor(_localId, edge, IsRoutableLocked) is Guid target && target != _localId && MonitorsOf(target).Count > 0)
                .ToList();
        }
    }

    public void Start()
    {
        RefreshDisplays();
        if (!IsSuspended)
        {
            _hook.Start();
        }
    }

    public void Dispose()
    {
        _hook.Stop();
        _injector.ReleaseAll();
    }

    /// <summary>
    /// Lets go of every key and button other PCs hold down here. Once more after the connections are closed: Ready KVM may
    /// close while another PC is using this one (for an update), and a key pressed at the last moment mustn't stay down.
    /// </summary>
    public void ReleaseInput() => _injector.ReleaseAll();

    public PeerInfoMessage BuildLocalInfo()
    {
        lock (_gate)
        {
            return new PeerInfoMessage(
                _settings().MachineName,
                typeof(KvmEngine).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                _localMonitors,
                _suspended,
                _suspendReason);
        }
    }

    /// <summary>Re-reads the monitor layout (call on display changes).</summary>
    public void RefreshDisplays()
    {
        var monitors = _platform.GetMonitors();
        bool changed;
        lock (_gate)
        {
            changed = !_localMonitors.SequenceEqual(monitors);
            _localMonitors = monitors;
            _parkPoint = monitors[0].Center;
            if (_homePoint == default)
            {
                _homePoint = _parkPoint;
            }
        }

        if (changed)
        {
            Log.Info($"Displays: {string.Join(", ", monitors)}");
            _peers.BroadcastLocalInfo();
        }
    }

    /// <summary>Pauses or resumes keyboard/mouse sharing on this PC (manual pause or auto-disable rule).</summary>
    public void SetSuspended(bool suspended, string? reason)
    {
        var release = false;
        var stopHook = false;
        var startHook = false;
        lock (_gate)
        {
            _suspendReason = suspended ? reason : null;
            if (_suspended != suspended)
            {
                _suspended = suspended;
                if (suspended)
                {
                    // The input hooks stop while paused, so nothing would bring a hidden pointer back.
                    ShowLeftBehindPointerLocked();
                    ReleaseRemoteOwnedLocked();
                    ReturnHomeLocked(sendDeactivate: true);
                    if (_controlledBy != Guid.Empty)
                    {
                        _peers.Send(_controlledBy, ControlReclaimedMessage.Instance);
                        _controlledBy = Guid.Empty;
                        release = true;
                    }

                    stopHook = true;
                }
                else
                {
                    startHook = true;
                }
            }
        }

        if (release)
        {
            _injector.ReleaseAll();
        }

        if (stopHook)
        {
            _hook.Stop();
        }

        if (startHook)
        {
            _hook.Start();
        }

        Log.Info(suspended ? $"Sharing paused: {reason}" : "Sharing resumed");
        _peers.BroadcastLocalInfo();
        RaiseStateChanged();
    }

    /// <summary>Brings the pointer back to this PC (hotkey, session lock, or UI).</summary>
    public void ReturnHome()
    {
        lock (_gate)
        {
            ReturnHomeLocked(sendDeactivate: true);
        }
    }

    /// <summary>Moves the pointer straight to another PC (hotkey or UI).</summary>
    public void JumpTo(Guid machine)
    {
        lock (_gate)
        {
            JumpToLocked(machine);
        }
    }

    public void OnPeerDisconnected(Peer peer)
    {
        var release = false;
        lock (_gate)
        {
            if (_active == peer.Id)
            {
                ReturnHomeLocked(sendDeactivate: false);
            }

            if (_controlledBy == peer.Id)
            {
                _controlledBy = Guid.Empty;
                release = true;
                RaiseStateChanged();
            }

            foreach (var key in _keyOwner.Where(k => k.Value == peer.Id).Select(k => k.Key).ToList())
            {
                _keyOwner.Remove(key);
            }

            foreach (var button in _buttonOwner.Where(b => b.Value == peer.Id).Select(b => b.Key).ToList())
            {
                _buttonOwner.Remove(button);
            }
        }

        if (release)
        {
            _injector.ReleaseAll();
        }
    }

    /// <summary>A peer paused (e.g. started a game): if it is being controlled, come back.</summary>
    public void OnPeerInfoChanged(Peer peer)
    {
        if (!peer.Suspended)
        {
            return;
        }

        lock (_gate)
        {
            if (_active == peer.Id)
            {
                ReturnHomeLocked(sendDeactivate: true);
            }
        }
    }

    public void HandlePeerMessage(Peer from, IMessage message)
    {
        switch (message)
        {
            case ActivateMessage activate:
                OnActivate(from, activate);
                break;
            case MouseMoveMessage move:
                if (IsControlledBy(from.Id))
                {
                    _injector.MoveTo(move.X, move.Y);
                }

                break;
            case MouseButtonMessage button:
                OnRemoteButton(from, button);
                break;
            case MouseWheelMessage wheel:
                if (IsControlledBy(from.Id))
                {
                    _injector.Wheel(wheel.Delta, wheel.Horizontal);
                }

                break;
            case KeyMessage key:
                if (!key.Up)
                {
                    if (IsControlledBy(from.Id))
                    {
                        _injector.Key(key.VirtualKey, key.ScanCode, key.Extended, up: false);
                    }
                }
                else if (_injector.IsKeyDown(key.VirtualKey))
                {
                    // Releases are always honoured so a key can never get stuck down.
                    _injector.Key(key.VirtualKey, key.ScanCode, key.Extended, up: true);
                }

                break;
            case DeactivateMessage deactivate:
                OnDeactivate(from, deactivate);
                break;
            case ControlReclaimedMessage:
                OnReclaimedByPeer(from);
                break;
            case DragProbeResultMessage probe when probe.Files.Entries.Count > 0:
                DeliverDragEnter(probe.DragId, from.Id, probe.Files);
                break;
            case DragEnterMessage enter when IsControlledBy(from.Id):
                BeginIncomingDrag(enter.DragId, enter.SourceId, enter.Files, isLocalTarget: false);
                break;
        }
    }

    /// <summary>
    /// Called by the UI when it is ready to start the local drag of received files: presses the left button
    /// (on the ghost window under the pointer). Returns false if the user already let go.
    /// </summary>
    public bool BeginIncomingOleDrag(IncomingDrag drag)
    {
        if (!drag.TryStartDragging())
        {
            if (drag.ButtonReleased)
            {
                _ = Task.Run(() => SaveIncomingDrag(drag));
            }

            return false;
        }

        if (drag.IsLocalTarget)
        {
            _injector.SendButtonRaw(MouseButton.Left, down: true);
        }
        else
        {
            _injector.Button(MouseButton.Left, down: true);
        }

        return true;
    }

    /// <summary>Called by the UI after the local drag of received files ended.</summary>
    public void CompleteIncomingDrag(IncomingDrag drag)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_incoming, drag))
            {
                _incoming = null;
            }
        }

        _injector.ForgetButton(MouseButton.Left);
        drag.SetFinished();
    }

    // ---------------------------------------------------------------- local input (hook thread)

    private bool OnMouse(MouseHookEvent e)
    {
        if (e.ExtraInfo == InputSignature.Value)
        {
            return false;
        }

        lock (_gate)
        {
            if (_controlledBy != Guid.Empty)
            {
                if (e.Injected || !IsDeliberateLocalMouse(e))
                {
                    return false;
                }

                ReclaimLocked();
            }

            // Someone is using this PC's own mouse again: show the pointer that was hidden when it moved on.
            if (_pointerHidden && IsDeliberateLocalMouse(e))
            {
                ShowLeftBehindPointerLocked();
            }

            return _active == _localId ? LocalMouseLocked(e) : RemoteMouseLocked(e);
        }
    }

    /// <summary>
    /// While another PC drives this one, a click or a real movement of this PC's own mouse takes control back.
    /// A pixel or two of sensor jitter does not.
    /// </summary>
    private bool IsDeliberateLocalMouse(MouseHookEvent e)
    {
        if (e.Message != InputMessages.WM_MOUSEMOVE)
        {
            return true;
        }

        var current = _platform.GetCursorPosition();
        var now = Environment.TickCount64;
        if (now - _lastPhysicalMoveTicks > 300)
        {
            _physicalMoveAccumulated = 0;
        }

        _lastPhysicalMoveTicks = now;
        _physicalMoveAccumulated += Math.Abs(e.X - current.X) + Math.Abs(e.Y - current.Y);
        return _physicalMoveAccumulated >= ReclaimMovePixels;
    }

    private bool OnKey(KeyHookEvent e)
    {
        if (e.ExtraInfo == InputSignature.Value)
        {
            return false;
        }

        lock (_gate)
        {
            if (_controlledBy != Guid.Empty)
            {
                if (e.Injected)
                {
                    return false;
                }

                ReclaimLocked();
            }

            TrackModifiers(e);

            if (!e.Up && _ctrlDown && _altDown && !_suspended && _settings().HotkeysEnabled && TryHotkeyLocked(e.VirtualKey))
            {
                _keyOwner[e.VirtualKey] = Swallowed;
                return true;
            }

            Guid owner;
            if (!e.Up)
            {
                if (!_keyOwner.TryGetValue(e.VirtualKey, out owner))
                {
                    owner = _active;
                    _keyOwner[e.VirtualKey] = owner;
                }
            }
            else if (!_keyOwner.Remove(e.VirtualKey, out owner))
            {
                owner = _active;
            }

            if (owner == _localId)
            {
                return false;
            }

            if (owner != Swallowed)
            {
                _peers.Send(owner, new KeyMessage(e.VirtualKey, e.ScanCode, e.Extended, e.Up));
            }

            return true;
        }
    }

    private bool LocalMouseLocked(MouseHookEvent e)
    {
        switch (e.Message)
        {
            case InputMessages.WM_MOUSEMOVE:
            {
                // The hook reports where the pointer *would* go, which can be past the screen edge (Windows
                // clamps it afterwards). Compare with where it is now to get this event's real movement.
                var current = _platform.GetCursorPosition();
                int dx = e.X - current.X, dy = e.Y - current.Y;
                if (CursorGeometry.IsImplausibleDelta(_localMonitors, current, dx, dy))
                {
                    return true; // computed before a pointer warp; applying it would make the pointer jump
                }

                var move = CursorGeometry.Move(_localMonitors, current, dx, dy);
                _lastLocal = move.Position;
                var localBounds = ScreenRect.Union(_localMonitors);
                UpdateEntryGuard(localBounds, move.Position);
                TrackPush(_localId, localBounds, current, dx, dy, move);
                if (_suspended || move.Exit is not Edge edge || Debounced() || IsEntryGuarded(edge))
                {
                    return false;
                }

                if (_settings().BlockCornerSwitching && CursorGeometry.IsNearCorner(_localMonitors, move.Position, edge, _settings().CornerPixels))
                {
                    if (_layout().Neighbor(_localId, edge) is Guid beyond && beyond != _localId)
                    {
                        NoteHeldAtEdgeLocked($"a corner of the screen, and \"Don't switch PCs at screen corners\" is on ({NameOf(beyond)} is beyond)");
                    }

                    return false;
                }

                if (_layout().Neighbor(_localId, edge, IsRoutableLocked) is not Guid target || target == _localId)
                {
                    NoteUnreachableNeighborLocked(_localId, edge);
                    return false;
                }

                var targetMonitors = MonitorsOf(target);
                if (targetMonitors.Count == 0)
                {
                    return false;
                }

                if (_hook.SeesEveryMove && IsResisted())
                {
                    return false;
                }

                var entry = CursorGeometry.MapEntry(edge, localBounds, move.Position, targetMonitors);
                _homePoint = move.Position;
                SwitchLocked(target, entry, edge);
                return true;
            }

            case InputMessages.WM_MOUSEWHEEL:
            case InputMessages.WM_MOUSEHWHEEL:
                return false;
        }

        if (ToButton(e) is not (MouseButton button, bool down))
        {
            return false;
        }

        if (down)
        {
            _buttonOwner[button] = _localId;
            return false;
        }

        if (button == MouseButton.Left)
        {
            _dragOutId = Guid.Empty;
            if (_incoming is { IsLocalTarget: true, ButtonReleased: false } drag)
            {
                _buttonOwner.Remove(button);
                var state = drag.MarkReleased();
                if (state == IncomingDragState.Ready)
                {
                    _ = Task.Run(() => SaveIncomingDrag(drag));
                }

                // During our own drag the release performs the drop; otherwise there is nothing to release.
                return state != IncomingDragState.Dragging;
            }
        }

        if (_buttonOwner.Remove(button, out var owner) && owner != _localId)
        {
            if (owner != Swallowed)
            {
                _peers.Send(owner, new MouseButtonMessage(button, false));
            }

            return true;
        }

        return false;
    }

    private bool RemoteMouseLocked(MouseHookEvent e)
    {
        switch (e.Message)
        {
            case InputMessages.WM_MOUSEMOVE:
            {
                // The local pointer is held still (every move is blocked), so the event's offset from the
                // current position is exactly how far the user moved the mouse.
                var current = _platform.GetCursorPosition();
                int dx = e.X - current.X, dy = e.Y - current.Y;
                if ((dx == 0 && dy == 0) || CursorGeometry.IsImplausibleDelta(_localMonitors, current, dx, dy))
                {
                    return true;
                }

                var peer = _peers.Get(_active);
                if (peer is not { IsConnected: true } || peer.Monitors.Count == 0)
                {
                    ReturnHomeLocked(sendDeactivate: false);
                    return true;
                }

                var result = CursorGeometry.Move(peer.Monitors, _remotePos, dx, dy);
                var remoteBounds = ScreenRect.Union(peer.Monitors);
                UpdateEntryGuard(remoteBounds, result.Position);
                TrackPush(_active, remoteBounds, _remotePos, dx, dy, result);
                if (result.Exit is Edge edge && !Debounced() && !IsEntryGuarded(edge))
                {
                    if (_layout().Neighbor(_active, edge, IsRoutableLocked) is Guid target && target != _active)
                    {
                        var targetMonitors = MonitorsOf(target);
                        if (targetMonitors.Count > 0 && !IsResisted())
                        {
                            var entry = CursorGeometry.MapEntry(edge, remoteBounds, result.Position, targetMonitors);
                            SwitchLocked(target, entry, edge);
                            return true;
                        }
                    }
                    else
                    {
                        NoteUnreachableNeighborLocked(_active, edge);
                    }
                }

                if (result.Position != _remotePos)
                {
                    _remotePos = result.Position;
                    _peers.Send(_active, new MouseMoveMessage(result.Position.X, result.Position.Y));
                }

                return true;
            }

            case InputMessages.WM_MOUSEWHEEL:
            case InputMessages.WM_MOUSEHWHEEL:
                _peers.Send(_active, new MouseWheelMessage((short)(e.MouseData >> 16), e.Message == InputMessages.WM_MOUSEHWHEEL));
                return true;
        }

        if (ToButton(e) is not (MouseButton button, bool down))
        {
            return true;
        }

        if (down)
        {
            _buttonOwner[button] = _active;
            _peers.Send(_active, new MouseButtonMessage(button, true));
            return true;
        }

        if (button == MouseButton.Left)
        {
            _dragOutId = Guid.Empty;
        }

        var owner = _buttonOwner.Remove(button, out var o) ? o : _active;
        if (owner == _localId)
        {
            return false;
        }

        if (owner != Swallowed)
        {
            _peers.Send(owner, new MouseButtonMessage(button, false));
        }

        return true;
    }

    // ---------------------------------------------------------------- switching

    /// <summary>
    /// Moves keyboard/mouse focus from the current machine to <paramref name="target"/>. <paramref name="via"/> is the
    /// edge the pointer left through (null for a jump by hotkey). Caller holds the lock.
    /// </summary>
    private void SwitchLocked(Guid target, ScreenPoint entry, Edge? via)
    {
        var previous = _active;
        _lastSwitchTicks = Environment.TickCount64;
        _entryEdge = via is Edge exit ? CursorGeometry.Opposite(exit) : null;
        _pushEdge = null;

        // Holding the left button while crossing may mean files are being dragged: ask the source to check.
        var leftHeld = _buttonOwner.TryGetValue(MouseButton.Left, out var leftOwner) && leftOwner == previous;
        var probe = leftHeld && _settings().DragDropEnabled;
        var dragId = probe ? Guid.NewGuid() : Guid.Empty;
        if (probe)
        {
            _dragOutId = dragId;
            _buttonOwner[MouseButton.Left] = target;
        }

        if (previous == _localId)
        {
            // Buttons held on this PC are released here (at the edge) rather than wherever the pointer gets parked.
            var held = _buttonOwner.Where(b => b.Value == _localId).Select(b => b.Key).ToList();
            foreach (var button in held)
            {
                _buttonOwner[button] = Swallowed;
            }

            if (probe)
            {
                held.Add(MouseButton.Left);
            }

            if (held.Count == 0)
            {
                // Usual case: park right away, so the very next mouse event is measured from the parked spot.
                ParkLocked();
            }
            else
            {
                // The pointer must stay at the edge while files are looked for and buttons are released there.
                _ = Task.Run(() => LeaveLocalAsync(probe, dragId, held));
            }
        }
        else
        {
            _peers.Send(previous, new DeactivateMessage(probe, dragId));
        }

        _active = target;
        if (target == _localId)
        {
            _ui.HideCursorHider();
            _platform.SetCursorPosition(entry); // first: while the mouse is still held, this says where it goes
            _hook.Release();
            _lastLocal = entry;
            RaiseCursorArrived();
        }
        else
        {
            _remotePos = entry;
            _peers.Send(target, new ActivateMessage(entry.X, entry.Y));
            _peers.NudgeAwake(target); // (only if it said it was going to sleep)
        }

        Log.Info($"Pointer -> {NameOf(target)}");
        RaiseStateChanged();
    }

    private async Task LeaveLocalAsync(bool probe, Guid dragId, List<MouseButton> held)
    {
        IReadOnlyList<string> files = Array.Empty<string>();
        if (probe)
        {
            try
            {
                files = await _ui.CaptureDraggedFilesAsync(_platform.GetCursorPosition(), ProbeTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Drag probe failed", ex);
            }
        }

        foreach (var button in held)
        {
            _injector.SendButtonRaw(button, down: false);
        }

        lock (_gate)
        {
            if (_active != _localId)
            {
                ParkLocked();
            }
        }

        if (files.Count > 0)
        {
            OfferDraggedFiles(dragId, files);
        }
    }

    private void ParkLocked()
    {
        _pointerHidden = false; // the parked (controller) pointer uses the same hiding window from here on
        _hook.Hold(_parkPoint); // first: where the desktop must be asked for the mouse, the pointer stays where it is
        _platform.SetCursorPosition(_parkPoint);
        _ui.ShowCursorHider(_parkPoint);
    }

    /// <summary>Once the pointer has moved well away from the edge it entered through, that edge works again.</summary>
    private void UpdateEntryGuard(ScreenRect bounds, ScreenPoint position)
    {
        if (_entryEdge is Edge edge && CursorGeometry.DistanceFromEdge(bounds, position, edge) >= EntryGuardPixels)
        {
            _entryEdge = null;
        }
    }

    /// <summary>
    /// Stops a hand wobble right after crossing from bouncing the pointer straight back through the same edge.
    /// Only for a moment: a pointer left near that edge (on a scroll bar, say) can still be pushed back through it.
    /// </summary>
    private bool IsEntryGuarded(Edge exit) =>
        _entryEdge == exit && Environment.TickCount64 - _lastSwitchTicks < EntryGuardMs;

    /// <summary>Keeps count of how far and how long the pointer is being pushed against an edge.</summary>
    private void TrackPush(Guid on, ScreenRect bounds, ScreenPoint from, int dx, int dy, MoveResult move)
    {
        if (move.Exit is not Edge edge)
        {
            if (_pushEdge is Edge pushed && (_pushOn != on || CursorGeometry.DistanceFromEdge(bounds, move.Position, pushed) > EntryGuardPixels))
            {
                _pushEdge = null; // it moved away from the edge
            }

            return;
        }

        var now = Environment.TickCount64;
        if (_pushEdge != edge || _pushOn != on || now - _pushLastTicks > PushGapMs)
        {
            _pushEdge = edge;
            _pushOn = on;
            _pushStartTicks = now;
            _pushPixels = 0;
        }

        _pushLastTicks = now;
        _pushPixels += edge is Edge.Left or Edge.Right
            ? Math.Abs(from.X + dx - move.Position.X)
            : Math.Abs(from.Y + dy - move.Position.Y);
    }

    /// <summary>
    /// "Edge resistance" is on, and the pointer only touched the edge so far. Never for long: see <see cref="LightPushMs"/>.
    /// </summary>
    private bool IsResisted()
    {
        var (pixels, time) = _settings().EdgeResistance switch
        {
            EdgeResistance.Light => (LightPushPixels, LightPushMs),
            EdgeResistance.Firm => (FirmPushPixels, FirmPushMs),
            _ => (0, 0),
        };
        return _pushPixels < pixels && Environment.TickCount64 - _pushStartTicks < time;
    }

    /// <summary>The pointer is pushed towards a PC that sleeps: wake it, once the push is clearly meant.</summary>
    private void WakeByPushLocked(Guid beyond)
    {
        if (_pushPixels >= WakePushPixels && Environment.TickCount64 - _pushStartTicks >= WakePushMs && _settings().WakeSleepingPcs
            && _peers.Get(beyond) is { Asleep: true })
        {
            WakeLocked(beyond, askedFor: false);
        }
    }

    private void WakeLocked(Guid id, bool askedFor)
    {
        if (!_peers.CanWake(id))
        {
            return;
        }

        var now = Environment.TickCount64;
        var tell = _wokenPc != id || now - _wokenTicks > WakeNoticeMs;
        if (!askedFor && !tell && now - _wokenCallTicks < 5_000)
        {
            return; // a push goes on for many movements
        }

        _wokenPc = id;
        _wokenTicks = tell ? now : _wokenTicks;
        _wokenCallTicks = now;
        var name = NameOf(id);
        ThreadPool.QueueUserWorkItem(_ => Raise(() =>
        {
            if (_peers.Wake(id) && tell)
            {
                _ui.Notify($"Waking {name}", "It takes a few seconds. Then move the pointer there again.");
            }
        }, "waking a PC"));
    }

    /// <summary>A PC lies beyond this edge in the layout, but the pointer can't go there: the log says why.</summary>
    private void NoteUnreachableNeighborLocked(Guid from, Edge edge)
    {
        if (_layout().Neighbor(from, edge) is not Guid beyond || beyond == from)
        {
            return; // nothing beyond this edge: pushing against it is just the end of the screen
        }

        WakeByPushLocked(beyond);

        var peer = beyond == _localId ? null : _peers.Get(beyond);
        var why = beyond == _localId ? "sharing is paused on this PC"
            : peer is { IsConnected: false, Asleep: true } ? $"{NameOf(beyond)} is asleep"
            : peer is not { IsConnected: true } ? $"{NameOf(beyond)} isn't connected"
            : peer.Suspended ? $"{NameOf(beyond)} has paused sharing"
            : peer.Monitors.Count == 0 ? $"{NameOf(beyond)} hasn't said what screens it has"
            : $"{NameOf(beyond)} can't take the pointer";
        NoteHeldAtEdgeLocked(why);
    }

    /// <summary>Logs why a push against an edge didn't cross, without repeating the same reason every move.</summary>
    private void NoteHeldAtEdgeLocked(string reason)
    {
        var now = Environment.TickCount64;
        if (reason == _heldAtEdgeReason && now - _heldAtEdgeTicks < HeldAtEdgeLogMs)
        {
            return;
        }

        _heldAtEdgeReason = reason;
        _heldAtEdgeTicks = now;
        Log.InfoRepeating($"held at edge {reason}", $"Pointer held at the edge: {reason}", HeldAtEdgeRepeat);
    }

    private void ReturnHomeLocked(bool sendDeactivate)
    {
        if (_active == _localId)
        {
            return;
        }

        if (sendDeactivate)
        {
            _peers.Send(_active, new DeactivateMessage(false, Guid.Empty));
        }

        _active = _localId;
        _entryEdge = null;
        _pushEdge = null;
        _pointerHidden = false;
        _ui.HideCursorHider();
        var home = InsetFromEdges(_homePoint);
        _platform.SetCursorPosition(home); // first: while the mouse is still held, this says where it goes
        _hook.Release();
        _lastLocal = home;
        _lastSwitchTicks = Environment.TickCount64;
        Log.Info("Pointer -> this PC");
        RaiseStateChanged();
        RaiseCursorArrived();
    }

    private void JumpToLocked(Guid machine)
    {
        if (machine == _active)
        {
            return;
        }

        if (machine == _localId)
        {
            ReturnHomeLocked(sendDeactivate: true);
            return;
        }

        if (!IsRoutableLocked(machine))
        {
            WakeLocked(machine, askedFor: true);
            return;
        }

        var monitors = MonitorsOf(machine);
        if (_active == _localId)
        {
            _homePoint = _lastLocal;
        }

        SwitchLocked(machine, monitors[0].Center, via: null);
    }

    private void ReclaimLocked()
    {
        var controller = _controlledBy;
        _controlledBy = Guid.Empty;
        _peers.Send(controller, ControlReclaimedMessage.Instance);
        _ = Task.Run(_injector.ReleaseAll);
        Log.Info("Local input detected: took control back");
        RaiseStateChanged();
    }

    private bool TryHotkeyLocked(ushort vk)
    {
        if (vk == VkHome)
        {
            ReturnHomeLocked(sendDeactivate: true);
            return true;
        }

        if (vk is >= VkF1 and <= VkF4)
        {
            var machines = _layout().Machines.ToList();
            var index = vk - VkF1;
            if (index < machines.Count)
            {
                JumpToLocked(machines[index]);
            }

            return true;
        }

        if (vk == VkP)
        {
            ThreadPool.QueueUserWorkItem(_ => Raise(PauseToggleRequested, "the pause shortcut"));
            return true;
        }

        return false;
    }

    private void TrackModifiers(KeyHookEvent e)
    {
        switch (e.VirtualKey)
        {
            case VkControl or VkLControl or VkRControl:
                _ctrlDown = !e.Up;
                break;
            case VkMenu or VkLMenu or VkRMenu:
                _altDown = !e.Up;
                break;
        }
    }

    /// <summary>Sends releases for keys/buttons that are held on remote PCs (used when pausing).</summary>
    private void ReleaseRemoteOwnedLocked()
    {
        foreach (var (vk, owner) in _keyOwner)
        {
            if (owner != _localId && owner != Swallowed)
            {
                _peers.Send(owner, new KeyMessage(vk, 0, false, true));
            }
        }

        foreach (var (button, owner) in _buttonOwner)
        {
            if (owner != _localId && owner != Swallowed)
            {
                _peers.Send(owner, new MouseButtonMessage(button, false));
            }
        }

        _keyOwner.Clear();
        _buttonOwner.Clear();
    }

    // ---------------------------------------------------------------- controlled side (network threads)

    private bool IsControlledBy(Guid id)
    {
        lock (_gate)
        {
            return _controlledBy == id && !_suspended;
        }
    }

    private void OnActivate(Peer from, ActivateMessage activate)
    {
        bool rejected;
        lock (_gate)
        {
            rejected = _suspended;
            if (!rejected)
            {
                // If this PC was controlling another PC, stop: someone else is driving this one now.
                ReturnHomeLocked(sendDeactivate: true);
                if (_controlledBy != Guid.Empty && _controlledBy != from.Id)
                {
                    _peers.Send(_controlledBy, ControlReclaimedMessage.Instance);
                }

                _controlledBy = from.Id;
                ShowLeftBehindPointerLocked(); // the pointer is back: show it again
            }
        }

        if (rejected)
        {
            _peers.Send(from.Id, ControlReclaimedMessage.Instance);
            return;
        }

        _injector.MoveTo(activate.X, activate.Y);
        RaiseStateChanged();
        RaiseCursorArrived();
    }

    private void OnDeactivate(Peer from, DeactivateMessage deactivate)
    {
        bool wasControlled;
        lock (_gate)
        {
            wasControlled = _controlledBy == from.Id;
            if (wasControlled)
            {
                _controlledBy = Guid.Empty;
            }
        }

        RaiseStateChanged();
        if (deactivate.ProbeDrag)
        {
            // Look for dragged files first (the pointer must stay put for that); it is hidden afterwards.
            _ = Task.Run(() => ProbeForControllerAsync(from.Id, deactivate.DragId));
        }
        else if (wasControlled)
        {
            HideLeftBehindPointer();
        }
    }

    /// <summary>
    /// The pointer moved on to another PC: hide this PC's own pointer so it isn't left sitting at the edge.
    /// It comes back when the pointer returns, or as soon as someone uses this PC's own mouse.
    /// </summary>
    private void HideLeftBehindPointer()
    {
        lock (_gate)
        {
            if (_controlledBy != Guid.Empty || _active != _localId || _suspended || _pointerHidden)
            {
                return;
            }

            _pointerHidden = true;
            _ui.ShowCursorHider(_platform.GetCursorPosition());
        }
    }

    private void ShowLeftBehindPointerLocked()
    {
        if (!_pointerHidden)
        {
            return;
        }

        _pointerHidden = false;
        _ui.HideCursorHider();
    }

    private async Task ProbeForControllerAsync(Guid controller, Guid dragId)
    {
        IReadOnlyList<string> files = Array.Empty<string>();
        try
        {
            files = await _ui.CaptureDraggedFilesAsync(_platform.GetCursorPosition(), ProbeTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Drag probe failed", ex);
        }

        if (_injector.IsButtonDown(MouseButton.Left))
        {
            _injector.Button(MouseButton.Left, down: false);
        }

        var manifest = FileManifest.Empty;
        if (files.Count > 0)
        {
            manifest = _files.RegisterOffer(dragId, files);
            Log.Info($"Files dragged off this PC: {manifest.Summary}");
            TellAboutSkipped(manifest.Skipped, manifest.Entries.Count > 0);
        }

        _peers.Send(controller, new DragProbeResultMessage(dragId, manifest));
        HideLeftBehindPointer();
    }

    private void OnRemoteButton(Peer from, MouseButtonMessage message)
    {
        if (message.Down)
        {
            if (IsControlledBy(from.Id))
            {
                _injector.Button(message.Button, down: true);
            }

            return;
        }

        IncomingDrag? drag;
        lock (_gate)
        {
            drag = _incoming;
        }

        if (message.Button == MouseButton.Left && drag is { IsLocalTarget: false, ButtonReleased: false })
        {
            var state = drag.MarkReleased();
            if (state == IncomingDragState.Dragging && _injector.IsButtonDown(MouseButton.Left))
            {
                _injector.Button(MouseButton.Left, down: false); // performs the drop
            }
            else if (state == IncomingDragState.Ready)
            {
                _ = Task.Run(() => SaveIncomingDrag(drag));
            }

            return;
        }

        if (_injector.IsButtonDown(message.Button))
        {
            _injector.Button(message.Button, down: false);
        }
    }

    private void OnReclaimedByPeer(Peer from)
    {
        lock (_gate)
        {
            if (_active == from.Id)
            {
                Log.Info($"{from.Name} took its own control back");
                ReturnHomeLocked(sendDeactivate: false);
            }
        }
    }

    // ---------------------------------------------------------------- drag and drop between PCs

    private void OfferDraggedFiles(Guid dragId, IReadOnlyList<string> files)
    {
        var manifest = _files.RegisterOffer(dragId, files);
        TellAboutSkipped(manifest.Skipped, manifest.Entries.Count > 0);
        if (manifest.Entries.Count == 0)
        {
            return;
        }

        var limit = (long)_settings().MaxDragDropMb * 1024 * 1024;
        if (manifest.TotalBytes > limit)
        {
            _ui.Notify("Too large to drag", $"{manifest.Describe()} is larger than the {_settings().MaxDragDropMb} MB drag-and-drop limit.");
            return;
        }

        Log.Info($"Files dragged off this PC: {manifest.Summary}");
        DeliverDragEnter(dragId, _localId, manifest);
    }

    /// <summary>Files from <paramref name="sourceId"/> are being dragged: hand them to whichever PC has the pointer now.</summary>
    private void DeliverDragEnter(Guid dragId, Guid sourceId, FileManifest manifest)
    {
        Guid target;
        lock (_gate)
        {
            if (_dragOutId != dragId)
            {
                return; // the button was released already
            }

            target = _active;
            if (target == sourceId
                || !_buttonOwner.TryGetValue(MouseButton.Left, out var owner)
                || owner != target)
            {
                return;
            }
        }

        if (target == _localId)
        {
            BeginIncomingDrag(dragId, sourceId, manifest, isLocalTarget: true);
        }
        else
        {
            _peers.Send(target, new DragEnterMessage(dragId, sourceId, manifest));
        }
    }

    private void BeginIncomingDrag(Guid dragId, Guid sourceId, FileManifest manifest, bool isLocalTarget)
    {
        if (!_settings().DragDropEnabled)
        {
            return;
        }

        var staging = Path.Combine(_stagingRoot, "drag", dragId.ToString("N"));
        var drag = new IncomingDrag(dragId, sourceId, NameOf(sourceId), manifest, isLocalTarget, staging);
        lock (_gate)
        {
            _incoming = drag;
        }

        Log.Info($"Receiving dragged files from {drag.SourceName}: {manifest.Summary}");
        _ui.ShowIncomingDrag(drag);
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _files.DownloadAsync(
                    sourceId, dragId, manifest.TotalBytes, staging, new InlineProgress(drag.SetProgress), CancellationToken.None).ConfigureAwait(false);
                drag.SetReady(result.TopLevelPaths);
                TellAboutSkipped(result.Skipped, result.TopLevelPaths.Count > 0);
                if (drag.ButtonReleased)
                {
                    SaveIncomingDrag(drag);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Receiving dragged files failed", ex);
                drag.SetFailed(ex.Message);
                _ui.Notify("Drag and drop failed", ex.Message);
                ClearIncoming(drag);
            }
        });
    }

    /// <summary>The user let go before the files arrived: keep them in the received-files folder instead.</summary>
    private void SaveIncomingDrag(IncomingDrag drag)
    {
        if (drag.IsDone || drag.State == IncomingDragState.Transferring || !drag.TryClaimSave())
        {
            return;
        }

        try
        {
            var folder = _settings().EffectiveReceivedFolder;
            Directory.CreateDirectory(folder);
            var saved = new List<string>();
            foreach (var path in drag.Paths)
            {
                var destination = UniquePath(Path.Combine(folder, Path.GetFileName(path)));
                MoveInto(path, destination);

                saved.Add(destination);
            }

            drag.SetSaved(saved);
            _ui.Notify("Files received", $"{drag.Files.Describe()} from {drag.SourceName} was saved to {folder}.", folder);
        }
        catch (Exception ex)
        {
            drag.SetFailed(ex.Message);
            Log.Error("Saving dropped files failed", ex);
            _ui.Notify("Files weren't saved", $"{drag.Files.Describe()} from {drag.SourceName} couldn't be saved: {ex.Message}");
        }

        ClearIncoming(drag);
    }

    /// <summary>Moves a received file or folder. A folder can't be moved to another drive in one go: it's copied there.</summary>
    private static void MoveInto(string path, string destination)
    {
        if (!Directory.Exists(path))
        {
            File.Move(path, destination);
            return;
        }

        try
        {
            Directory.Move(path, destination);
        }
        catch (IOException) when (!Directory.Exists(destination))
        {
            CopyDirectory(path, destination);
            FileTransferService.TryDeleteDirectory(path);
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        }

        foreach (var folder in Directory.EnumerateDirectories(from))
        {
            CopyDirectory(folder, Path.Combine(to, Path.GetFileName(folder)));
        }
    }

    private void TellAboutSkipped(IReadOnlyList<string> skipped, bool othersCopied)
    {
        if (skipped.Count > 0)
        {
            _ui.Notify("Some files weren't copied", FileTransferService.DescribeSkipped(skipped, othersCopied));
        }
    }

    private void ClearIncoming(IncomingDrag drag)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_incoming, drag))
            {
                _incoming = null;
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private bool Debounced() => Environment.TickCount64 - _lastSwitchTicks < SwitchDebounceMs;

    private bool IsRoutableLocked(Guid id) => id == _localId ? !_suspended : _peers.Get(id)?.IsRoutable == true;

    private IReadOnlyList<ScreenRect> MonitorsOf(Guid id) =>
        id == _localId ? _localMonitors : _peers.Get(id)?.Monitors ?? Array.Empty<ScreenRect>();

    private string NameOf(Guid id) => id == _localId ? "this PC" : _peers.Get(id)?.Name ?? LayoutName(id) ?? "another PC";

    private ScreenPoint InsetFromEdges(ScreenPoint point)
    {
        if (_localMonitors.Count == 0)
        {
            return point;
        }

        var index = CursorGeometry.FindMonitor(_localMonitors, point.X, point.Y);
        var m = _localMonitors[index >= 0 ? index : CursorGeometry.NearestMonitor(_localMonitors, point.X, point.Y)];
        var insetX = Math.Min(HomeInset, m.Width / 4);
        var insetY = Math.Min(HomeInset, m.Height / 4);
        return new ScreenPoint(
            Math.Clamp(point.X, m.Left + insetX, m.Right - 1 - insetX),
            Math.Clamp(point.Y, m.Top + insetY, m.Bottom - 1 - insetY));
    }

    private static (MouseButton Button, bool Down)? ToButton(MouseHookEvent e) => e.Message switch
    {
        InputMessages.WM_LBUTTONDOWN => (MouseButton.Left, true),
        InputMessages.WM_LBUTTONUP => (MouseButton.Left, false),
        InputMessages.WM_RBUTTONDOWN => (MouseButton.Right, true),
        InputMessages.WM_RBUTTONUP => (MouseButton.Right, false),
        InputMessages.WM_MBUTTONDOWN => (MouseButton.Middle, true),
        InputMessages.WM_MBUTTONUP => (MouseButton.Middle, false),
        InputMessages.WM_XBUTTONDOWN => ((e.MouseData >> 16) == 1 ? MouseButton.X1 : MouseButton.X2, true),
        InputMessages.WM_XBUTTONUP => ((e.MouseData >> 16) == 1 ? MouseButton.X1 : MouseButton.X2, false),
        _ => null,
    };

    private static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(directory, $"{name} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private void RaiseStateChanged() => ThreadPool.QueueUserWorkItem(_ => Raise(StateChanged, "a change of state"));

    private void RaiseCursorArrived() => ThreadPool.QueueUserWorkItem(_ => Raise(CursorArrived, "the pointer arriving"));

    /// <summary>
    /// Tells the listeners on a pool thread. An error there would end the whole app, and listeners can trip over
    /// something being shut down (as PCs disconnect while it stops), so it's logged instead.
    /// </summary>
    private static void Raise(Action? listeners, string what)
    {
        try
        {
            listeners?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Warn($"Handling {what} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
