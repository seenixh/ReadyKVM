using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ReadyKvm.App.Services;
using ReadyKvm.Core;
using ReadyKvm.Core.Security;
using ReadyKvm.Core.Trust;

namespace ReadyKvm.App.ViewModels;

public sealed class SecurityViewModel : ObservableObject
{
    private readonly ReadyKvmHost _host;
    private bool _showKey;
    private string _newKey = string.Empty;
    private string? _keyMessage;
    private bool _confirmRegenerate;

    public SecurityViewModel(ReadyKvmHost host)
    {
        _host = host;
        ToggleShowKeyCommand = new RelayCommand(() =>
        {
            _showKey = !_showKey;
            RaiseAll();
        });
        CopyKeyCommand = new RelayCommand(() =>
        {
            try
            {
                Clipboard.SetText(_host.Settings.Current.SecurityKey);
                KeyMessage = "Key copied.";
            }
            catch
            {
                KeyMessage = "Couldn't copy the key. Try again.";
            }
        });
        RegenerateCommand = new RelayCommand(() =>
        {
            if (!ConfirmRegenerate)
            {
                ConfirmRegenerate = true;
                return;
            }

            ConfirmRegenerate = false;
            _host.SetSecurityKey(SecurityKey.Generate());
            _showKey = true;
            KeyMessage = "New key created. Enter it on your other PCs to reconnect them.";
            RaiseAll();
        });
        CancelRegenerateCommand = new RelayCommand(() => ConfirmRegenerate = false);
        ApplyKeyCommand = new RelayCommand(ApplyKey, () => !string.IsNullOrWhiteSpace(NewKey));
        UnblockCommand = new RelayCommand(p =>
        {
            if (p is BlockedItem item)
            {
                _host.Peers.Unblock(item.Id);
            }
        });
    }

    public bool TrustedEnabled
    {
        get => _host.Settings.Current.TrustedNetworkEnabled;
        set => _host.SetTrustedNetworkEnabled(value);
    }

    public bool IsTrustedActive => _host.Trust.IsTrustedActive;

    public string TrustedStatus => !TrustedEnabled
        ? "Off. PCs pair with the security key."
        : IsTrustedActive
            ? "Active. New PCs on this network that have trusted network turned on can ask to connect. You approve each one once."
            : _host.Trust.TrustedButPaused is { } network
                ? $"On, but automatic pairing is paused on \"{network.Name}\". {NetworkItem.WhyNotTrusted(network)}"
                : "On, but this PC isn't connected to a trusted network right now. Trust the current network below.";

    public ObservableCollection<NetworkItem> CurrentNetworks { get; } = new();

    public ObservableCollection<ApprovedItem> Approved { get; } = new();

    public bool HasApproved => Approved.Count > 0;

    public ObservableCollection<SavedNetworkItem> SavedNetworks { get; } = new();

    public ObservableCollection<BlockedItem> Blocked { get; } = new();

    public bool HasSavedNetworks => SavedNetworks.Count > 0;

    public bool HasBlocked => Blocked.Count > 0;

    public bool NoCurrentNetwork => CurrentNetworks.Count == 0;

    public string DisplayedKey => _showKey
        ? _host.Settings.Current.SecurityKey
        : string.Concat(_host.Settings.Current.SecurityKey.Select(c => c == '-' ? '-' : '•'));

    public string ShowKeyLabel => _showKey ? "Hide" : "Show";

    public string NewKey
    {
        get => _newKey;
        set => Set(ref _newKey, value);
    }

    public string? KeyMessage
    {
        get => _keyMessage;
        private set => Set(ref _keyMessage, value);
    }

    public bool ConfirmRegenerate
    {
        get => _confirmRegenerate;
        private set => Set(ref _confirmRegenerate, value);
    }

    public ICommand ToggleShowKeyCommand { get; }

    public ICommand CopyKeyCommand { get; }

    public ICommand RegenerateCommand { get; }

    public ICommand CancelRegenerateCommand { get; }

    public ICommand ApplyKeyCommand { get; }

    public ICommand UnblockCommand { get; }

    public void Refresh()
    {
        var settings = _host.Settings.Current;
        var current = _host.Trust.CurrentNetworks;

        CurrentNetworks.Clear();
        foreach (var network in current)
        {
            CurrentNetworks.Add(new NetworkItem(_host, network, settings.TrustedNetworks.Any(t => t.Id == network.Id)));
        }

        SavedNetworks.Clear();
        foreach (var saved in settings.TrustedNetworks)
        {
            SavedNetworks.Add(new SavedNetworkItem(
                saved.Name,
                current.Any(n => n.Id == saved.Id) ? "Connected now" : $"Added {saved.AddedUtc.ToLocalTime():d}",
                new RelayCommand(() => _host.UntrustNetwork(saved.Id))));
        }

        Blocked.Clear();
        foreach (var blocked in settings.BlockedPeers)
        {
            Blocked.Add(new BlockedItem(blocked.Id, blocked.Name));
        }

        Approved.Clear();
        foreach (var approved in settings.ApprovedPeers.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var id = approved.Id;
            Approved.Add(new ApprovedItem(
                approved.Name,
                $"{approved.Method} · {approved.ApprovedUtc.ToLocalTime():d}",
                new RelayCommand(() => _host.ForgetPeer(id))));
        }

        RaiseAll();
    }

    private void ApplyKey()
    {
        if (!SecurityKey.IsValid(NewKey))
        {
            KeyMessage = $"A key needs at least {SecurityKey.MinimumLength} letters or digits.";
            return;
        }

        _host.SetSecurityKey(NewKey);
        NewKey = string.Empty;
        KeyMessage = "Key updated. PCs with the same key will connect automatically.";
        RaiseAll();
    }
}

public sealed class NetworkItem
{
    public NetworkItem(ReadyKvmHost host, NetworkDescriptor network, bool trusted)
    {
        Name = network.Name;
        IsTrusted = trusted;
        CanBeTrusted = TrustedNetworkMonitor.CanBeTrusted(network);
        Detail = string.Join(" · ", new[]
        {
            network.Via is { } via ? $"Connected through {via}" : null,
            network.Category is { } category ? $"Windows treats it as a {category.ToLowerInvariant()} network" : null,
        }.Where(s => s is not null));
        Hint = WhyNotTrusted(network);
        ToggleCommand = new RelayCommand(() =>
        {
            if (trusted)
            {
                host.UntrustNetwork(network.Id);
            }
            else if (CanBeTrusted && (!TrustedNetworkMonitor.AskBeforeTrusting(network) || ConfirmItIsYours(network)))
            {
                host.TrustNetwork(network);
            }
        });
    }

    /// <summary>What to do instead on a network that can't be trusted.</summary>
    public static string WhyNotTrusted(NetworkDescriptor network) => network.Category switch
    {
        "Domain" => "This is a managed (domain) network, which can't be trusted. Pair your PCs with the security key instead.",
        _ => "Windows couldn't identify this network, so it can't be trusted. Pair your PCs with the security key instead.",
    };

    /// <summary>Windows calls most new networks public, a home as much as a café, so only the user can tell.</summary>
    private static bool ConfirmItIsYours(NetworkDescriptor network) => Reports.Ask(
        "Is this your own network?",
        $"Windows treats \"{network.Name}\" as a public network. It does that with many home networks too, and you don't need to change it.\n\n"
        + "Trust it only if it's yours, at home or at work. In a café or hotel, other people's devices could ask to connect to this PC. "
        + "Nothing connects until you allow it.",
        "Trust this network",
        "Cancel");

    public string Name { get; }

    /// <summary>It may be trusted (see <see cref="TrustedNetworkMonitor.CanBeTrusted"/>).</summary>
    public bool CanBeTrusted { get; }

    /// <summary>The trust button works: either to stop trusting, or to trust it.</summary>
    public bool ActionEnabled => IsTrusted || CanBeTrusted;

    public bool ShowHint => !CanBeTrusted;

    /// <summary>Why it can't be trusted.</summary>
    public string Hint { get; }

    /// <summary>Which adapter reaches this network, e.g. "Connected through Ethernet".</summary>
    public string Detail { get; }

    public bool IsTrusted { get; }

    public bool IsNotTrusted => !IsTrusted;

    public string ActionLabel => IsTrusted ? "Stop trusting" : "Trust this network";

    public ICommand ToggleCommand { get; }
}

public sealed record SavedNetworkItem(string Name, string Detail, ICommand RemoveCommand);

public sealed record BlockedItem(Guid Id, string Name);

public sealed record ApprovedItem(string Name, string Detail, ICommand RemoveCommand);
