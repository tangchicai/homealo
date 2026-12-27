using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Homealo.Core;

namespace Homealo.Video;

public sealed record VideoPlayRequest(
    VideoItem Item,
    string MediaTarget,
    string? SubtitleTarget,
    double? StartSeconds);

public sealed record VideoPlaybackState(
    VideoItem Item,
    double PositionSeconds,
    double DurationSeconds,
    bool IsPlaying,
    bool IsCompleted,
    string StatusText);

/// <summary>
/// Pluggable video player abstraction (currently implemented by MpvIpcPlayerAdapter on Desktop and
/// ExternalMpvPlayerAdapter on Android; designed so an embedded libmpv adapter can plug in later).
/// </summary>
public interface IVideoPlayerAdapter : IAsyncDisposable
{
    string Name { get; }
    bool SupportsLiveProgressPolling { get; }

    Task<(bool Launched, string Message)> PlayAsync(
        VideoPlayRequest request,
        Func<VideoPlaybackState, Task>? onProgressAsync = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pure-managed, zero-reflection MPV JSON IPC client (Windows Named Pipe &amp; Linux Unix Domain Socket).
/// Runs a continuous background reader so unsolicited MPV events never stall the pipe buffer or deadlock writes,
/// and correlates replies by request_id.
/// </summary>
public sealed class MpvJsonIpcClient : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _stream;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<double?>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoopTask;
    private int _nextRequestId = 100;
    private bool _disposed;

    public MpvJsonIpcClient(Stream stream)
    {
        _stream = stream;
        _reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    public static string ExtractWindowsPipeName(string ipcServerPath)
    {
        const string prefix = @"\\.\pipe\";
        string trimmed = ipcServerPath.Trim();
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..]
            : trimmed;
    }

    public static async Task<MpvJsonIpcClient> ConnectAsync(string ipcServerPath, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            string pipeName = ExtractWindowsPipeName(ipcServerPath);
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync((int)Math.Clamp(connectTimeout.TotalMilliseconds, 100, 10_000), cancellationToken);
                return new MpvJsonIpcClient(pipe);
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(connectTimeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(ipcServerPath), timeoutCts.Token);
            return new MpvJsonIpcClient(new NetworkStream(socket, ownsSocket: true));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<double?> GetDoublePropertyAsync(string propertyName, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int reqId = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reqId] = tcs;

        using CancellationTokenRegistration reg = cancellationToken.Register(static state =>
        {
            ((TaskCompletionSource<double?>)state!).TrySetCanceled();
        }, tcs);

        try
        {
            string commandJson = $"{{\"command\":[\"get_property\",\"{propertyName}\"],\"request_id\":{reqId}}}\n";
            byte[] bytes = Utf8NoBom.GetBytes(commandJson);

            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await _stream.WriteAsync(bytes, cancellationToken);
                await _stream.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }

            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(reqId, out _);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line = await _reader.ReadLineAsync(_cts.Token);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (TryParseAnyPropertyDoubleResponse(line, out int reqId, out double? value) &&
                    _pending.TryRemove(reqId, out TaskCompletionSource<double?>? tcs))
                {
                    tcs.TrySetResult(value);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            foreach ((int key, TaskCompletionSource<double?> tcs) in _pending)
            {
                if (_pending.TryRemove(key, out _))
                    tcs.TrySetResult(null);
            }
        }
    }

    public static bool TryParsePropertyDoubleResponse(string jsonLine, int expectedRequestId, out bool matchedRequestId, out double? value)
    {
        if (TryParseAnyPropertyDoubleResponse(jsonLine, out int reqId, out value) && reqId == expectedRequestId)
        {
            matchedRequestId = true;
            return true;
        }
        matchedRequestId = false;
        value = null;
        return false;
    }

    public static bool TryParseAnyPropertyDoubleResponse(string jsonLine, out int requestId, out double? value)
    {
        requestId = 0;
        value = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonLine);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("request_id", out JsonElement idEl) || !idEl.TryGetInt32(out requestId))
                return false;

            if (root.TryGetProperty("error", out JsonElement errEl) &&
                !string.Equals(errEl.GetString(), "success", StringComparison.OrdinalIgnoreCase))
                return true;

            if (root.TryGetProperty("data", out JsonElement dataEl) &&
                dataEl.ValueKind == JsonValueKind.Number &&
                dataEl.TryGetDouble(out double d) &&
                double.IsFinite(d))
            {
                value = d;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { await _cts.CancelAsync(); } catch { }
        try { await _stream.DisposeAsync(); } catch { }
        try { await _readLoopTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        _reader.Dispose();
        _writeLock.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Desktop native MPV adapter that preserves user mpv.conf (Dolby Vision vo=gpu-next, etc.) and attaches
/// --input-ipc-server to poll time-pos/duration every 3 seconds for automatic cross-device watch progress sync.
/// </summary>
public sealed class MpvIpcPlayerAdapter : IVideoPlayerAdapter
{
    private readonly DesktopMpvLauncher _launcher;
    private readonly TimeSpan _pollInterval;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _activeSessionCts;
    private Task? _activeMonitorTask;

    public string Name => "Native MPV (JSON IPC)";
    public bool SupportsLiveProgressPolling => true;

    public MpvIpcPlayerAdapter(DesktopMpvLauncher launcher, TimeSpan? pollInterval = null)
    {
        _launcher = launcher;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(3);
    }

    public static string CreateIpcServerEndpoint()
    {
        string id = Guid.NewGuid().ToString("N")[..12];
        return OperatingSystem.IsWindows()
            ? $@"\\.\pipe\homealo-mpv-{id}"
            : Path.Combine(Path.GetTempPath(), $"homealo-mpv-{id}.sock");
    }

    public async Task<(bool Launched, string Message)> PlayAsync(
        VideoPlayRequest request,
        Func<VideoPlaybackState, Task>? onProgressAsync = null,
        CancellationToken cancellationToken = default)
    {
        string ipcPath = CreateIpcServerEndpoint();
        var launchReq = new MpvLaunchRequest(
            MediaUrl: request.MediaTarget,
            Title: request.Item.CleanTitle,
            SubtitleUrl: request.SubtitleTarget,
            StartSeconds: request.StartSeconds,
            IpcServerName: ipcPath);

        Process? proc = _launcher.StartProcess(launchReq, out string message);
        if (proc is null)
            return (false, message);

        // Cancel any previous IPC monitor (leaves prior MPV window untouched if user keeps multiple windows)
        CancellationTokenSource sessionCts = new();
        lock (_gate)
        {
            _activeSessionCts?.Cancel();
            _activeSessionCts?.Dispose();
            _activeSessionCts = sessionCts;
            _activeMonitorTask = MonitorSessionAsync(proc, ipcPath, request.Item, onProgressAsync, sessionCts.Token);
        }

        if (onProgressAsync is not null)
        {
            await onProgressAsync(new VideoPlaybackState(
                request.Item,
                request.StartSeconds ?? 0,
                0,
                IsPlaying: true,
                IsCompleted: false,
                StatusText: $"已启动 MPV：{request.Item.CleanTitle}（等待 IPC 进度连接…）"));
        }

        return (true, $"{message} · 已启用 JSON IPC 自动续播同步");
    }

    private async Task MonitorSessionAsync(
        Process proc,
        string ipcPath,
        VideoItem item,
        Func<VideoPlaybackState, Task>? onProgressAsync,
        CancellationToken ct)
    {
        double lastPos = 0;
        double lastDur = 0;
        MpvJsonIpcClient? ipc = null;

        try
        {
            // Retry connecting while MPV initializes its window and IPC pipe (up to 15s)
            for (int attempt = 0; attempt < 60 && !ct.IsCancellationRequested && !proc.HasExited; attempt++)
            {
                try
                {
                    ipc = await MpvJsonIpcClient.ConnectAsync(ipcPath, TimeSpan.FromMilliseconds(350), ct);
                    break;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    await Task.Delay(250, ct);
                }
            }

            if (ipc is null)
                return;

            while (!ct.IsCancellationRequested && !proc.HasExited)
            {
                try
                {
                    double? pos = await ipc.GetDoublePropertyAsync("time-pos", ct);
                    double? dur = await ipc.GetDoublePropertyAsync("duration", ct);

                    if (pos is { } p && p >= 0) lastPos = p;
                    if (dur is { } d && d > 0) lastDur = d;

                    if (onProgressAsync is not null && (lastPos > 0 || lastDur > 0))
                    {
                        bool completed = VideoProgressRecord.ComputeWatched(lastPos, lastDur);
                        await onProgressAsync(new VideoPlaybackState(
                            item,
                            lastPos,
                            lastDur,
                            IsPlaying: true,
                            IsCompleted: completed,
                            StatusText: $"MPV 播放中：{item.CleanTitle} · {FormatDuration(lastPos)} / {FormatDuration(lastDur)}"));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    if (proc.HasExited)
                        break;
                }

                await Task.Delay(_pollInterval, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ipc is not null)
            {
                try { await ipc.DisposeAsync(); } catch { }
            }

            if (onProgressAsync is not null)
            {
                try
                {
                    bool completed = VideoProgressRecord.ComputeWatched(lastPos, lastDur);
                    await onProgressAsync(new VideoPlaybackState(
                        item,
                        lastPos,
                        lastDur,
                        IsPlaying: false,
                        IsCompleted: completed,
                        StatusText: lastPos > 5
                            ? $"MPV 已退出 · 已保存进度 {FormatDuration(lastPos)}{(lastDur > 0 ? " / " + FormatDuration(lastDur) : string.Empty)}"
                            : "MPV 已退出"));
                }
                catch { }
            }

            proc.Dispose();

            if (!OperatingSystem.IsWindows() && File.Exists(ipcPath))
            {
                try { File.Delete(ipcPath); } catch { }
            }
        }
    }

    public static string FormatDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return "00:00";
        int total = (int)Math.Floor(seconds);
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}";
    }

    public async ValueTask DisposeAsync()
    {
        Task? monitor;
        lock (_gate)
        {
            _activeSessionCts?.Cancel();
            _activeSessionCts?.Dispose();
            _activeSessionCts = null;
            monitor = _activeMonitorTask;
            _activeMonitorTask = null;
        }
        if (monitor is not null)
        {
            try { await monitor.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }
}

/// <summary>
/// External MPV launcher adapter (used on Android 11+ via mpv-android Intent or fallback environments without IPC).
/// </summary>
public sealed class ExternalMpvPlayerAdapter(IMpvLauncher launcher) : IVideoPlayerAdapter
{
    public string Name => "External MPV (Intent / Launcher)";
    public bool SupportsLiveProgressPolling => false;

    public async Task<(bool Launched, string Message)> PlayAsync(
        VideoPlayRequest request,
        Func<VideoPlaybackState, Task>? onProgressAsync = null,
        CancellationToken cancellationToken = default)
    {
        var launchReq = new MpvLaunchRequest(
            MediaUrl: request.MediaTarget,
            Title: request.Item.CleanTitle,
            SubtitleUrl: request.SubtitleTarget,
            StartSeconds: request.StartSeconds);

        (bool ok, string msg) = await launcher.LaunchAsync(launchReq, cancellationToken);
        if (ok && onProgressAsync is not null)
        {
            await onProgressAsync(new VideoPlaybackState(
                request.Item,
                request.StartSeconds ?? 0,
                0,
                IsPlaying: false,
                IsCompleted: false,
                StatusText: msg));
        }

        return (ok, msg);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
