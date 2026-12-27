using Homealo.Core;

namespace Homealo.Video;

/// <summary>
/// Unified coordinator for Phase 4 Video Library: local disk scan + SQLite index, IIS /video/ compatibility,
/// remote Homealo Host sync, offline ffmpeg thumbnail cache, Jellyfin aggregation, and MPV IPC playback.
/// </summary>
public sealed class VideoLibraryService : IAsyncDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly VideoLibraryRepository _repository;
    private readonly LocalVideoScanner _localScanner;
    private readonly FfmpegThumbnailService _thumbnailService;
    private readonly IVideoPlayerAdapter _playerAdapter;
    private readonly VideoSyncClient _syncClient = new();
    private readonly Lock _cacheGate = new();
    private List<VideoItem> _cachedLocalItems = [];
    private bool _disposed;

    public VideoLibraryRepository Repository => _repository;
    public FfmpegThumbnailService ThumbnailService => _thumbnailService;
    public IVideoPlayerAdapter PlayerAdapter => _playerAdapter;
    public bool IsConnectedToRemote => _syncClient.State == VideoSyncState.Connected;
    public string? ConnectedRemoteUrl => _syncClient.ConnectedBaseUrl;

    public event Action<VideoScanResponseDto>? LibraryScanned;
    public event Action<VideoProgressRecord>? ProgressUpserted;
    public event Action<string>? ProgressDeleted;
    public event Action? ProgressCleared;
    public event Action<VideoPlaybackState>? PlaybackStateChanged;
    public event Action<VideoSyncState, string?>? SyncStateChanged;

    public VideoLibraryService(
        AppPaths paths,
        SettingsStore settingsStore,
        VideoLibraryRepository repository,
        IVideoPlayerAdapter playerAdapter)
    {
        _settingsStore = settingsStore;
        _repository = repository;
        _playerAdapter = playerAdapter;
        _localScanner = new LocalVideoScanner(() => _settingsStore.Current.Video.LocalLibraryDirectories);
        _thumbnailService = new FfmpegThumbnailService(paths.VideoThumbnailsDirectory, () => _settingsStore.Current.Video);

        _cachedLocalItems = _repository.GetLocalItems();

        _syncClient.StateChanged += (s, msg) => SyncStateChanged?.Invoke(s, msg);
        _syncClient.ProgressSnapshotReceived += OnRemoteProgressSnapshot;
        _syncClient.ProgressUpserted += OnRemoteProgressUpserted;
        _syncClient.ProgressDeleted += OnRemoteProgressDeleted;
        _syncClient.ProgressCleared += OnRemoteProgressCleared;
        _syncClient.LibraryUpdated += dto => LibraryScanned?.Invoke(dto);
    }

    public VideoLibrarySnapshot GetLocalSnapshot(bool? filterJunkOverride = null)
    {
        bool filterJunk = filterJunkOverride ?? _settingsStore.Current.Video.FilterJunkDirectories;
        List<VideoItem> items;
        lock (_cacheGate)
            items = [.. _cachedLocalItems];

        List<VideoProgressRecord> progress = _repository.GetAllProgress();
        Dictionary<string, VideoProgressRecord> progMap = progress.ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);
        (List<VideoSeriesGroup> series, List<VideoItem> movies) = VideoLibraryAggregator.Aggregate(items, progMap, filterJunk);

        int dirCount = _settingsStore.Current.Video.LocalLibraryDirectories.Count;
        return new VideoLibrarySnapshot
        {
            ScannedAtUtc = DateTimeOffset.UtcNow,
            SourceKind = VideoSourceKind.Local,
            SourceSummary = dirCount > 0 ? $"本地片库 ({dirCount} 个目录)" : "本地片库（尚未添加目录）",
            Items = items,
            Series = series,
            Movies = movies,
            Progress = progress
        };
    }

    public async Task<VideoScanResponseDto> ScanLocalLibraryAsync(CancellationToken cancellationToken = default)
    {
        List<VideoItem> scanned = await _localScanner.LoadItemsAsync(cancellationToken: cancellationToken);

        // Optional offline ffmpeg thumbnail generation (strictly gated by EnableFfmpegThumbnailExtraction)
        if (_settingsStore.Current.Video.EnableFfmpegThumbnailExtraction)
        {
            var thumbTasks = new List<Task>();
            foreach (VideoItem item in scanned)
            {
                if (item.Kind == MediaEntryKind.Video && !item.HasPoster && !item.IsJunk)
                {
                    thumbTasks.Add(Task.Run(async () =>
                    {
                        string? thumbPath = await _thumbnailService.TryGetOrExtractThumbnailAsync(item, cancellationToken);
                        if (!string.IsNullOrWhiteSpace(thumbPath))
                        {
                            item.PosterLocalPath = thumbPath;
                            item.HasPoster = true;
                            item.PosterUrl = $"/media/poster/{item.Id}";
                        }
                    }, cancellationToken));
                }
            }
            if (thumbTasks.Count > 0)
                await Task.WhenAll(thumbTasks);
        }

        _repository.ReplaceLocalItems(scanned);
        lock (_cacheGate)
            _cachedLocalItems = scanned;

        List<VideoProgressRecord> progress = _repository.GetAllProgress();
        Dictionary<string, VideoProgressRecord> progMap = progress.ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);
        (List<VideoSeriesGroup> series, List<VideoItem> movies) = VideoLibraryAggregator.Aggregate(
            scanned, progMap, _settingsStore.Current.Video.FilterJunkDirectories);

        var summary = new VideoScanResponseDto(
            Ok: true,
            VideoCount: scanned.Count(static x => x.Kind == MediaEntryKind.Video && !x.IsJunk),
            SeriesCount: series.Count,
            MovieCount: movies.Count,
            Message: $"扫描完成：{series.Count} 部剧集 · {movies.Count} 部单集/电影（共 {scanned.Count} 个视频文件）");

        LibraryScanned?.Invoke(summary);
        return summary;
    }

    public async Task<VideoLibrarySnapshot> LoadIisDirectoryAsync(
        string rootUrl,
        string? relativePath = null,
        bool aggregateFirstLevelSubdirs = false,
        CancellationToken cancellationToken = default)
    {
        using var provider = new IisDirectorySourceProvider(rootUrl);
        string cleanRel = (relativePath ?? string.Empty).Trim('/');
        List<VideoItem> items = await provider.LoadItemsAsync(cleanRel, cancellationToken);

        if (aggregateFirstLevelSubdirs && cleanRel.Length == 0)
        {
            var subDirs = items
                .Where(static x => x.Kind == MediaEntryKind.Directory && !x.IsJunk)
                .Take(24)
                .ToList();

            foreach (VideoItem dir in subDirs)
            {
                try
                {
                    List<VideoItem> childItems = await provider.LoadItemsAsync(dir.RelativePath, cancellationToken);
                    items.AddRange(childItems.Where(static c => c.Kind == MediaEntryKind.Video));
                }
                catch
                {
                }
            }
        }

        List<VideoProgressRecord> progress = _repository.GetAllProgress();
        Dictionary<string, VideoProgressRecord> progMap = progress.ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);
        (List<VideoSeriesGroup> series, List<VideoItem> movies) = VideoLibraryAggregator.Aggregate(
            items, progMap, _settingsStore.Current.Video.FilterJunkDirectories);

        return new VideoLibrarySnapshot
        {
            ScannedAtUtc = DateTimeOffset.UtcNow,
            SourceKind = VideoSourceKind.Iis,
            SourceSummary = $"IIS 目录 · {IisDirectorySourceProvider.NormalizeRootUrl(rootUrl)}{cleanRel}",
            CurrentRelativePath = cleanRel,
            Items = items,
            Series = series,
            Movies = movies,
            Progress = progress
        };
    }

    public async Task<VideoLibrarySnapshot?> LoadRemoteHostLibraryAsync(string hostBaseUrl, CancellationToken cancellationToken = default)
    {
        string normalized = VideoSyncClient.NormalizeHttpBase(hostBaseUrl);
        VideoLibraryResponseDto? dto = await _syncClient.FetchRemoteLibraryAsync(normalized, cancellationToken);
        if (dto is null || !dto.Ok)
            return null;

        // Normalize relative stream/sub/poster URLs against remote host
        foreach (VideoItem item in dto.Items)
        {
            item.SourceKind = VideoSourceKind.RemoteHost;
            item.StreamUrl = VideoMediaHelpers.ResolvePlayableUrl(item, normalized, preferLocalFile: false);
            item.SubtitleUrl = VideoMediaHelpers.ResolveSubtitleTarget(item, normalized, preferLocalFile: false);
            item.PosterUrl = VideoMediaHelpers.ResolvePosterUrl(item.PosterUrl, normalized);
        }

        _repository.MergeRemoteProgressSnapshot(dto.Progress);
        List<VideoProgressRecord> mergedProgress = _repository.GetAllProgress();
        Dictionary<string, VideoProgressRecord> progMap = mergedProgress.ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);
        (List<VideoSeriesGroup> series, List<VideoItem> movies) = VideoLibraryAggregator.Aggregate(
            dto.Items, progMap, _settingsStore.Current.Video.FilterJunkDirectories);

        return new VideoLibrarySnapshot
        {
            ScannedAtUtc = dto.ScannedAtUtc,
            SourceKind = VideoSourceKind.RemoteHost,
            SourceSummary = $"远端主机 · {normalized}",
            Items = dto.Items,
            Series = series,
            Movies = movies,
            Progress = mergedProgress
        };
    }

    public Task ConnectRemoteSyncAsync(string hostBaseUrl, CancellationToken cancellationToken = default) =>
        _syncClient.ConnectAsync(hostBaseUrl, cancellationToken);

    public Task DisconnectRemoteSyncAsync() => _syncClient.DisconnectAsync();

    public VideoItem? ResolveLocalItemById(string id)
    {
        lock (_cacheGate)
        {
            foreach (VideoItem item in _cachedLocalItems)
            {
                if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
        }
        return _repository.GetLocalItemById(id);
    }

    public bool IsPathInsideConfiguredLibraries(string fullPath)
    {
        string normalizedTarget;
        try { normalizedTarget = Path.GetFullPath(fullPath); }
        catch { return false; }

        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string rawRoot in _settingsStore.Current.Video.LocalLibraryDirectories)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            string root;
            try { root = Path.GetFullPath(rawRoot.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar; }
            catch { continue; }

            if (normalizedTarget.StartsWith(root, cmp))
                return true;
        }
        return false;
    }

    public async Task<string?> ResolveOrGeneratePosterFileAsync(string itemId, CancellationToken cancellationToken = default)
    {
        VideoItem? item = ResolveLocalItemById(itemId);
        if (item is null)
            return null;

        if (!string.IsNullOrWhiteSpace(item.PosterLocalPath) && File.Exists(item.PosterLocalPath))
            return item.PosterLocalPath;

        string? extracted = await _thumbnailService.TryGetOrExtractThumbnailAsync(item, cancellationToken);
        if (!string.IsNullOrWhiteSpace(extracted))
        {
            item.PosterLocalPath = extracted;
            item.HasPoster = true;
            item.PosterUrl = $"/media/poster/{item.Id}";
            _repository.UpdatePosterPath(item.Id, extracted, item.PosterUrl);
        }
        return extracted;
    }

    public async Task<(bool Launched, string Message)> PlayItemAsync(
        VideoItem item,
        string? hostBaseUrl = null,
        double? overrideStartSeconds = null,
        CancellationToken cancellationToken = default)
    {
        bool preferLocal = item.SourceKind == VideoSourceKind.Local;
        string? target = VideoMediaHelpers.ResolvePlayableUrl(item, hostBaseUrl, preferLocal);
        if (string.IsNullOrWhiteSpace(target))
            return (false, "无法解析该视频的播放地址（文件不存在或未启动 Host）。");

        string? subtitleTarget = VideoMediaHelpers.ResolveSubtitleTarget(item, hostBaseUrl, preferLocal);

        double? startSec = overrideStartSeconds;
        if (startSec is null)
        {
            VideoProgressRecord? saved = _repository.GetProgress(item.ProgressKey);
            if (saved is not null && !saved.IsWatched && saved.PositionSeconds > 5.0)
                startSec = saved.PositionSeconds;
        }

        // Immediately record that MPV was invoked (essential for Android Intent & non-IPC fallback)
        await RecordProgressAsync(new VideoProgressUpsertRequest(
            ProgressKey: item.ProgressKey,
            Title: item.CleanTitle,
            SeriesTitle: item.SeriesTitle,
            SeasonNumber: item.SeasonNumber,
            EpisodeNumber: item.EpisodeNumber,
            ItemId: item.Id,
            MediaUrl: VideoMediaHelpers.ResolvePlayableUrl(item, hostBaseUrl, preferLocalFile: false) ?? target,
            PositionSeconds: startSec ?? 0,
            MarkMpvPlayed: true,
            SourceDevice: _settingsStore.Current.DeviceName), cancellationToken);

        var playReq = new VideoPlayRequest(item, target, subtitleTarget, startSec);
        return await _playerAdapter.PlayAsync(playReq, async state =>
        {
            PlaybackStateChanged?.Invoke(state);
            if (state.PositionSeconds > 0 || state.DurationSeconds > 0)
            {
                await RecordProgressAsync(new VideoProgressUpsertRequest(
                    ProgressKey: item.ProgressKey,
                    Title: item.CleanTitle,
                    SeriesTitle: item.SeriesTitle,
                    SeasonNumber: item.SeasonNumber,
                    EpisodeNumber: item.EpisodeNumber,
                    ItemId: item.Id,
                    MediaUrl: VideoMediaHelpers.ResolvePlayableUrl(item, hostBaseUrl, preferLocalFile: false) ?? target,
                    PositionSeconds: state.PositionSeconds,
                    DurationSeconds: state.DurationSeconds,
                    IsWatched: state.IsCompleted ? true : null,
                    MarkMpvPlayed: true,
                    SourceDevice: _settingsStore.Current.DeviceName));
            }
        }, cancellationToken);
    }

    public async Task<VideoProgressRecord> RecordProgressAsync(VideoProgressUpsertRequest req, CancellationToken cancellationToken = default)
    {
        VideoProgressRecord saved = _repository.UpsertProgress(req, _settingsStore.Current.DeviceName);
        ProgressUpserted?.Invoke(saved);

        if (_syncClient.ConnectedBaseUrl is { } remoteUrl)
        {
            try { await _syncClient.PushProgressAsync(remoteUrl, req, cancellationToken); }
            catch { }
        }
        return saved;
    }

    public async Task<VideoProgressRecord> ToggleWatchedAsync(VideoItem item, bool watched, CancellationToken cancellationToken = default)
    {
        return await RecordProgressAsync(new VideoProgressUpsertRequest(
            ProgressKey: item.ProgressKey,
            Title: item.CleanTitle,
            SeriesTitle: item.SeriesTitle,
            SeasonNumber: item.SeasonNumber,
            EpisodeNumber: item.EpisodeNumber,
            ItemId: item.Id,
            MediaUrl: item.StreamUrl,
            PositionSeconds: watched ? 0 : 0,
            IsWatched: watched,
            SourceDevice: _settingsStore.Current.DeviceName), cancellationToken);
    }

    public async Task<bool> DeleteProgressAsync(string progressKey, CancellationToken cancellationToken = default)
    {
        bool deleted = _repository.DeleteProgress(progressKey);
        if (deleted)
            ProgressDeleted?.Invoke(progressKey);

        if (_syncClient.ConnectedBaseUrl is { } remoteUrl)
        {
            try { await _syncClient.DeleteRemoteProgressAsync(remoteUrl, progressKey, cancellationToken); }
            catch { }
        }
        return deleted;
    }

    public async Task<int> ClearProgressAsync(CancellationToken cancellationToken = default)
    {
        int removed = _repository.ClearAllProgress();
        ProgressCleared?.Invoke();

        if (_syncClient.ConnectedBaseUrl is { } remoteUrl)
        {
            try { await _syncClient.ClearRemoteProgressAsync(remoteUrl, cancellationToken); }
            catch { }
        }
        return removed;
    }

    public List<VideoProgressRecord> GetAllProgress() => _repository.GetAllProgress();

    private void OnRemoteProgressSnapshot(List<VideoProgressRecord> list)
    {
        _repository.MergeRemoteProgressSnapshot(list);
        foreach (VideoProgressRecord rec in list)
            ProgressUpserted?.Invoke(rec);
    }

    private void OnRemoteProgressUpserted(VideoProgressRecord rec)
    {
        _repository.MergeRemoteProgressSnapshot([rec]);
        ProgressUpserted?.Invoke(rec);
    }

    private void OnRemoteProgressDeleted(string key)
    {
        _repository.DeleteProgress(key);
        ProgressDeleted?.Invoke(key);
    }

    private void OnRemoteProgressCleared()
    {
        _repository.ClearAllProgress();
        ProgressCleared?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _syncClient.DisposeAsync();
        await _playerAdapter.DisposeAsync();
        _thumbnailService.Dispose();
    }
}
