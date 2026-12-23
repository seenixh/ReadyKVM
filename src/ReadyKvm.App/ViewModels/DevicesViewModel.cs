using System.Collections.ObjectModel;
using System.Windows.Input;
using ReadyKvm.Core;
using ReadyKvm.Core.Layout;
using ReadyKvm.Core.Net;
using ReadyKvm.Core.Security;

namespace ReadyKvm.App.ViewModels;

/// <summary>One cell of the layout grid: empty, this PC, or another PC.</summary>
public sealed class LayoutCellViewModel
{
    public required int Row { get; init; }

    public required int Column { get; init; }

    public Guid? MachineId { get; init; }

    public string Name { get; init; } = string.Empty;

    public string Detail { get; init; } = string.Empty;

    /// <summary>"self", "online", "paused" or "offline" — drives the tile styling.</summary>
    public string Kind { get; init; } = "offline";

    public bool IsEmpty => MachineId is null;

    public bool HasMachine => MachineId is not null;

    public bool IsSelf { get; init; }

    public bool HasPointer { get; init; }

    public ICommand? JumpCommand { get; init; }

    public ICommand? RemoveCommand { get; init; }

    /// <summary>Identifies what the tile shows, to skip redrawing unchanged tiles.</summary>
    public string Key => $"{Row},{Column},{MachineId},{Name},{Detail},{Kind},{HasPointer}";
}

public sealed class DevicesViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private readonly Dictionary<Guid, PeerItemViewModel> _peerItems = new();
    private int _rows;
    private int _columns;
    private bool _wrapAround;
    private bool _dragging;
    private string _manualAddress = string.Empty;
    private string? _manualStatus;
    private bool _manualBusy;

    public DevicesViewModel(ReadyKvmHost host)
    {
        _host = host;
        AddColumnCommand = new RelayCommand(() => Resize(0, 1), () => Columns < MachineLayout.MaxColumns);
        RemoveColumnCommand = new RelayCommand(() => Resize(0, -1), () => Columns > 1);
        AddRowCommand = new RelayCommand(() => Resize(1, 0), () => Rows < MachineLayout.MaxRows);
        RemoveRowCommand = new RelayCommand(() => Resize(-1, 0), () => Rows > 1);
        ConnectManualCommand = new RelayCommand(async () => await ConnectManualAsync(), () => !ManualBusy && !string.IsNullOrWhiteSpace(ManualAddress));
    }

    public ObservableCollection<LayoutCellViewModel> Cells { get; } = new();

    public ObservableCollection<PeerItemViewModel> Peers { get; } = new();

    public int Rows
    {
        get => _rows;
        private set => Set(ref _rows, value);
    }

    public int Columns
    {
        get => _columns;
        private set => Set(ref _columns, value);
    }

    public bool WrapAround
    {
        get => _wrapAround;
        set
        {
            if (Set(ref _wrapAround, value))
            {
                _host.UpdateLayout(l => l.WrapAround = value);
            }
        }
    }

    public bool HasPeers => Peers.Count > 0;

    public bool NoPeers => Peers.Count == 0;

    public string ManualAddress
    {
        get => _manualAddress;
        set => Set(ref _manualAddress, value);
    }

    public string? ManualStatus
    {
        get => _manualStatus;
        private set => Set(ref _manualStatus, value);
    }

    public bool ManualBusy
    {
        get => _manualBusy;
        private set => Set(ref _manualBusy, value);
    }

    public ICommand AddColumnCommand { get; }

    public ICommand RemoveColumnCommand { get; }

    public ICommand AddRowCommand { get; }

    public ICommand RemoveRowCommand { get; }

    public ICommand ConnectManualCommand { get; }

    public void MoveMachine(Guid id, int row, int column) => _host.UpdateLayout(l => l.Place(id, row, column));

    /// <summary>
    /// A PC is being dragged in the layout: the tiles stay as they are until it's dropped, so a refresh doesn't pull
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
                if (!value)
                {
                    Refresh();
                }
            }
        }
    }

    public void Refresh()
    {
        var layout = _host.Layout;
        var localId = _host.LocalId;
        var active = _host.Engine.ActiveMachine;
        var controlledBy = _host.Engine.ControlledBy;
        var settings = _host.Settings.Current;

        _wrapAround = layout.WrapAround;
        OnPropertyChanged(nameof(WrapAround));
        if (!_dragging)
        {
            RefreshCells(layout, localId, active, controlledBy);
        }

        // Other PCs: everything discovered, paired or connected.
        var peers = _host.Peers.Peers.Where(p => p.Id != localId).ToList();
        foreach (var stale in _peerItems.Keys.Except(peers.Select(p => p.Id)).ToList())
        {
            _peerItems.Remove(stale);
        }

        var ordered = new List<PeerItemViewModel>();
        foreach (var peer in peers.OrderByDescending(p => p.IsConnected).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!_peerItems.TryGetValue(peer.Id, out var item))
            {
                item = new PeerItemViewModel(_host, peer.Id);
                _peerItems[peer.Id] = item;
            }

            item.Update(peer, layout.Contains(peer.Id), _host.Trust.IsTrustedActive, settings.BlockedPeers.Any(b => b.Id == peer.Id));
            ordered.Add(item);
        }

        // Only rebuild the list when membership or order changes, so an open pairing box keeps its focus.
        if (!Peers.SequenceEqual(ordered))
        {
            Peers.Clear();
            ordered.ForEach(Peers.Add);
        }

        OnPropertyChanged(nameof(HasPeers));
        OnPropertyChanged(nameof(NoPeers));
    }

    private void RefreshCells(MachineLayout layout, Guid localId, Guid active, Guid controlledBy)
    {
        Rows = layout.Rows;
        Columns = layout.Columns;

        // Update cells in place so tiles are not recreated (keeps a drag and focus stable).
        var cells = new List<LayoutCellViewModel>();
        for (var r = 0; r < layout.Rows; r++)
        {
            for (var c = 0; c < layout.Columns; c++)
            {
                cells.Add(BuildCell(layout[r, c], r, c, localId, active, controlledBy));
            }
        }

        if (Cells.Count != cells.Count)
        {
            Cells.Clear();
            cells.ForEach(Cells.Add);
        }
        else
        {
            for (var i = 0; i < cells.Count; i++)
            {
                if (Cells[i].Key != cells[i].Key)
                {
                    Cells[i] = cells[i];
                }
            }
        }
    }

    private LayoutCellViewModel BuildCell(Guid id, int row, int column, Guid localId, Guid active, Guid controlledBy)
    {
        if (id == Guid.Empty)
        {
            return new LayoutCellViewModel { Row = row, Column = column };
        }

        var jump = new RelayCommand(() => _host.Engine.JumpTo(id));
        var remove = new RelayCommand(() => _host.UpdateLayout(l => l.Remove(id)), () => id != localId);

        if (id == localId)
        {
            var monitors = _host.Engine.LocalMonitors.Count;
            var detail = controlledBy != Guid.Empty
                ? $"Controlled from {_host.Peers.Get(controlledBy)?.Name ?? "another PC"}"
                : _host.Engine.IsSuspended ? "Sharing paused" : Displays(monitors);
            return new LayoutCellViewModel
            {
                Row = row,
                Column = column,
                MachineId = id,
                Name = _host.Settings.Current.MachineName,
                Detail = detail,
                Kind = _host.Engine.IsSuspended ? "paused" : "self",
                IsSelf = true,
                HasPointer = active == localId,
                JumpCommand = jump,
                RemoveCommand = remove,
            };
        }

        var peer = _host.Peers.Get(id);
        var name = _host.NameOf(id) ?? "Unknown PC";
        string kind, text;
        if (peer is { IsConnected: true, Suspended: true })
        {
            kind = "paused";
            text = peer.SuspendReason ?? "Paused";
        }
        else if (peer is { IsConnected: true })
        {
            kind = "online";
            text = Displays(peer.Monitors.Count);
        }
        else
        {
            kind = "offline";
            text = peer?.State switch
            {
                PeerState.KeyMismatch => "Key doesn't match",
                PeerState.Disconnected => "Disconnected",
                _ when peer is { IsWaking: true } => "Waking it up…",
                _ when peer is { Asleep: true } => "Asleep",
                _ => "Offline",
            };
        }

        return new LayoutCellViewModel
        {
            Row = row,
            Column = column,
            MachineId = id,
            Name = name,
            Detail = text,
            Kind = kind,
            HasPointer = active == id,
            JumpCommand = jump,
            RemoveCommand = remove,
        };
    }

    private static string Displays(int count) => count == 1 ? "1 display" : $"{count} displays";

    private void Resize(int rows, int columns) =>
        _host.UpdateLayout(l => l.Resize(l.Rows + rows, l.Columns + columns));

    private async Task ConnectManualAsync()
    {
        ManualBusy = true;
        ManualStatus = $"Connecting to {ManualAddress.Trim()}…";
        try
        {
            var error = await _host.Peers.ConnectManualAsync(ManualAddress);
            ManualStatus = error ?? "Connected. If it asks for approval, approve it on both PCs.";
            if (error is null)
            {
                ManualAddress = string.Empty;
            }
        }
        finally
        {
            ManualBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

/// <summary>Another PC in the "PCs" list, with inline pairing.</summary>
public sealed class PeerItemViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private Peer? _peer;
    private bool _isPairing;
    private string _pairKey = string.Empty;
    private string? _pairError;
    private bool _pairBusy;

    public PeerItemViewModel(ReadyKvmHost host, Guid id)
    {
        _host = host;
        Id = id;
        BeginPairCommand = new RelayCommand(() => IsPairing = true);
        CancelPairCommand = new RelayCommand(() =>
        {
            IsPairing = false;
            PairError = null;
        });
        ConfirmPairCommand = new RelayCommand(async () => await PairAsync(), () => !PairBusy);
        AddToLayoutCommand = new RelayCommand(() => _host.UpdateLayout(l => l.AddToFirstFree(Id)));
        DisconnectCommand = new RelayCommand(() => _host.Peers.Disconnect(Id));
        ReconnectCommand = new RelayCommand(() => _host.Peers.Reconnect(Id));
        WakeCommand = new RelayCommand(() => _host.Peers.Wake(Id), () => CanWake);
        ForgetCommand = new RelayCommand(() => _host.ForgetPeer(Id));
        ApproveCommand = new RelayCommand(() => Task.Run(() => _host.Peers.Approve(Id)), () => CanApprove);
        DeclineCommand = new RelayCommand(() => Task.Run(() => _host.Peers.Decline(Id, block: false)), () => CanApprove);
        AskAgainCommand = new RelayCommand(() => _host.Peers.RetryApproval(Id));
        BlockCommand = new RelayCommand(() =>
        {
            _host.UpdateLayout(l => l.Remove(Id));
            _host.Peers.Block(Id);
        });
        UnblockCommand = new RelayCommand(() => _host.Peers.Unblock(Id));
        JumpCommand = new RelayCommand(() => _host.Engine.JumpTo(Id), () => _peer?.IsRoutable == true);
    }

    public Guid Id { get; }

    public string Name { get; private set; } = string.Empty;

    public string Address { get; private set; } = string.Empty;

    public string StateText { get; private set; } = string.Empty;

    /// <summary>"online", "paused", "available", "error" or "blocked".</summary>
    public string Kind { get; private set; } = "available";

    public bool IsConnected { get; private set; }

    public bool IsInLayout { get; private set; }

    public bool CanAddToLayout => IsConnected && !IsInLayout;

    public bool CanPair { get; private set; }

    /// <summary>It is waiting for this PC's owner to approve it.</summary>
    public bool CanApprove { get; private set; }

    /// <summary>Approval was declined (by either side): offer to ask again.</summary>
    public bool CanAskAgain { get; private set; }

    /// <summary>This PC blocked it (Unblock lets it connect again).</summary>
    public bool IsBlocked { get; private set; }

    public bool CanBlock => !IsBlocked;

    /// <summary>Connected now: Disconnect keeps it disconnected until one of the two PCs reconnects.</summary>
    public bool CanDisconnect { get; private set; }

    /// <summary>It isn't connected, and said earlier how it can be woken (it may also just be off or away).</summary>
    public bool CanWake { get; private set; }

    /// <summary>Disconnected on purpose (here or on the other PC): Reconnect connects them again.</summary>
    public bool IsDisconnected { get; private set; }

    public bool IsPairing
    {
        get => _isPairing;
        set => Set(ref _isPairing, value);
    }

    public string PairKey
    {
        get => _pairKey;
        set => Set(ref _pairKey, value);
    }

    public string? PairError
    {
        get => _pairError;
        private set => Set(ref _pairError, value);
    }

    public bool PairBusy
    {
        get => _pairBusy;
        private set => Set(ref _pairBusy, value);
    }

    public ICommand BeginPairCommand { get; }

    public ICommand CancelPairCommand { get; }

    public ICommand ConfirmPairCommand { get; }

    public ICommand AddToLayoutCommand { get; }

    public ICommand DisconnectCommand { get; }

    public ICommand ReconnectCommand { get; }

    public ICommand WakeCommand { get; }

    public ICommand ForgetCommand { get; }

    public ICommand ApproveCommand { get; }

    public ICommand DeclineCommand { get; }

    public ICommand AskAgainCommand { get; }

    public ICommand BlockCommand { get; }

    public ICommand UnblockCommand { get; }

    public ICommand JumpCommand { get; }

    public void Update(Peer peer, bool inLayout, bool trustedActive, bool blocked)
    {
        _peer = peer;
        Name = peer.Name;
        Address = peer.Address?.ToString() ?? "Address unknown";
        IsConnected = peer.IsConnected;
        IsInLayout = inLayout;
        IsBlocked = blocked;
        IsDisconnected = !blocked && peer.State == PeerState.Disconnected;
        CanDisconnect = !blocked && !IsDisconnected && peer.IsConnected;

        (Kind, StateText) = (peer.State, peer.IsConnected, peer.Suspended) switch
        {
            _ when blocked => ("blocked", "Blocked"),
            (PeerState.Disconnected, _, _) when peer.DisconnectedThere => ("available", $"{peer.Name} disconnected from this PC"),
            (PeerState.Disconnected, _, _) => ("available", "Disconnected until you reconnect"),
            (_, true, true) => ("paused", $"Paused · {peer.SuspendReason ?? "sharing off"}"),
            (_, true, false) => ("online", peer.ConnectedVia == AuthMode.TrustedNetwork ? "Connected · trusted network" : "Connected · security key"),
            _ when peer.IsWaking => ("available", "Waking it up…"),
            _ when peer is { IsConnected: false, Asleep: true } => ("available", "Asleep"),
            (PeerState.AwaitingYourApproval, _, _) => ("attention", $"Wants to connect · code {peer.VerificationCode}"),
            (PeerState.AwaitingTheirApproval, _, _) => ("available", $"Waiting for approval on {peer.Name} · code {peer.VerificationCode}"),
            (PeerState.Declined, _, _) => ("error", $"{peer.Name} didn't approve this PC"),
            (PeerState.NotApproved, _, _) => ("available", "You chose not to approve it for now"),
            (PeerState.IdentityMismatch, _, _) => ("error", "Refused: its identity changed. Forget it to pair again"),
            (PeerState.Blocked, _, _) => ("error", $"{peer.Name} has blocked this PC"), // blocked over there, not here
            (PeerState.Connecting, _, _) => ("available", "Connecting…"),
            (PeerState.KeyMismatch, _, _) => ("error", "Security key doesn't match"),
            (PeerState.Unreachable, _, _) => ("error", "Can't reach this PC"),
            _ when peer.AdvertisesTrusted && !trustedActive => ("available", "Uses trusted network · pair with the key, or trust this network"),
            _ => ("available", "Not paired yet"),
        };

        CanWake = !blocked && !peer.IsWaking && _host.Peers.CanWake(peer.Id)
            && peer.State is PeerState.Unreachable or PeerState.Available or PeerState.Connecting;
        CanApprove = !peer.IsConnected && !blocked && peer.State == PeerState.AwaitingYourApproval;
        CanAskAgain = !peer.IsConnected && !blocked && peer.State is PeerState.Declined or PeerState.NotApproved;
        CanPair = !peer.IsConnected && !blocked && !peer.IsWaking && !peer.Asleep
            && peer.State is not (PeerState.AwaitingYourApproval or PeerState.AwaitingTheirApproval
                or PeerState.Connecting or PeerState.IdentityMismatch or PeerState.Declined or PeerState.NotApproved
                or PeerState.Disconnected);
        if (peer.IsConnected)
        {
            IsPairing = false;
        }

        RaiseAll();
    }

    private async Task PairAsync()
    {
        if (!SecurityKey.IsValid(PairKey))
        {
            PairError = $"Enter the key shown on {Name} (at least {SecurityKey.MinimumLength} letters and digits).";
            return;
        }

        if (_peer?.Address is null)
        {
            PairError = "This PC's address isn't known yet. Try again in a few seconds.";
            return;
        }

        PairBusy = true;
        PairError = null;
        try
        {
            // Pair with that PC's key without switching this PC to it: other PCs paired with other keys stay paired.
            var error = await _host.Peers.ConnectManualAsync($"{_peer.Address}:{_peer.Port}", PairKey);
            if (error is null)
            {
                IsPairing = false;
                PairKey = string.Empty;
            }
            else
            {
                PairError = error;
            }
        }
        finally
        {
            PairBusy = false;
        }
    }
}
