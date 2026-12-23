using System.Collections.ObjectModel;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Security;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>
/// The Devices page: this PC, where the PCs sit (the layout every PC shares), what stops this PC being used (if
/// anything), and the other PCs, with pairing.
/// </summary>
internal sealed class DevicesViewModel : ViewModel
{
    private readonly MainViewModel _main;
    private readonly Dictionary<Guid, PeerItem> _peerItems = [];
    private ServiceStatus? _status;
    private bool _editingName;
    private string _nameText = string.Empty;
    private LayoutStatus? _shownLayout;
    private bool _dragging;
    private string _connectAddress = string.Empty;
    private string _connectKey = string.Empty;
    private string? _connectMessage;
    private bool _connectFailed;

    public DevicesViewModel(MainViewModel main)
    {
        _main = main;
        RenameCommand = new Command(() =>
        {
            NameText = MachineName;
            EditingName = true;
        }, () => _status is not null);
        SaveNameCommand = main.Act(SaveNameAsync, () => _status is not null);
        CancelNameCommand = new Command(() => EditingName = false);
        ResetNameCommand = main.Act(async () =>
        {
            if (await _main.SendAsync(new ControlRequest(ControlCommand.Rename)))
            {
                EditingName = false;
            }
        }, () => _status?.Renamed == true);
        AddColumnCommand = main.Act(() => ResizeAsync(0, 1), () => _status?.Layout is { Columns: < MachineLayout.MaxColumns });
        RemoveColumnCommand = main.Act(() => ResizeAsync(0, -1), () => _status?.Layout is { Columns: > 1 });
        AddRowCommand = main.Act(() => ResizeAsync(1, 0), () => _status?.Layout is { Rows: < MachineLayout.MaxRows });
        RemoveRowCommand = main.Act(() => ResizeAsync(-1, 0), () => _status?.Layout is { Rows: > 1 });
        ConnectCommand = main.Act(ConnectAsync, () => _status is not null && ConnectAddress.Trim().Length > 0);
    }

    public bool HasStatus => _status is not null;

    public string MachineName => _status?.MachineName ?? string.Empty;

    public string Address => _status is { } s
        ? (s.Addresses.Count == 0 ? "Not connected to a network" : string.Join(", ", s.Addresses)) + $" · port {s.TcpPort}"
        : string.Empty;

    public string Screen => _status?.Screen ?? string.Empty;

    public string Clipboard => _status is null ? string.Empty
        : _status.Clipboard is { } backend ? $"Shared, through {backend}" : "Not shared: install xclip or wl-clipboard";

    /// <summary>What this PC's own mouse and keyboard do.</summary>
    public string MouseAndKeyboard => _status switch
    {
        null => string.Empty,
        { Options.ControlOtherPcs: false } => "Used on this PC only (turned off in Settings)",
        { ControlProblem: not null } => "Used on this PC only (see above)",
        { ControlMethod: null } => "Used on this PC only",
        { LinkedEdges.Count: 0 } => "Ready to control other PCs: put one beside this PC in the layout",
        { } s => $"Controls other PCs past the {Join(s.LinkedEdges)} {(s.LinkedEdges.Count == 1 ? "edge" : "edges")} ({s.ControlMethod})",
    };

    public string? ControlledBy => _status?.ControlledBy is { } c ? $"{c} is using this PC now." : null;

    public string? PointerOn => _status?.PointerOn is { } p ? $"This PC's mouse and keyboard are on {p} now." : null;

    public string? InputProblem => _status?.InputProblem;

    public bool HasInputProblem => InputProblem is not null;

    public string? ControlProblem => _status?.ControlProblem;

    public bool HasControlProblem => ControlProblem is not null;

    /// <summary>What to change in the virtual machine (shown while nothing's wrong otherwise).</summary>
    public string? ControlHint => _status is { ControlProblem: null } s ? s.ControlHint : null;

    public bool HasControlHint => ControlHint is not null;

    public string? NetworkProblem => _status?.NetworkProblem;

    public bool HasNetworkProblem => NetworkProblem is not null;

    public string PairingHint => _status is { } s
        ? $"Other PCs connect by themselves when they use the same security key as this one ({s.SecurityKey}; Security changes it). "
            + "A PC that uses another key shows a Pair button above: click it and enter that PC's key. On Windows, click Pair on "
            + $"{s.MachineName} instead and enter this PC's key. Either way, both PCs keep their own keys."
        : string.Empty;

    // ---- the layout ---------------------------------------------------------------------------------------

    public ObservableCollection<LayoutCellItem> Cells { get; } = [];

    public int Rows => _shownLayout?.Rows ?? 1;

    public int Columns => _shownLayout?.Columns ?? 2;

    public bool HasLayout => _status?.Layout is not null;

    public bool WrapAround
    {
        get => _status?.Layout?.WrapAround ?? false;
        set
        {
            if (_status?.Layout is { } layout && layout.WrapAround != value)
            {
                _ = SendQuietlyAsync(new ControlRequest(ControlCommand.WrapAround) { Flag = value });
            }
        }
    }

    /// <summary>
    /// A PC is being dragged in the layout: the places stay as they are until it's dropped, so a refresh doesn't pull
    /// the dragged tile out from under the pointer. Letting go shows the latest layout.
    /// </summary>
    public bool Dragging
    {
        get => _dragging;
        set
        {
            if (_dragging != value)
            {
                _dragging = value;
                if (!value && !ReferenceEquals(_shownLayout, _status?.Layout))
                {
                    ApplyLayout(_status?.Layout);
                    Raise(nameof(Rows));
                    Raise(nameof(Columns));
                }
            }
        }
    }

    public Command AddColumnCommand { get; }

    public Command RemoveColumnCommand { get; }

    public Command AddRowCommand { get; }

    public Command RemoveRowCommand { get; }

    /// <summary>A PC was dragged onto a place in the layout.</summary>
    public async Task MoveAsync(Guid id, int row, int column)
    {
        if (Cells.FirstOrDefault(c => c.Id == id) is { } from && from.Row == row && from.Column == column)
        {
            return;
        }

        await _main.SendAsync(new ControlRequest(ControlCommand.Place) { Peer = id, Row = row, Column = column });
    }

    // ---- the other PCs ------------------------------------------------------------------------------------

    public ObservableCollection<PeerItem> Peers { get; } = [];

    public bool HasPeers => Peers.Count > 0;

    public bool NoPeers => _status is not null && Peers.Count == 0;

    public string ConnectAddress
    {
        get => _connectAddress;
        set
        {
            if (Set(ref _connectAddress, value ?? string.Empty))
            {
                ConnectCommand.Refresh();
            }
        }
    }

    public string ConnectKey
    {
        get => _connectKey;
        set => Set(ref _connectKey, value ?? string.Empty);
    }

    /// <summary>How connecting by address went.</summary>
    public string? ConnectMessage
    {
        get => _connectMessage;
        private set
        {
            if (Set(ref _connectMessage, value))
            {
                Raise(nameof(HasConnectMessage));
            }
        }
    }

    public bool HasConnectMessage => _connectMessage is not null;

    public bool ConnectFailed
    {
        get => _connectFailed;
        private set => Set(ref _connectFailed, value);
    }

    public Command ConnectCommand { get; }

    // ---- renaming -----------------------------------------------------------------------------------------

    public bool EditingName
    {
        get => _editingName;
        set
        {
            if (Set(ref _editingName, value))
            {
                Raise(nameof(NotEditingName));
            }
        }
    }

    public bool NotEditingName => !_editingName;

    public string NameText
    {
        get => _nameText;
        set => Set(ref _nameText, value ?? string.Empty);
    }

    public string NameLimit => $"Up to {ServiceControl.MaxNameLength} characters. Leave it empty to use the computer's own name.";

    public Command RenameCommand { get; }

    public Command SaveNameCommand { get; }

    public Command CancelNameCommand { get; }

    public Command ResetNameCommand { get; }

    internal void Apply(ServiceStatus? status)
    {
        _status = status;
        if (!_dragging)
        {
            ApplyLayout(status?.Layout);
        }

        ApplyPeers(status);
        if (status is null)
        {
            EditingName = false;
        }

        RaiseAll();
        foreach (var command in new[] { RenameCommand, SaveNameCommand, ResetNameCommand, AddColumnCommand, RemoveColumnCommand, AddRowCommand, RemoveRowCommand, ConnectCommand })
        {
            command.Refresh();
        }
    }

    private void ApplyLayout(LayoutStatus? layout)
    {
        _shownLayout = layout;
        var cells = layout?.Cells ?? [];

        // Update in place: unchanged places keep their tiles.
        if (Cells.Count != cells.Count)
        {
            Cells.Clear();
            foreach (var cell in cells)
            {
                Cells.Add(new LayoutCellItem(cell, _main));
            }
        }
        else
        {
            for (var i = 0; i < cells.Count; i++)
            {
                if (Cells[i].Cell != cells[i])
                {
                    Cells[i] = new LayoutCellItem(cells[i], _main);
                }
            }
        }
    }

    private void ApplyPeers(ServiceStatus? status)
    {
        var peers = status?.Peers ?? [];
        foreach (var gone in _peerItems.Keys.Except(peers.Select(p => p.Id)).ToList())
        {
            _peerItems.Remove(gone);
        }

        var ordered = new List<PeerItem>();
        foreach (var peer in peers.OrderByDescending(p => p.Connected).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!_peerItems.TryGetValue(peer.Id, out var item))
            {
                _peerItems[peer.Id] = item = new PeerItem(peer.Id, _main);
            }

            item.Update(peer);
            ordered.Add(item);
        }

        // Only rebuilt when PCs come, go or change places, so an open pairing box keeps what's typed in it.
        if (!Peers.SequenceEqual(ordered))
        {
            Peers.Clear();
            foreach (var item in ordered)
            {
                Peers.Add(item);
            }
        }
    }

    private Task ResizeAsync(int rows, int columns)
    {
        var layout = _status?.Layout ?? throw new InvalidOperationException("Ready KVM isn't running.");
        return _main.SendAsync(new ControlRequest(ControlCommand.ResizeLayout) { Row = layout.Rows + rows, Column = layout.Columns + columns });
    }

    private async Task SendQuietlyAsync(ControlRequest request)
    {
        await _main.SendAsync(request);
        Raise(nameof(WrapAround));
    }

    private async Task ConnectAsync()
    {
        var key = ConnectKey.Trim();
        if (key.Length > 0 && !SecurityKey.IsValid(key))
        {
            ConnectFailed = true;
            ConnectMessage = $"A security key needs at least {SecurityKey.MinimumLength} letters or digits.";
            return;
        }

        ConnectFailed = false;
        ConnectMessage = $"Connecting to {ConnectAddress.Trim()}…";
        var error = await _main.TrySendAsync(new ControlRequest(ControlCommand.Connect) { Text = ConnectAddress.Trim(), Key = key.Length > 0 ? key : null });
        ConnectFailed = error is not null;
        ConnectMessage = error ?? "Connecting. It appears under Other PCs; once it's connected, put it in the layout.";
        if (error is null)
        {
            ConnectAddress = string.Empty;
            ConnectKey = string.Empty;
        }
    }

    private async Task SaveNameAsync()
    {
        var name = NameText.Trim();
        if (name.Length > ServiceControl.MaxNameLength)
        {
            throw new ArgumentException($"Please use a name of {ServiceControl.MaxNameLength} characters or fewer.");
        }

        if (await _main.SendAsync(new ControlRequest(ControlCommand.Rename) { Text = name.Length == 0 ? null : name }))
        {
            EditingName = false;
        }
    }

    private static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        2 => $"{items[0]} and {items[1]}",
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };
}

/// <summary>One place in the layout: empty, this PC or another PC.</summary>
internal sealed class LayoutCellItem : ViewModel
{
    private bool _isDropTarget;

    public LayoutCellItem(LayoutCell cell, MainViewModel main)
    {
        Cell = cell;
        RemoveCommand = main.Act(
            () => main.SendAsync(new ControlRequest(ControlCommand.Unplace) { Peer = cell.Id }),
            () => cell.Id is not null && !cell.IsSelf);
    }

    public LayoutCell Cell { get; }

    public int Row => Cell.Row;

    public int Column => Cell.Column;

    public Guid? Id => Cell.Id;

    public string Name => Cell.Name;

    public string Detail => Cell.Detail;

    public bool IsEmpty => Cell.Id is null;

    public bool HasMachine => Cell.Id is not null;

    public bool IsSelf => Cell.IsSelf;

    public bool HasPointer => Cell.HasPointer;

    public bool CanRemove => HasMachine && !IsSelf;

    public bool IsOnline => Cell.Kind is "online" or "self";

    /// <summary>Another PC that is connected (its screen is drawn lit).</summary>
    public bool IsPeerOnline => Cell.Kind == "online";

    public bool IsPaused => Cell.Kind == "paused";

    public bool IsOffline => Cell.Kind == "offline";

    /// <summary>A PC is being dragged over this place.</summary>
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set => Set(ref _isDropTarget, value);
    }

    public Command RemoveCommand { get; }
}

/// <summary>Another PC on the Devices page.</summary>
internal sealed class PeerItem : ViewModel
{
    private readonly MainViewModel _main;
    private PeerStatus? _peer;
    private bool _confirming;
    private bool _pairing;
    private string _pairKey = string.Empty;
    private string? _pairError;

    public PeerItem(Guid id, MainViewModel main)
    {
        Id = id;
        _main = main;
        AskForgetCommand = new Command(() => Confirming = true);
        CancelForgetCommand = new Command(() => Confirming = false);
        ForgetCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Forget) { Peer = Id }));
        BeginPairCommand = new Command(() =>
        {
            PairError = null;
            Pairing = true;
        });
        CancelPairCommand = new Command(() =>
        {
            Pairing = false;
            PairKey = string.Empty;
            PairError = null;
        });
        PairCommand = main.Act(PairAsync, () => PairKey.Trim().Length > 0);
        AddToLayoutCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Place) { Peer = Id }));
        UnblockCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Unblock) { Peer = Id }));
        DisconnectCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Disconnect) { Peer = Id }));
        WakeCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Wake) { Peer = Id }));
        ReconnectCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Reconnect) { Peer = Id }));
    }

    public Guid Id { get; }

    public string Name => _peer?.Name ?? string.Empty;

    public bool Connected => _peer?.Connected == true;

    public string Detail => _peer?.Description is { Length: > 0 } d ? char.ToUpperInvariant(d[0]) + d[1..] : string.Empty;

    /// <summary>Paired or approved (so there is something to forget).</summary>
    public bool CanForget => _peer?.Known == true;

    public bool CanPair => _peer?.CanPair == true;

    public bool ShowPair => CanPair && !_pairing && !_confirming;

    public bool CanAddToLayout => _peer is { Connected: true, InLayout: false };

    /// <summary>This PC blocked it: Unblock lets it connect and pair again.</summary>
    public bool Blocked => _peer?.Blocked == true;

    /// <summary>It isn't connected, and said earlier how it can be woken (it may also just be off or away).</summary>
    public bool CanWake => _peer?.CanWake == true;

    /// <summary>Disconnected on purpose (on either PC): Reconnect connects them again.</summary>
    public bool Disconnected => _peer?.Disconnected == true;

    /// <summary>Connected: Disconnect keeps both PCs disconnected until one of them reconnects.</summary>
    public bool CanDisconnect => _peer is { Connected: true, Disconnected: false, Blocked: false } && !_pairing && !_confirming;

    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (Set(ref _confirming, value))
            {
                Raise(nameof(ShowForget));
                Raise(nameof(ShowPair));
                Raise(nameof(CanDisconnect));
            }
        }
    }

    public bool ShowForget => CanForget && !_confirming && !_pairing;

    public string ForgetQuestion => $"Forget {Name}? It's disconnected and its pairing is removed. If it uses this PC's security key, it connects again when it's found.";

    public bool Pairing
    {
        get => _pairing;
        set
        {
            if (Set(ref _pairing, value))
            {
                Raise(nameof(ShowPair));
                Raise(nameof(ShowForget));
                Raise(nameof(CanDisconnect));
            }
        }
    }

    public string PairKey
    {
        get => _pairKey;
        set
        {
            if (Set(ref _pairKey, value ?? string.Empty))
            {
                PairCommand.Refresh();
            }
        }
    }

    public string PairPrompt => $"Enter the security key shown in Ready KVM on {Name}, under Security.";

    public string? PairError
    {
        get => _pairError;
        private set
        {
            if (Set(ref _pairError, value))
            {
                Raise(nameof(HasPairError));
            }
        }
    }

    public bool HasPairError => _pairError is not null;

    public Command AskForgetCommand { get; }

    public Command CancelForgetCommand { get; }

    public Command ForgetCommand { get; }

    public Command BeginPairCommand { get; }

    public Command CancelPairCommand { get; }

    public Command PairCommand { get; }

    public Command AddToLayoutCommand { get; }

    public Command UnblockCommand { get; }

    public Command DisconnectCommand { get; }

    public Command ReconnectCommand { get; }

    public Command WakeCommand { get; }

    internal void Update(PeerStatus peer)
    {
        if (peer == _peer)
        {
            return;
        }

        _peer = peer;
        if (peer.Connected)
        {
            Pairing = false;
        }

        RaiseAll();
    }

    private async Task PairAsync()
    {
        var key = PairKey.Trim();
        if (!SecurityKey.IsValid(key))
        {
            PairError = $"Enter the key shown on {Name} (at least {SecurityKey.MinimumLength} letters and digits).";
            return;
        }

        PairError = null;
        var error = await _main.TrySendAsync(new ControlRequest(ControlCommand.Pair) { Peer = Id, Key = key });
        if (error is not null)
        {
            PairError = error;
            return;
        }

        Pairing = false;
        PairKey = string.Empty;
    }
}
