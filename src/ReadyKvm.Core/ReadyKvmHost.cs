using ReadyKvm.Core.AutoDisable;
using ReadyKvm.Core.Clipboard;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Engine;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Platform;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Settings;
using ReadyKvm.Core.Transfer;
using ReadyKvm.Core.Trust;

namespace ReadyKvm.Core;

public enum SharingStatus
{
    Active,
    PausedByUser,
    PausedByApp,
}

/// <summary>Wires all services together. One instance per running app.</summary>
public sealed class ReadyKvmHost : IAsyncDisposable
{
    private readonly object _layoutGate = new();
    private MachineLayout _layout = new();
    private bool _manuallyPaused;
    private string? _pausedByApp;

    /// <summary>Until then, this PC being locked is another PC's doing (<see cref="LockMessage"/>): that one isn't passed on.</summary>
    private long _lockedByOtherUntilTicks;

    public ReadyKvmHost(string dataDirectory, IPlatform platform)
    {
        DataDirectory = dataDirectory;
        StagingDirectory = Path.Combine(dataDirectory, "Staging");
        Platform = platform;
        Settings = new SettingsStore(dataDirectory, platform.Secrets);
    }

    public IPlatform Platform { get; }

    public string DataDirectory { get; }

    public string StagingDirectory { get; }

    public SettingsStore Settings { get; }

    public LocalIdentity Identity { get; private set; } = null!;

    public PeerManager Peers { get; private set; } = null!;

    public KvmEngine Engine { get; private set; } = null!;

    public FileTransferService Files { get; private set; } = null!;

    public TrustedNetworkMonitor Trust { get; private set; } = null!;

    public AppWatcher Watcher { get; private set; } = null!;

    public ClipboardCoordinator Clipboard { get; private set; } = null!;

    public Guid LocalId => Identity.MachineId;

    /// <summary>A copy of the current layout (safe to modify; use <see cref="UpdateLayout"/> to apply edits).</summary>
    public MachineLayout Layout
    {
        get
        {
            lock (_layoutGate)
            {
                return _layout.Clone();
            }
        }
    }

    public SharingStatus Status => _manuallyPaused ? SharingStatus.PausedByUser
        : _pausedByApp is not null ? SharingStatus.PausedByApp
        : SharingStatus.Active;

    public string? PausedByApp => _pausedByApp;

    /// <summary>Anything shown in the UI may have changed (peers, pointer location, pause state, trust).</summary>
    public event Action? StatusChanged;

    public event Action? LayoutChanged;

    /// <summary>Loads settings and starts networking, input sharing, clipboard sync and the app watcher.</summary>
    /// <param name="configure">Optional settings overrides applied after loading (e.g. ports from the command line).</param>
    /// <param name="localOnly">Accept connections from this PC only and skip LAN discovery (diagnostics and testing).</param>
    public void Start(IUiBridge ui, IClipboardPlatform clipboard, bool enableDiscovery = true, Action<AppSettings>? configure = null, bool localOnly = false)
    {
        Settings.Load();
        if (configure is not null)
        {
            Settings.Update(configure);
        }

        if (Path.GetDirectoryName(Log.FilePath) is { } logs)
        {
            _ = Task.Run(() => LogReport.MaskOldLogs(logs, Log.FilePath));
        }

        var settings = Settings.Current;
        Identity = new LocalIdentity(settings.MachineId, settings.MachineName, settings.IdentityKey);
        _layout = MachineLayout.FromState(settings.Layout);
        if (_layout.AddToFirstFree(LocalId))
        {
            Settings.Update(s => s.Layout = _layout.ToState());
        }

        Trust = new TrustedNetworkMonitor(Settings, Platform.GetConnectedNetworks);
        Peers = new PeerManager(Settings, Identity, () => Trust.IsTrustedActive, () => Engine.BuildLocalInfo());
        Files = new FileTransferService(Peers);
        Engine = new KvmEngine(LocalId, Peers, Files, ui, () => Volatile.Read(ref _layout), () => Settings.Current, StagingDirectory, Platform)
        {
            LayoutName = NameOf,
        };
        Clipboard = new ClipboardCoordinator(clipboard, Peers, Files, Settings, () => Engine.IsCursorHere, StagingDirectory,
            (title, message) => ui.Notify(title, message));
        Watcher = new AppWatcher(() => Settings.Current, Platform.GetForegroundExeName);

        Peers.MessageReceived += OnPeerMessage;
        Peers.PeerConnected += OnPeerConnected;
        Peers.PeerDisconnected += peer =>
        {
            Engine.OnPeerDisconnected(peer);
            Files.OnPeerDisconnected(peer.Id);
        };
        Peers.PeersChanged += RaiseStatus;
        Peers.SecurityWarning += (title, message) => ui.Notify(title, message);
        Engine.StateChanged += RaiseStatus;
        Engine.CursorArrived += Clipboard.OnCursorArrived;
        Engine.PauseToggleRequested += () => SetManualPause(!_manuallyPaused);
        Trust.Changed += () =>
        {
            Peers.OnTrustChanged();
            RaiseStatus();
        };
        Watcher.Changed += rule =>
        {
            _pausedByApp = rule;
            ApplySuspension();
            if (Settings.Current.ShowNotifications)
            {
                ui.Notify(
                    rule is null ? "Sharing resumed" : "Sharing paused",
                    rule is null ? "Mouse and keyboard sharing is back on." : $"{rule} is running, so mouse and keyboard sharing is paused on this PC.");
            }
        };

        CleanStaging();
        Trust.Start();
        Engine.Start();
        Peers.Start(enableDiscovery && !localOnly, localOnly ? System.Net.IPAddress.Loopback : null);
        Clipboard.Start();
        Watcher.Start();
    }

    public void SetManualPause(bool paused)
    {
        _manuallyPaused = paused;
        ApplySuspension();
    }

    /// <summary>Applies an edit to the layout and shares it with every connected PC.</summary>
    public void UpdateLayout(Action<MachineLayout> edit)
    {
        MachineLayout updated;
        lock (_layoutGate)
        {
            updated = _layout.Clone();
            edit(updated);
            updated.AddToFirstFree(LocalId);
            updated.Version = Math.Max(DateTime.UtcNow.Ticks, _layout.Version + 1);
            Volatile.Write(ref _layout, updated);
        }

        Settings.Update(s => s.Layout = updated.ToState());
        Peers.Broadcast(LayoutMessage(updated));
        LayoutChanged?.Invoke();
    }

    public void SetSecurityKey(string key)
    {
        if (!SecurityKey.IsValid(key))
        {
            throw new ArgumentException($"A security key needs at least {SecurityKey.MinimumLength} letters or digits.");
        }

        Settings.Update(s => s.SecurityKey = SecurityKey.Format(key));
        Peers.OnSecurityKeyChanged();
    }

    public void SetTrustedNetworkEnabled(bool enabled)
    {
        Settings.Update(s => s.TrustedNetworkEnabled = enabled);
        Trust.Refresh();
    }

    public void TrustNetwork(NetworkDescriptor network)
    {
        if (!TrustedNetworkMonitor.CanBeTrusted(network))
        {
            throw new InvalidOperationException("Only networks Windows treats as Private can be trusted.");
        }

        Settings.Update(s =>
        {
            if (s.TrustedNetworks.All(t => t.Id != network.Id))
            {
                s.TrustedNetworks.Add(new TrustedNetwork { Id = network.Id, Name = network.Name });
            }
        });
        Trust.Refresh();
    }

    /// <summary>Removes a PC from the layout and forgets it (including its approval).</summary>
    public void ForgetPeer(Guid peerId)
    {
        UpdateLayout(l => l.Remove(peerId));
        Peers.Forget(peerId);
    }

    public void UntrustNetwork(string networkId)
    {
        Settings.Update(s => s.TrustedNetworks.RemoveAll(t => t.Id == networkId));
        Trust.Refresh();
    }

    public async ValueTask DisposeAsync()
    {
        Watcher?.Dispose();
        Engine?.Dispose();
        Trust?.Dispose();
        if (Peers is not null)
        {
            await Peers.DisposeAsync().ConfigureAwait(false);
        }

        Engine?.ReleaseInput();
    }

    /// <summary>What a PC is called, also one in the layout that this PC was never connected to. Null if nobody said.</summary>
    public string? NameOf(Guid id)
    {
        var settings = Settings.Current;
        return id == LocalId ? settings.MachineName
            : Peers.Get(id)?.Name
            ?? settings.KnownPeers.FirstOrDefault(k => k.Id == id)?.Name
            ?? settings.LayoutNames.GetValueOrDefault(id);
    }

    /// <summary>
    /// This PC was locked. With "Lock all PCs together" on, the others lock too, if it was the user who locked it: not
    /// when it locked itself after a while without use, because another PC may be in use then.
    /// </summary>
    public void OnLocked(bool byUser)
    {
        if (byUser && Settings.Current.LockTogether && Environment.TickCount64 >= Interlocked.Read(ref _lockedByOtherUntilTicks))
        {
            LockOthers();
        }
    }

    /// <summary>Locks this PC and every connected one (the notification area's menu).</summary>
    public void LockAll()
    {
        Interlocked.Exchange(ref _lockedByOtherUntilTicks, Environment.TickCount64 + 10_000);
        LockOthers();
        LockThisPc();
    }

    private void LockOthers()
    {
        var others = Peers.Peers.Where(p => p.IsConnected && p.AppVersion >= LockMessage.Since).ToList();
        foreach (var peer in others)
        {
            Peers.Send(peer.Id, LockMessage.Instance);
        }

        if (others.Count > 0)
        {
            Log.Info($"Locking the other PCs too: {string.Join(", ", others.Select(p => p.Name))}");
        }
    }

    private void OnLockMessage(Peer from)
    {
        if (Settings.Current.LockTogether)
        {
            Log.Info($"{from.Name} was locked: locking this PC too");
            Interlocked.Exchange(ref _lockedByOtherUntilTicks, Environment.TickCount64 + 10_000);
            LockThisPc();
        }
    }

    private void LockThisPc()
    {
        try
        {
            if (!Platform.LockScreen())
            {
                Log.Info("This PC can't be locked from here");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Locking this PC failed", ex);
        }
    }

    /// <summary>How this copy is set up, for a report about a problem (it's masked when it's written).</summary>
    public IReadOnlyList<string> DescribeForReport()
    {
        var s = Settings.Current;
        var layout = Layout;
        var lines = new List<string>
        {
            $"Screens: {string.Join(", ", Engine.LocalMonitors)}",
            $"Sharing: {(Status == SharingStatus.Active ? "on" : Status == SharingStatus.PausedByApp ? $"paused, because {_pausedByApp} runs" : "paused")}; "
                + $"pointer {(Engine.IsCursorHere ? "here" : "on another PC")}{(Engine.ControlledBy != Guid.Empty ? ", controlled from another PC" : string.Empty)}",
            $"Layout: {layout.Rows} x {layout.Columns}, {layout.Machines.Count()} PCs{(layout.WrapAround ? ", wraps around" : string.Empty)}",
            $"Pointer: resistance {s.EdgeResistance.ToString().ToLowerInvariant()}, corners {(s.BlockCornerSwitching ? $"hold it ({s.CornerPixels} px)" : "don't hold it")}, "
                + $"shortcuts {OnOff(s.HotkeysEnabled)}, wake sleeping PCs {OnOff(s.WakeSleepingPcs)}, lock together {OnOff(s.LockTogether)}",
            $"Clipboard: {OnOff(s.ShareClipboard)} (text {OnOff(s.ShareClipboardText)}, images {OnOff(s.ShareClipboardImages)}, files {OnOff(s.ShareClipboardFiles)} "
                + $"up to {s.MaxClipboardFilesMb} MB, private copies {(s.KeepPrivateCopies ? "stay here" : "are shared")}); dragging files {OnOff(s.DragDropEnabled)} up to {s.MaxDragDropMb} MB",
            $"Trusted network pairing: {(s.TrustedNetworkEnabled ? Trust.IsTrustedActive ? "on and active" : "on, not active here" : "off")}; "
                + $"pause for apps: {OnOff(s.AutoDisableEnabled)} ({s.DisableRules.Count(r => r.Enabled)} apps)",
            $"Listening on port {Peers.ListenPort}{(Peers.StartupError is null ? string.Empty : " (FAILED: " + Peers.StartupError + ")")}, discovery on {s.DiscoveryPort}; "
                + $"updates: {(s.CheckForUpdates ? "checked automatically" : "checked by hand")}",
        };
        foreach (var peer in Peers.Peers)
        {
            lines.Add($"PC {peer.Name}: {(peer.IsConnected ? $"connected with {peer.ConnectedVia}, version {peer.AppVersion}" : peer.State.ToString())}"
                + $"{(peer.Suspended ? ", paused" : string.Empty)}{(peer.Asleep ? ", asleep" : string.Empty)}{(peer.StatusMessage is { } said ? $" ({said})" : string.Empty)}, "
                + $"{peer.Monitors.Count} screens, {(peer.WakeAddresses.Count > 0 ? "can be woken" : "can't be woken")}, {(layout.Contains(peer.Id) ? "in" : "not in")} the layout");
        }

        return lines;

        static string OnOff(bool on) => on ? "on" : "off";
    }

    private LayoutUpdateMessage LayoutMessage(MachineLayout layout)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var id in layout.Machines)
        {
            if (NameOf(id) is { Length: > 0 } name)
            {
                names[id] = name;
            }
        }

        return new LayoutUpdateMessage(layout.ToState(), names);
    }

    /// <summary>Keeps the names of PCs in the layout that this PC doesn't know itself.</summary>
    private void RememberNames(IReadOnlyDictionary<Guid, string>? names)
    {
        var settings = Settings.Current;
        var news = names?
            .Where(n => n.Key != LocalId && n.Value.Length is > 0 and <= 64 && settings.KnownPeers.All(k => k.Id != n.Key)
                && settings.LayoutNames.GetValueOrDefault(n.Key) != n.Value)
            .ToList();
        if (news is not { Count: > 0 })
        {
            return;
        }

        Settings.Update(s =>
        {
            foreach (var (id, name) in news)
            {
                s.LayoutNames[id] = name;
            }

            // Only the PCs that are, or just were, in the layout: it has at most twelve places.
            foreach (var id in s.LayoutNames.Keys.Where(k => news.All(n => n.Key != k) && !s.Layout.Cells.Contains(k)).ToList())
            {
                s.LayoutNames.Remove(id);
            }
        });
        LayoutChanged?.Invoke();
    }

    private void ApplySuspension()
    {
        var reason = _manuallyPaused ? "Paused" : _pausedByApp is not null ? $"{_pausedByApp} is running" : null;
        Engine.SetSuspended(reason is not null, reason);
        RaiseStatus();
    }

    private void OnPeerConnected(Peer peer)
    {
        MachineLayout snapshot;
        lock (_layoutGate)
        {
            snapshot = _layout;
        }

        Peers.Send(peer.Id, LayoutMessage(snapshot));
        if (!snapshot.Contains(peer.Id))
        {
            UpdateLayout(l => l.AddToFirstFree(peer.Id));
        }
    }

    private void OnPeerMessage(Peer peer, IMessage message)
    {
        switch (message)
        {
            case PeerInfoMessage:
                Engine.OnPeerInfoChanged(peer);
                break;
            case LayoutUpdateMessage update:
                RememberNames(update.Names);
                AdoptLayout(update.Layout);
                break;
            case LockMessage:
                OnLockMessage(peer);
                break;
            case ClipboardDataMessage or ClipboardFilesMessage:
                Clipboard.HandleMessage(peer, message);
                break;
            case FileRequestMessage or FileHeaderMessage or FileChunkMessage or FileDoneMessage or FileErrorMessage or FileCancelMessage:
                Files.HandleMessage(peer.Id, message);
                break;
            default:
                Engine.HandlePeerMessage(peer, message);
                break;
        }
    }

    /// <summary>Takes a newer layout from another PC (newest edit wins), making sure this PC stays in it.</summary>
    private void AdoptLayout(LayoutState state)
    {
        MachineLayout adopted;
        bool modified;
        lock (_layoutGate)
        {
            if (state.Version <= _layout.Version)
            {
                return;
            }

            adopted = MachineLayout.FromState(state);
            modified = adopted.AddToFirstFree(LocalId);
            if (modified)
            {
                adopted.Version = Math.Max(DateTime.UtcNow.Ticks, state.Version + 1);
            }

            Volatile.Write(ref _layout, adopted);
        }

        Settings.Update(s => s.Layout = adopted.ToState());
        if (modified)
        {
            Peers.Broadcast(LayoutMessage(adopted));
        }

        LayoutChanged?.Invoke();
    }

    private void CleanStaging()
    {
        try
        {
            if (!Directory.Exists(StagingDirectory))
            {
                return;
            }

            foreach (var kind in Directory.GetDirectories(StagingDirectory))
            {
                foreach (var item in Directory.GetDirectories(kind))
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(item) > TimeSpan.FromDays(1))
                    {
                        Directory.Delete(item, recursive: true);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not clean old transfer files: {ex.Message}");
        }
    }

    private void RaiseStatus() => StatusChanged?.Invoke();
}
