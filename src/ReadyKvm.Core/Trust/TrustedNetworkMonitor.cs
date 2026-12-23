using System.Net.NetworkInformation;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Settings;

namespace ReadyKvm.Core.Trust;

/// <summary>
/// Tracks whether trusted-network pairing is currently active: the feature is turned on AND this PC is
/// connected to a network the user marked as trusted AND Windows treats that network as Private.
/// Re-checks whenever the network changes.
/// </summary>
public sealed class TrustedNetworkMonitor : IDisposable
{
    public const string PrivateCategory = "Private";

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
    /// Only networks Windows treats as Private (a home or work network you control) can be trusted. Public
    /// networks (cafés, hotels) and domain networks (shared corporate networks) cannot.
    /// </summary>
    public static bool CanBeTrusted(NetworkDescriptor network) => network.Category == PrivateCategory;

    public bool IsTrustedActive
    {
        get
        {
            var s = _settings.Current;
            return s.TrustedNetworkEnabled
                && CurrentNetworks.Any(n => CanBeTrusted(n) && s.TrustedNetworks.Any(t => t.Id == n.Id));
        }
    }

    /// <summary>A network you trusted that Windows currently treats as public, which pauses trusted pairing.</summary>
    public NetworkDescriptor? TrustedButNotPrivate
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
