using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Homealo.Games.Xiangqi;

public enum XiangqiOnlineConnectionState
{
    Disconnected,
    Connecting,
    Connected
}

/// <summary>
/// Native ClientWebSocket client for authoritative WireGuard/LAN Xiangqi multiplayer (/ws/games/xiangqi).
/// Preserves seat token across automatic reconnects so players reclaim Red/Black seats transparently.
/// </summary>
public sealed class XiangqiOnlineClient : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private ClientWebSocket? _socket;
    private string? _seatToken;
    private bool _disposed;

    public XiangqiOnlineConnectionState State { get; private set; } = XiangqiOnlineConnectionState.Disconnected;
    public string? SeatToken => _seatToken;

    public event Action<XiangqiOnlineConnectionState, string?>? StateChanged;
    public event Action<XiangqiPublicStateDto>? PublicStateReceived;
    public event Action<string>? ErrorReceived;

    public async Task ConnectAsync(
        string hostBaseUrl,
        string roomId,
        string playerName,
        XiangqiMode initialMode,
        string desiredRole = "auto",
        string? explicitToken = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DisconnectAsync();

        if (!string.IsNullOrWhiteSpace(explicitToken))
            _seatToken = explicitToken;

        string normalized = NormalizeHttpBase(hostBaseUrl);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_gate)
        {
            _cts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(normalized, roomId, playerName, initialMode, desiredRole, cts.Token), cts.Token);
        }
    }

    public async Task DisconnectAsync(bool clearToken = false)
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is not null)
        {
            try { await cts.CancelAsync(); } catch { }
            cts.Dispose();
        }
        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (clearToken)
            _seatToken = null;

        SetState(XiangqiOnlineConnectionState.Disconnected, "已断开联机房间");
    }

    public void SendMove(int from, int to) =>
        SendInbound(new XiangqiOnlineInboundMessage { Type = "move", From = from, To = to });

    public void SendUndoRequest() =>
        SendInbound(new XiangqiOnlineInboundMessage { Type = "undoRequest" });

    public void SendUndoResponse(bool accept) =>
        SendInbound(new XiangqiOnlineInboundMessage { Type = "undoResponse", Accept = accept });

    public void SendResign() =>
        SendInbound(new XiangqiOnlineInboundMessage { Type = "resign" });

    public void SendNewGame(XiangqiMode? mode = null) =>
        SendInbound(new XiangqiOnlineInboundMessage { Type = "newGame", Mode = mode });

    private void SendInbound(XiangqiOnlineInboundMessage msg)
    {
        ClientWebSocket? ws = _socket;
        if (ws is null || ws.State != WebSocketState.Open)
            return;

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(msg, XiangqiJsonContext.Default.XiangqiOnlineInboundMessage);
        _ = Task.Run(async () =>
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            }
            catch { }
        });
    }

    private async Task RunLoopAsync(
        string httpBase,
        string roomId,
        string playerName,
        XiangqiMode initialMode,
        string desiredRole,
        CancellationToken ct)
    {
        int backoffMs = 800;
        while (!ct.IsCancellationRequested)
        {
            Uri wsUri = BuildWsUri(httpBase, roomId, playerName, initialMode, desiredRole, _seatToken);
            SetState(XiangqiOnlineConnectionState.Connecting, $"正在连接棋局房间 {roomId}...");

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _socket = ws;

            try
            {
                await ws.ConnectAsync(wsUri, ct);
                backoffMs = 800;
                SetState(XiangqiOnlineConnectionState.Connected, $"已连接房间 {roomId} ({wsUri.Host}:{wsUri.Port})");
                await ReceiveLoopAsync(ws, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                SetState(XiangqiOnlineConnectionState.Connecting, $"联机重连中: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_socket, ws))
                    _socket = null;
            }

            try { await Task.Delay(backoffMs, ct); }
            catch (OperationCanceledException) { break; }
            backoffMs = Math.Min(backoffMs * 2, 8_000);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult res = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                if (res.MessageType == WebSocketMessageType.Close) break;
                if (res.MessageType != WebSocketMessageType.Text) continue;

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage) continue;

                HandlePayload(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandlePayload(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8.ToArray());
            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl) ||
                !doc.RootElement.TryGetProperty("data", out JsonElement dataEl))
                return;

            string? type = typeEl.GetString();
            string rawData = dataEl.GetRawText();

            if (type == "state")
            {
                XiangqiPublicStateDto? state = JsonSerializer.Deserialize(rawData, XiangqiJsonContext.Default.XiangqiPublicStateDto);
                if (state is not null)
                {
                    if (!string.IsNullOrWhiteSpace(state.YourToken))
                        _seatToken = state.YourToken;
                    PublicStateReceived?.Invoke(state);
                }
            }
            else if (type == "error")
            {
                XiangqiOnlineErrorDto? err = JsonSerializer.Deserialize(rawData, XiangqiJsonContext.Default.XiangqiOnlineErrorDto);
                if (!string.IsNullOrWhiteSpace(err?.Message))
                    ErrorReceived?.Invoke(err.Message);
            }
        }
        catch { }
    }

    private void SetState(XiangqiOnlineConnectionState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    private static string NormalizeHttpBase(string raw)
    {
        string s = raw.Trim().TrimEnd('/');
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s;
        return s;
    }

    private static Uri BuildWsUri(
        string httpBase,
        string roomId,
        string playerName,
        XiangqiMode mode,
        string desiredRole,
        string? seatToken)
    {
        var uri = new Uri(httpBase);
        string modeParam = mode switch
        {
            XiangqiMode.Normal => "normal",
            XiangqiMode.FullBlind => "full",
            _ => "semi"
        };
        string query = $"room={Uri.EscapeDataString(roomId)}&name={Uri.EscapeDataString(playerName)}&mode={modeParam}&role={Uri.EscapeDataString(desiredRole)}";
        if (!string.IsNullOrWhiteSpace(seatToken))
            query += $"&token={Uri.EscapeDataString(seatToken)}";

        var ub = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/ws/games/xiangqi",
            Query = query
        };
        return ub.Uri;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync();
    }
}
