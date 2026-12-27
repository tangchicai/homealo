using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Homealo.Video;

public enum VideoSyncState
{
    Disconnected,
    Connecting,
    Connected
}

/// <summary>
/// Remote Homealo Host client for video library browsing and real-time cross-device watch progress sync (/ws/video + /api/video/*).
/// </summary>
public sealed class VideoSyncClient : IAsyncDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private ClientWebSocket? _socket;
    private string? _baseHttpUrl;
    private bool _disposed;

    public VideoSyncState State { get; private set; } = VideoSyncState.Disconnected;
    public string? ConnectedBaseUrl => _baseHttpUrl;

    public event Action<VideoSyncState, string?>? StateChanged;
    public event Action<List<VideoProgressRecord>>? ProgressSnapshotReceived;
    public event Action<VideoProgressRecord>? ProgressUpserted;
    public event Action<string>? ProgressDeleted;
    public event Action? ProgressCleared;
    public event Action<VideoScanResponseDto>? LibraryUpdated;

    public async Task<VideoLibraryResponseDto?> FetchRemoteLibraryAsync(string hostBaseUrl, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeHttpBase(hostBaseUrl);
        using HttpResponseMessage res = await _http.GetAsync($"{normalized}/api/video/library", cancellationToken);
        res.EnsureSuccessStatusCode();
        await using Stream stream = await res.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync(stream, VideoJsonContext.Default.VideoLibraryResponseDto, cancellationToken);
    }

    public async Task<VideoProgressRecord?> PushProgressAsync(string hostBaseUrl, VideoProgressUpsertRequest req, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeHttpBase(hostBaseUrl);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(req, VideoJsonContext.Default.VideoProgressUpsertRequest);
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using HttpResponseMessage res = await _http.PostAsync($"{normalized}/api/video/progress", content, cancellationToken);
        if (!res.IsSuccessStatusCode)
            return null;
        await using Stream stream = await res.Content.ReadAsStreamAsync(cancellationToken);
        VideoProgressMutationResponseDto? dto = await JsonSerializer.DeserializeAsync(stream, VideoJsonContext.Default.VideoProgressMutationResponseDto, cancellationToken);
        return dto?.Record;
    }

    public async Task<bool> DeleteRemoteProgressAsync(string hostBaseUrl, string progressKey, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeHttpBase(hostBaseUrl);
        using HttpResponseMessage res = await _http.DeleteAsync($"{normalized}/api/video/progress/{Uri.EscapeDataString(progressKey)}", cancellationToken);
        return res.IsSuccessStatusCode;
    }

    public async Task<bool> ClearRemoteProgressAsync(string hostBaseUrl, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeHttpBase(hostBaseUrl);
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using HttpResponseMessage res = await _http.PostAsync($"{normalized}/api/video/progress/clear", content, cancellationToken);
        return res.IsSuccessStatusCode;
    }

    public async Task ConnectAsync(string hostBaseUrl, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await DisconnectAsync();

        string normalized = NormalizeHttpBase(hostBaseUrl);
        _baseHttpUrl = normalized;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate)
        {
            _cts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(normalized, cts.Token), cts.Token);
        }
    }

    public async Task DisconnectAsync()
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
        _baseHttpUrl = null;
        SetState(VideoSyncState.Disconnected, "已断开远端视频同步");
    }

    private async Task RunLoopAsync(string baseHttpUrl, CancellationToken ct)
    {
        Uri wsUri = BuildWsUri(baseHttpUrl);
        int backoffMs = 1000;

        while (!ct.IsCancellationRequested)
        {
            SetState(VideoSyncState.Connecting, $"正在连接 {wsUri.Host}:{wsUri.Port}...");
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            _socket = ws;

            try
            {
                await ws.ConnectAsync(wsUri, ct);
                backoffMs = 1000;
                SetState(VideoSyncState.Connected, $"已连接远端片库 ({wsUri.Host}:{wsUri.Port})");
                await ReceiveLoopAsync(ws, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                SetState(VideoSyncState.Connecting, $"远端片库重连中: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_socket, ws))
                    _socket = null;
            }

            try { await Task.Delay(backoffMs, ct); }
            catch (OperationCanceledException) { break; }
            backoffMs = Math.Min(backoffMs * 2, 10_000);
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
                if (res.MessageType == WebSocketMessageType.Close)
                    break;
                if (res.MessageType != WebSocketMessageType.Text)
                    continue;

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                HandleMessage(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void HandleMessage(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8.ToArray());
            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl))
                return;
            string? type = typeEl.GetString();
            if (string.IsNullOrWhiteSpace(type) || !doc.RootElement.TryGetProperty("data", out JsonElement dataEl))
                return;

            string rawData = dataEl.GetRawText();
            switch (type)
            {
                case "snapshot":
                    if (JsonSerializer.Deserialize(rawData, VideoJsonContext.Default.ListVideoProgressRecord) is { } list)
                        ProgressSnapshotReceived?.Invoke(list);
                    break;
                case "progress:updated":
                    if (JsonSerializer.Deserialize(rawData, VideoJsonContext.Default.VideoProgressRecord) is { } rec)
                        ProgressUpserted?.Invoke(rec);
                    break;
                case "progress:deleted":
                    if (dataEl.ValueKind == JsonValueKind.String && dataEl.GetString() is { } key)
                        ProgressDeleted?.Invoke(key);
                    break;
                case "progress:cleared":
                    ProgressCleared?.Invoke();
                    break;
                case "library:updated":
                    if (JsonSerializer.Deserialize(rawData, VideoJsonContext.Default.VideoScanResponseDto) is { } scan)
                        LibraryUpdated?.Invoke(scan);
                    break;
            }
        }
        catch
        {
        }
    }

    private void SetState(VideoSyncState state, string? detail)
    {
        State = state;
        StateChanged?.Invoke(state, detail);
    }

    public static string NormalizeHttpBase(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);
        string s = raw.Trim().TrimEnd('/');
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s;
        return s;
    }

    private static Uri BuildWsUri(string httpBase)
    {
        var uri = new Uri(httpBase);
        var ub = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/ws/video",
            Query = string.Empty
        };
        return ub.Uri;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync();
        _http.Dispose();
    }
}
