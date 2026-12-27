using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Homealo.Clipboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Homealo.Host.Core;

/// <summary>
/// Real-time WebSocket (/ws/clipboard) and no-cache REST (/api/clipboard/*) host adapter for ClipboardService.
/// Uses per-client bounded Channels to avoid slow-receiver blocking or double-close races.
/// </summary>
public sealed class ClipboardWebAdapter : IAsyncDisposable
{
    private sealed class WsPeer(long id, WebSocket socket)
    {
        public long Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public Channel<ReadOnlyMemory<byte>> Outbound { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

        public void Enqueue(ReadOnlyMemory<byte> payload) => Outbound.Writer.TryWrite(payload);
        public void Complete() => Outbound.Writer.TryComplete();
    }

    private readonly ClipboardService _service;
    private readonly ConcurrentDictionary<long, WsPeer> _peers = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _nextPeerId;
    private bool _disposed;

    public int ConnectedClients => _peers.Count;

    public ClipboardWebAdapter(ClipboardService service)
    {
        _service = service;
        _service.ItemUpserted += OnItemUpserted;
        _service.ItemsDeleted += OnItemsDeleted;
        _service.SnapshotReplaced += OnSnapshotReplaced;
    }

    public void MapEndpoints(WebApplication app)
    {
        app.Map("/ws/clipboard", HandleWebSocketAsync);

        app.MapGet("/api/clipboard", async context =>
        {
            SetNoCache(context);
            await WriteJsonAsync(context, new ClipboardListResponseDto(true, _service.GetAll()), ClipboardJsonContext.Default.ClipboardListResponseDto);
        });

        app.MapPost("/api/clipboard", async context =>
        {
            SetNoCache(context);
            ClipboardAddRequest? req = await ReadJsonAsync(context, ClipboardJsonContext.Default.ClipboardAddRequest);
            if (req is null || string.IsNullOrWhiteSpace(req.Text))
            {
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(false, null, 0, "请输入要保存的内容"), ClipboardJsonContext.Default.ClipboardMutationResponseDto, StatusCodes.Status400BadRequest);
                return;
            }

            try
            {
                string source = !string.IsNullOrWhiteSpace(req.SourceDevice)
                    ? req.SourceDevice
                    : context.Connection.RemoteIpAddress?.ToString() ?? "LAN";
                ClipboardItem item = _service.AddOrBump(req.Text, req.Note, source);
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(true, item, 1), ClipboardJsonContext.Default.ClipboardMutationResponseDto);
            }
            catch (ArgumentException ex)
            {
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(false, null, 0, ex.Message), ClipboardJsonContext.Default.ClipboardMutationResponseDto, StatusCodes.Status400BadRequest);
            }
        });

        app.MapPost("/api/clipboard/pin", async context =>
        {
            SetNoCache(context);
            ClipboardPinRequest? req = await ReadJsonAsync(context, ClipboardJsonContext.Default.ClipboardPinRequest);
            if (req is null || string.IsNullOrWhiteSpace(req.Id))
            {
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(false, null, 0, "缺少条目 ID"), ClipboardJsonContext.Default.ClipboardMutationResponseDto, StatusCodes.Status400BadRequest);
                return;
            }

            ClipboardItem? item = _service.TogglePin(req.Id, req.IsPinned);
            if (item is null)
            {
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(false, null, 0, "记录不存在"), ClipboardJsonContext.Default.ClipboardMutationResponseDto, StatusCodes.Status404NotFound);
                return;
            }

            await WriteJsonAsync(context, new ClipboardMutationResponseDto(true, item, 1), ClipboardJsonContext.Default.ClipboardMutationResponseDto);
        });

        app.MapDelete("/api/clipboard/{id}", async (HttpContext context, string id) =>
        {
            SetNoCache(context);
            bool deleted = _service.Delete(id);
            await WriteJsonAsync(context, new ClipboardMutationResponseDto(true, null, deleted ? 1 : 0), ClipboardJsonContext.Default.ClipboardMutationResponseDto);
        });

        app.MapPost("/api/clipboard/delete-many", async context =>
        {
            SetNoCache(context);
            ClipboardDeleteManyRequest? req = await ReadJsonAsync(context, ClipboardJsonContext.Default.ClipboardDeleteManyRequest);
            int removed = req?.Ids is { Length: > 0 } ? _service.DeleteMany(req.Ids) : 0;
            await WriteJsonAsync(context, new ClipboardMutationResponseDto(true, null, removed), ClipboardJsonContext.Default.ClipboardMutationResponseDto);
        });

        app.MapPost("/api/clipboard/clean-expired", async context =>
        {
            SetNoCache(context);
            (int removed, _) = _service.DeleteExpired();
            await WriteJsonAsync(context, new ClipboardMutationResponseDto(true, null, removed), ClipboardJsonContext.Default.ClipboardMutationResponseDto);
        });

        app.MapPost("/api/clipboard/import-legacy", async context =>
        {
            SetNoCache(context);
            ClipboardImportRequest? req = await ReadJsonAsync(context, ClipboardJsonContext.Default.ClipboardImportRequest);
            if (req is null)
            {
                await WriteJsonAsync(context, new ClipboardMutationResponseDto(false, null, 0, "无效的导入数据"), ClipboardJsonContext.Default.ClipboardMutationResponseDto, StatusCodes.Status400BadRequest);
                return;
            }
            ClipboardImportResultDto res = _service.ImportLegacyItems(req.Items);
            await WriteJsonAsync(context, res, ClipboardJsonContext.Default.ClipboardImportResultDto);
        });
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using WebSocket ws = await context.WebSockets.AcceptWebSocketAsync();
        long peerId = Interlocked.Increment(ref _nextPeerId);
        var peer = new WsPeer(peerId, ws);
        _peers[peerId] = peer;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdownCts.Token);
        peer.Enqueue(Serialize("snapshot", _service.GetAll(), ClipboardJsonContext.Default.ClipboardWsEnvelopeListClipboardItem));

        Task writer = RunWriterLoopAsync(peer, cts.Token);
        try
        {
            await RunReaderLoopAsync(peer, context.Connection.RemoteIpAddress?.ToString() ?? "LAN", cts.Token);
        }
        finally
        {
            _peers.TryRemove(peerId, out _);
            peer.Complete();
            await cts.CancelAsync();
            try { await writer; } catch { }
        }
    }

    private static async Task RunWriterLoopAsync(WsPeer peer, CancellationToken ct)
    {
        try
        {
            await foreach (ReadOnlyMemory<byte> msg in peer.Outbound.Reader.ReadAllAsync(ct))
            {
                if (peer.Socket.State != WebSocketState.Open)
                    break;
                await peer.Socket.SendAsync(msg, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task RunReaderLoopAsync(WsPeer peer, string remoteIp, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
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

                if (ms.Length + res.Count > 512 * 1024)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                HandleInbound(peer, remoteIp, ms.GetBuffer().AsSpan().Slice(0, (int)ms.Length));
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

    private void HandleInbound(WsPeer peer, string remoteIp, ReadOnlySpan<byte> utf8)
    {
        ClipboardWsInboundMessage? msg;
        try { msg = JsonSerializer.Deserialize(utf8, ClipboardJsonContext.Default.ClipboardWsInboundMessage); }
        catch { return; }

        if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
            return;

        switch (msg.Type)
        {
            case "add":
                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    try
                    {
                        string src = string.IsNullOrWhiteSpace(msg.SourceDevice) ? remoteIp : msg.SourceDevice;
                        _service.AddOrBump(msg.Text, msg.Note, src);
                    }
                    catch { }
                }
                break;

            case "delete":
                if (!string.IsNullOrWhiteSpace(msg.Id))
                    _service.Delete(msg.Id);
                break;

            case "deleteMany":
                if (msg.Ids is { Length: > 0 })
                    _service.DeleteMany(msg.Ids);
                break;

            case "togglePin":
                if (!string.IsNullOrWhiteSpace(msg.Id) && msg.IsPinned is { } pin)
                    _service.TogglePin(msg.Id, pin);
                break;

            case "refresh":
                peer.Enqueue(Serialize("snapshot", _service.GetAll(), ClipboardJsonContext.Default.ClipboardWsEnvelopeListClipboardItem));
                break;
        }
    }

    private void OnItemUpserted(ClipboardItem item) =>
        Broadcast(Serialize("item:added", item, ClipboardJsonContext.Default.ClipboardWsEnvelopeClipboardItem));

    private void OnItemsDeleted(string[] ids) =>
        Broadcast(Serialize("items:deleted", ids, ClipboardJsonContext.Default.ClipboardWsEnvelopeStringArray));

    private void OnSnapshotReplaced(List<ClipboardItem> snapshot) =>
        Broadcast(Serialize("snapshot", snapshot, ClipboardJsonContext.Default.ClipboardWsEnvelopeListClipboardItem));

    private void Broadcast(ReadOnlyMemory<byte> payload)
    {
        if (_disposed || _peers.IsEmpty)
            return;
        foreach (WsPeer peer in _peers.Values)
            peer.Enqueue(payload);
    }

    private static ReadOnlyMemory<byte> Serialize<T>(string type, T data, JsonTypeInfo<ClipboardWsEnvelope<T>> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(new ClipboardWsEnvelope<T>(type, data), typeInfo);

    private static void SetNoCache(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
    }

    private static async Task WriteJsonAsync<T>(HttpContext context, T value, JsonTypeInfo<T> typeInfo, int statusCode = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo)
    {
        if (context.Request.ContentLength is 0)
            return default;
        try { return await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted); }
        catch (JsonException) { return default; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _service.ItemUpserted -= OnItemUpserted;
        _service.ItemsDeleted -= OnItemsDeleted;
        _service.SnapshotReplaced -= OnSnapshotReplaced;

        await _shutdownCts.CancelAsync();
        foreach (WsPeer peer in _peers.Values)
            peer.Complete();
        _peers.Clear();
        _shutdownCts.Dispose();
    }
}
