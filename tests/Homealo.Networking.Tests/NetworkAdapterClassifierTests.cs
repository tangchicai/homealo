using System.Net;
using System.Net.NetworkInformation;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.Networking.Tests;

public sealed class NetworkAdapterClassifierTests
{
    private static RawAdapterSnapshot[] MakeTypicalDualTunHost() =>
    [
        new("id-singbox", "sing-tun", "Wintun Userspace Tunnel (sing-box)", NetworkInterfaceType.Unknown, true, false, 21, IPAddress.Parse("172.19.0.1"), IPAddress.Parse("255.255.255.252"), null),
        new("id-wg", "wg-home", "WireGuard Tunnel", NetworkInterfaceType.Unknown, true, false, 18, IPAddress.Parse("10.240.0.2"), IPAddress.Parse("255.255.255.0"), null),
        new("id-eth", "Ethernet0", "Intel(R) 82574L Gigabit Network Connection", NetworkInterfaceType.Ethernet, true, true, 5, IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0"), IPAddress.Parse("192.168.1.1")),
        new("id-wsl", "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, true, true, 12, IPAddress.Parse("172.28.144.1"), IPAddress.Parse("255.255.240.0"), null),
        new("id-lo", "Loopback Pseudo-Interface 1", "Software Loopback Interface 1", NetworkInterfaceType.Loopback, true, false, 1, IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), null)
    ];

    [Test]
    public async Task ClassifiesSingBoxProxyTunWireGuardPhysicalLanAndVirtualBridgeAccurately()
    {
        var settings = new NetworkSettings();
        IReadOnlyList<NetworkAdapterInfo> adapters = NetworkAdapterClassifier.ClassifyAll(MakeTypicalDualTunHost(), settings);

        NetworkAdapterInfo singbox = adapters.Single(static a => a.Id == "id-singbox");
        NetworkAdapterInfo wg = adapters.Single(static a => a.Id == "id-wg");
        NetworkAdapterInfo eth = adapters.Single(static a => a.Id == "id-eth");
        NetworkAdapterInfo wsl = adapters.Single(static a => a.Id == "id-wsl");
        NetworkAdapterInfo lo = adapters.Single(static a => a.Id == "id-lo");

        await Assert.That(singbox.Kind).IsEqualTo(NetworkAdapterKind.ProxyTun);
        await Assert.That(singbox.IsDefaultBindCandidate).IsFalse();

        await Assert.That(wg.Kind).IsEqualTo(NetworkAdapterKind.WireGuardTun);
        await Assert.That(wg.IsDefaultBindCandidate).IsTrue();

        await Assert.That(eth.Kind).IsEqualTo(NetworkAdapterKind.PhysicalLan);
        await Assert.That(eth.DirectedBroadcastAddress).IsEqualTo(IPAddress.Parse("192.168.1.255"));

        await Assert.That(wsl.Kind).IsEqualTo(NetworkAdapterKind.VirtualBridge);
        await Assert.That(lo.Kind).IsEqualTo(NetworkAdapterKind.Loopback);
    }

    [Test]
    public async Task ManualRoleOverrideWinsAndBindTargetsAlwaysExcludeProxyTun()
    {
        var settings = new NetworkSettings
        {
            AdapterRoleOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["id-custom-tun"] = nameof(NetworkAdapterKind.ProxyTun)
            },
            // Even if ProxyTun IP is mistakenly in SelectedBindIps, ResolveBindTargets must exclude it
            SelectedBindIps = ["172.19.0.1", "10.240.0.2", "192.168.1.10"]
        };

        RawAdapterSnapshot[] snapshots =
        [
            .. MakeTypicalDualTunHost(),
            new("id-custom-tun", "my-mystery-tun", "Generic Wintun", NetworkInterfaceType.Tunnel, true, false, 30, IPAddress.Parse("10.99.0.1"), IPAddress.Parse("255.255.255.0"), null)
        ];

        IReadOnlyList<NetworkAdapterInfo> adapters = NetworkAdapterClassifier.ClassifyAll(snapshots, settings);
        NetworkAdapterInfo custom = adapters.Single(static a => a.Id == "id-custom-tun");
        await Assert.That(custom.Kind).IsEqualTo(NetworkAdapterKind.ProxyTun);
        await Assert.That(custom.IsRoleOverridden).IsTrue();

        List<NetworkAdapterInfo> targets = NetworkAdapterClassifier.ResolveBindTargets(adapters, settings, includeLoopback: true);
        await Assert.That(targets.Any(static t => t.Kind == NetworkAdapterKind.ProxyTun)).IsFalse();
        await Assert.That(targets.Any(static t => t.IPv4Address.Equals(IPAddress.Parse("10.240.0.2")))).IsTrue();
        await Assert.That(targets.Any(static t => t.IPv4Address.Equals(IPAddress.Parse("192.168.1.10")))).IsTrue();
        await Assert.That(targets.Any(static t => t.IPv4Address.Equals(IPAddress.Loopback))).IsTrue();
    }

    [Test]
    public async Task ClassifiesAndroidWlanWithUnknownInterfaceTypeAsPhysicalLan()
    {
        var settings = new NetworkSettings();
        RawAdapterSnapshot[] snapshots =
        [
            new("wlan0", "wlan0", "wlan0", NetworkInterfaceType.Unknown, true, true, 12, IPAddress.Parse("192.168.10.55"), IPAddress.Parse("255.255.255.0"), null),
            new("lo", "lo", "lo", NetworkInterfaceType.Loopback, true, false, 1, IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), null)
        ];

        IReadOnlyList<NetworkAdapterInfo> adapters = NetworkAdapterClassifier.ClassifyAll(snapshots, settings);
        NetworkAdapterInfo wlan = adapters.Single(static a => a.Name == "wlan0");

        await Assert.That(wlan.Kind).IsEqualTo(NetworkAdapterKind.PhysicalLan);
        List<NetworkAdapterInfo> targets = NetworkAdapterClassifier.ResolveBindTargets(adapters, settings, includeLoopback: true);
        await Assert.That(targets.Any(static t => t.IPv4Address.Equals(IPAddress.Parse("192.168.10.55")))).IsTrue();
    }
}
