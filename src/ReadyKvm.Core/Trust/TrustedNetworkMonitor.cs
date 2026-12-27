using System.Net.NetworkInformation;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Trust;

/// <summary>
/// Tracks whether trusted-network pairing is currently active: the feature is turned on AND this PC is
/// connected to a network the user marked as trusted. Whether Windows treats that network as Public or Private doesn't
/// matter: asking people to make theirs Private changed whether other PCs could reach their shared folders, since
/// Windows keeps separate sharing settings for each. Re-checks whenever the network changes.
/// </summary>
public sealed class TrustedNetworkMonitor : IDisposable
{
    public const string PrivateCategory = "Private";
    public const string PublicCategory = "Public";

    private readonly SettingsStore _settings;
    private readonly Func<IReadOnlyList<NetworkDescriptor>> _source;
    private IReadOnlyList<NetworkDescriptor> _current = Array.Empty<NetworkDescriptor>();
    private Timer? _poll;
    private Timer? _debounce;
    private bool _lastActive;
    private string _lastSignature = string.Empty;

    /// <param name="source">Where the current networks come from (the platform; replaceable for tests).</param>
    public TrustedNetworkMonitor(SettingsStore settings, Func<IReadOnlyList<NetworkDescriptor>> source)
    {
        _settings = settings;
        _source = source;
    }

    public IReadOnlyList<NetworkDescriptor> CurrentNetworks => Volatile.Read(ref _current);

    /// <summary>
    /// Your own network can be trusted, whichever type Windows gives it (it calls most new ones Public). Domain networks
    /// (shared corporate networks) can't, nor can a Public one that Windows couldn't identify.
    /// </summary>
    public static bool CanBeTrusted(NetworkDescriptor network) => network.Category switch
    {
        PrivateCategory => true,
        PublicCategory => network.Identified,
        _ => false,
    };

    /// <summary>It could be a café's or a hotel's network, so the user is asked whether it's theirs before it's trusted.</summary>
    public static bool AskBeforeTrusting(NetworkDescriptor network) => network.Category != PrivateCategory;

    public bool IsTrustedActive
    {
        get
        {
            var s = _settings.Current;
            return s.TrustedNetworkEnabled
                && CurrentNetworks.Any(n => CanBeTrusted(n) && s.TrustedNetworks.Any(t => t.Id == n.Id));
        }
    }

    /// <summary>A network you trusted that can't be trusted the way it is now (see <see cref="CanBeTrusted"/>), which pauses trusted pairing.</summary>
    public NetworkDescriptor? TrustedButPaused
    {
        get
        {
            var s = _settings.Current;
            return s.TrustedNetworkEnabled
                ? CurrentNetworks.FirstOrDefault(n => !CanBeTrusted(n) && s.TrustedNetworks.Any(t => t.Id == n.Id))
                : null;
        }
    }

    public event Action? Changed;

    public void Start()
    {
        Refresh();
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        _settings.Changed += Evaluate;

        // Changing a network between Public and Private raises no address event, so also poll.
        _poll = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    public void Refresh()
    {
        try
        {
            var networks = _source();
            foreach (var network in networks)
            {
                LogPrivacy.AddNetwork(network.Name);
            }

            Volatile.Write(ref _current, networks);
        }
        catch (Exception ex)
        {
            Log.Error("Could not identify the current network", ex);
        }

        Evaluate();
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _settings.Changed -= Evaluate;
        _poll?.Dispose();
        _debounce?.Dispose();
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        _debounce?.Dispose();
        _debounce = new Timer(_ => Refresh(), null, TimeSpan.FromSeconds(1.5), Timeout.InfiniteTimeSpan);
    }

    private void Evaluate()
    {
        var active = IsTrustedActive;
        var signature = string.Join("|", CurrentNetworks.Select(n => $"{n.Id}={n.Name}@{n.Via}/{n.Category}"))
            + "#" + string.Join("|", _settings.Current.TrustedNetworks.Select(t => t.Id))
            + "#" + _settings.Current.TrustedNetworkEnabled;
        if (active == _lastActive && signature == _lastSignature)
        {
            return;
        }

        if (active != _lastActive)
        {
            Log.Info(active ? "Trusted network pairing is active" : "Trusted network pairing is inactive");
        }

        _lastActive = active;
        _lastSignature = signature;
        Changed?.Invoke();
    }
}
