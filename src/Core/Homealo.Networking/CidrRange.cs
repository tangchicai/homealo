using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Homealo.Networking;

/// <summary>
/// Immutable IPv4 CIDR block supporting fast containment checks, directed broadcast computation, and FakeIP detection.
/// </summary>
public readonly record struct CidrRange
{
    public static readonly CidrRange FakeIpRange = Parse("198.18.0.0/15");
    public static readonly CidrRange Rfc1918ClassA = Parse("10.0.0.0/8");
    public static readonly CidrRange Rfc1918ClassB = Parse("172.16.0.0/12");
    public static readonly CidrRange Rfc1918ClassC = Parse("192.168.0.0/16");
    public static readonly CidrRange CgnatRange = Parse("100.64.0.0/10");
    public static readonly CidrRange LinkLocalRange = Parse("169.254.0.0/16");
    public static readonly CidrRange LoopbackRange = Parse("127.0.0.0/8");

    public uint NetworkHostOrder { get; }
    public uint MaskHostOrder { get; }
    public int PrefixLength { get; }

    public CidrRange(IPAddress address, int prefixLength)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Only IPv4 addresses are supported.", nameof(address));
        if (prefixLength is < 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "Prefix length must be in [0, 32].");

        PrefixLength = prefixLength;
        MaskHostOrder = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        NetworkHostOrder = ToHostOrderUInt32(address) & MaskHostOrder;
    }

    public IPAddress NetworkAddress => FromHostOrderUInt32(NetworkHostOrder);
    public IPAddress SubnetMask => FromHostOrderUInt32(MaskHostOrder);

    public bool Contains(IPAddress? address)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        return (ToHostOrderUInt32(address) & MaskHostOrder) == NetworkHostOrder;
    }

    public override string ToString() => $"{NetworkAddress}/{PrefixLength}";

    public static CidrRange Parse(string text)
    {
        if (!TryParse(text, out CidrRange range))
            throw new FormatException($"Invalid IPv4 CIDR: '{text}'");
        return range;
    }

    public static bool TryParse(string? text, out CidrRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        int slash = span.IndexOf('/');
        if (slash < 0)
        {
            if (!IPAddress.TryParse(span, out IPAddress? singleIp) || singleIp.AddressFamily != AddressFamily.InterNetwork)
                return false;
            range = new CidrRange(singleIp, 32);
            return true;
        }

        if (!IPAddress.TryParse(span.Slice(0, slash), out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        if (!int.TryParse(span.Slice(slash + 1), out int prefix) || prefix is < 0 or > 32)
            return false;

        range = new CidrRange(ip, prefix);
        return true;
    }

    public static bool IsFakeIp(IPAddress? address) => FakeIpRange.Contains(address);

    public static bool IsPrivateOrCgnat(IPAddress? address) =>
        Rfc1918ClassA.Contains(address) ||
        Rfc1918ClassB.Contains(address) ||
        Rfc1918ClassC.Contains(address) ||
        CgnatRange.Contains(address);

    public static bool IsUsableUnderlayEndpoint(IPAddress? address)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
            return false;
        if (LoopbackRange.Contains(address) || LinkLocalRange.Contains(address) || FakeIpRange.Contains(address))
            return false;

        return true;
    }

    public static IPAddress? ComputeDirectedBroadcast(IPAddress? ip, IPAddress? mask)
    {
        if (ip is null || mask is null ||
            ip.AddressFamily != AddressFamily.InterNetwork ||
            mask.AddressFamily != AddressFamily.InterNetwork)
            return null;

        uint ipVal = ToHostOrderUInt32(ip);
        uint maskVal = ToHostOrderUInt32(mask);
        if (maskVal is 0u or uint.MaxValue)
            return null;

        return FromHostOrderUInt32(ipVal | ~maskVal);
    }

    public static int PrefixLengthFromMask(IPAddress? mask)
    {
        if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork)
            return 32;

        uint val = ToHostOrderUInt32(mask);
        int count = 0;
        for (int bit = 31; bit >= 0; bit--)
        {
            if (((val >> bit) & 1u) != 0)
                count++;
            else
                break;
        }
        return count;
    }

    public static uint ToHostOrderUInt32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
            throw new ArgumentException("Address is not IPv4.", nameof(address));
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    public static uint ToNetworkOrderUInt32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int written) || written != 4)
            throw new ArgumentException("Address is not IPv4.", nameof(address));
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    public static IPAddress FromHostOrderUInt32(uint hostOrder)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, hostOrder);
        return new IPAddress(bytes);
    }

    public static IPAddress FromNetworkOrderUInt32(uint networkOrder)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, networkOrder);
        return new IPAddress(bytes);
    }
}
