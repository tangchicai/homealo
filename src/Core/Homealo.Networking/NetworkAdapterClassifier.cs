using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Homealo.Core;

namespace Homealo.Networking;

public interface INetworkAdapterProvider
{
    IReadOnlyList<NetworkAdapterInfo> GetAdapters(NetworkSettings settings);
}

public static partial class NetworkAdapterClassifier
{
    [GeneratedRegex(@"(?i)(sing[-_ ]?box|sing[-_ ]?tun|tun[-_ ]?sb|mihomo|clash|meta\b|nekobox|flclash|v2ray|xray|shadowrocket|hiddify|surge|loon|quantumult|utun[-_ ]?proxy)", RegexOptions.CultureInvariant)]
    private static partial Regex ProxyTunNameRegex();

    [GeneratedRegex(@"(?i)(wireguard|\bwg\d*\b|amneziawg|wgcf)", RegexOptions.CultureInvariant)]
    private static partial Regex WireGuardNameRegex();

    [GeneratedRegex(@"(?i)(wintun|\btun\d*\b|\butun\d*\b|\btap\b|tunnel)", RegexOptions.CultureInvariant)]
    private static partial Regex GenericTunNameRegex();

    [GeneratedRegex(@"(?i)(vethernet|hyper-v|wsl|vmware|vmnet|virtualbox|vbox|docker|\bveth|\bbr-|virbr|podman|radmin|hamachi|zerotier|npcap|loopback adapter)", RegexOptions.CultureInvariant)]
    private static partial Regex VirtualBridgeNameRegex();

    [GeneratedRegex(@"(?i)^(wlan|swlan|wifi|eth|enp|eno|ens|enx|rmnet|ccmni|usb)\d*$", RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalInterfaceNameRegex();

    public static IReadOnlyList<NetworkAdapterInfo> ClassifyAll(IEnumerable<RawAdapterSnapshot> snapshots, NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(settings);

        List<CidrRange> wgCidrs = ParseCidrs(settings.WireGuardCidrs);
        List<CidrRange> proxyCidrs = ParseCidrs(settings.ProxyTunCidrs);

        var result = new List<NetworkAdapterInfo>();
        foreach (RawAdapterSnapshot raw in snapshots)
        {
            (NetworkAdapterKind kind, bool overridden) = ClassifySingle(raw, settings.AdapterRoleOverrides, wgCidrs, proxyCidrs);
            IPAddress? broadcast = kind == NetworkAdapterKind.PhysicalLan
                ? CidrRange.ComputeDirectedBroadcast(raw.IPv4Address, raw.SubnetMask)
                : null;

            result.Add(new NetworkAdapterInfo(
                Id: raw.Id,
                Name: raw.Name,
                Description: raw.Description,
                Kind: kind,
                IsRoleOverridden: overridden,
                IsUp: raw.IsUp,
                SupportsMulticast: raw.SupportsMulticast,
                InterfaceIndex: raw.IPv4InterfaceIndex,
                IPv4Address: raw.IPv4Address,
                SubnetMask: raw.SubnetMask,
                DefaultGateway: raw.IPv4Gateway,
                DirectedBroadcastAddress: broadcast,
                RawInterfaceType: raw.InterfaceType));
        }

        result.Sort(static (a, b) =>
        {
            int rankCmp = KindSortOrder(a.Kind).CompareTo(KindSortOrder(b.Kind));
            if (rankCmp != 0) return rankCmp;
            int upCmp = b.IsUp.CompareTo(a.IsUp);
            if (upCmp != 0) return upCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return result;
    }

    public static (NetworkAdapterKind Kind, bool Overridden) ClassifySingle(
        RawAdapterSnapshot raw,
        IReadOnlyDictionary<string, string>? overrides,
        IReadOnlyList<CidrRange> wgCidrs,
        IReadOnlyList<CidrRange> proxyCidrs)
    {
        if (raw.InterfaceType == NetworkInterfaceType.Loopback || IPAddress.IsLoopback(raw.IPv4Address))
            return (NetworkAdapterKind.Loopback, false);

        if (TryGetOverride(raw, overrides, out NetworkAdapterKind manualKind))
            return (manualKind, true);

        string combined = $"{raw.Name} {raw.Description}";
        bool isTunnelType = raw.InterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or (NetworkInterfaceType)53;

        // 1. Proxy TUN detection takes highest priority (sing-box / Clash / FakeIP / 172.19.0.x)
        if (ProxyTunNameRegex().IsMatch(combined) || MatchesAny(raw.IPv4Address, proxyCidrs) || CidrRange.IsFakeIp(raw.IPv4Address))
            return (NetworkAdapterKind.ProxyTun, false);

        // 2. WireGuard TUN detection (name or configured WG subnet like 10.240.0.0/16)
        if (WireGuardNameRegex().IsMatch(combined) || MatchesAny(raw.IPv4Address, wgCidrs))
            return (NetworkAdapterKind.WireGuardTun, false);

        // 3. Virtual bridges (WSL / Hyper-V / Docker / VMware)
        if (VirtualBridgeNameRegex().IsMatch(combined))
            return (NetworkAdapterKind.VirtualBridge, false);

        // 4. Generic Wintun/TUN adapter without explicit sing-box/WG match:
        //    If it has a point-to-point /30 or /32 with non-WG RFC1918 and no WG name, check if it looks like a proxy TUN
        if (isTunnelType || GenericTunNameRegex().IsMatch(combined))
        {
            int prefix = CidrRange.PrefixLengthFromMask(raw.SubnetMask);
            if (prefix >= 30 && raw.IPv4Address.ToString().StartsWith("172.", StringComparison.Ordinal))
                return (NetworkAdapterKind.ProxyTun, false);
            return (NetworkAdapterKind.WireGuardTun, false);
        }

        // 5. Real physical Ethernet / Wi-Fi / Android wireless & cellular adapters
        if (raw.InterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211
            or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
            || (raw.InterfaceType == NetworkInterfaceType.Unknown && PhysicalInterfaceNameRegex().IsMatch(raw.Name)))
        {
            if (CidrRange.LinkLocalRange.Contains(raw.IPv4Address))
                return (NetworkAdapterKind.Other, false);
            return (NetworkAdapterKind.PhysicalLan, false);
        }

        return (NetworkAdapterKind.Other, false);
    }

    public static NetworkAdapterInfo? SelectPrimaryPhysicalAdapter(IReadOnlyList<NetworkAdapterInfo> adapters, NetworkSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PreferredPhysicalAdapterId))
        {
            foreach (NetworkAdapterInfo a in adapters)
            {
                if (a.IsUp && a.Kind == NetworkAdapterKind.PhysicalLan &&
                    (string.Equals(a.Id, settings.PreferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a.Name, settings.PreferredPhysicalAdapterId, StringComparison.OrdinalIgnoreCase)))
                    return a;
            }
        }

        NetworkAdapterInfo? bestWithGateway = null;
        NetworkAdapterInfo? bestWithoutGateway = null;
        foreach (NetworkAdapterInfo a in adapters)
        {
            if (!a.IsUp || a.Kind != NetworkAdapterKind.PhysicalLan)
                continue;
            if (a.DefaultGateway is not null)
            {
                bestWithGateway ??= a;
                // Prefer wired Ethernet over Wi-Fi if both have gateways
                if (bestWithGateway.RawInterfaceType == NetworkInterfaceType.Wireless80211 &&
                    a.RawInterfaceType != NetworkInterfaceType.Wireless80211)
                    bestWithGateway = a;
            }
            else
            {
                bestWithoutGateway ??= a;
            }
        }

        return bestWithGateway ?? bestWithoutGateway;
    }

    public static NetworkAdapterInfo? SelectPrimaryWireGuardAdapter(IReadOnlyList<NetworkAdapterInfo> adapters, NetworkSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PreferredWireGuardAdapterId))
        {
            foreach (NetworkAdapterInfo a in adapters)
            {
                if (a.IsUp && a.Kind == NetworkAdapterKind.WireGuardTun &&
                    (string.Equals(a.Id, settings.PreferredWireGuardAdapterId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a.Name, settings.PreferredWireGuardAdapterId, StringComparison.OrdinalIgnoreCase)))
                    return a;
            }
        }

        foreach (NetworkAdapterInfo a in adapters)
        {
            if (a.IsUp && a.Kind == NetworkAdapterKind.WireGuardTun)
                return a;
        }
        return null;
    }

    public static List<NetworkAdapterInfo> ResolveBindTargets(IReadOnlyList<NetworkAdapterInfo> adapters, NetworkSettings settings, bool includeLoopback = true)
    {
        var selected = new List<NetworkAdapterInfo>();
        bool hasManual = settings.SelectedBindIps.Count > 0;
        var manualSet = hasManual
            ? new HashSet<string>(settings.SelectedBindIps, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (NetworkAdapterInfo a in adapters)
        {
            if (!a.IsUp || a.Kind == NetworkAdapterKind.ProxyTun)
                continue;

            if (a.Kind == NetworkAdapterKind.Loopback)
            {
                if (includeLoopback || (manualSet is not null && manualSet.Contains(a.IPv4Address.ToString())))
                    selected.Add(a);
                continue;
            }

            if (manualSet is not null)
            {
                if (manualSet.Contains(a.IPv4Address.ToString()))
                    selected.Add(a);
            }
            else if (a.Kind is NetworkAdapterKind.WireGuardTun or NetworkAdapterKind.PhysicalLan)
            {
                selected.Add(a);
            }
        }

        return selected;
    }

    private static bool TryGetOverride(RawAdapterSnapshot raw, IReadOnlyDictionary<string, string>? overrides, out NetworkAdapterKind kind)
    {
        kind = default;
        if (overrides is null || overrides.Count == 0)
            return false;

        if ((overrides.TryGetValue(raw.Id, out string? rawVal) || overrides.TryGetValue(raw.Name, out rawVal)) &&
            Enum.TryParse(rawVal, ignoreCase: true, out NetworkAdapterKind parsed))
        {
            kind = parsed;
            return true;
        }

        return false;
    }

    private static List<CidrRange> ParseCidrs(IEnumerable<string> rawCidrs)
    {
        var list = new List<CidrRange>();
        foreach (string item in rawCidrs)
        {
            if (CidrRange.TryParse(item, out CidrRange range))
                list.Add(range);
        }
        return list;
    }

    private static bool MatchesAny(IPAddress ip, IReadOnlyList<CidrRange> cidrs)
    {
        for (int i = 0; i < cidrs.Count; i++)
        {
            if (cidrs[i].Contains(ip))
                return true;
        }
        return false;
    }

    private static int KindSortOrder(NetworkAdapterKind kind) => kind switch
    {
        NetworkAdapterKind.WireGuardTun => 0,
        NetworkAdapterKind.PhysicalLan => 1,
        NetworkAdapterKind.ProxyTun => 2,
        NetworkAdapterKind.Loopback => 3,
        NetworkAdapterKind.VirtualBridge => 4,
        _ => 5
    };
}

public sealed class SystemNetworkAdapterProvider : INetworkAdapterProvider
{
    public IReadOnlyList<NetworkAdapterInfo> GetAdapters(NetworkSettings settings)
    {
        var snapshots = new List<RawAdapterSnapshot>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                IPInterfaceProperties props;
                try { props = ni.GetIPProperties(); }
                catch { continue; }

                int ifIndex = 0;
                try
                {
                    IPv4InterfaceProperties? ipv4Props = props.GetIPv4Properties();
                    if (ipv4Props is not null)
                        ifIndex = ipv4Props.Index;
                }
                catch
                {
                    // Some platforms/adapters omit IPv4InterfaceProperties when down
                }

                IPAddress? gateway = null;
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !gw.Address.Equals(IPAddress.Any))
                    {
                        gateway = gw.Address;
                        break;
                    }
                }

                // Android 11+ SELinux blocks /sys/class/net operstate reads so active interfaces report Unknown.
                bool isUp = ni.OperationalStatus == OperationalStatus.Up
                    || (!OperatingSystem.IsWindows() && ni.OperationalStatus == OperationalStatus.Unknown);
                foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    bool addrUp = isUp && !(ni.OperationalStatus == OperationalStatus.Unknown && CidrRange.LinkLocalRange.Contains(uni.Address));
                    IPAddress mask = uni.IPv4Mask ?? IPAddress.Parse("255.255.255.255");
                    snapshots.Add(new RawAdapterSnapshot(
                        Id: ni.Id,
                        Name: ni.Name,
                        Description: ni.Description,
                        InterfaceType: ni.NetworkInterfaceType,
                        IsUp: addrUp,
                        SupportsMulticast: ni.SupportsMulticast,
                        IPv4InterfaceIndex: ifIndex,
                        IPv4Address: uni.Address,
                        SubnetMask: mask,
                        IPv4Gateway: gateway));
                }
            }
        }
        catch
        {
            // Swallow enumeration platform errors and return whatever was collected
        }

        return NetworkAdapterClassifier.ClassifyAll(snapshots, settings);
    }
}
