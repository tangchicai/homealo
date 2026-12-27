using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Homealo.Networking;

[SupportedOSPlatform("windows")]
internal static partial class WindowsIpHelperInterop
{
    public const ushort AfInet = 2;
    public const uint NoError = 0;
    public const uint ErrorAccessDenied = 5;
    public const uint ErrorNotFound = 1168;
    public const uint ErrorObjectAlreadyExists = 5010;
    public const int MibIpProtoNetMgmt = 3;

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct SockAddrInet
    {
        [FieldOffset(0)]
        public ushort Family;

        [FieldOffset(2)]
        public ushort Port;

        [FieldOffset(4)]
        public uint IPv4AddressNetworkOrder;

        public static SockAddrInet FromIPv4(IPAddress address) => new()
        {
            Family = AfInet,
            Port = 0,
            IPv4AddressNetworkOrder = CidrRange.ToNetworkOrderUInt32(address)
        };

        public readonly IPAddress? ToIPv4() =>
            Family == AfInet ? CidrRange.FromNetworkOrderUInt32(IPv4AddressNetworkOrder) : null;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    public struct IpAddressPrefix
    {
        [FieldOffset(0)]
        public SockAddrInet Prefix;

        [FieldOffset(28)]
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    public struct MibIpForwardRow2
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(8)] public uint InterfaceIndex;
        [FieldOffset(12)] public IpAddressPrefix DestinationPrefix;
        [FieldOffset(44)] public SockAddrInet NextHop;
        [FieldOffset(72)] public byte SitePrefixLength;
        [FieldOffset(76)] public uint ValidLifetime;
        [FieldOffset(80)] public uint PreferredLifetime;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public int Protocol;
        [FieldOffset(92)] public byte Loopback;
        [FieldOffset(93)] public byte AutoconfigureAddress;
        [FieldOffset(94)] public byte Publish;
        [FieldOffset(95)] public byte Immortal;
        [FieldOffset(96)] public uint Age;
        [FieldOffset(100)] public int Origin;
    }

    [LibraryImport("iphlpapi.dll")]
    public static partial uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid);

    [LibraryImport("iphlpapi.dll")]
    public static partial void InitializeIpForwardEntry(out MibIpForwardRow2 row);

    [LibraryImport("iphlpapi.dll")]
    public static partial uint GetBestRoute2(
        nint interfaceLuid,
        uint interfaceIndex,
        nint sourceAddress,
        in SockAddrInet destinationAddress,
        uint addressSortOptions,
        out MibIpForwardRow2 bestRoute,
        out SockAddrInet bestSourceAddress);

    [LibraryImport("iphlpapi.dll")]
    public static partial uint CreateIpForwardEntry2(in MibIpForwardRow2 row);

    [LibraryImport("iphlpapi.dll")]
    public static partial uint SetIpForwardEntry2(in MibIpForwardRow2 row);

    [LibraryImport("iphlpapi.dll")]
    public static partial uint DeleteIpForwardEntry2(in MibIpForwardRow2 row);

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static MibIpForwardRow2 BuildForwardRow(DesiredRouteEntry entry)
    {
        InitializeIpForwardEntry(out MibIpForwardRow2 row);
        row.InterfaceIndex = (uint)entry.InterfaceIndex;
        if (ConvertInterfaceIndexToLuid((uint)entry.InterfaceIndex, out ulong luid) == NoError)
            row.InterfaceLuid = luid;

        row.DestinationPrefix = new IpAddressPrefix
        {
            Prefix = SockAddrInet.FromIPv4(IPAddress.Parse(entry.DestinationIp)),
            PrefixLength = (byte)entry.PrefixLength
        };
        row.NextHop = SockAddrInet.FromIPv4(IPAddress.Parse(entry.NextHop));
        row.Metric = entry.Metric;
        row.Protocol = MibIpProtoNetMgmt;
        return row;
    }
}
