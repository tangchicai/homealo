using System.Collections.Concurrent;
using System.Net;
using Homealo.Networking;

namespace Homealo.Voice;

/// <summary>
/// Transparent Host UDP relay fallback for WireGuard star-topology peers unable to exchange direct P2P UDP.
/// Binds strictly to selected non-ProxyTun adapters via MultiInterfaceUdpHost and forwards datagrams only between peers in the same room.
/// </summary>
public sealed class VoiceUdpRelayServer : IAsyncDisposable
{
    private readonly record struct RegisteredPeerEndpoint(IPEndPoint RemoteEndPoint, BoundUdpEndpoint ReceivingLocalEndpoint, long LastSeenMs);

    private readonly VoiceSignalingHub _hub;
    private readonly ConcurrentDictionary<uint, RegisteredPeerEndpoint> _peerEndpoints = new();
    private MultiInterfaceUdpHost? _udpHost;
    private long _relayedPackets;
    private int _boundPort;
    private bool _disposed;

    public int BoundPort => _boundPort;
    public long RelayedPackets => Interlocked.Read(ref _relayedPackets);
    public bool IsRunning => _udpHost is not null;

    public VoiceUdpRelayServer(VoiceSignalingHub hub)
    {
        _hub = hub;
        _hub.PeerLeft += OnPeerLeft;
    }

    public int Start(IReadOnlyList<NetworkAdapterInfo> bindAdapters, int requestedPort, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_udpHost is not null)
            return _boundPort;

        var host = new MultiInterfaceUdpHost();
        int boundSockets = host.Start(bindAdapters, [requestedPort], HandleDatagram, cancellationToken: cancellationToken);
        if (boundSockets == 0 || host.ActiveEndpoints.Count == 0)
        {
            _ = host.DisposeAsync().AsTask();
            throw new InvalidOperationException($"无法绑定语音 UDP 中继端口 {requestedPort}");
        }

        _udpHost = host;
        _boundPort = host.ActiveEndpoints[0].Port;
        return _boundPort;
    }

    private void OnPeerLeft(uint peerId, string roomId) =>
        _peerEndpoints.TryRemove(peerId, out _);

    private void HandleDatagram(UdpDatagramReceived dgram)
    {
        if (_disposed || _udpHost is null)
            return;

        ReadOnlySpan<byte> span = dgram.Payload.Span;
        if (!VoicePacketCodec.TryReadHeader(span, out VoicePacketHeader header))
            return;

        if (!_hub.TryGetRoomIdForPeer(header.SenderPeerId, out _))
            return;

        long nowMs = Environment.TickCount64;
        _peerEndpoints[header.SenderPeerId] = new RegisteredPeerEndpoint(dgram.RemoteEndPoint, dgram.LocalEndpoint, nowMs);

        if (header.Type == VoicePacketType.RelayRegister)
        {
            // Echo a lightweight Pong back to confirm Host Relay reachability & RTT
            byte[] ack = new byte[VoicePacketCodec.HeaderSize + Math.Min(8, span.Length - VoicePacketCodec.HeaderSize)];
            ReadOnlySpan<byte> payload = span.Slice(VoicePacketCodec.HeaderSize, ack.Length - VoicePacketCodec.HeaderSize);
            VoicePacketCodec.WritePacket(
                ack,
                VoicePacketType.Pong,
                VoicePacketOptions.Relayed,
                senderPeerId: 0,
                targetPeerId: header.SenderPeerId,
                sequence: header.Sequence,
                timestampMs16: header.TimestampMs16,
                payload: payload);
            FireAndForget(_udpHost.SendFromAsync(dgram.LocalEndpoint.LocalAddress, dgram.LocalEndpoint.Port, dgram.RemoteEndPoint, ack));
            return;
        }

        if (header.TargetPeerId == 0 || header.TargetPeerId == header.SenderPeerId)
            return;

        if (!_hub.ArePeersInSameRoom(header.SenderPeerId, header.TargetPeerId))
            return;

        if (!_peerEndpoints.TryGetValue(header.TargetPeerId, out RegisteredPeerEndpoint target))
            return;

        // Forward opaque datagram (preserving E2E ChaCha20Poly1305 encryption if enabled!) with Relayed flag set
        byte[] forwardCopy = span.ToArray();
        forwardCopy[2] |= (byte)VoicePacketOptions.Relayed;
        Interlocked.Increment(ref _relayedPackets);
        FireAndForget(_udpHost.SendFromAsync(
            target.ReceivingLocalEndpoint.LocalAddress,
            target.ReceivingLocalEndpoint.Port,
            target.RemoteEndPoint,
            forwardCopy));
    }

    private static void FireAndForget(ValueTask<bool> task)
    {
        if (!task.IsCompletedSuccessfully)
            _ = task.AsTask();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _hub.PeerLeft -= OnPeerLeft;
        _peerEndpoints.Clear();
        if (_udpHost is not null)
        {
            await _udpHost.DisposeAsync();
            _udpHost = null;
        }
        _boundPort = 0;
    }
}
