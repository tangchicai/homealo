using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Homealo.Core;
using Homealo.Networking;
using Microsoft.Data.Sqlite;

namespace Homealo.Networking.Tests;

public sealed class NetworkingAndCoreIntegrationTests
{
    [Test]
    public async Task CidrRangeAndFakeIpDetectionAreAccurate()
    {
        await Assert.That(CidrRange.IsFakeIp(IPAddress.Parse("198.18.0.1"))).IsTrue();
        await Assert.That(CidrRange.IsFakeIp(IPAddress.Parse("198.19.255.254"))).IsTrue();
        await Assert.That(CidrRange.IsFakeIp(IPAddress.Parse("198.20.0.1"))).IsFalse();
        await Assert.That(CidrRange.IsUsableUnderlayEndpoint(IPAddress.Parse("198.18.0.10"))).IsFalse();
        await Assert.That(CidrRange.IsUsableUnderlayEndpoint(IPAddress.Parse("127.0.0.1"))).IsFalse();
        await Assert.That(CidrRange.IsUsableUnderlayEndpoint(IPAddress.Parse("203.0.113.10"))).IsTrue();

        CidrRange wg = CidrRange.Parse("10.240.0.0/16");
        await Assert.That(wg.Contains(IPAddress.Parse("10.240.5.9"))).IsTrue();
        await Assert.That(wg.Contains(IPAddress.Parse("10.241.0.1"))).IsFalse();
        await Assert.That(CidrRange.ComputeDirectedBroadcast(IPAddress.Parse("192.168.1.42"), IPAddress.Parse("255.255.255.0")))
            .IsEqualTo(IPAddress.Parse("192.168.1.255"));
    }

    [Test]
    public async Task DnsAQueryAndCompressedResponseParsingWorkAccurately()
    {
        const ushort txId = 0xBEEF;
        byte[] query = FakeIpSafeDnsResolver.BuildDnsAQuery("friend.example.com", txId);
        await Assert.That(BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan().Slice(0, 2))).IsEqualTo(txId);
        await Assert.That(BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan().Slice(4, 2))).IsEqualTo((ushort)1);

        // Construct valid RFC 1035 response copying question section + 1 compressed-pointer A record (203.0.113.77)
        byte[] response = new byte[query.Length + 16];
        query.CopyTo(response, 0);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan().Slice(2, 2), 0x8180); // QR=1, RD=1, RA=1, NOERROR
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan().Slice(6, 2), 1);      // ANCOUNT = 1

        int ans = query.Length;
        response[ans] = 0xC0;
        response[ans + 1] = 0x0C; // Pointer to offset 12 (QNAME)
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan().Slice(ans + 2, 2), 1);  // TYPE A
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan().Slice(ans + 4, 2), 1);  // CLASS IN
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan().Slice(ans + 6, 4), 60); // TTL
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan().Slice(ans + 10, 2), 4); // RDLENGTH
        response[ans + 12] = 203;
        response[ans + 13] = 0;
        response[ans + 14] = 113;
        response[ans + 15] = 77;

        bool ok = FakeIpSafeDnsResolver.TryParseDnsAResponse(response, txId, out List<IPAddress> ips);
        await Assert.That(ok).IsTrue();
        await Assert.That(ips.Count).IsEqualTo(1);
        await Assert.That(ips[0]).IsEqualTo(IPAddress.Parse("203.0.113.77"));

        // Mismatched TxId must fail
        await Assert.That(FakeIpSafeDnsResolver.TryParseDnsAResponse(response, 0x1234, out _)).IsFalse();
    }

    [Test]
    public async Task WindowsIpHelperStructSizesAndNonAdminGetBestRoute2WorkOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await Assert.That(Marshal.SizeOf<WindowsIpHelperInterop.SockAddrInet>()).IsEqualTo(28);
        await Assert.That(Marshal.SizeOf<WindowsIpHelperInterop.IpAddressPrefix>()).IsEqualTo(32);
        await Assert.That(Marshal.SizeOf<WindowsIpHelperInterop.MibIpForwardRow2>()).IsEqualTo(104);

        var provider = new SystemNetworkAdapterProvider();
        IReadOnlyList<NetworkAdapterInfo> adapters = provider.GetAdapters(new NetworkSettings());
        var svc = new WindowsRouteService();

        BestRouteLookup loLookup = svc.QueryBestRoute(IPAddress.Loopback, adapters);
        await Assert.That(loLookup.Success).IsTrue();
        await Assert.That(loLookup.InterfaceIndex).IsGreaterThan(0);
    }

    [Test]
    public async Task MultiInterfaceUdpHostExcludesProxyTunAndSupportsSameSocketReply()
    {
        var loAdapter = new NetworkAdapterInfo(
            "lo", "Loopback", "Loopback", NetworkAdapterKind.Loopback,
            false, true, false, 1, IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), null, null, NetworkInterfaceType.Loopback);
        var proxyAdapter = new NetworkAdapterInfo(
            "sb", "sing-tun", "sing-box", NetworkAdapterKind.ProxyTun,
            false, true, false, 99, IPAddress.Parse("172.19.0.1"), IPAddress.Parse("255.255.255.252"), null, null, NetworkInterfaceType.Unknown);

        await using var host = new MultiInterfaceUdpHost();
        var receivedTcs = new TaskCompletionSource<UdpDatagramReceived>(TaskCreationOptions.RunContinuationsAsynchronously);

        int count = host.Start([loAdapter, proxyAdapter], [0], d => receivedTcs.TrySetResult(d));
        await Assert.That(count).IsEqualTo(1);
        await Assert.That(host.ActiveEndpoints.Count).IsEqualTo(1);
        await Assert.That(host.ActiveEndpoints[0].LocalAddress).IsEqualTo(IPAddress.Loopback);

        int port = host.ActiveEndpoints[0].Port;
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync("PING"u8.ToArray(), "127.0.0.1", port);

        UdpDatagramReceived recv = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(recv.Payload.Span.SequenceEqual("PING"u8)).IsTrue();

        bool sentReply = await host.SendFromAsync(recv.LocalEndpoint.LocalAddress, recv.LocalEndpoint.Port, recv.RemoteEndPoint, "PONG"u8.ToArray());
        await Assert.That(sentReply).IsTrue();

        UdpReceiveResult reply = await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(reply.Buffer.AsSpan().SequenceEqual("PONG"u8)).IsTrue();
    }

    [Test]
    public async Task SettingsStoreAndSqliteWalDatabasePersistCleanly()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-core-test-").FullName;
        try
        {
            string settingsPath = Path.Combine(tmpDir, "settings.json");
            var store = new SettingsStore(settingsPath);
            HomealoSettings s = store.Current;
            s.Video.EnableFfmpegThumbnailExtraction = true;
            s.Network.HostPort = 7099;
            s.Network.WgPeers.Add(new WgPeerConfig { Name = "好友1", WgTunnelIp = "10.240.0.3", WgEndpointHost = "203.0.113.8" });
            store.Save(s);

            var reloaded = new SettingsStore(settingsPath);
            await Assert.That(reloaded.Current.Video.EnableFfmpegThumbnailExtraction).IsTrue();
            await Assert.That(reloaded.Current.Network.HostPort).IsEqualTo(7099);
            await Assert.That(reloaded.Current.Network.WgPeers.Count).IsEqualTo(1);

            string dbPath = Path.Combine(tmpDir, "homealo.db");
            var db = new HomealoDatabase(dbPath);
            db.EnsureBaseSchema();
            using (SqliteConnection conn = db.OpenConnection())
            using (SqliteCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode;";
                string? mode = Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                await Assert.That(mode).IsEqualTo("wal");
            }
            db.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
