using System.Net;
using System.Net.Sockets;

namespace ReadyKvm.Core.Net;

/// <summary>Wakes a sleeping PC with the "magic packet" network adapters listen for while the PC sleeps (Wake-on-LAN).</summary>
internal static class WakeOnLan
{
    /// <summary>Six times FF, then the adapter's hardware address sixteen times.</summary>
    public static byte[] Packet(byte[] address)
    {
        if (address.Length != 6)
        {
            throw new ArgumentException("A hardware address has 6 bytes.", nameof(address));
        }

        var packet = new byte[6 + (16 * 6)];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++)
        {
            address.CopyTo(packet, 6 + (i * 6));
        }

        return packet;
    }

    /// <summary>Sends the packet for each address a few times (UDP gets lost) to everyone on this PC's networks.</summary>
    public static async Task SendAsync(IReadOnlyList<byte[]> addresses, IEnumerable<IPAddress> targets, CancellationToken ct, int port = 9)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var everyone = targets.ToList();
        for (var round = 0; round < 3; round++)
        {
            foreach (var address in addresses)
            {
                var packet = Packet(address);
                foreach (var target in everyone)
                {
                    try
                    {
                        await udp.SendAsync(packet, new IPEndPoint(target, port), ct).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        // A network that's gone; the others may still work.
                    }
                }
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }
}
