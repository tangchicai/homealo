using System.Net;
using System.Text;
using System.Text.Json;
using Homealo.Core;

namespace Homealo.Networking;

public sealed record ResolvedPeerEndpoint(WgPeerConfig Peer, IPAddress? EndpointIp, string? Warning);

public static class RouteBypassPlanner
{
    public const uint BypassRouteMetric = 5;

    public static RouteBypassPlan BuildPlan(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        NetworkSettings settings,
        IReadOnlyList<ResolvedPeerEndpoint> resolvedPeers)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(resolvedPeers);

        var desired = new List<DesiredRouteEntry>();
        var warnings = new List<string>();
        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludeOrder = new List<string>();

        void AddExclude(string cidr)
        {
            if (excludeSet.Add(cidr))
                excludeOrder.Add(cidr);
        }

        // Standard private ranges + user WG CIDRs for sing-box route_exclude_address
        foreach (string wgCidr in settings.WireGuardCidrs)
        {
            if (CidrRange.TryParse(wgCidr, out CidrRange parsed))
                AddExclude(parsed.ToString());
        }
        AddExclude("192.168.0.0/16");

        NetworkAdapterInfo? physical = NetworkAdapterClassifier.SelectPrimaryPhysicalAdapter(adapters, settings);
        NetworkAdapterInfo? wgAdapter = NetworkAdapterClassifier.SelectPrimaryWireGuardAdapter(adapters, settings);

        if (physical is null)
            warnings.Add("未找到在线的物理局域网网卡，无法生成外层 WG 旁路路由。");
        else if (physical.DefaultGateway is null)
            warnings.Add($"物理网卡 '{physical.Name}' 缺少默认网关，外层 /32 路由无法确定下一跳。");

        // 1. Underlay /32 host routes for each friend's WG Endpoint -> Physical NIC Default Gateway
        foreach (ResolvedPeerEndpoint item in resolvedPeers)
        {
            WgPeerConfig peer = item.Peer;
            if (!peer.Enabled || !peer.BypassSingBox)
                continue;

            string peerName = string.IsNullOrWhiteSpace(peer.Name) ? peer.WgEndpointHost : peer.Name;
            if (!string.IsNullOrWhiteSpace(item.Warning))
                warnings.Add($"[{peerName}] {item.Warning}");

            if (item.EndpointIp is null)
                continue;

            if (!CidrRange.IsUsableUnderlayEndpoint(item.EndpointIp))
            {
                warnings.Add($"[{peerName}] 跳过非法/FakeIP 目标地址 {item.EndpointIp}。");
                continue;
            }

            string cidr32 = $"{item.EndpointIp}/32";
            AddExclude(cidr32);

            if (physical is not null && physical.DefaultGateway is not null && seenDestinations.Add(cidr32))
            {
                desired.Add(new DesiredRouteEntry(
                    DestinationIp: item.EndpointIp.ToString(),
                    PrefixLength: 32,
                    NextHop: physical.DefaultGateway.ToString(),
                    InterfaceIndex: physical.InterfaceIndex,
                    InterfaceName: physical.Name,
                    Metric: BypassRouteMetric,
                    Purpose: RoutePurpose.WgUnderlayEndpoint,
                    Label: $"{peerName} (WG 外层直出)"));
            }
        }

        // 2. Overlay WG subnet routes -> WireGuard TUN interface (prevents sing-box TUN from swallowing 10.240.0.x)
        if (settings.InjectOverlayWgSubnetRoutes && wgAdapter is not null)
        {
            foreach (string rawCidr in settings.WireGuardCidrs)
            {
                if (!CidrRange.TryParse(rawCidr, out CidrRange range))
                    continue;
                string norm = range.ToString();
                if (!seenDestinations.Add(norm))
                    continue;

                desired.Add(new DesiredRouteEntry(
                    DestinationIp: range.NetworkAddress.ToString(),
                    PrefixLength: range.PrefixLength,
                    NextHop: "0.0.0.0",
                    InterfaceIndex: wgAdapter.InterfaceIndex,
                    InterfaceName: wgAdapter.Name,
                    Metric: BypassRouteMetric,
                    Purpose: RoutePurpose.WgOverlaySubnet,
                    Label: $"WG 内网段 ({norm})"));
            }
        }
        else if (settings.InjectOverlayWgSubnetRoutes && wgAdapter is null && resolvedPeers.Count > 0)
        {
            warnings.Add("未检测到在线的 WireGuard 虚拟网卡（可能尚未启动 WG 隧道），已仅规划物理外层路由。");
        }

        string snippet = BuildSingBoxExcludeSnippet(excludeOrder);
        return new RouteBypassPlan(desired, warnings, excludeOrder, snippet);
    }

    public static string BuildSingBoxExcludeSnippet(IReadOnlyList<string> excludeCidrs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// 放入 sing-box 配置中 type=\"tun\" 的 inbound 内：");
        sb.Append("\"route_exclude_address\": ");
        sb.Append(JsonSerializer.Serialize([.. excludeCidrs], NetworkingJsonContext.Default.ListString));
        return sb.ToString();
    }
}

/// <summary>
/// Parses standard WireGuard .conf [Peer] sections to import friends' Endpoint and AllowedIPs cleanly.
/// </summary>
public static class WgConfigImporter
{
    public static List<WgPeerConfig> ParsePeersFromWireGuardConf(string confText)
    {
        var peers = new List<WgPeerConfig>();
        if (string.IsNullOrWhiteSpace(confText))
            return peers;

        bool inPeer = false;
        string? pendingCommentName = null;
        string? endpoint = null;
        string? allowedIp = null;

        void FlushPeer()
        {
            if (!inPeer)
                return;
            if (!string.IsNullOrWhiteSpace(endpoint) || !string.IsNullOrWhiteSpace(allowedIp))
            {
                (string host, int port) = SplitEndpoint(endpoint ?? string.Empty);
                string tunnelIp = ExtractFirstTunnelIp(allowedIp ?? string.Empty);
                string displayName = !string.IsNullOrWhiteSpace(pendingCommentName)
                    ? pendingCommentName
                    : !string.IsNullOrWhiteSpace(tunnelIp)
                        ? $"WG-{tunnelIp}"
                        : host;

                peers.Add(new WgPeerConfig
                {
                    Name = displayName,
                    WgTunnelIp = tunnelIp,
                    WgEndpointHost = host,
                    WgEndpointPort = port,
                    BypassSingBox = true,
                    Enabled = true
                });
            }
            pendingCommentName = null;
            endpoint = null;
            allowedIp = null;
        }

        using var reader = new StringReader(confText);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('#'))
            {
                string comment = line.TrimStart('#', ' ', '\t').Trim();
                if (comment.Length is > 0 and <= 40)
                    pendingCommentName = comment;
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                FlushPeer();
                inPeer = line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inPeer)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();
            if (key.Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
                endpoint = val;
            else if (key.Equals("AllowedIPs", StringComparison.OrdinalIgnoreCase))
                allowedIp = val;
        }

        FlushPeer();
        return peers;
    }

    private static (string Host, int Port) SplitEndpoint(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (string.Empty, 51820);

        int colon = raw.LastIndexOf(':');
        if (colon > 0 && raw.IndexOf(':') == colon && int.TryParse(raw.AsSpan(colon + 1), out int port) && port is > 0 and <= 65535)
            return (raw.Substring(0, colon).Trim(), port);

        return (raw.Trim(), 51820);
    }

    private static string ExtractFirstTunnelIp(string allowedIps)
    {
        foreach (string part in allowedIps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (CidrRange.TryParse(part, out CidrRange range) && range.PrefixLength >= 24 && range.PrefixLength <= 32)
                return range.NetworkAddress.ToString();
        }
        return string.Empty;
    }
}
