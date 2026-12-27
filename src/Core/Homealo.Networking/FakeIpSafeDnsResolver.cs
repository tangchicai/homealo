using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Homealo.Networking;

public sealed record EndpointResolutionResult(
    bool Success,
    IPAddress? ResolvedIp,
    bool UsedDirectDns,
    bool RejectedFakeIp,
    string? Warning);

/// <summary>
/// Resolves friend WireGuard endpoint hostnames while strictly rejecting sing-box FakeIP (198.18.0.0/15).
/// Supports direct RFC 1035 UDP DNS A-record queries bound to the physical NIC so DDNS lookups bypass TUN DNS hijack.
/// </summary>
public static class FakeIpSafeDnsResolver
{
    public static async Task<EndpointResolutionResult> ResolveUnderlayEndpointAsync(
        string? rawHost,
        NetworkAdapterInfo? physicalAdapter,
        IReadOnlyList<string> directDnsServers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
            return new EndpointResolutionResult(false, null, false, false, "未配置好友 WG Endpoint 地址");

        string cleaned = StripPortIfPresent(rawHost.Trim());
        if (IPAddress.TryParse(cleaned, out IPAddress? literalIp))
        {
            if (literalIp.IsIPv4MappedToIPv6)
                literalIp = literalIp.MapToIPv4();
            if (CidrRange.IsFakeIp(literalIp))
                return new EndpointResolutionResult(false, null, false, true, $"拒绝 FakeIP 地址: {literalIp}（不能作为物理旁路目标）");
            if (!CidrRange.IsUsableUnderlayEndpoint(literalIp))
                return new EndpointResolutionResult(false, null, false, false, $"不支持的外层 Endpoint IP: {literalIp}");
            return new EndpointResolutionResult(true, literalIp, false, false, null);
        }

        // 1. Try direct UDP DNS bound to the physical NIC to bypass sing-box FakeIP DNS
        if (physicalAdapter is not null)
        {
            var servers = new List<IPAddress>();
            if (physicalAdapter.DefaultGateway is not null)
                servers.Add(physicalAdapter.DefaultGateway);
            foreach (string s in directDnsServers)
            {
                if (IPAddress.TryParse(s.Trim(), out IPAddress? dnsIp) && dnsIp.AddressFamily == AddressFamily.InterNetwork)
                    servers.Add(dnsIp);
            }

            foreach (IPAddress dnsServer in servers)
            {
                try
                {
                    IPAddress? resolved = await QueryDirectDnsAAsync(cleaned, dnsServer, physicalAdapter, cancellationToken);
                    if (resolved is not null && CidrRange.IsUsableUnderlayEndpoint(resolved))
                        return new EndpointResolutionResult(true, resolved, true, false, null);
                }
                catch
                {
                    // Try next direct DNS server
                }
            }
        }

        // 2. Fallback to system DNS, strictly rejecting 198.18.0.0/15 FakeIP
        try
        {
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(cleaned, AddressFamily.InterNetwork, cancellationToken);
            bool sawFakeIp = false;
            foreach (IPAddress ip in addrs)
            {
                if (CidrRange.IsFakeIp(ip))
                {
                    sawFakeIp = true;
                    continue;
                }
                if (CidrRange.IsUsableUnderlayEndpoint(ip))
                    return new EndpointResolutionResult(true, ip, false, sawFakeIp, sawFakeIp ? "系统 DNS 返回了 FakeIP，已过滤并选用真实 IP" : null);
            }

            if (sawFakeIp)
                return new EndpointResolutionResult(false, null, false, true, $"域名 '{cleaned}' 仅解析出 FakeIP (198.18.x.x)，请在 sing-box 中放行该域名或直接填写朋友真实公网 IP");
        }
        catch (Exception ex)
        {
            return new EndpointResolutionResult(false, null, false, false, $"DNS 解析 '{cleaned}' 失败: {ex.Message}");
        }

        return new EndpointResolutionResult(false, null, false, false, $"域名 '{cleaned}' 未返回可用 IPv4 地址");
    }

    public static string StripPortIfPresent(string hostOrEndpoint)
    {
        if (string.IsNullOrWhiteSpace(hostOrEndpoint))
            return string.Empty;

        string trimmed = hostOrEndpoint.Trim();
        int lastColon = trimmed.LastIndexOf(':');
        if (lastColon > 0 && trimmed.IndexOf(':') == lastColon && int.TryParse(trimmed.AsSpan(lastColon + 1), out _))
            return trimmed.Substring(0, lastColon);

        return trimmed;
    }

    public static byte[] BuildDnsAQuery(string hostName, ushort transactionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);

        string[] labels = hostName.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        int qnameLen = 1;
        foreach (string label in labels)
            qnameLen += 1 + Encoding.ASCII.GetByteCount(label);

        byte[] packet = new byte[12 + qnameLen + 4];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan().Slice(0, 2), transactionId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan().Slice(2, 2), 0x0100); // Standard query, RD=1
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan().Slice(4, 2), 1);      // QDCOUNT = 1

        int pos = 12;
        foreach (string label in labels)
        {
            byte[] labelBytes = Encoding.ASCII.GetBytes(label);
            if (labelBytes.Length > 63)
                throw new ArgumentException("DNS label exceeds 63 bytes.", nameof(hostName));
            packet[pos++] = (byte)labelBytes.Length;
            labelBytes.CopyTo(packet, pos);
            pos += labelBytes.Length;
        }
        packet[pos++] = 0; // Root terminator

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan().Slice(pos, 2), 1);     // QTYPE = A
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan().Slice(pos + 2, 2), 1); // QCLASS = IN
        return packet;
    }

    public static bool TryParseDnsAResponse(ReadOnlySpan<byte> response, ushort expectedTxId, out List<IPAddress> addresses)
    {
        addresses = [];
        if (response.Length < 12)
            return false;

        ushort txId = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(0, 2));
        if (txId != expectedTxId)
            return false;

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(2, 2));
        bool isResponse = (flags & 0x8000) != 0;
        int rcode = flags & 0x000F;
        if (!isResponse || rcode != 0)
            return false;

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(4, 2));
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(6, 2));

        int pos = 12;
        for (int q = 0; q < qdCount; q++)
        {
            if (!TrySkipDnsName(response, ref pos) || pos + 4 > response.Length)
                return false;
            pos += 4; // QTYPE + QCLASS
        }

        for (int a = 0; a < anCount; a++)
        {
            if (!TrySkipDnsName(response, ref pos) || pos + 10 > response.Length)
                return false;

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos, 2));
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos + 2, 2));
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos + 8, 2));
            pos += 10;

            if (pos + rdLength > response.Length)
                return false;

            if (type == 1 && cls == 1 && rdLength == 4)
                addresses.Add(new IPAddress(response.Slice(pos, 4)));

            pos += rdLength;
        }

        return addresses.Count > 0;
    }

    private static bool TrySkipDnsName(ReadOnlySpan<byte> packet, ref int pos)
    {
        int jumps = 0;
        while (pos < packet.Length)
        {
            byte len = packet[pos];
            if (len == 0)
            {
                pos++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 2 > packet.Length)
                    return false;
                pos += 2;
                return true;
            }
            pos += 1 + len;
            if (++jumps > 128 || pos > packet.Length)
                return false;
        }
        return false;
    }

    private static async Task<IPAddress?> QueryDirectDnsAAsync(
        string hostName,
        IPAddress dnsServer,
        NetworkAdapterInfo physicalAdapter,
        CancellationToken cancellationToken)
    {
        ushort txId = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        byte[] query = BuildDnsAQuery(hostName, txId);

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        SocketInterfaceBinding.BindToAdapter(socket, physicalAdapter.IPv4Address, 0, physicalAdapter.InterfaceIndex, physicalAdapter.Name);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));

        await socket.SendToAsync(query, SocketFlags.None, new IPEndPoint(dnsServer, 53), timeoutCts.Token);

        byte[] recvBuf = new byte[512];
        SocketReceiveFromResult res = await socket.ReceiveFromAsync(recvBuf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeoutCts.Token);
        if (TryParseDnsAResponse(recvBuf.AsSpan().Slice(0, res.ReceivedBytes), txId, out List<IPAddress> ips))
        {
            foreach (IPAddress ip in ips)
            {
                if (CidrRange.IsUsableUnderlayEndpoint(ip))
                    return ip;
            }
        }
        return null;
    }
}
