using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Serialization;

namespace Homealo.Networking;

[JsonConverter(typeof(JsonStringEnumConverter<NetworkAdapterKind>))]
public enum NetworkAdapterKind
{
    ProxyTun,
    WireGuardTun,
    PhysicalLan,
    VirtualBridge,
    Loopback,
    Other
}

/// <summary>
/// Platform-agnostic raw interface snapshot for deterministic classification & unit testing.
/// </summary>
public sealed record RawAdapterSnapshot(
    string Id,
    string Name,
    string Description,
    NetworkInterfaceType InterfaceType,
    bool IsUp,
    bool SupportsMulticast,
    int IPv4InterfaceIndex,
    IPAddress IPv4Address,
    IPAddress SubnetMask,
    IPAddress? IPv4Gateway);

public sealed record NetworkAdapterInfo(
    string Id,
    string Name,
    string Description,
    NetworkAdapterKind Kind,
    bool IsRoleOverridden,
    bool IsUp,
    bool SupportsMulticast,
    int InterfaceIndex,
    IPAddress IPv4Address,
    IPAddress SubnetMask,
    IPAddress? DefaultGateway,
    IPAddress? DirectedBroadcastAddress,
    NetworkInterfaceType RawInterfaceType)
{
    public string CidrText => $"{IPv4Address}/{CidrRange.PrefixLengthFromMask(SubnetMask)}";

    public bool IsDefaultBindCandidate =>
        IsUp && Kind is NetworkAdapterKind.WireGuardTun or NetworkAdapterKind.PhysicalLan or NetworkAdapterKind.Loopback;

    public string KindBadge => Kind switch
    {
        NetworkAdapterKind.ProxyTun => "代理 TUN (避开)",
        NetworkAdapterKind.WireGuardTun => "WireGuard 组网",
        NetworkAdapterKind.PhysicalLan => "物理网卡",
        NetworkAdapterKind.VirtualBridge => "虚拟桥接",
        NetworkAdapterKind.Loopback => "本机回环",
        _ => "其他网卡"
    };
}
