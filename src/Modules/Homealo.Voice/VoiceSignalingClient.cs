using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Homealo.Voice;

/// <summary>
/// Native ClientWebSocket + HTTP client for Homealo VoiceSignalingHub (/ws/voice &amp; /api/voice/rooms).
/// </summary>
public sealed class VoiceSignalingClient : IAsyncDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Channel<ReadOnlyMemory<byte>>? _outbound;
    private List<VoiceEndpointCandidateDto> _localCandidates = [];
    private bool _isConnected;
    private bool _disposed;

    public bool IsConnected { get { lock (_gate) return _isConnected; } }

    public event Action<VoiceWelcomeDto>? WelcomeReceived;
    public event Action<VoicePeersEventDto>? PeersReceived;
    public event Action<string>? ErrorReceived;
    public event Action<bool, string>? ConnectionChanged;

    public static (Uri WsUri, Uri HttpBaseUri) NormalizeEndpoints(string hostUrl, string roomId, string displayName)
    {
        if (string.IsNullOrWhiteSpace(hostUrl))
            throw new ArgumentException("信令主机地址不能为空", nameof(hostUrl));

        string trimmed = hostUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"http://{trimmed}";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"无效的信令主机地址: {hostUrl}", nameof(hostUrl));

        string wsScheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            ? "wss"
            : "ws";
        string httpScheme = wsScheme == "wss" ? "https" : "http";

        string query = $"room={Uri.EscapeDataString(roomId.Trim())}&name={Uri.EscapeDataString(displayName.Trim())}";
        var wsBuilder = new UriBuilder(wsScheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, "/ws/voice") { Query = query };
        var httpBuilder = new UriBuilder(httpScheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, "/");
        return (wsBuilder.Uri, httpBuilder.Uri);
    }

    public async Task<VoiceRoomsResponseDto?> FetchRoomsAsync(string hostUrl, CancellationToken ct = default)
    {
        try
        {
            (_, Uri httpBase) = NormalizeEndpoints(hostUrl, "list", "list");
            using HttpResponseMessage res = await _http.GetAsync(new Uri(httpBase, "/api/voice/rooms"), ct);
            if (!res.IsSuccessStatusCode)
                return null;
            await using Stream stream = await res.Content.ReadAsStreamAsync(ct);
            return await JsonSerializer.DeserializeAsync(stream, VoiceJsonContext.Default.VoiceRoomsResponseDto, ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task ConnectAsync(string hostUrl, string roomId, string displayName, List<VoiceEndpointCandidateDto> localCandidates)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        (Uri wsUri, _) = NormalizeEndpoints(hostUrl, roomId, displayName);
        await DisconnectAsync();

        var cts = new CancellationTokenSource();
        var outbound = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        lock (_gate)
        {
            _localCandidates = [.. localCandidates];
            _cts = cts;
            _outbound = outbound;
            _loopTask = Task.Run(() => RunLoopAsync(wsUri, outbound, cts.Token), CancellationToken.None);
        }

        ConnectionChanged?.Invoke(false, $"正在连接语音房间 {roomId} ({wsUri.Authority})...");
    }

    public async Task DisconnectAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        Channel<ReadOnlyMemory<byte>>? outbound;

        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            loopTask = _loopTask;
            _loopTask = null;
            outbound = _outbound;
            _outbound = null;
            _isConnected = false;
        }

        outbound?.Writer.TryComplete();
        if (cts is not null)
        {
            try { await cts.CancelAsync(); } catch { }
            if (loopTask is not null)
            {
                try { await loopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            cts.Dispose();
        }
    }

    public void AnnounceUdpCandidates(List<VoiceEndpointCandidateDto> candidates)
    {
        lock (_gate)
            _localCandidates = [.. candidates];

        EnqueueMessage(new VoiceClientMessage
        {
            Type = "announce_udp",
            UdpCandidates = [.. candidates]
        });
    }

    public void SendPeerState(bool isMuted, bool isSpeaking) =>
        EnqueueMessage(new VoiceClientMessage
        {
            Type = "peer_state",
            IsMuted = isMuted,
            IsSpeaking = isSpeaking
        });

    private void EnqueueMessage(VoiceClientMessage msg)
    {
        Channel<ReadOnlyMemory<byte>>? outbound;
        lock (_gate) outbound = _outbound;
        if (outbound is null) return;

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg, VoiceJsonContext.Default.VoiceClientMessage);
        outbound.Writer.TryWrite(bytes);
    }

    private async Task RunLoopAsync(Uri wsUri, Channel<ReadOnlyMemory<byte>> outbound, CancellationToken ct)
    {
        int backoffMs = 500;
        byte[] recvBuf = ArrayPool<byte>.Shared.Rent(16384);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

                try
                {
                    await ws.ConnectAsync(wsUri, ct);
                    backoffMs = 500;
                    lock (_gate) _isConnected = true;
                    ConnectionChanged?.Invoke(true, $"已连接信令 {wsUri.Authority}");

                    List<VoiceEndpointCandidateDto> candidates;
                    lock (_gate) candidates = [.. _localCandidates];
                    if (candidates.Count > 0)
                    {
                        byte[] announceBytes = JsonSerializer.SerializeToUtf8Bytes(
                            new VoiceClientMessage { Type = "announce_udp", UdpCandidates = candidates },
                            VoiceJsonContext.Default.VoiceClientMessage);
                        await ws.SendAsync(announceBytes, WebSocketMessageType.Text, endOfMessage: true, ct);
                    }

                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task writerTask = RunWriterAsync(ws, outbound.Reader, connCts.Token);
                    try
                    {
                        await RunReaderAsync(ws, recvBuf, connCts.Token);
                    }
                    finally
                    {
                        await connCts.CancelAsync();
                        try { await writerTask; } catch { }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (_gate) _isConnected = false;
                    ConnectionChanged?.Invoke(false, $"信令断开，{backoffMs}ms 后重连 ({ex.Message})");
                }

                lock (_gate) _isConnected = false;
                if (ct.IsCancellationRequested)
                    break;

                try { await Task.Delay(backoffMs, ct); }
                catch (OperationCanceledException) { break; }
                backoffMs = Math.Min(3000, (int)Math.Round(backoffMs * 1.45));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuf);
        }
    }

    private static async Task RunWriterAsync(ClientWebSocket ws, ChannelReader<ReadOnlyMemory<byte>> reader, CancellationToken ct)
    {
        try
        {
            await foreach (ReadOnlyMemory<byte> payload in reader.ReadAllAsync(ct))
            {
                if (ws.State != WebSocketState.Open) break;
                await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private async Task RunReaderAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream(8192);
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ValueWebSocketReceiveResult res = await ws.ReceiveAsync(buffer.AsMemory(), ct);
            if (res.MessageType == WebSocketMessageType.Close)
                break;
            if (res.MessageType != WebSocketMessageType.Text)
                continue;

            ms.Write(buffer, 0, res.Count);
            if (!res.EndOfMessage)
                continue;

            DispatchFrame(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
            ms.SetLength(0);
        }
    }

    private void DispatchFrame(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty) return;
        try
        {
            string? msgType = null;
            var reader = new Utf8JsonReader(utf8);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("type"u8))
                {
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                        msgType = reader.GetString();
                    break;
                }
            }

            switch (msgType)
            {
                case "welcome":
                    VoiceServerEnvelope<VoiceWelcomeDto>? w = JsonSerializer.Deserialize(utf8, VoiceJsonContext.Default.VoiceServerEnvelopeVoiceWelcomeDto);
                    if (w?.Data is not null) WelcomeReceived?.Invoke(w.Data);
                    break;
                case "peers":
                    VoiceServerEnvelope<VoicePeersEventDto>? p = JsonSerializer.Deserialize(utf8, VoiceJsonContext.Default.VoiceServerEnvelopeVoicePeersEventDto);
                    if (p?.Data is not null) PeersReceived?.Invoke(p.Data);
                    break;
                case "error":
                    VoiceServerEnvelope<VoiceErrorDto>? e = JsonSerializer.Deserialize(utf8, VoiceJsonContext.Default.VoiceServerEnvelopeVoiceErrorDto);
                    if (e?.Data is not null) ErrorReceived?.Invoke(e.Data.Message);
                    break;
            }
        }
        catch (JsonException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync();
        _http.Dispose();
    }
}
