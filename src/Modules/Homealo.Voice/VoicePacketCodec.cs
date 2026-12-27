using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Homealo.Voice;

public enum VoicePacketType : byte
{
    Audio = 1,
    Ping = 2,
    Pong = 3,
    RelayRegister = 4
}

[Flags]
public enum VoicePacketOptions : byte
{
    None = 0,
    Encrypted = 1 << 0,
    Relayed = 1 << 1,
    HasFec = 1 << 2,
    LosslessPcm16 = 1 << 3
}

public readonly record struct VoicePacketHeader(
    byte Version,
    VoicePacketOptions Options,
    VoicePacketType Type,
    uint SenderPeerId,
    uint TargetPeerId,
    ushort Sequence,
    ushort TimestampMs16);

/// <summary>
/// Ultra-compact 16-byte binary UDP voice framing codec with optional BCL ChaCha20Poly1305 AEAD encryption.
/// Wire layout (16 bytes header):
///   [0..1]   Magic 'H','V' (0x48, 0x56)
///   [2]      Version (upper 4 bits = 1) | Flags (lower 4 bits)
///   [3]      PacketType (Audio/Ping/Pong/RelayRegister)
///   [4..7]   SenderPeerId (uint32 big-endian)
///   [8..11]  TargetPeerId (uint32 big-endian; 0 = direct/broadcast, non-zero = Host Relay target)
///   [12..13] Sequence (uint16 big-endian)
///   [14..15] TimestampMs16 (uint16 big-endian)
/// Encrypted payload layout (when Flags.Encrypted is set):
///   [16..27] 12-byte Nonce
///   [28..N-17] Ciphertext
///   [N-16..N-1] 16-byte Poly1305 Tag (16-byte header authenticated as AAD)
/// </summary>
public static class VoicePacketCodec
{
    public const int HeaderSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int EncryptionOverhead = NonceSize + TagSize;
    public const byte CurrentVersion = 1;

    private const byte Magic0 = (byte)'H';
    private const byte Magic1 = (byte)'V';

    public static byte[]? DeriveRoomKey(string roomId, string? psk)
    {
        if (string.IsNullOrWhiteSpace(psk))
            return null;

        byte[] input = Encoding.UTF8.GetBytes($"homealo.voice.v1:{roomId.Trim()}:{psk.Trim()}");
        return SHA256.HashData(input);
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> datagram, out VoicePacketHeader header)
    {
        if (datagram.Length < HeaderSize || datagram[0] != Magic0 || datagram[1] != Magic1)
        {
            header = default;
            return false;
        }

        byte verFlags = datagram[2];
        byte version = (byte)(verFlags >> 4);
        if (version != CurrentVersion)
        {
            header = default;
            return false;
        }

        var flags = (VoicePacketOptions)(verFlags & 0x0F);
        var type = (VoicePacketType)datagram[3];
        uint senderId = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(4, 4));
        uint targetId = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(8, 4));
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(12, 2));
        ushort ts16 = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(14, 2));

        header = new VoicePacketHeader(version, flags, type, senderId, targetId, seq, ts16);
        return true;
    }

    public static int WritePacket(
        Span<byte> destination,
        VoicePacketType type,
        VoicePacketOptions options,
        uint senderPeerId,
        uint targetPeerId,
        ushort sequence,
        ushort timestampMs16,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> roomKey = default,
        uint nonceCounter = 0)
    {
        bool encrypt = !roomKey.IsEmpty && type == VoicePacketType.Audio;
        VoicePacketOptions actualFlags = encrypt ? (options | VoicePacketOptions.Encrypted) : (options & ~VoicePacketOptions.Encrypted);
        int requiredSize = HeaderSize + payload.Length + (encrypt ? EncryptionOverhead : 0);
        if (destination.Length < requiredSize)
            throw new ArgumentException($"Destination buffer too small ({destination.Length} < {requiredSize})", nameof(destination));

        destination[0] = Magic0;
        destination[1] = Magic1;
        destination[2] = (byte)((CurrentVersion << 4) | ((byte)actualFlags & 0x0F));
        destination[3] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), senderPeerId);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), targetPeerId);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(12, 2), sequence);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(14, 2), timestampMs16);

        if (!encrypt)
        {
            payload.CopyTo(destination.Slice(HeaderSize, payload.Length));
            return requiredSize;
        }

        Span<byte> nonce = destination.Slice(HeaderSize, NonceSize);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.Slice(0, 4), senderPeerId);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.Slice(4, 4), nonceCounter);
        BinaryPrimitives.WriteUInt16BigEndian(nonce.Slice(8, 2), sequence);
        BinaryPrimitives.WriteUInt16BigEndian(nonce.Slice(10, 2), timestampMs16);

        Span<byte> ciphertext = destination.Slice(HeaderSize + NonceSize, payload.Length);
        Span<byte> tag = destination.Slice(HeaderSize + NonceSize + payload.Length, TagSize);
        ReadOnlySpan<byte> aad = destination.Slice(0, HeaderSize);

        using var aead = new ChaCha20Poly1305(roomKey);
        aead.Encrypt(nonce, payload, ciphertext, tag, aad);
        return requiredSize;
    }

    public static bool TryDecodePayload(
        ReadOnlySpan<byte> datagram,
        Span<byte> payloadOutput,
        ReadOnlySpan<byte> roomKey,
        out VoicePacketHeader header,
        out int payloadLength)
    {
        payloadLength = 0;
        if (!TryReadHeader(datagram, out header))
            return false;

        ReadOnlySpan<byte> body = datagram.Slice(HeaderSize);
        bool isEncrypted = (header.Options & VoicePacketOptions.Encrypted) != 0;
        if (!isEncrypted)
        {
            // When the room mandates PSK encryption, reject unencrypted audio packets
            if (!roomKey.IsEmpty && header.Type == VoicePacketType.Audio)
                return false;
            if (body.Length > payloadOutput.Length)
                return false;
            body.CopyTo(payloadOutput);
            payloadLength = body.Length;
            return true;
        }

        if (roomKey.IsEmpty || body.Length < EncryptionOverhead)
            return false;

        int cipherLen = body.Length - EncryptionOverhead;
        if (cipherLen > payloadOutput.Length)
            return false;

        ReadOnlySpan<byte> nonce = body.Slice(0, NonceSize);
        ReadOnlySpan<byte> ciphertext = body.Slice(NonceSize, cipherLen);
        ReadOnlySpan<byte> tag = body.Slice(NonceSize + cipherLen, TagSize);
        ReadOnlySpan<byte> aad = datagram.Slice(0, HeaderSize);

        try
        {
            using var aead = new ChaCha20Poly1305(roomKey);
            aead.Decrypt(nonce, ciphertext, tag, payloadOutput.Slice(0, cipherLen), aad);
            payloadLength = cipherLen;
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
