using System.Net;
using System.Net.NetworkInformation;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.Networking.Tests;

public sealed class RouteBypassPlannerTests
{
    private sealed class StubRouteInspector(Func<IPAddress, BestRouteLookup> resolver) : IRouteInspector
    {
        public bool SupportsRouteDiagnostics => true;
        public BestRouteLookup QueryBestRoute(IPAddress destination, IReadOnlyList<NetworkAdapterInfo> knownAdapters) => resolver(destination);
    }

    private static IReadOnlyList<NetworkAdapterInfo> MakeAdapters()
    {
        var settings = new NetworkSettings();
        return NetworkAdapterClassifier.ClassifyAll(
        [
            new("id-singbox", "sing-tun", "sing-box TUN", NetworkInterfaceType.Unknown, true, false, 21, IPAddress.Parse("172.19.0.1"), IPAddress.Parse("255.255.255.252"), null),
            new("id-wg", "wg0", "WireGuard Tunnel", NetworkInterfaceType.Unknown, true, false, 18, IPAddress.Parse("10.240.0.2"), IPAddress.Parse("255.255.255.0"), null),
            new("id-eth", "Ethernet0", "Intel Gigabit", NetworkInterfaceType.Ethernet, true, true, 5, IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0"), IPAddress.Parse("192.168.1.1"))
        ], settings);
    }

    [Test]
    public async Task BuildsUnderlayHostRoutesAndOverlaySubnetRoutesWhileRejectingFakeIp()
    {
        IReadOnlyList<NetworkAdapterInfo> adapters = MakeAdapters();
        var settings = new NetworkSettings
        {
            WireGuardCidrs = ["10.240.0.0/24"],
            InjectOverlayWgSubnetRoutes = true
        };

        var friendA = new WgPeerConfig { Name = "朋友A", WgTunnelIp = "10.240.0.3", WgEndpointHost = "203.0.113.45", BypassSingBox = true, Enabled = true };
        var friendFake = new WgPeerConfig { Name = "假IP测试", WgTunnelIp = "10.240.0.4", WgEndpointHost = "friend.ddns.example", BypassSingBox = true, Enabled = true };

        ResolvedPeerEndpoint[] resolved =
        [
            new(friendA, IPAddress.Parse("203.0.113.45"), null),
            new(friendFake, IPAddress.Parse("198.18.0.99"), null)
        ];

        RouteBypassPlan plan = RouteBypassPlanner.BuildPlan(adapters, settings, resolved);

        DesiredRouteEntry? underlay = plan.DesiredRoutes.FirstOrDefault(static r => r.Purpose == RoutePurpose.WgUnderlayEndpoint);
        DesiredRouteEntry? overlay = plan.DesiredRoutes.FirstOrDefault(static r => r.Purpose == RoutePurpose.WgOverlaySubnet);

        await Assert.That(underlay).IsNotNull();
        await Assert.That(underlay!.DestinationCidr).IsEqualTo("203.0.113.45/32");
        await Assert.That(underlay.NextHop).IsEqualTo("192.168.1.1");
        await Assert.That(underlay.InterfaceIndex).IsEqualTo(5);
        await Assert.That(underlay.Metric).IsEqualTo(RouteBypassPlanner.BypassRouteMetric);

        await Assert.That(overlay).IsNotNull();
        await Assert.That(overlay!.DestinationCidr).IsEqualTo("10.240.0.0/24");
        await Assert.That(overlay.InterfaceIndex).IsEqualTo(18);

        // FakeIP must be rejected with warning and never added to desired routes or sing-box excludes
        await Assert.That(plan.DesiredRoutes.Any(static r => r.DestinationIp.StartsWith("198.18.", StringComparison.Ordinal))).IsFalse();
        await Assert.That(plan.Warnings.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(plan.SingBoxExcludeAddresses).Contains("203.0.113.45/32");
        await Assert.That(plan.SingBoxExcludeAddresses).Contains("10.240.0.0/24");
        await Assert.That(plan.SingBoxConfigSnippet).Contains("route_exclude_address");
    }

    [Test]
    public async Task RouteDiagnosticsDetectsSingBoxHijackVsHealthyBypass()
    {
        IReadOnlyList<NetworkAdapterInfo> adapters = MakeAdapters();

        var hijackedInspector = new StubRouteInspector(static _ => new BestRouteLookup(true, 21, "sing-tun", IPAddress.Any, null));
        RouteDiagnosisResult bad = RouteDiagnosticsEvaluator.EvaluateTarget(
            "朋友A WG 外层", IPAddress.Parse("203.0.113.45"), RoutePurpose.WgUnderlayEndpoint, adapters, hijackedInspector);
        await Assert.That(bad.Status).IsEqualTo(RouteDiagnosisStatus.HijackedByProxyTun);

        var healthyInspector = new StubRouteInspector(static _ => new BestRouteLookup(true, 5, "Ethernet0", IPAddress.Parse("192.168.1.1"), null));
        RouteDiagnosisResult good = RouteDiagnosticsEvaluator.EvaluateTarget(
            "朋友A WG 外层", IPAddress.Parse("203.0.113.45"), RoutePurpose.WgUnderlayEndpoint, adapters, healthyInspector);
        await Assert.That(good.Status).IsEqualTo(RouteDiagnosisStatus.Healthy);
    }

    [Test]
    public async Task ParsesWireGuardConfPeerSectionsCleanly()
    {
        const string conf = """
            [Interface]
            PrivateKey = dummy
            Address = 10.240.0.2/24

            # 朋友A 家里宽带
            [Peer]
            PublicKey = pubA
            AllowedIPs = 10.240.0.3/32, 192.168.50.0/24
            Endpoint = friend-a.ddns.net:51820

            [Peer]
            PublicKey = pubB
            AllowedIPs = 10.240.0.4/32
            Endpoint = 198.51.100.22:51821
            """;

        List<WgPeerConfig> peers = WgConfigImporter.ParsePeersFromWireGuardConf(conf);
        await Assert.That(peers.Count).IsEqualTo(2);
        await Assert.That(peers[0].Name).IsEqualTo("朋友A 家里宽带");
        await Assert.That(peers[0].WgTunnelIp).IsEqualTo("10.240.0.3");
        await Assert.That(peers[0].WgEndpointHost).IsEqualTo("friend-a.ddns.net");
        await Assert.That(peers[0].WgEndpointPort).IsEqualTo(51820);

        await Assert.That(peers[1].Name).IsEqualTo("WG-10.240.0.4");
        await Assert.That(peers[1].WgEndpointHost).IsEqualTo("198.51.100.22");
        await Assert.That(peers[1].WgEndpointPort).IsEqualTo(51821);
    }
}
