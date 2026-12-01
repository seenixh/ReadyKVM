using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Core.Net;

/// <summary>What a PC broadcasts about itself on the LAN.</summary>
public sealed record DiscoveryAnnouncement(
    string App,
    int Protocol,
    Guid Id,
    string Name,
    int Port,
    bool Trusted,
    bool Suspended);

/// <summary>
/// Finds other Ready KVM PCs on the local network with UDP broadcasts. Announcements carry no secrets:
/// just the machine id, name, TCP port, and whether trusted-network pairing is active.
/// </summary>
public sealed class DiscoveryService : IDisposable
{
    // Wire label from before the app was renamed; changing it would hide PCs running earlier versions.
    public const string AppTag = "glide";
    private static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(3);

    private readonly int _port;
    private readonly Func<DiscoveryAnnouncement> _self;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private long _lastPromptAnnounce;

    public DiscoveryService(int port, Func<DiscoveryAnnouncement> self)
    {
        _port = port;
        _self = self;
    }

    public event Action<DiscoveryAnnouncement, IPAddress>? PeerAnnounced;

    public void Start()
    {
        try
        {
            _udp = new UdpClient { ExclusiveAddressUse = false, EnableBroadcast = true };
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
        }
        catch (Exception ex)
        {
            Log.Error($"Discovery could not bind UDP port {_port}; nearby PCs will not be found automatically", ex);
            _udp?.Dispose();
            _udp = null;
            return;
        }

        _ = Task.Run(ReceiveLoopAsync);
        _ = Task.Run(AnnounceLoopAsync);
    }

    /// <summary>Broadcasts immediately (rate limited), e.g. after settings change or a new PC appears.</summary>
    public void AnnounceSoon()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastPromptAnnounce) < 1000)
        {
            return;
        }

        Interlocked.Exchange(ref _lastPromptAnnounce, now);
        _ = Task.Run(SendAnnouncementAsync);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp?.Dispose();
    }

    public static byte[] Serialize(DiscoveryAnnouncement announcement) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(announcement));

    public static DiscoveryAnnouncement? TryParse(ReadOnlySpan<byte> data)
    {
        try
        {
            var a = JsonSerializer.Deserialize<DiscoveryAnnouncement>(data);
            return a is not null && a.App == AppTag && a.Id != Guid.Empty && a.Port is > 0 and < 65536 ? a : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task AnnounceLoopAsync()
    {
        using var timer = new PeriodicTimer(AnnounceInterval);
        try
        {
            do
            {
                await SendAnnouncementAsync().ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendAnnouncementAsync()
    {
        var udp = _udp;
        if (udp is null || _cts.IsCancellationRequested)
        {
            return;
        }

        byte[] payload;
        try
        {
            payload = Serialize(_self());
        }
        catch (Exception ex)
        {
            Log.Error("Could not build discovery announcement", ex);
            return;
        }

        foreach (var target in BroadcastAddresses())
        {
            try
            {
                await udp.SendAsync(payload, new IPEndPoint(target, _port), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // Interfaces come and go; try again next round.
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var udp = _udp!;
        var selfId = _self().Id;
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var announcement = TryParse(result.Buffer);
            if (announcement is null || announcement.Id == selfId)
            {
                continue;
            }

            try
            {
                PeerAnnounced?.Invoke(announcement, result.RemoteEndPoint.Address);
            }
            catch (Exception ex)
            {
                Log.Error("Discovery handler failed", ex);
            }
        }
    }

    /// <summary>The limited broadcast address plus each active IPv4 interface's subnet broadcast address.</summary>
    private static IEnumerable<IPAddress> BroadcastAddresses()
    {
        var result = new HashSet<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    var ip = unicast.Address.GetAddressBytes();
                    var mask = unicast.IPv4Mask.GetAddressBytes();
                    if (mask.All(b => b == 0))
                    {
                        continue;
                    }

                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcast[i] = (byte)(ip[i] | ~mask[i]);
                    }

                    result.Add(new IPAddress(broadcast));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }

        return result;
    }
}
