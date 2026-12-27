using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Homealo.Video;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Homealo.Host.Core;

/// <summary>
/// Slim Kestrel host adapter for Homealo.Video:
/// - REST library &amp; watch-progress endpoints (/api/video/*)
/// - Real-time cross-device progress sync (/ws/video) using bounded Channels
/// - RFC 9110 HTTP Range (206 Partial Content / 416) zero-copy streaming (/media/stream/{id})
/// - External subtitle streaming with optional on-the-fly SRT->WebVTT conversion (/media/sub/{id})
/// - Local poster / offline ffmpeg thumbnail endpoint (/media/poster/{id})
/// - Dynamic .m3u8 playlist generation (/api/video/playlist.m3u8)
/// </summary>
public sealed class VideoWebAdapter : IAsyncDisposable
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

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly VideoLibraryService _service;
    private readonly ConcurrentDictionary<long, WsPeer> _peers = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _nextPeerId;
    private bool _disposed;

    public int ConnectedClients => _peers.Count;

    public VideoWebAdapter(VideoLibraryService service)
    {
        _service = service;
        _service.ProgressUpserted += OnProgressUpserted;
        _service.ProgressDeleted += OnProgressDeleted;
        _service.ProgressCleared += OnProgressCleared;
        _service.LibraryScanned += OnLibraryScanned;
    }

    public void MapEndpoints(WebApplication app)
    {
        app.Map("/ws/video", HandleWebSocketAsync);

        app.MapGet("/api/video/library", async context =>
        {
            SetNoCache(context);
            bool? filterJunk = null;
            if (bool.TryParse(context.Request.Query["filterJunk"], out bool fj))
                filterJunk = fj;

            VideoLibrarySnapshot snap = _service.GetLocalSnapshot(filterJunk);
            var dto = new VideoLibraryResponseDto(
                Ok: true,
                ScannedAtUtc: snap.ScannedAtUtc,
                SourceKind: snap.SourceKind,
                SourceSummary: snap.SourceSummary,
                Items: snap.Items,
                Series: snap.Series,
                Movies: snap.Movies,
                Progress: snap.Progress);
            await WriteJsonAsync(context, dto, VideoJsonContext.Default.VideoLibraryResponseDto);
        });

        app.MapPost("/api/video/scan", async context =>
        {
            SetNoCache(context);
            VideoScanResponseDto res = await _service.ScanLocalLibraryAsync(context.RequestAborted);
            await WriteJsonAsync(context, res, VideoJsonContext.Default.VideoScanResponseDto);
        });

        app.MapGet("/api/video/progress", async context =>
        {
            SetNoCache(context);
            await WriteJsonAsync(context, new VideoProgressListDto(true, _service.GetAllProgress()), VideoJsonContext.Default.VideoProgressListDto);
        });

        app.MapPost("/api/video/progress", async context =>
        {
            SetNoCache(context);
            VideoProgressUpsertRequest? req = await ReadJsonAsync(context, VideoJsonContext.Default.VideoProgressUpsertRequest);
            if (req is null || string.IsNullOrWhiteSpace(req.ProgressKey))
            {
                await WriteJsonAsync(
                    context,
                    new VideoProgressMutationResponseDto(false, null, 0, "缺少 progressKey"),
                    VideoJsonContext.Default.VideoProgressMutationResponseDto,
                    StatusCodes.Status400BadRequest);
                return;
            }

            string device = !string.IsNullOrWhiteSpace(req.SourceDevice)
                ? req.SourceDevice
                : context.Connection.RemoteIpAddress?.ToString() ?? "LAN";

            VideoProgressRecord saved = await _service.RecordProgressAsync(req with { SourceDevice = device }, context.RequestAborted);
            await WriteJsonAsync(
                context,
                new VideoProgressMutationResponseDto(true, saved, 1),
                VideoJsonContext.Default.VideoProgressMutationResponseDto);
        });

        app.MapDelete("/api/video/progress/{*key}", async (HttpContext context, string key) =>
        {
            SetNoCache(context);
            string decoded = Uri.UnescapeDataString(key);
            bool removed = await _service.DeleteProgressAsync(decoded, context.RequestAborted);
            await WriteJsonAsync(
                context,
                new VideoProgressMutationResponseDto(true, null, removed ? 1 : 0),
                VideoJsonContext.Default.VideoProgressMutationResponseDto);
        });

        app.MapPost("/api/video/progress/clear", async context =>
        {
            SetNoCache(context);
            int removed = await _service.ClearProgressAsync(context.RequestAborted);
            await WriteJsonAsync(
                context,
                new VideoProgressMutationResponseDto(true, null, removed),
                VideoJsonContext.Default.VideoProgressMutationResponseDto);
        });

        app.MapGet("/api/video/playlist.m3u8", async context =>
        {
            SetNoCache(context);
            string baseUrl = $"{context.Request.Scheme}://{context.Request.Host}";
            string? id = context.Request.Query["id"].FirstOrDefault();
            string? seriesKey = context.Request.Query["series"].FirstOrDefault();

            VideoLibrarySnapshot snap = _service.GetLocalSnapshot();
            IEnumerable<VideoItem> selected;
            if (!string.IsNullOrWhiteSpace(id))
            {
                VideoItem? single = _service.ResolveLocalItemById(id);
                selected = single is not null ? [single] : [];
            }
            else if (!string.IsNullOrWhiteSpace(seriesKey))
            {
                VideoSeriesGroup? group = snap.Series.FirstOrDefault(s => string.Equals(s.SeriesKey, seriesKey, StringComparison.OrdinalIgnoreCase));
                selected = group?.Episodes ?? [];
            }
            else
            {
                selected = snap.Items.Where(static x => x.Kind == MediaEntryKind.Video && !x.IsJunk);
            }

            string m3u8 = VideoMediaHelpers.BuildM3u8Playlist(selected, baseUrl);
            context.Response.ContentType = "application/vnd.apple.mpegurl; charset=utf-8";
            context.Response.Headers.ContentDisposition = "inline; filename=\"homealo-playlist.m3u8\"";
            byte[] bytes = Utf8NoBom.GetBytes(m3u8);
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
        });

        app.MapMethods("/media/stream/{id}", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context, string id) =>
        {
            VideoItem? item = _service.ResolveLocalItemById(id);
            if (item is null ||
                string.IsNullOrWhiteSpace(item.LocalFilePath) ||
                !_service.IsPathInsideConfiguredLibraries(item.LocalFilePath) ||
                !File.Exists(item.LocalFilePath))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string contentType = VideoMediaHelpers.GetMimeTypeForExtension(item.Extension);
            await ServeFileWithRangeSupportAsync(context, item.LocalFilePath, contentType, cachePublic: false, context.RequestAborted);
        });

        app.MapMethods("/media/sub/{id}", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context, string id) =>
        {
            VideoItem? item = _service.ResolveLocalItemById(id);
            if (item is null || item.Subtitles.Length == 0)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            int trackIndex = 0;
            if (int.TryParse(context.Request.Query["track"].FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedIdx) &&
                parsedIdx >= 0 && parsedIdx < item.Subtitles.Length)
            {
                trackIndex = parsedIdx;
            }

            VideoSubtitleTrack track = item.Subtitles[trackIndex];
            if (string.IsNullOrWhiteSpace(track.LocalPath) ||
                !_service.IsPathInsideConfiguredLibraries(track.LocalPath) ||
                !File.Exists(track.LocalPath))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string? format = context.Request.Query["format"].FirstOrDefault();
            if (string.Equals(format, "vtt", StringComparison.OrdinalIgnoreCase) &&
                track.Extension.Equals("srt", StringComparison.OrdinalIgnoreCase))
            {
                string srt = await File.ReadAllTextAsync(track.LocalPath, context.RequestAborted);
                string vtt = VideoMediaHelpers.ConvertSrtToWebVtt(srt);
                byte[] bytes = Utf8NoBom.GetBytes(vtt);
                context.Response.ContentType = "text/vtt; charset=utf-8";
                context.Response.ContentLength = bytes.Length;
                if (!HttpMethods.IsHead(context.Request.Method))
                    await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                return;
            }

            string contentType = VideoMediaHelpers.GetMimeTypeForExtension(track.Extension);
            await ServeFileWithRangeSupportAsync(context, track.LocalPath, contentType, cachePublic: false, context.RequestAborted);
        });

        app.MapMethods("/media/poster/{id}", [HttpMethods.Get, HttpMethods.Head], async (HttpContext context, string id) =>
        {
            string? posterPath = await _service.ResolveOrGeneratePosterFileAsync(id, context.RequestAborted);
            if (string.IsNullOrWhiteSpace(posterPath) || !File.Exists(posterPath))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string ext = MediaTitleParser.GetExtensionNoDot(posterPath);
            string contentType = VideoMediaHelpers.GetMimeTypeForExtension(ext);
            await ServeFileWithRangeSupportAsync(context, posterPath, contentType, cachePublic: true, context.RequestAborted);
        });
    }

    /// <summary>
    /// RFC 9110 single-range HTTP file streamer (supports 200 OK, 206 Partial Content, 304 Not Modified, 416 Range Not Satisfiable,
    /// HEAD, and zero-copy Kestrel SendFileAsync without needing full MVC/logging DI).
    /// </summary>
    internal static async Task ServeFileWithRangeSupportAsync(
        HttpContext context,
        string filePath,
        string contentType,
        bool cachePublic,
        CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        long totalLength = fi.Length;
        DateTimeOffset lastModified = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
        // Truncate sub-second ticks per HTTP date precision
        lastModified = new DateTimeOffset(lastModified.Year, lastModified.Month, lastModified.Day, lastModified.Hour, lastModified.Minute, lastModified.Second, TimeSpan.Zero);
        string etag = $"\"{fi.LastWriteTimeUtc.Ticks:x}-{totalLength:x}\"";

        context.Response.Headers.AcceptRanges = "bytes";
        context.Response.Headers.ETag = etag;
        context.Response.Headers.LastModified = lastModified.ToString("R", CultureInfo.InvariantCulture);
        context.Response.Headers.CacheControl = cachePublic ? "public, max-age=3600" : "no-cache";
        context.Response.ContentType = contentType;

        // Conditional GET (304)
        string? ifNoneMatch = context.Request.Headers.IfNoneMatch.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
            (string.Equals(ifNoneMatch.Trim(), etag, StringComparison.Ordinal) || ifNoneMatch.Trim() == "*"))
        {
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        string? rangeHeaderRaw = context.Request.Headers.Range.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rangeHeaderRaw))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentLength = totalLength;
            if (!HttpMethods.IsHead(context.Request.Method) && totalLength > 0)
                await context.Response.SendFileAsync(filePath, 0, totalLength, ct);
            return;
        }

        if (!TryResolveSingleByteRange(rangeHeaderRaw, totalLength, out long start, out long end, out bool invalidRange))
        {
            if (invalidRange)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers.ContentRange = $"bytes */{totalLength}";
                return;
            }

            // Malformed or non-bytes unit: serve full 200 OK per RFC 9110
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentLength = totalLength;
            if (!HttpMethods.IsHead(context.Request.Method) && totalLength > 0)
                await context.Response.SendFileAsync(filePath, 0, totalLength, ct);
            return;
        }

        long length = end - start + 1;
        context.Response.StatusCode = StatusCodes.Status206PartialContent;
        context.Response.Headers.ContentRange = $"bytes {start}-{end}/{totalLength}";
        context.Response.ContentLength = length;

        if (!HttpMethods.IsHead(context.Request.Method) && length > 0)
            await context.Response.SendFileAsync(filePath, start, length, ct);
    }

    internal static bool TryResolveSingleByteRange(
        string rangeHeaderRaw,
        long totalLength,
        out long start,
        out long end,
        out bool unsatisfiable)
    {
        start = 0;
        end = 0;
        unsatisfiable = false;

        if (!RangeHeaderValue.TryParse(rangeHeaderRaw, out RangeHeaderValue? parsed) ||
            !string.Equals(parsed.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase) ||
            parsed.Ranges.Count == 0)
        {
            return false;
        }

        if (totalLength <= 0)
        {
            unsatisfiable = true;
            return false;
        }

        RangeItemHeaderValue range = parsed.Ranges.First();
        if (range.From is { } from)
        {
            if (from < 0 || from >= totalLength)
            {
                unsatisfiable = true;
                return false;
            }

            long to = range.To is { } explicitTo ? Math.Min(explicitTo, totalLength - 1) : totalLength - 1;
            if (to < from)
            {
                unsatisfiable = true;
                return false;
            }

            start = from;
            end = to;
            return true;
        }

        if (range.To is { } suffixLen)
        {
            if (suffixLen <= 0)
            {
                unsatisfiable = true;
                return false;
            }

            long actualLen = Math.Min(suffixLen, totalLength);
            start = totalLength - actualLen;
            end = totalLength - 1;
            return true;
        }

        unsatisfiable = true;
        return false;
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
        peer.Enqueue(Serialize("snapshot", _service.GetAllProgress(), VideoJsonContext.Default.VideoWsEnvelopeListVideoProgressRecord));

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

                if (ms.Length + res.Count > 256 * 1024)
                {
                    ms.SetLength(0);
                    continue;
                }

                ms.Write(buffer, 0, res.Count);
                if (!res.EndOfMessage)
                    continue;

                await HandleInboundAsync(peer, remoteIp, ms.GetBuffer().AsMemory(0, (int)ms.Length), ct);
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

    private async Task HandleInboundAsync(WsPeer peer, string remoteIp, ReadOnlyMemory<byte> utf8, CancellationToken ct)
    {
        VideoWsInboundMessage? msg;
        try { msg = JsonSerializer.Deserialize(utf8.Span, VideoJsonContext.Default.VideoWsInboundMessage); }
        catch { return; }

        if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
            return;

        switch (msg.Type)
        {
            case "upsertProgress" when msg.Progress is not null && !string.IsNullOrWhiteSpace(msg.Progress.ProgressKey):
                string device = string.IsNullOrWhiteSpace(msg.Progress.SourceDevice) ? remoteIp : msg.Progress.SourceDevice;
                await _service.RecordProgressAsync(msg.Progress with { SourceDevice = device }, ct);
                break;

            case "deleteProgress" when !string.IsNullOrWhiteSpace(msg.ProgressKey):
                await _service.DeleteProgressAsync(msg.ProgressKey, ct);
                break;

            case "clearProgress":
                await _service.ClearProgressAsync(ct);
                break;

            case "refresh":
                peer.Enqueue(Serialize("snapshot", _service.GetAllProgress(), VideoJsonContext.Default.VideoWsEnvelopeListVideoProgressRecord));
                break;
        }
    }

    private void OnProgressUpserted(VideoProgressRecord record) =>
        Broadcast(Serialize("progress:updated", record, VideoJsonContext.Default.VideoWsEnvelopeVideoProgressRecord));

    private void OnProgressDeleted(string key) =>
        Broadcast(Serialize("progress:deleted", key, VideoJsonContext.Default.VideoWsEnvelopeString));

    private void OnProgressCleared() =>
        Broadcast(Serialize("progress:cleared", "all", VideoJsonContext.Default.VideoWsEnvelopeString));

    private void OnLibraryScanned(VideoScanResponseDto summary) =>
        Broadcast(Serialize("library:updated", summary, VideoJsonContext.Default.VideoWsEnvelopeVideoScanResponseDto));

    private void Broadcast(ReadOnlyMemory<byte> payload)
    {
        if (_disposed || _peers.IsEmpty)
            return;
        foreach (WsPeer peer in _peers.Values)
            peer.Enqueue(payload);
    }

    private static ReadOnlyMemory<byte> Serialize<T>(string type, T data, JsonTypeInfo<VideoWsEnvelope<T>> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(new VideoWsEnvelope<T>(type, data), typeInfo);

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

        _service.ProgressUpserted -= OnProgressUpserted;
        _service.ProgressDeleted -= OnProgressDeleted;
        _service.ProgressCleared -= OnProgressCleared;
        _service.LibraryScanned -= OnLibraryScanned;

        await _shutdownCts.CancelAsync();
        foreach (WsPeer peer in _peers.Values)
            peer.Complete();
        _peers.Clear();
        _shutdownCts.Dispose();
    }
}
