using System.Collections.ObjectModel;
using ReadyKvm.Linux.Control;

namespace ReadyKvm.Linux.Gui.ViewModels;

/// <summary>The Devices page: this PC, what stops it being controlled (if anything), and the other PCs.</summary>
internal sealed class DevicesViewModel : ViewModel
{
    private readonly MainViewModel _main;
    private ServiceStatus? _status;
    private IReadOnlyList<PeerStatus> _peers = [];
    private bool _editingName;
    private string _nameText = string.Empty;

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
    }

    public bool HasStatus => _status is not null;

    public string MachineName => _status?.MachineName ?? string.Empty;

    public string Address => _status is { } s
        ? (s.Addresses.Count == 0 ? "Not connected to a network" : string.Join(", ", s.Addresses)) + $" · port {s.TcpPort}"
        : string.Empty;

    public string Screen => _status?.Screen ?? string.Empty;

    public string Clipboard => _status is null ? string.Empty
        : _status.Clipboard is { } backend ? $"Shared, through {backend}" : "Not shared: install xclip or wl-clipboard";

    public string? ControlledBy => _status?.ControlledBy is { } c ? $"{c} is using this PC now." : null;

    public string? InputProblem => _status?.InputProblem;

    public bool HasInputProblem => InputProblem is not null;

    public string? NetworkProblem => _status?.NetworkProblem;

    public bool HasNetworkProblem => NetworkProblem is not null;

    public string PairingHint => _status is { } s
        ? $"In Ready KVM on Windows, open Devices, click Pair on {s.MachineName}, and enter this PC's security key: {s.SecurityKey}. Then drag its tile to where this PC sits on your desk."
        : string.Empty;

    public ObservableCollection<PeerItem> Peers { get; } = [];

    public bool HasPeers => Peers.Count > 0;

    public bool NoPeers => _status is not null && Peers.Count == 0;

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
        var peers = status?.Peers ?? [];
        if (!peers.SequenceEqual(_peers))
        {
            _peers = peers;
            Peers.Clear();
            foreach (var peer in peers.OrderByDescending(p => p.Connected).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                Peers.Add(new PeerItem(peer, _main));
            }
        }

        if (status is null)
        {
            EditingName = false;
        }

        RaiseAll();
        RenameCommand.Refresh();
        SaveNameCommand.Refresh();
        ResetNameCommand.Refresh();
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
}

/// <summary>Another PC on the Devices page.</summary>
internal sealed class PeerItem : ViewModel
{
    private bool _confirming;

    public PeerItem(PeerStatus peer, MainViewModel main)
    {
        Name = peer.Name;
        Connected = peer.Connected;
        Detail = peer.Description.Length == 0 ? string.Empty : char.ToUpperInvariant(peer.Description[0]) + peer.Description[1..];
        CanForget = peer.Known;
        AskForgetCommand = new Command(() => Confirming = true);
        CancelForgetCommand = new Command(() => Confirming = false);
        ForgetCommand = main.Act(() => main.SendAsync(new ControlRequest(ControlCommand.Forget) { Peer = peer.Id }));
    }

    public string Name { get; }

    public bool Connected { get; }

    public string Detail { get; }

    /// <summary>Paired or approved (so there is something to forget).</summary>
    public bool CanForget { get; }

    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (Set(ref _confirming, value))
            {
                Raise(nameof(ShowForget));
            }
        }
    }

    public bool ShowForget => CanForget && !_confirming;

    public string ForgetQuestion => $"Forget {Name}? It's disconnected and its pairing is removed. If it uses this PC's security key, it connects again when it's found.";

    public Command AskForgetCommand { get; }

    public Command CancelForgetCommand { get; }

    public Command ForgetCommand { get; }
}
