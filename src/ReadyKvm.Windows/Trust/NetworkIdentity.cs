using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Trust;
using ReadyKvm.Windows.Native;

namespace ReadyKvm.Windows.Trust;

/// <summary>
/// Identifies the networks this PC is connected to using Windows' Network List Manager (the same network
/// profiles Windows shows in Settings). Falls back to the default gateway's MAC address.
/// </summary>
public static class NetworkIdentity
{
    private static readonly Guid NetworkListManagerClsid = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");

    public static IReadOnlyList<NetworkDescriptor> GetConnectedNetworks()
    {
        try
        {
            var networks = FromNetworkListManager();
            if (networks.Count > 0)
            {
                return networks;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Network List Manager unavailable, using gateway fingerprint: {ex.Message}");
        }

        return FromGateways();
    }

    private static List<NetworkDescriptor> FromNetworkListManager()
    {
        var result = new List<NetworkDescriptor>();
        var type = Type.GetTypeFromCLSID(NetworkListManagerClsid, throwOnError: true)!;
        var manager = (INetworkListManager)Activator.CreateInstance(type)!;
        try
        {
            var enumerator = manager.GetNetworks(NlmEnumNetwork.Connected);
            try
            {
                while (enumerator.Next(1, out var network, out var fetched) == 0 && fetched == 1)
                {
                    try
                    {
                        result.Add(new NetworkDescriptor(
                            "nlm:" + network.GetNetworkId().ToString("D"),
                            network.GetName(),
                            TryGetAdapters(network),
                            TryGetCategory(network))
                        {
                            Identified = IsIdentified(network),
                        });
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(network);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }

        return result;
    }

    /// <summary>Names of the adapters connecting to a network, e.g. "Ethernet" or "Wi-Fi".</summary>
    private static string? TryGetAdapters(INetwork network)
    {
        try
        {
            var adapters = new HashSet<Guid>();
            var connections = network.GetNetworkConnections();
            try
            {
                while (connections.Next(1, out var connection, out var fetched) == 0 && fetched == 1)
                {
                    try
                    {
                        adapters.Add(connection.GetAdapterId());
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(connection);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(connections);
            }

            var names = NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => Guid.TryParse(nic.Id, out var id) && adapters.Contains(id))
                .Select(nic => nic.Name)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return names.Count > 0 ? string.Join(" + ", names) : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the adapters of a network: {ex.Message}");
            return null;
        }
    }

    private static string? TryGetCategory(INetwork network)
    {
        try
        {
            return network.GetCategory() switch
            {
                0 => "Public",
                1 => "Private",
                2 => "Domain",
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>False only when Windows says it couldn't identify the network, or is still trying to.</summary>
    private static bool IsIdentified(INetwork network)
    {
        const uint identifying = 1, unidentified = 3; // NLM_NETWORK_CLASS
        try
        {
            object? value = null;
            return ((IPropertyBag)network).Read("NA_NetworkClass", ref value, IntPtr.Zero) != 0
                || value is not (identifying or unidentified);
        }
        catch
        {
            return true;
        }
    }

    private static List<NetworkDescriptor> FromGateways()
    {
        var result = new List<NetworkDescriptor>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var properties = nic.GetIPProperties();
            var gateway = properties.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            if (gateway is null)
            {
                continue;
            }

            var mac = new byte[6];
            var length = mac.Length;
            var id = Win32.SendARP(BitConverter.ToUInt32(gateway.GetAddressBytes(), 0), 0, mac, ref length) == 0
                ? "gw:" + Convert.ToHexString(mac, 0, length)
                : "gw:" + gateway;
            var name = string.IsNullOrWhiteSpace(properties.DnsSuffix) ? nic.Name : properties.DnsSuffix;
            result.Add(new NetworkDescriptor(id, name, nic.Name));
        }

        return result;
    }

    private enum NlmEnumNetwork
    {
        Connected = 0x01,
    }

    [ComImport]
    [Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager
    {
        IEnumNetworks GetNetworks(NlmEnumNetwork flags);
    }

    [ComImport]
    [Guid("DCB00003-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworks
    {
        [DispId(-4)]
        object NewEnum { [return: MarshalAs(UnmanagedType.IUnknown)] get; }

        [PreserveSig]
        int Next(uint count, out INetwork network, out uint fetched);
    }

    [ComImport]
    [Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetName();

        void SetName([MarshalAs(UnmanagedType.BStr)] string name);

        [return: MarshalAs(UnmanagedType.BStr)]
        string GetDescription();

        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);

        Guid GetNetworkId();

        int GetDomainType();

        IEnumNetworkConnections GetNetworkConnections();

        void GetTimeCreatedAndConnected(out uint lowCreated, out uint highCreated, out uint lowConnected, out uint highConnected);

        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        int GetConnectivity();

        /// <summary>0 = public, 1 = private, 2 = domain.</summary>
        int GetCategory();
    }

    [ComImport]
    [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read([MarshalAs(UnmanagedType.LPWStr)] string name, [In, Out, MarshalAs(UnmanagedType.Struct)] ref object? value, IntPtr errorLog);
    }

    [ComImport]
    [Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections
    {
        [DispId(-4)]
        object NewEnum { [return: MarshalAs(UnmanagedType.IUnknown)] get; }

        [PreserveSig]
        int Next(uint count, out INetworkConnection connection, out uint fetched);
    }

    [ComImport]
    [Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection
    {
        INetwork GetNetwork();

        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        bool IsConnected { [return: MarshalAs(UnmanagedType.VariantBool)] get; }

        int GetConnectivity();

        Guid GetConnectionId();

        Guid GetAdapterId();
    }
}
