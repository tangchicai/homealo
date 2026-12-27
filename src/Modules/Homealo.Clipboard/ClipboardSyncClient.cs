using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Homealo.Clipboard;

public enum ClipboardSyncState
{
    Disconnected,
    Connecting,
    Connected
}

/// <summary>
/// Real-time WebSocket client syncing clipboard items with a remote Homealo Host (/ws/clipboard).
/// Automatically reconnects with exponential backoff and supports clean cancellation.
/// </summary>
public sealed class ClipboardSyncClient : IAsyncDisposable
{
    private readonly Channel<byte[]> _outbound = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private ClipboardSyncState _state = ClipboardSyncState.Disconnected;
    private bool _disposed;

    public ClipboardSyncState State => _state;
    public Uri? RemoteWsUri { get; private set; }

    public event Action<ClipboardSyncState, string?>? StateChanged;
    public event Action<List<ClipboardItem>>? SnapshotReceived;
    public event Action<ClipboardItem>? ItemUpserted;
    public event Action<string[]>? ItemsDeleted;

    public static Uri BuildWebSocketUri(string rawHostUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawHostUrl);
        string trimmed = rawHostUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"http://{trimmed}";

        var uri = new Uri(trimmed, UriKind.Absolute);
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)
                ? "wss"
                : "ws",
            Path = "/ws/clipboard",
            Query = string.Empty
        };
        return builder.Uri;
    }

    public Task ConnectAsync(string rawHostUrl, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Uri wsUri = BuildWebSocketUri(rawHostUrl);
        return StartLoopAsync(wsUri, cancellationToken);
    }

    private async Task StartLoopAsync(Uri wsUri, CancellationToken cancellationToken)
    {
        await DisconnectAsync();
        RemoteWsUri = wsUri;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runTask = RunReconnectLoopAsync(wsUri, _cts.Token);
    }

    public async Task DisconnectAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            if (_runTask is not null)
            {
                try { await _runTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                _runTask = null;
            }
            _cts.Dispose();
            _cts = null;
        }
        SetState(ClipboardSyncState.Disconnected, null);
    }

    public void SendAdd(string text, string? note, string sourceDevice) =>
        Enqueue(new ClipboardWsInboundMessage { Type = "add", Text = text, Note = note, SourceDevice = sourceDevice });

    public void SendDelete(string id) =>
        Enqueue(new ClipboardWsInboundMessage { Type = "delete", Id = id });

    public void SendDeleteMany(string[] ids) =>
        Enqueue(new ClipboardWsInboundMessage { Type = "deleteMany", Ids = ids });

    public void SendTogglePin(string id, bool isPinned) =>
        Enqueue(new ClipboardWsInboundMessage { Type = "togglePin", Id = id, IsPinned = isPinned });

    public void SendRefresh() =>
        Enqueue(new ClipboardWsInboundMessage { Type = "refresh" });

    private void Enqueue(ClipboardWsInboundMessage msg)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(msg, ClipboardJsonContext.Default.ClipboardWsInboundMessage);
        _outbound.Writer.TryWrite(bytes);
    }

    private async Task RunReconnectLoopAsync(Uri wsUri, CancellationToken ct)
    {
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(ClipboardSyncState.Connecting, attempt == 0 ? $"正在连接 {wsUri.Authority}..." : $"正在重连 {wsUri.Authority} (第 {attempt + 1} 次)...");
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                await ws.ConnectAsync(wsUri, ct);
                attempt = 0;
                SetState(ClipboardSyncState.Connected, $"已实时同步: {wsUri.Authority}");

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task writer = RunWriterLoopAsync(ws, connCts.Token);
                try
                {
                    await RunReaderLoopAsync(ws, connCts.Token);
                }
                finally
                {
                    await connCts.CancelAsync();
                    try { await writer; } catch { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                attempt++;
                int delayMs = Math.Min(15_000, 1000 * (1 << Math.Min(attempt - 1, 4)));
                SetState(ClipboardSyncState.Disconnected, $"连接断开 ({ex.Message})，{delayMs / 1000}s 后重试...");
                try { await Task.Delay(delayMs, ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        SetState(ClipboardSyncState.Disconnected, null);
    }

    private async Task RunWriterLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            await foreach (byte[] msg in _outbound.Reader.ReadAllAsync(ct))
            {
                if (ws.State != WebSocketState.Open)
                    break;
                await ws.SendAsync(msg, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private async Task RunReaderLoopAsync(ClientWebSocket ws, CancellationToken ct)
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

                if (ms.Length + res.Count > 4 * 1024 * 1024)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                DispatchServerFrame(ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
                ms.SetLength(0);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void DispatchServerFrame(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8.ToArray());
            if (!doc.RootElement.TryGetProperty("type", out JsonElement typeEl))
                return;

            string? msgType = typeEl.GetString();
            if (!doc.RootElement.TryGetProperty("data", out JsonElement dataEl))
                return;

            switch (msgType)
            {
                case "snapshot":
                {
                    List<ClipboardItem>? list = dataEl.Deserialize(ClipboardJsonContext.Default.ListClipboardItem);
                    if (list is not null)
                        SnapshotReceived?.Invoke(list);
                    break;
                }
                case "item:added":
                case "item:updated":
                {
                    ClipboardItem? item = dataEl.Deserialize(ClipboardJsonContext.Default.ClipboardItem);
                    if (item is not null)
                        ItemUpserted?.Invoke(item);
                    break;
                }
                case "item:deleted":
                {
                    string? id = dataEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        ItemsDeleted?.Invoke([id]);
                    break;
                }
                case "items:deleted":
                {
                    if (dataEl.ValueKind == JsonValueKind.Array)
                    {
                        var parsed = new List<string>(dataEl.GetArrayLength());
                        foreach (JsonElement el in dataEl.EnumerateArray())
                        {
                            string? s = el.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                                parsed.Add(s);
                        }
                        if (parsed.Count > 0)
                            ItemsDeleted?.Invoke([.. parsed]);
                    }
                    break;
                }
            }
        }
        catch
        {
            // Ignore malformed frames
        }
    }

    private void SetState(ClipboardSyncState next, string? detail)
    {
        _state = next;
        StateChanged?.Invoke(next, detail);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync();
        _outbound.Writer.TryComplete();
    }
}
