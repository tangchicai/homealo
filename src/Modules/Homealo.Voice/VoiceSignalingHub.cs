using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace Homealo.Voice;

/// <summary>
/// Full C# WebSocket voice signaling hub (/ws/voice) replacing the legacy Go hub.
/// Uses per-connection bounded Channels + single-writer teardown to completely eliminate slow-client close races.
/// </summary>
public sealed class VoiceSignalingHub : IAsyncDisposable
{
    private sealed class VoiceClient(uint peerId, string roomId, string name, string observedIp, WebSocket socket)
    {
        private readonly Lock _metaLock = new();
        private List<VoiceEndpointCandidateDto> _udpCandidates = [];
        private bool _isMuted;
        private bool _isSpeaking;

        public uint PeerId { get; } = peerId;
        public string RoomId { get; } = roomId;
        public string Name { get; } = name;
        public string ObservedIp { get; } = observedIp;
        public WebSocket Socket { get; } = socket;

        // Bounded per-client channel prevents slow peers from stalling broadcast loops (zero close-on-send races)
        public Channel<ReadOnlyMemory<byte>> Outbound { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(128)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

        public void UpdateCandidates(List<VoiceEndpointCandidateDto>? candidates)
        {
            lock (_metaLock)
                _udpCandidates = candidates is not null ? [.. candidates] : [];
        }

        public bool UpdateState(bool? muted, bool? speaking)
        {
            lock (_metaLock)
            {
                bool changed = false;
                if (muted.HasValue && _isMuted != muted.Value) { _isMuted = muted.Value; changed = true; }
                if (speaking.HasValue && _isSpeaking != speaking.Value) { _isSpeaking = speaking.Value; changed = true; }
                return changed;
            }
        }

        public VoicePeerDto ToDto()
        {
            lock (_metaLock)
                return new VoicePeerDto(PeerId, Name, ObservedIp, [.. _udpCandidates], _isMuted, _isSpeaking);
        }

        public void Enqueue(ReadOnlyMemory<byte> utf8Json) => Outbound.Writer.TryWrite(utf8Json);
        public void CompleteOutbound() => Outbound.Writer.TryComplete();
    }

    private sealed class VoiceRoom(string roomId)
    {
        public string RoomId { get; } = roomId;
        public Dictionary<uint, VoiceClient> ClientsById { get; } = [];
        public Dictionary<string, VoiceClient> ClientsByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Lock _roomsLock = new();
    private readonly Dictionary<string, VoiceRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, VoiceClient> _allClients = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private uint _nextPeerId;
    private bool _disposed;

    public Func<int>? ResolveHostRelayUdpPort { get; set; }
    public event Action<uint, string>? PeerJoined;
    public event Action<uint, string>? PeerLeft;

    public List<VoiceRoomSummaryDto> ListRooms()
    {
        int relayPort = ResolveHostRelayUdpPort?.Invoke() ?? 0;
        var result = new List<VoiceRoomSummaryDto>();
        lock (_roomsLock)
        {
            foreach (VoiceRoom room in _rooms.Values)
            {
                if (room.ClientsById.Count > 0)
                    result.Add(new VoiceRoomSummaryDto(room.RoomId, room.ClientsById.Count, relayPort));
            }
        }

        result.Sort(static (a, b) =>
        {
            int userCmp = b.Users.CompareTo(a.Users);
            return userCmp != 0 ? userCmp : StringComparer.OrdinalIgnoreCase.Compare(a.RoomId, b.RoomId);
        });
        return result;
    }

    public bool TryGetRoomIdForPeer(uint peerId, out string roomId)
    {
        if (_allClients.TryGetValue(peerId, out VoiceClient? client))
        {
            roomId = client.RoomId;
            return true;
        }
        roomId = string.Empty;
        return false;
    }

    public bool ArePeersInSameRoom(uint peerA, uint peerB) =>
        _allClients.TryGetValue(peerA, out VoiceClient? a) &&
        _allClients.TryGetValue(peerB, out VoiceClient? b) &&
        string.Equals(a.RoomId, b.RoomId, StringComparison.OrdinalIgnoreCase);

    public async Task HandleWebSocketAsync(WebSocket ws, string roomId, string displayName, string observedIp, CancellationToken requestAborted)
    {
        string cleanRoom = roomId.Trim();
        string cleanName = displayName.Trim();
        uint peerId = Interlocked.Increment(ref _nextPeerId);
        var client = new VoiceClient(peerId, cleanRoom, cleanName, observedIp, ws);

        List<VoicePeerDto>? initialPeers = null;
        bool duplicateName = false;
        lock (_roomsLock)
        {
            if (_disposed)
                return;

            if (!_rooms.TryGetValue(cleanRoom, out VoiceRoom? room))
            {
                room = new VoiceRoom(cleanRoom);
                _rooms[cleanRoom] = room;
            }

            if (room.ClientsByName.ContainsKey(cleanName))
            {
                duplicateName = true;
            }
            else
            {
                room.ClientsById[peerId] = client;
                room.ClientsByName[cleanName] = client;
                _allClients[peerId] = client;
                initialPeers = BuildPeerDtosLocked(room, excludePeerId: peerId);
            }
        }

        if (duplicateName)
        {
            byte[] errPayload = Serialize("error", new VoiceErrorDto($"房间 \"{cleanRoom}\" 中已存在同名成员 \"{cleanName}\""), VoiceJsonContext.Default.VoiceServerEnvelopeVoiceErrorDto);
            try
            {
                await ws.SendAsync(errPayload, WebSocketMessageType.Text, endOfMessage: true, requestAborted);
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "duplicate name", CancellationToken.None);
            }
            catch { }
            return;
        }

        PeerJoined?.Invoke(peerId, cleanRoom);

        int relayPort = ResolveHostRelayUdpPort?.Invoke() ?? 0;
        client.Enqueue(Serialize(
            "welcome",
            new VoiceWelcomeDto(peerId, cleanRoom, cleanName, relayPort, observedIp, initialPeers ?? []),
            VoiceJsonContext.Default.VoiceServerEnvelopeVoiceWelcomeDto));

        BroadcastPeers(cleanRoom);

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _shutdownCts.Token);
        Task writerTask = RunWriterLoopAsync(client, connCts.Token);

        try
        {
            await RunReaderLoopAsync(client, connCts.Token);
        }
        finally
        {
            RemoveClient(client);
            client.CompleteOutbound();
            await connCts.CancelAsync();
            try { await writerTask; } catch { }
            PeerLeft?.Invoke(peerId, cleanRoom);
        }
    }

    private void RemoveClient(VoiceClient client)
    {
        bool broadcastNeeded = false;
        lock (_roomsLock)
        {
            _allClients.TryRemove(client.PeerId, out _);
            if (_rooms.TryGetValue(client.RoomId, out VoiceRoom? room))
            {
                room.ClientsById.Remove(client.PeerId);
                if (room.ClientsByName.TryGetValue(client.Name, out VoiceClient? existing) && ReferenceEquals(existing, client))
                    room.ClientsByName.Remove(client.Name);

                if (room.ClientsById.Count == 0)
                    _rooms.Remove(client.RoomId);
                else
                    broadcastNeeded = true;
            }
        }

        if (broadcastNeeded)
            BroadcastPeers(client.RoomId);
    }

    private static async Task RunWriterLoopAsync(VoiceClient client, CancellationToken ct)
    {
        try
        {
            await foreach (ReadOnlyMemory<byte> msg in client.Outbound.Reader.ReadAllAsync(ct))
            {
                if (client.Socket.State != WebSocketState.Open)
                    break;
                await client.Socket.SendAsync(msg, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunReaderLoopAsync(VoiceClient client, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult res = await client.Socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    try { await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                    catch { }
                    break;
                }
                if (res.MessageType != WebSocketMessageType.Text)
                    continue;
                if (ms.Length + res.Count > 32768)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                HandleInboundMessage(client, ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleInboundMessage(VoiceClient client, ReadOnlySpan<byte> utf8)
    {
        VoiceClientMessage? msg;
        try { msg = JsonSerializer.Deserialize(utf8, VoiceJsonContext.Default.VoiceClientMessage); }
        catch (JsonException) { return; }

        if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
            return;

        switch (msg.Type)
        {
            case "announce_udp":
                client.UpdateCandidates(msg.UdpCandidates);
                BroadcastPeers(client.RoomId);
                break;
            case "peer_state":
                if (client.UpdateState(msg.IsMuted, msg.IsSpeaking))
                    BroadcastPeers(client.RoomId);
                break;
            case "list_peers":
                SendPeersToSingle(client);
                break;
        }
    }

    private void SendPeersToSingle(VoiceClient target)
    {
        List<VoicePeerDto>? peers = null;
        lock (_roomsLock)
        {
            if (_rooms.TryGetValue(target.RoomId, out VoiceRoom? room))
                peers = BuildPeerDtosLocked(room, excludePeerId: target.PeerId);
        }

        if (peers is not null)
        {
            target.Enqueue(Serialize(
                "peers",
                new VoicePeersEventDto(target.RoomId, peers),
                VoiceJsonContext.Default.VoiceServerEnvelopeVoicePeersEventDto));
        }
    }

    private void BroadcastPeers(string roomId)
    {
        List<(VoiceClient Client, List<VoicePeerDto> Peers)> deliveries = [];
        lock (_roomsLock)
        {
            if (!_rooms.TryGetValue(roomId, out VoiceRoom? room))
                return;

            foreach (VoiceClient c in room.ClientsById.Values)
                deliveries.Add((c, BuildPeerDtosLocked(room, excludePeerId: c.PeerId)));
        }

        foreach ((VoiceClient client, List<VoicePeerDto> peers) in deliveries)
        {
            client.Enqueue(Serialize(
                "peers",
                new VoicePeersEventDto(roomId, peers),
                VoiceJsonContext.Default.VoiceServerEnvelopeVoicePeersEventDto));
        }
    }

    private static List<VoicePeerDto> BuildPeerDtosLocked(VoiceRoom room, uint excludePeerId)
    {
        var list = new List<VoicePeerDto>(Math.Max(0, room.ClientsById.Count - 1));
        foreach (VoiceClient peer in room.ClientsById.Values)
        {
            if (peer.PeerId != excludePeerId)
                list.Add(peer.ToDto());
        }
        return list;
    }

    private static byte[] Serialize<T>(string type, T data, JsonTypeInfo<VoiceServerEnvelope<T>> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(new VoiceServerEnvelope<T>(type, data), typeInfo);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        await _shutdownCts.CancelAsync();
        foreach (VoiceClient c in _allClients.Values)
            c.CompleteOutbound();
        _allClients.Clear();
        lock (_roomsLock) _rooms.Clear();
        _shutdownCts.Dispose();
    }
}
