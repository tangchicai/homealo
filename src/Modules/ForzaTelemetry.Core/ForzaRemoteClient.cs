using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ForzaTelemetry.Core;

public sealed record ForzaRemoteConnectionState(bool IsConnected, string StatusText, string? EndpointUrl);

/// <summary>
/// Native ClientWebSocket + REST client compatible with both Homealo.Host (/ws, /ws/forza) and legacy fh6-server.
/// Consumes telemetry frames at the server's full push rate (unlimited or up to 240 Hz) with zero artificial client throttling.
/// </summary>
public sealed class ForzaRemoteClient : IAsyncDisposable
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private Channel<ReadOnlyMemory<byte>>? _outbound;
    private Uri? _wsUri;
    private Uri? _httpBaseUri;
    private string[] _subscribedDrivers = [];
    private bool _isConnected;
    private bool _disposed;

    public bool IsConnected { get { lock (_gate) return _isConnected; } }
    public string? EndpointUrl { get { lock (_gate) return _wsUri?.ToString(); } }

    public event Action<TelemetryPayloadDto>? TelemetryReceived;
    public event Action<ServerInfoDto>? ServerInfoReceived;
    public event Action<DriversListEventDto>? DriversListReceived;
    public event Action<CarUpdatedEventDto>? CarUpdated;
    public event Action<ControlDeniedDto>? ControlDenied;
    public event Action<bool, CaptureStatusDto>? CaptureStateChanged;
    public event Action<ForzaRemoteConnectionState>? ConnectionStateChanged;

    public static (Uri WsUri, Uri HttpBaseUri) NormalizeEndpoints(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new ArgumentException("远端地址不能为空", nameof(rawUrl));

        string trimmed = rawUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"http://{trimmed}";

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"无效的远端地址: {rawUrl}", nameof(rawUrl));

        string wsScheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
            ? "wss"
            : "ws";
        string httpScheme = wsScheme == "wss" ? "https" : "http";

        string path = uri.AbsolutePath.TrimEnd('/');
        if (string.IsNullOrEmpty(path) || path == "/")
            path = "/ws";
        else if (!path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/ws/forza", StringComparison.OrdinalIgnoreCase))
            path += "/ws";

        var wsBuilder = new UriBuilder(wsScheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, path);
        var httpBuilder = new UriBuilder(httpScheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, "/");
        return (wsBuilder.Uri, httpBuilder.Uri);
    }

    public async Task ConnectAsync(string rawUrl, string[]? initialDrivers = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        (Uri wsUri, Uri httpUri) = NormalizeEndpoints(rawUrl);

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
            _wsUri = wsUri;
            _httpBaseUri = httpUri;
            _subscribedDrivers = initialDrivers is { Length: > 0 } ? [.. initialDrivers] : [];
            _cts = cts;
            _outbound = outbound;
            _loopTask = Task.Run(() => RunConnectionLoopAsync(wsUri, outbound, cts.Token), CancellationToken.None);
        }

        ConnectionStateChanged?.Invoke(new ForzaRemoteConnectionState(false, $"正在连接 {wsUri}...", wsUri.ToString()));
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

        ConnectionStateChanged?.Invoke(new ForzaRemoteConnectionState(false, "未连接远端遥测主机", null));
    }

    public void SendSubscribe(string[]? drivers)
    {
        string[] normalized = drivers is { Length: > 0 } ? [.. drivers] : [];
        lock (_gate)
            _subscribedDrivers = normalized;

        EnqueueOutbound(new WsInboundMessage { Type = "subscribe", Drivers = normalized });
    }

    public void SendDemoToggle(bool enabled, bool dual) =>
        EnqueueOutbound(new WsInboundMessage { Type = "demo:toggle", Enabled = enabled, Dual = dual });

    public void SendGameProfile(string profile) =>
        EnqueueOutbound(new WsInboundMessage { Type = "game:profile", Profile = ForzaParser.NormalizeGameProfile(profile) });

    public void SendWsTargetHz(int targetHz) =>
        EnqueueOutbound(new WsInboundMessage { Type = "ws:hz", TargetHz = ForzaTelemetryEngine.NormalizeWsTargetHz(targetHz) });

    public void SendCaptureToggle(bool enabled) =>
        EnqueueOutbound(new WsInboundMessage { Type = "capture:toggle", Enabled = enabled });

    public async Task<(bool Ok, string Message)> SaveCustomCarAsync(int ordinal, string name, CancellationToken ct = default)
    {
        Uri? baseUri;
        lock (_gate) baseUri = _httpBaseUri;
        if (baseUri is null)
            return (false, "尚未连接远端主机");

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new CarCustomRequestDto(ordinal, name), TelemetryJsonContext.Default.CarCustomRequestDto);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/json");
        using HttpResponseMessage res = await _httpClient.PostAsync(new Uri(baseUri, "/api/cars/custom"), content, ct);
        if (res.IsSuccessStatusCode)
            return (true, $"已保存远端车型 #{ordinal} -> {name}");

        string err = await TryReadErrorAsync(res, ct);
        return (false, err);
    }

    public async Task<(bool Ok, string Message)> ResetCustomCarAsync(int ordinal, CancellationToken ct = default)
    {
        Uri? baseUri;
        lock (_gate) baseUri = _httpBaseUri;
        if (baseUri is null)
            return (false, "尚未连接远端主机");

        using HttpResponseMessage res = await _httpClient.DeleteAsync(new Uri(baseUri, $"/api/cars/custom/{ordinal}"), ct);
        if (res.IsSuccessStatusCode)
            return (true, $"已恢复远端车型 #{ordinal} 默认名称");

        string err = await TryReadErrorAsync(res, ct);
        return (false, err);
    }

    public async Task<(bool Ok, string Message)> SaveDriverAliasAsync(string driverId, string alias, CancellationToken ct = default)
    {
        Uri? baseUri;
        lock (_gate) baseUri = _httpBaseUri;
        if (baseUri is null)
            return (false, "尚未连接远端主机");

        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new DriverAliasRequestDto(driverId, alias), TelemetryJsonContext.Default.DriverAliasRequestDto);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("application/json");
        using HttpResponseMessage res = await _httpClient.PostAsync(new Uri(baseUri, "/api/drivers/alias"), content, ct);
        if (res.IsSuccessStatusCode)
            return (true, $"已设置远端车手昵称 {driverId} -> {alias}");

        string err = await TryReadErrorAsync(res, ct);
        return (false, err);
    }

    public async Task<(bool Ok, string Message)> ResetDriverAliasAsync(string driverId, CancellationToken ct = default)
    {
        Uri? baseUri;
        lock (_gate) baseUri = _httpBaseUri;
        if (baseUri is null)
            return (false, "尚未连接远端主机");

        using HttpResponseMessage res = await _httpClient.DeleteAsync(new Uri(baseUri, $"/api/drivers/alias/{Uri.EscapeDataString(driverId)}"), ct);
        if (res.IsSuccessStatusCode)
            return (true, $"已恢复远端车手 {driverId} 默认名称");

        string err = await TryReadErrorAsync(res, ct);
        return (false, err);
    }

    private static async Task<string> TryReadErrorAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            byte[] payload = await res.Content.ReadAsByteArrayAsync(ct);
            ErrorResponseDto? err = JsonSerializer.Deserialize(payload, TelemetryJsonContext.Default.ErrorResponseDto);
            if (!string.IsNullOrWhiteSpace(err?.Error))
                return err.Error;
        }
        catch { }
        return $"HTTP {(int)res.StatusCode}";
    }

    private void EnqueueOutbound(WsInboundMessage message)
    {
        Channel<ReadOnlyMemory<byte>>? outbound;
        lock (_gate) outbound = _outbound;
        if (outbound is null) return;

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, TelemetryJsonContext.Default.WsInboundMessage);
        outbound.Writer.TryWrite(bytes);
    }

    private async Task RunConnectionLoopAsync(Uri wsUri, Channel<ReadOnlyMemory<byte>> outbound, CancellationToken ct)
    {
        int backoffMs = 500;
        byte[] recvBuf = ArrayPool<byte>.Shared.Rent(32768);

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
                    ConnectionStateChanged?.Invoke(new ForzaRemoteConnectionState(true, $"已连接远端 {wsUri.Authority}", wsUri.ToString()));

                    string[] driversSnapshot;
                    lock (_gate) driversSnapshot = [.. _subscribedDrivers];
                    byte[] subBytes = JsonSerializer.SerializeToUtf8Bytes(
                        new WsInboundMessage { Type = "subscribe", Drivers = driversSnapshot },
                        TelemetryJsonContext.Default.WsInboundMessage);
                    await ws.SendAsync(subBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task writerTask = RunWriterLoopAsync(ws, outbound.Reader, connCts.Token);
                    try
                    {
                        await RunReaderLoopAsync(ws, recvBuf, connCts.Token);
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
                    ConnectionStateChanged?.Invoke(new ForzaRemoteConnectionState(false, $"远端断开，{backoffMs}ms 后重连 ({ex.Message})", wsUri.ToString()));
                }

                lock (_gate) _isConnected = false;
                if (ct.IsCancellationRequested)
                    break;

                try { await Task.Delay(backoffMs, ct); }
                catch (OperationCanceledException) { break; }
                backoffMs = Math.Min(2500, (int)Math.Round(backoffMs * 1.45));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuf);
        }
    }

    private static async Task RunWriterLoopAsync(ClientWebSocket ws, ChannelReader<ReadOnlyMemory<byte>> reader, CancellationToken ct)
    {
        try
        {
            await foreach (ReadOnlyMemory<byte> payload in reader.ReadAllAsync(ct))
            {
                if (ws.State != WebSocketState.Open)
                    break;
                await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private async Task RunReaderLoopAsync(ClientWebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using var ms = new MemoryStream(16384);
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

            DispatchInboundFrame(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
            ms.SetLength(0);
        }
    }

    private void DispatchInboundFrame(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
            return;

        try
        {
            string? msgType = null;
            var typeReader = new Utf8JsonReader(utf8);
            while (typeReader.Read())
            {
                if (typeReader.TokenType == JsonTokenType.PropertyName && typeReader.ValueTextEquals("type"u8))
                {
                    if (typeReader.Read() && typeReader.TokenType == JsonTokenType.String)
                        msgType = typeReader.GetString();
                    break;
                }
            }

            if (string.IsNullOrEmpty(msgType))
                return;

            switch (msgType)
            {
                case "telemetry":
                    WsOutboundMessage<TelemetryPayloadDto>? tele = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageTelemetryPayloadDto);
                    if (tele?.Data is not null)
                        TelemetryReceived?.Invoke(tele.Data);
                    break;
                case "server:info":
                    WsOutboundMessage<ServerInfoDto>? info = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageServerInfoDto);
                    if (info?.Data is not null)
                        ServerInfoReceived?.Invoke(info.Data);
                    break;
                case "drivers:list":
                    WsOutboundMessage<DriversListEventDto>? drivers = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageDriversListEventDto);
                    if (drivers?.Data is not null)
                        DriversListReceived?.Invoke(drivers.Data);
                    break;
                case "car:updated":
                    WsOutboundMessage<CarUpdatedEventDto>? car = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageCarUpdatedEventDto);
                    if (car?.Data is not null)
                        CarUpdated?.Invoke(car.Data);
                    break;
                case "control:denied":
                    WsOutboundMessage<ControlDeniedDto>? denied = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageControlDeniedDto);
                    if (denied?.Data is not null)
                        ControlDenied?.Invoke(denied.Data);
                    break;
                case "capture:started":
                    WsOutboundMessage<CaptureStatusDto>? capStart = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageCaptureStatusDto);
                    if (capStart?.Data is not null)
                        CaptureStateChanged?.Invoke(true, capStart.Data);
                    break;
                case "capture:stopped":
                    WsOutboundMessage<CaptureStatusDto>? capStop = JsonSerializer.Deserialize(utf8, TelemetryJsonContext.Default.WsOutboundMessageCaptureStatusDto);
                    if (capStop?.Data is not null)
                        CaptureStateChanged?.Invoke(false, capStop.Data);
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
        _httpClient.Dispose();
    }
}
