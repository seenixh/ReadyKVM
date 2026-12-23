using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ReadyKvm.Core.Protocol;

namespace ReadyKvm.Core.Net;

/// <summary>
/// Facts about this PC's network adapters. Asking the system for them takes a while, so they're kept until the network
/// changes (or a minute has passed, in case the system didn't say).
/// </summary>
internal static class LocalNetwork
{
    private const long KeepMs = 60_000;
    private static readonly object Gate = new();
    private static (IReadOnlyList<IPAddress> Broadcast, IReadOnlyList<byte[]> Wake)? _facts;
    private static long _ticks;

    static LocalNetwork()
    {
        try
        {
            NetworkChange.NetworkAddressChanged += (_, _) => Forget();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // Then a minute is how long a change can take to be noticed.
        }
    }

    /// <summary>The limited broadcast address plus each active IPv4 interface's subnet broadcast address.</summary>
    public static IReadOnlyList<IPAddress> BroadcastAddresses => Get().Broadcast;

    /// <summary>The hardware addresses of the adapters that connect this PC to its network: what a wake-up call is sent to.</summary>
    public static IReadOnlyList<byte[]> WakeAddresses => Get().Wake;

    public static void Forget()
    {
        lock (Gate)
        {
            _facts = null;
        }
    }

    private static (IReadOnlyList<IPAddress> Broadcast, IReadOnlyList<byte[]> Wake) Get()
    {
        lock (Gate)
        {
            if (_facts is { } known && Environment.TickCount64 - _ticks < KeepMs)
            {
                return known;
            }

            var facts = Read();
            _facts = facts;
            _ticks = Environment.TickCount64;
            return facts;
        }
    }

    private static (IReadOnlyList<IPAddress> Broadcast, IReadOnlyList<byte[]> Wake) Read()
    {
        var broadcast = new HashSet<IPAddress> { IPAddress.Broadcast };
        var wake = new List<byte[]>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var properties = nic.GetIPProperties();
                foreach (var unicast in properties.UnicastAddresses)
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

                    broadcast.Add(new IPAddress([.. ip.Zip(mask, (a, m) => (byte)(a | ~m))]));
                }

                // (An adapter with a gateway: not one of the virtual ones that VPNs and virtual machines add)
                var address = nic.GetPhysicalAddress().GetAddressBytes();
                if (address.Length == 6 && address.Any(b => b != 0) && wake.Count < PeerInfoMessage.MaxWakeAddresses
                    && nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.Wireless80211
                    && properties.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))
                {
                    wake.Add(address);
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            // The limited broadcast address will do.
        }

        return ([.. broadcast], wake);
    }
}
