using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Homealo.Games.Core;

namespace Homealo.Games.Xiangqi;

/// <summary>
/// Authoritative anti-cheat Host hub for WireGuard/LAN Xiangqi multiplayer:
/// - Keeps secret hidden-piece Truth[90] strictly in Host memory (NEVER serialized to any client).
/// - Validates turn order &amp; legal moves authoritatively on the server.
/// - Supports Normal / SemiBlind / FullBlind modes, undo negotiation with full Truth rollback,
///   resignation, spectators, and disconnect/reconnect seat reclamation via seat tokens.
/// </summary>
public sealed class XiangqiOnlineHub : IAsyncDisposable
{
    private sealed class SeatSlot(string name, string token)
    {
        public string Name { get; set; } = name;
        public string Token { get; } = token;
        public long? ActivePeerId { get; set; }
    }

    private sealed class WsPeer(long id, WebSocket socket, string displayName)
    {
        public long Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public string DisplayName { get; } = displayName;
        public XiangqiSeatRole Role { get; set; } = XiangqiSeatRole.Spectator;
        public string? SeatToken { get; set; }
        public Channel<ReadOnlyMemory<byte>> Outbound { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

        public void Enqueue(ReadOnlyMemory<byte> payload) => Outbound.Writer.TryWrite(payload);
        public void Complete() => Outbound.Writer.TryComplete();
    }

    private sealed class Room
    {
        public string RoomId { get; }
        public Lock Gate { get; } = new();
        public List<XiangqiSnapshot> History { get; } = [];
        public SeatSlot? RedSeat { get; set; }
        public SeatSlot? BlackSeat { get; set; }
        public int PendingUndoFromSide { get; set; }
        public ConcurrentDictionary<long, WsPeer> Peers { get; } = new();
        public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.UtcNow;

        public Room(string roomId, XiangqiMode initialMode, Random? rng = null)
        {
            RoomId = roomId;
            History.Add(XiangqiRules.CreateNewGame(initialMode, rng));
        }

        public XiangqiSnapshot Current => History[^1];
    }

    private readonly ConcurrentDictionary<string, Room> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _nextPeerId;
    private bool _disposed;

    public List<OnlineGameRoomSummary> ListRooms()
    {
        var list = new List<OnlineGameRoomSummary>(_rooms.Count);
        foreach (Room room in _rooms.Values)
        {
            lock (room.Gate)
            {
                XiangqiSnapshot cur = room.Current;
                int spectators = room.Peers.Values.Count(static p => p.Role == XiangqiSeatRole.Spectator);
                string status = cur.IsOver
                    ? $"已结束 ({cur.Reason})"
                    : cur.SideToMove == XiangqiConst.Red ? "红方走棋" : "黑方走棋";
                list.Add(new OnlineGameRoomSummary(
                    GameId: "xiangqi",
                    RoomId: room.RoomId,
                    Mode: cur.Mode.ToString(),
                    RedPlayer: room.RedSeat?.Name,
                    BlackPlayer: room.BlackSeat?.Name,
                    SpectatorCount: spectators,
                    MoveCount: Math.Max(0, room.History.Count - 1),
                    IsOver: cur.IsOver,
                    StatusText: status));
            }
        }
        return list;
    }

    public async Task HandleWebSocketAsync(
        WebSocket socket,
        string roomId,
        string displayName,
        XiangqiMode requestedMode,
        string? desiredRole,
        string? reconnectToken,
        CancellationToken requestAborted)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string cleanRoom = NormalizeRoomId(roomId);
        string cleanName = string.IsNullOrWhiteSpace(displayName) ? "玩家" : displayName.Trim();
        if (cleanName.Length > 24) cleanName = cleanName[..24];

        Room room = _rooms.GetOrAdd(cleanRoom, id => new Room(id, requestedMode));
        long peerId = Interlocked.Increment(ref _nextPeerId);
        var peer = new WsPeer(peerId, socket, cleanName);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, _shutdownCts.Token);

        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            AssignSeatLocked(room, peer, desiredRole, reconnectToken);
            room.Peers[peerId] = peer;
            BroadcastPublicStateLocked(room, $"{cleanName} 加入房间（{RoleDisplay(peer.Role)}）");
        }

        Task writer = RunWriterLoopAsync(peer, cts.Token);
        try
        {
            await RunReaderLoopAsync(room, peer, cts.Token);
        }
        finally
        {
            lock (room.Gate)
            {
                room.Peers.TryRemove(peerId, out _);
                if (room.RedSeat?.ActivePeerId == peerId) room.RedSeat.ActivePeerId = null;
                if (room.BlackSeat?.ActivePeerId == peerId) room.BlackSeat.ActivePeerId = null;
                room.LastActivityUtc = DateTimeOffset.UtcNow;

                if (!room.Peers.IsEmpty)
                    BroadcastPublicStateLocked(room, $"{cleanName} 已离线（席位保留可重连）");
                else if (room.History.Count <= 1)
                    _rooms.TryRemove(cleanRoom, out _);
            }

            peer.Complete();
            await cts.CancelAsync();
            try { await writer; } catch { }
        }
    }

    private static void AssignSeatLocked(Room room, WsPeer peer, string? desiredRole, string? reconnectToken)
    {
        // 1. Reclaim existing seat by token (disconnect/reconnect continuity)
        if (!string.IsNullOrWhiteSpace(reconnectToken))
        {
            if (room.RedSeat is not null && string.Equals(room.RedSeat.Token, reconnectToken, StringComparison.Ordinal))
            {
                room.RedSeat.Name = peer.DisplayName;
                room.RedSeat.ActivePeerId = peer.Id;
                peer.Role = XiangqiSeatRole.Red;
                peer.SeatToken = room.RedSeat.Token;
                return;
            }
            if (room.BlackSeat is not null && string.Equals(room.BlackSeat.Token, reconnectToken, StringComparison.Ordinal))
            {
                room.BlackSeat.Name = peer.DisplayName;
                room.BlackSeat.ActivePeerId = peer.Id;
                peer.Role = XiangqiSeatRole.Black;
                peer.SeatToken = room.BlackSeat.Token;
                return;
            }
        }

        string want = (desiredRole ?? "auto").Trim().ToLowerInvariant();
        if (want == "spectator")
        {
            peer.Role = XiangqiSeatRole.Spectator;
            return;
        }

        bool canTakeRed = room.RedSeat is null || room.RedSeat.ActivePeerId is null && room.History.Count <= 1;
        bool canTakeBlack = room.BlackSeat is null || room.BlackSeat.ActivePeerId is null && room.History.Count <= 1;

        if (want == "red" && canTakeRed)
        {
            ClaimRedLocked(room, peer);
            return;
        }
        if (want == "black" && canTakeBlack)
        {
            ClaimBlackLocked(room, peer);
            return;
        }

        if (want == "auto")
        {
            if (canTakeRed) { ClaimRedLocked(room, peer); return; }
            if (canTakeBlack) { ClaimBlackLocked(room, peer); return; }
        }

        peer.Role = XiangqiSeatRole.Spectator;
    }

    private static void ClaimRedLocked(Room room, WsPeer peer)
    {
        string token = Guid.NewGuid().ToString("N")[..16];
        room.RedSeat = new SeatSlot(peer.DisplayName, token) { ActivePeerId = peer.Id };
        peer.Role = XiangqiSeatRole.Red;
        peer.SeatToken = token;
    }

    private static void ClaimBlackLocked(Room room, WsPeer peer)
    {
        string token = Guid.NewGuid().ToString("N")[..16];
        room.BlackSeat = new SeatSlot(peer.DisplayName, token) { ActivePeerId = peer.Id };
        peer.Role = XiangqiSeatRole.Black;
        peer.SeatToken = token;
    }

    private static async Task RunWriterLoopAsync(WsPeer peer, CancellationToken ct)
    {
        try
        {
            await foreach (ReadOnlyMemory<byte> msg in peer.Outbound.Reader.ReadAllAsync(ct))
            {
                if (peer.Socket.State != WebSocketState.Open) break;
                await peer.Socket.SendAsync(msg, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task RunReaderLoopAsync(Room room, WsPeer peer, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && peer.Socket.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult res = await peer.Socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    try { await peer.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                    catch { }
                    break;
                }
                if (res.MessageType != WebSocketMessageType.Text)
                    continue;

                if (ms.Length + res.Count > 32 * 1024)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                HandleInbound(room, peer, ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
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

    private static void HandleInbound(Room room, WsPeer peer, ReadOnlySpan<byte> utf8)
    {
        XiangqiOnlineInboundMessage? msg;
        try { msg = JsonSerializer.Deserialize(utf8, XiangqiJsonContext.Default.XiangqiOnlineInboundMessage); }
        catch { return; }

        if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
            return;

        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            switch (msg.Type)
            {
                case "move":
                    HandleMoveLocked(room, peer, msg.From, msg.To);
                    break;
                case "undoRequest":
                    HandleUndoRequestLocked(room, peer);
                    break;
                case "undoResponse":
                    HandleUndoResponseLocked(room, peer, msg.Accept);
                    break;
                case "resign":
                    HandleResignLocked(room, peer);
                    break;
                case "newGame":
                    HandleNewGameLocked(room, peer, msg.Mode ?? room.Current.Mode);
                    break;
                case "sync":
                    SendStateToPeerLocked(room, peer, null);
                    break;
            }
        }
    }

    private static void HandleMoveLocked(Room room, WsPeer peer, int from, int to)
    {
        if (peer.Role == XiangqiSeatRole.Spectator)
        {
            SendError(peer, "观战席不能落子");
            return;
        }

        XiangqiSnapshot cur = room.Current;
        if (cur.IsOver)
        {
            SendError(peer, "对局已结束");
            return;
        }

        int senderSide = peer.Role == XiangqiSeatRole.Red ? XiangqiConst.Red : XiangqiConst.Black;
        if (senderSide != cur.SideToMove)
        {
            SendError(peer, "还没轮到你行棋");
            return;
        }

        if (from is < 0 or >= 90 || to is < 0 or >= 90)
        {
            SendError(peer, "坐标越界");
            return;
        }

        int encoded = XiangqiRules.EncodeMove(from, to);
        List<int> legal = XiangqiRules.GetLegalMoves(cur.Board, cur.SideToMove, cur.Mode);
        if (!legal.Contains(encoded))
        {
            SendError(peer, "非法着法（已由权威 Host 拒绝）");
            return;
        }

        XiangqiSnapshot next = XiangqiRules.ApplyMoveToNewSnapshot(cur, encoded, room.History);
        room.History.Add(next);
        room.PendingUndoFromSide = 0;

        string? notice = null;
        if (next.LastMove is { } mv && mv.WasHidden)
        {
            string revealedSideLabel = mv.RevealedSide == XiangqiConst.Red ? "红" : "黑";
            string revealedPiece = XiangqiRules.PieceName(mv.RevealedType, mv.RevealedSide);
            notice = mv.Converted
                ? $"⚡ 翻出敌子！控制权转为 {revealedSideLabel}{revealedPiece}{(next.SelfExposed ? " · ⚠️ 自露将警报！" : string.Empty)}"
                : $"翻开暗子：{revealedSideLabel}{revealedPiece}";
        }
        else if (next.IsOver)
        {
            notice = next.Winner == 0 ? $"和棋 · {next.Reason}" : $"{(next.Winner == XiangqiConst.Red ? "红方" : "黑方")}胜 · {next.Reason}";
        }

        BroadcastPublicStateLocked(room, notice);
    }

    private static void HandleUndoRequestLocked(Room room, WsPeer peer)
    {
        if (peer.Role == XiangqiSeatRole.Spectator)
        {
            SendError(peer, "观战席不能请求悔棋");
            return;
        }
        if (room.Current.IsOver || room.History.Count <= 1)
        {
            SendError(peer, "当前无法悔棋");
            return;
        }

        int senderSide = peer.Role == XiangqiSeatRole.Red ? XiangqiConst.Red : XiangqiConst.Black;
        room.PendingUndoFromSide = senderSide;
        BroadcastPublicStateLocked(room, $"{peer.DisplayName} 请求悔棋，等待对方确认…");
    }

    private static void HandleUndoResponseLocked(Room room, WsPeer peer, bool accept)
    {
        if (peer.Role == XiangqiSeatRole.Spectator || room.PendingUndoFromSide == 0)
            return;

        int senderSide = peer.Role == XiangqiSeatRole.Red ? XiangqiConst.Red : XiangqiConst.Black;
        if (senderSide == room.PendingUndoFromSide)
        {
            SendError(peer, "需由对方确认悔棋请求");
            return;
        }

        room.PendingUndoFromSide = 0;
        if (accept && room.History.Count > 1)
        {
            // Pops authoritative snapshot cleanly, restoring Host's exact secret Truth[90] before the move!
            room.History.RemoveAt(room.History.Count - 1);
            BroadcastPublicStateLocked(room, $"{peer.DisplayName} 同意悔棋，已回退一手");
        }
        else
        {
            BroadcastPublicStateLocked(room, $"{peer.DisplayName} 拒绝了悔棋请求");
        }
    }

    private static void HandleResignLocked(Room room, WsPeer peer)
    {
        if (peer.Role == XiangqiSeatRole.Spectator || room.Current.IsOver)
            return;

        int senderSide = peer.Role == XiangqiSeatRole.Red ? XiangqiConst.Red : XiangqiConst.Black;
        XiangqiSnapshot resigned = room.Current.Clone();
        resigned.IsOver = true;
        resigned.Winner = -senderSide;
        resigned.Reason = $"{(senderSide == XiangqiConst.Red ? "红方" : "黑方")}认输";
        room.History[^1] = resigned;
        room.PendingUndoFromSide = 0;
        BroadcastPublicStateLocked(room, $"{peer.DisplayName} 认输，{(resigned.Winner == XiangqiConst.Red ? "红方" : "黑方")}获胜");
    }

    private static void HandleNewGameLocked(Room room, WsPeer peer, XiangqiMode mode)
    {
        if (peer.Role == XiangqiSeatRole.Spectator)
        {
            SendError(peer, "观战席不能重开对局");
            return;
        }

        room.History.Clear();
        room.History.Add(XiangqiRules.CreateNewGame(mode));
        room.PendingUndoFromSide = 0;
        BroadcastPublicStateLocked(room, $"{peer.DisplayName} 开启新局（{ModeName(mode)}）");
    }

    /// <summary>
    /// Builds a strictly sanitized public DTO with ZERO Truth[90] fields and sends to every connected peer.
    /// </summary>
    private static void BroadcastPublicStateLocked(Room room, string? notice)
    {
        foreach (WsPeer peer in room.Peers.Values)
            SendStateToPeerLocked(room, peer, notice);
    }

    private static void SendStateToPeerLocked(Room room, WsPeer peer, string? notice)
    {
        XiangqiSnapshot cur = room.Current;
        var moves = new List<MoveRecord>(Math.Max(0, room.History.Count - 1));
        for (int i = 1; i < room.History.Count; i++)
        {
            if (room.History[i].LastMove is { } mv)
                moves.Add(mv);
        }

        int spectators = room.Peers.Values.Count(static p => p.Role == XiangqiSeatRole.Spectator);
        var dto = new XiangqiPublicStateDto(
            RoomId: room.RoomId,
            Mode: cur.Mode,
            Board: [.. cur.Board],
            SeenRed: [.. cur.SeenRed],
            SeenBlack: [.. cur.SeenBlack],
            SideToMove: cur.SideToMove,
            LastMove: cur.LastMove,
            MoveHistory: moves,
            IsOver: cur.IsOver,
            Winner: cur.Winner,
            Reason: cur.Reason,
            InCheck: cur.InCheck,
            SelfExposed: cur.SelfExposed,
            RedPlayer: room.RedSeat?.Name,
            BlackPlayer: room.BlackSeat?.Name,
            SpectatorCount: spectators,
            PendingUndoFromSide: room.PendingUndoFromSide,
            YourRole: peer.Role,
            YourToken: peer.SeatToken,
            Notice: notice);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            new XiangqiWsEnvelope<XiangqiPublicStateDto>("state", dto),
            XiangqiJsonContext.Default.XiangqiWsEnvelopeXiangqiPublicStateDto);
        peer.Enqueue(payload);
    }

    private static void SendError(WsPeer peer, string message)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            new XiangqiWsEnvelope<XiangqiOnlineErrorDto>("error", new XiangqiOnlineErrorDto(message)),
            XiangqiJsonContext.Default.XiangqiWsEnvelopeXiangqiOnlineErrorDto);
        peer.Enqueue(payload);
    }

    private static string NormalizeRoomId(string? raw)
    {
        string s = (raw ?? "default").Trim();
        return s.Length == 0 ? "default" : s.Length > 32 ? s[..32] : s;
    }

    private static string RoleDisplay(XiangqiSeatRole role) => role switch
    {
        XiangqiSeatRole.Red => "红方",
        XiangqiSeatRole.Black => "黑方",
        _ => "观战"
    };

    private static string ModeName(XiangqiMode mode) => mode switch
    {
        XiangqiMode.Normal => "普通象棋",
        XiangqiMode.SemiBlind => "半盲揭棋",
        _ => "全随机盲棋"
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _shutdownCts.CancelAsync();
        foreach (Room room in _rooms.Values)
        {
            foreach (WsPeer peer in room.Peers.Values)
                peer.Complete();
            room.Peers.Clear();
        }
        _rooms.Clear();
        _shutdownCts.Dispose();
    }
}
