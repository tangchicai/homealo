using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Homealo.Core;
using Homealo.Video;

namespace Homealo.UI.ViewModels;

public sealed record VideoBadgeItem(string Text, string Background, string Foreground);

public sealed partial class VideoLibraryFolderChipViewModel(string path, Action<string> onRemove) : ObservableObject
{
    public string FolderPath { get; } = path;
    public string DisplayName => Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } n
        ? $"{n} ({FolderPath})"
        : FolderPath;

    [RelayCommand]
    private void Remove() => onRemove(FolderPath);
}

public sealed partial class VideoBreadcrumbItemViewModel(string label, string relativePath, bool isCurrent, Action<string> onNavigate) : ObservableObject
{
    public string Label { get; } = label;
    public string RelativePath { get; } = relativePath;
    public bool IsCurrent { get; } = isCurrent;
    public string Background => IsCurrent ? "#0369A1" : "#1E293B";

    [RelayCommand]
    private void Navigate() => onNavigate(RelativePath);
}

public sealed partial class VideoContinueItemViewModel : ObservableObject
{
    private readonly Func<VideoContinueItemViewModel, Task> _onResume;
    private readonly Func<VideoContinueItemViewModel, Task> _onRemove;

    public VideoProgressRecord Record { get; }
    public string ProgressKey => Record.ProgressKey;
    public string Title => Record.Title;
    public string DeviceBadge => string.IsNullOrWhiteSpace(Record.SourceDevice) ? "本机" : Record.SourceDevice;
    public double ProgressPercent => Record.DurationSeconds > 0 ? Record.ProgressPercent : (Record.MpvPlayedAtUtc is not null ? 100.0 : 0.0);
    public string MetaText { get; }

    public VideoContinueItemViewModel(
        VideoProgressRecord record,
        Func<VideoContinueItemViewModel, Task> onResume,
        Func<VideoContinueItemViewModel, Task> onRemove)
    {
        Record = record;
        _onResume = onResume;
        _onRemove = onRemove;

        bool isMpvOnly = record.MpvPlayedAtUtc is not null && record.PositionSeconds < 5.0;
        MetaText = isMpvOnly
            ? $"▶ MPV 播过 · {record.MpvPlayedAtUtc!.Value.ToLocalTime():MM-dd HH:mm}"
            : $"续播 {MpvIpcPlayerAdapter.FormatDuration(record.PositionSeconds)}{(record.DurationSeconds > 0 ? " / " + MpvIpcPlayerAdapter.FormatDuration(record.DurationSeconds) : string.Empty)}";
    }

    [RelayCommand]
    private Task ResumeAsync() => _onResume(this);

    [RelayCommand]
    private Task RemoveAsync() => _onRemove(this);
}

public sealed partial class VideoCardViewModel : ObservableObject
{
    private static readonly (string Bg, string Accent)[] CinemaPalettes =
    [
        ("#1E1B4B", "#818CF8"),
        ("#172554", "#38BDF8"),
        ("#064E3B", "#34D399"),
        ("#3B0764", "#E879F9"),
        ("#451A03", "#FBBF24"),
        ("#4C0519", "#FB7185"),
        ("#0F172A", "#22D3EE"),
        ("#1E293B", "#A78BFA")
    ];

    private readonly Func<VideoCardViewModel, Task> _onPrimaryAction;
    private readonly Action<VideoCardViewModel> _onCopyLink;
    private readonly Func<VideoCardViewModel, Task> _onToggleWatched;

    public VideoSeriesGroup? Series { get; }
    public VideoItem? Item { get; }
    public string? DirectoryRelativePath { get; }

    public bool IsSeries => Series is not null;
    public bool IsDirectory => DirectoryRelativePath is not null;
    public bool IsVideo => Item is not null && Item.Kind == MediaEntryKind.Video;
    public bool ShowVideoActions => IsVideo;

    public string Title { get; }
    public string SubtitleMeta { get; }
    public string? YearText { get; }
    public bool HasYear => !string.IsNullOrWhiteSpace(YearText);
    public string? PosterLocalPath { get; }
    public string? PosterUrl { get; }

    public string PosterFallbackBg { get; }
    public string PosterAccent { get; }
    public string PosterMonogram { get; }
    public string KindLabel { get; }

    public ObservableCollection<VideoBadgeItem> QualityBadges { get; } = [];

    public bool HasTopRightBadge { get; }
    public string TopRightBadgeText { get; } = string.Empty;
    public string TopRightBadgeBg { get; } = "#0F766E";

    public bool HasProgressBar { get; }
    public double ProgressPercent { get; }
    public bool IsWatched { get; }
    public string WatchedToggleText => IsWatched ? "✓ 已看" : "标已看";
    public string PrimaryActionText => IsSeries ? "查看分集" : IsDirectory ? "打开目录" : "▶ MPV 播放";
    public string CardBorderBrush { get; }
    public DateTimeOffset SortTimestamp { get; }
    public long SortSizeBytes { get; }
    public DateTimeOffset SortLastWatched { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPosterBitmap))]
    [NotifyPropertyChangedFor(nameof(ShowFallbackPoster))]
    private Bitmap? _posterBitmap;

    public bool HasPosterBitmap => PosterBitmap is not null;
    public bool ShowFallbackPoster => PosterBitmap is null;

    // Series card constructor
    public VideoCardViewModel(
        VideoSeriesGroup series,
        IReadOnlyDictionary<string, VideoProgressRecord> progressMap,
        Func<VideoCardViewModel, Task> onPrimaryAction,
        Action<VideoCardViewModel> onCopyLink,
        Func<VideoCardViewModel, Task> onToggleWatched)
    {
        Series = series;
        _onPrimaryAction = onPrimaryAction;
        _onCopyLink = onCopyLink;
        _onToggleWatched = onToggleWatched;

        Title = series.Title;
        YearText = series.Year?.ToString(CultureInfo.InvariantCulture);
        PosterLocalPath = series.PosterLocalPath;
        PosterUrl = series.PosterUrl;
        KindLabel = series.Seasons.Length > 1 ? $"剧集 · {series.Seasons.Length} 季" : "剧集";
        SubtitleMeta = $"已看 {series.WatchedEpisodes}/{series.TotalEpisodes} 集 · {series.LibraryRootName}";
        SortTimestamp = series.LatestModifiedUtc;
        SortSizeBytes = series.Episodes.Sum(static e => Math.Max(0, e.SizeBytes));

        DateTimeOffset lastWatched = DateTimeOffset.MinValue;
        foreach (VideoItem ep in series.Episodes)
        {
            if (progressMap.TryGetValue(ep.ProgressKey, out VideoProgressRecord? p) && p.UpdatedAtUtc > lastWatched)
                lastWatched = p.UpdatedAtUtc;
        }
        SortLastWatched = lastWatched;

        (PosterFallbackBg, PosterAccent) = PickPalette(Title);
        PosterMonogram = BuildMonogram(Title);
        PopulateBadges(QualityBadges, series.BestTags);

        IsWatched = series.TotalEpisodes > 0 && series.WatchedEpisodes >= series.TotalEpisodes;
        HasTopRightBadge = true;
        if (IsWatched)
        {
            TopRightBadgeText = "全集已看 ✓";
            TopRightBadgeBg = "#15803D";
        }
        else
        {
            TopRightBadgeText = $"{series.TotalEpisodes} 集";
            TopRightBadgeBg = "#0F766E";
        }

        if (series.TotalEpisodes > 0 && series.WatchedEpisodes > 0 && !IsWatched)
        {
            HasProgressBar = true;
            ProgressPercent = series.WatchedEpisodes * 100.0 / series.TotalEpisodes;
        }

        CardBorderBrush = series.BestTags.IsDolbyVision ? "#7E22CE" : "#1E293B";
    }

    // Movie / single video card constructor
    public VideoCardViewModel(
        VideoItem item,
        VideoProgressRecord? progress,
        Func<VideoCardViewModel, Task> onPrimaryAction,
        Action<VideoCardViewModel> onCopyLink,
        Func<VideoCardViewModel, Task> onToggleWatched)
    {
        Item = item;
        _onPrimaryAction = onPrimaryAction;
        _onCopyLink = onCopyLink;
        _onToggleWatched = onToggleWatched;

        Title = string.IsNullOrWhiteSpace(item.CleanTitle) ? item.FileName : item.CleanTitle;
        YearText = item.Year?.ToString(CultureInfo.InvariantCulture);
        PosterLocalPath = item.PosterLocalPath;
        PosterUrl = item.PosterUrl;
        KindLabel = item.IsSeriesEpisode ? "分集" : item.Extension.ToUpperInvariant();
        string sizePart = item.SizeBytes >= 0 ? VideoMediaHelpers.FormatFileSize(item.SizeBytes) : "-";
        string datePart = item.LastModifiedUtc > DateTimeOffset.MinValue
            ? item.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : string.Empty;
        SubtitleMeta = string.IsNullOrEmpty(datePart) ? $"{sizePart} · {item.Extension.ToUpperInvariant()}" : $"{sizePart} · {datePart}";
        SortTimestamp = item.LastModifiedUtc;
        SortSizeBytes = item.SizeBytes;
        SortLastWatched = progress?.UpdatedAtUtc ?? DateTimeOffset.MinValue;

        (PosterFallbackBg, PosterAccent) = PickPalette(Title);
        PosterMonogram = BuildMonogram(Title);
        PopulateBadges(QualityBadges, item.Tags);

        IsWatched = progress?.IsWatched ?? false;
        bool mpvPlayed = !IsWatched && progress?.MpvPlayedAtUtc is not null;
        if (IsWatched)
        {
            HasTopRightBadge = true;
            TopRightBadgeText = "已看完 ✓";
            TopRightBadgeBg = "#15803D";
        }
        else if (mpvPlayed)
        {
            HasTopRightBadge = true;
            TopRightBadgeText = "MPV 播过";
            TopRightBadgeBg = "#7E22CE";
        }

        if (progress is not null && !IsWatched && progress.ProgressPercent > 0.5)
        {
            HasProgressBar = true;
            ProgressPercent = progress.ProgressPercent;
        }

        CardBorderBrush = item.Tags.IsDolbyVision ? "#7E22CE" : item.Tags.IsHdr ? "#B45309" : "#1E293B";
    }

    // Directory card constructor (raw tree / IIS folder browse)
    public VideoCardViewModel(
        string folderName,
        string relativePath,
        int childCount,
        Func<VideoCardViewModel, Task> onPrimaryAction,
        Action<VideoCardViewModel> onCopyLink,
        Func<VideoCardViewModel, Task> onToggleWatched)
    {
        DirectoryRelativePath = relativePath;
        _onPrimaryAction = onPrimaryAction;
        _onCopyLink = onCopyLink;
        _onToggleWatched = onToggleWatched;

        Title = folderName;
        KindLabel = "文件夹";
        SubtitleMeta = childCount > 0 ? $"包含 {childCount} 项" : "目录";
        PosterFallbackBg = "#1E293B";
        PosterAccent = "#FACC15";
        PosterMonogram = "📁";
        CardBorderBrush = "#334155";
        SortTimestamp = DateTimeOffset.MaxValue;
    }

    public static void PopulateBadges(ObservableCollection<VideoBadgeItem> target, VideoMediaTags tags)
    {
        target.Clear();
        if (tags.IsDolbyVision)
            target.Add(new VideoBadgeItem("DV", "#9333EA", "#FAF5FF"));
        else if (tags.IsHdr10Plus)
            target.Add(new VideoBadgeItem("HDR10+", "#D97706", "#111827"));
        else if (tags.IsHdr)
            target.Add(new VideoBadgeItem("HDR", "#D97706", "#111827"));

        if (!string.IsNullOrWhiteSpace(tags.Resolution))
            target.Add(new VideoBadgeItem(tags.Resolution, "#0369A1", "#F0F9FF"));

        if (tags.IsAtmos)
            target.Add(new VideoBadgeItem("Atmos", "#4338CA", "#EEF2FF"));
        else if (tags.IsTrueHd)
            target.Add(new VideoBadgeItem("TrueHD", "#4338CA", "#EEF2FF"));
        else if (tags.IsDts)
            target.Add(new VideoBadgeItem("DTS", "#334155", "#E2E8F0"));

        if (tags.HasSubtitle)
            target.Add(new VideoBadgeItem("CC", "#1D4ED8", "#DBEAFE"));
    }

    private static (string Bg, string Accent) PickPalette(string key)
    {
        uint hash = 2166136261u;
        foreach (char c in key)
            hash = (hash ^ c) * 16777619u;
        return CinemaPalettes[hash % (uint)CinemaPalettes.Length];
    }

    private static string BuildMonogram(string title)
    {
        string trimmed = title.Trim();
        if (trimmed.Length == 0) return "🎬";
        return trimmed.Length <= 2 ? trimmed.ToUpperInvariant() : trimmed[..2].ToUpperInvariant();
    }

    [RelayCommand]
    private Task PrimaryActionAsync() => _onPrimaryAction(this);

    [RelayCommand]
    private void CopyLink() => _onCopyLink(this);

    [RelayCommand]
    private Task ToggleWatchedAsync() => _onToggleWatched(this);
}

public sealed partial class VideoSeasonTabViewModel : ObservableObject
{
    private readonly Action<int> _onSelect;

    public int SeasonNumber { get; }
    public string Label => SeasonNumber == 0 ? "特别篇" : $"第 {SeasonNumber} 季";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Background))]
    private bool _isSelected;

    public string Background => IsSelected ? "#0284C7" : "#1E293B";

    public VideoSeasonTabViewModel(int seasonNumber, bool isSelected, Action<int> onSelect)
    {
        SeasonNumber = seasonNumber;
        _isSelected = isSelected;
        _onSelect = onSelect;
    }

    [RelayCommand]
    private void Select() => _onSelect(SeasonNumber);
}

public sealed partial class VideoEpisodeRowViewModel : ObservableObject
{
    private readonly Func<VideoEpisodeRowViewModel, Task> _onPlay;
    private readonly Action<VideoEpisodeRowViewModel> _onCopyLink;
    private readonly Func<VideoEpisodeRowViewModel, Task> _onToggleWatched;

    public VideoItem Item { get; }
    public string EpisodeCode { get; }
    public string Title { get; }
    public string FileName => Item.FileName;
    public string SizeText => Item.SizeBytes >= 0 ? VideoMediaHelpers.FormatFileSize(Item.SizeBytes) : "-";
    public ObservableCollection<VideoBadgeItem> QualityBadges { get; } = [];

    public bool IsWatched { get; }
    public bool HasProgress { get; }
    public double ProgressPercent { get; }
    public string ProgressText { get; }
    public string WatchedButtonText => IsWatched ? "标未看" : "标已看";
    public string RowBorderBrush => IsWatched ? "#166534" : Item.Tags.IsDolbyVision ? "#6B21A8" : "#1E293B";

    public VideoEpisodeRowViewModel(
        VideoItem item,
        VideoProgressRecord? progress,
        Func<VideoEpisodeRowViewModel, Task> onPlay,
        Action<VideoEpisodeRowViewModel> onCopyLink,
        Func<VideoEpisodeRowViewModel, Task> onToggleWatched)
    {
        Item = item;
        _onPlay = onPlay;
        _onCopyLink = onCopyLink;
        _onToggleWatched = onToggleWatched;

        EpisodeCode = item.SeasonNumber is { } s && item.EpisodeNumber is { } e
            ? $"S{s:D2}E{e:D2}"
            : item.EpisodeNumber is { } ep
                ? $"E{ep:D2}"
                : "EP";
        Title = string.IsNullOrWhiteSpace(item.CleanTitle) ? item.FileName : item.CleanTitle;
        VideoCardViewModel.PopulateBadges(QualityBadges, item.Tags);

        IsWatched = progress?.IsWatched ?? false;
        if (IsWatched)
        {
            ProgressText = "已看完 ✓";
            HasProgress = false;
        }
        else if (progress is not null && progress.PositionSeconds >= 5)
        {
            HasProgress = progress.DurationSeconds > 0;
            ProgressPercent = progress.ProgressPercent;
            ProgressText = $"续播 {MpvIpcPlayerAdapter.FormatDuration(progress.PositionSeconds)}{(progress.DurationSeconds > 0 ? " / " + MpvIpcPlayerAdapter.FormatDuration(progress.DurationSeconds) : string.Empty)}";
        }
        else if (progress?.MpvPlayedAtUtc is not null)
        {
            ProgressText = $"MPV 播过 ({progress.MpvPlayedAtUtc.Value.ToLocalTime():MM-dd HH:mm})";
        }
        else
        {
            ProgressText = "未观看";
        }
    }

    [RelayCommand]
    private Task PlayAsync() => _onPlay(this);

    [RelayCommand]
    private void CopyLink() => _onCopyLink(this);

    [RelayCommand]
    private Task ToggleWatchedAsync() => _onToggleWatched(this);
}

public sealed partial class VideoPageViewModel : ObservableObject, IDisposable
{
    private const int MaxPosterCacheSize = 160;

    private readonly HomealoAppServices _services;
    private readonly VideoLibraryService _videoService;
    private readonly HttpClient _posterHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, Bitmap> _posterCache = new(StringComparer.OrdinalIgnoreCase);

    private VideoLibrarySnapshot _currentSnapshot = new();
    private VideoSeriesGroup? _selectedSeries;
    private int _selectedSeasonNumber = 1;
    private string _rawBrowseRelPath = string.Empty;
    private bool _suppressSettingCallbacks;
    private bool _disposed;

    public static string[] SourceModeOptions { get; } = ["本地片库", "远端 Homealo Host", "IIS 目录 (/video/)"];
    public static string[] FilterOptions { get; } = ["全部", "剧集", "电影/单集", "杜比视界 / HDR", "有外挂字幕 (CC)", "未看完", "已看完"];
    public static string[] SortOptions { get; } = ["名称 A→Z", "名称 Z→A", "最新修改", "体积从大到小", "最近观看"];

    public ObservableCollection<VideoLibraryFolderChipViewModel> LocalFolders { get; } = [];
    public ObservableCollection<VideoContinueItemViewModel> ContinueWatchingItems { get; } = [];
    public ObservableCollection<VideoBreadcrumbItemViewModel> Breadcrumbs { get; } = [];
    public ObservableCollection<VideoCardViewModel> DisplayedCards { get; } = [];
    public ObservableCollection<VideoSeasonTabViewModel> SeriesSeasonTabs { get; } = [];
    public ObservableCollection<VideoEpisodeRowViewModel> SeriesEpisodes { get; } = [];
    public ObservableCollection<VideoBadgeItem> SeriesDetailBadges { get; } = [];

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = "就绪（支持本地片库 HTTP Range 串流、IIS /video/ 兼容与无损 MPV 杜比视界播放）";
    [ObservableProperty] private string _sourceSummaryText = "本地片库";
    [ObservableProperty] private string _countSummaryText = "0 项";
    [ObservableProperty] private string _hostStreamHint = string.Empty;

    // Source mode & remote/IIS addresses
    [ObservableProperty] private string _selectedSourceMode = "本地片库";
    [ObservableProperty] private bool _isLocalSourceMode = true;
    [ObservableProperty] private bool _isRemoteSourceMode;
    [ObservableProperty] private bool _isIisSourceMode;
    [ObservableProperty] private string _newFolderPathInput = string.Empty;
    [ObservableProperty] private string _remoteHostUrlInput = string.Empty;
    [ObservableProperty] private string _iisRootUrlInput = string.Empty;
    [ObservableProperty] private bool _iisAggregateSubdirs;
    [ObservableProperty] private string _syncBadgeText = "本地模式";
    [ObservableProperty] private string _syncBadgeBackground = "#1E293B";

    // View & filter options
    [ObservableProperty] private bool _isJellyfinAggregatedView = true;
    [ObservableProperty] private bool _filterJunkDirectories = true;
    [ObservableProperty] private bool _isCompactListView;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilter = "全部";
    [ObservableProperty] private string _selectedSort = "名称 A→Z";
    [ObservableProperty] private bool _hasContinueWatching;
    [ObservableProperty] private bool _showBreadcrumbs;
    [ObservableProperty] private bool _isEmptyState;
    [ObservableProperty] private string _emptyStateTitle = "尚未添加视频目录";
    [ObservableProperty] private string _emptyStateHint = "点击上方「+ 选择目录」添加你的电影/剧集硬盘目录，或切换到 IIS / 远端 Host 模式。";

    // Active MPV IPC playback banner
    [ObservableProperty] private bool _isMpvPlaying;
    [ObservableProperty] private string _mpvPlaybackBannerText = string.Empty;

    // MPV & offline FFmpeg settings
    [ObservableProperty] private string _mpvPathInput = string.Empty;
    [ObservableProperty] private string _mpvDetectedHint = string.Empty;
    [ObservableProperty] private bool _enableFfmpegThumbnailExtraction;
    [ObservableProperty] private string _ffmpegPathInput = string.Empty;
    [ObservableProperty] private string _ffmpegDetectedHint = string.Empty;
    public static string RecommendedMpvConfText => VideoMediaHelpers.RecommendedDolbyVisionMpvConf;

    // Series detail panel state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLibraryGridVisible))]
    private bool _isSeriesDetailOpen;

    public bool IsLibraryGridVisible => !IsSeriesDetailOpen;

    [ObservableProperty] private string _seriesDetailTitle = string.Empty;
    [ObservableProperty] private string _seriesDetailMeta = string.Empty;
    [ObservableProperty] private string _seriesDetailPlot = string.Empty;
    [ObservableProperty] private bool _hasSeriesDetailPlot;
    [ObservableProperty] private string _seriesNextEpisodeButtonText = "▶ 播放第 1 集";
    [ObservableProperty] private Bitmap? _seriesDetailPoster;
    [ObservableProperty] private bool _hasSeriesDetailPoster;

    public VideoPageViewModel(HomealoAppServices services)
    {
        _services = services;
        _videoService = services.VideoService;

        LoadSettingsIntoViewModel(services.SettingsStore.Current);

        _videoService.ProgressUpserted += OnProgressChanged;
        _videoService.ProgressDeleted += OnProgressDeleted;
        _videoService.ProgressCleared += OnProgressCleared;
        _videoService.LibraryScanned += OnLibraryScanned;
        _videoService.PlaybackStateChanged += OnPlaybackStateChanged;
        _videoService.SyncStateChanged += OnSyncStateChanged;
        _services.SettingsStore.SettingsSaved += OnExternalSettingsSaved;
        _services.HostController.StatusChanged += OnHostStatusChanged;

        UpdateHostStreamHint(_services.HostController.GetStatus());
        _currentSnapshot = _videoService.GetLocalSnapshot(FilterJunkDirectories);
        RebuildAllViews();
    }

    public async Task InitializeAsync()
    {
        if (IsLocalSourceMode && _services.SettingsStore.Current.Video.LocalLibraryDirectories.Count > 0 && _currentSnapshot.Items.Count == 0)
            await ScanOrRefreshAsync();
    }

    private void LoadSettingsIntoViewModel(HomealoSettings settings)
    {
        _suppressSettingCallbacks = true;
        try
        {
            VideoSettings v = settings.Video;
            SelectedSourceMode = v.SourceMode switch
            {
                "remote" => SourceModeOptions[1],
                "iis" => SourceModeOptions[2],
                _ => SourceModeOptions[0]
            };
            UpdateSourceModeBooleans();

            IsJellyfinAggregatedView = v.JellyfinAggregatedView;
            FilterJunkDirectories = v.FilterJunkDirectories;
            MpvPathInput = v.MpvPath;
            EnableFfmpegThumbnailExtraction = v.EnableFfmpegThumbnailExtraction;
            FfmpegPathInput = v.FfmpegPath;
            IisRootUrlInput = v.IisVideoRootUrl;
            RemoteHostUrlInput = settings.Network.RemoteHostUrl;

            RebuildFolderChips();
            UpdateToolHints();
        }
        finally
        {
            _suppressSettingCallbacks = false;
        }
    }

    private void UpdateSourceModeBooleans()
    {
        IsLocalSourceMode = SelectedSourceMode == SourceModeOptions[0];
        IsRemoteSourceMode = SelectedSourceMode == SourceModeOptions[1];
        IsIisSourceMode = SelectedSourceMode == SourceModeOptions[2];
    }

    partial void OnSelectedSourceModeChanged(string value)
    {
        UpdateSourceModeBooleans();
        if (_suppressSettingCallbacks) return;

        _services.SettingsStore.Current.Video.SourceMode = value switch
        {
            "远端 Homealo Host" => "remote",
            "IIS 目录 (/video/)" => "iis",
            _ => "local"
        };
        _services.SettingsStore.Save(_services.SettingsStore.Current);

        IsSeriesDetailOpen = false;
        _rawBrowseRelPath = string.Empty;

        if (IsLocalSourceMode)
        {
            _currentSnapshot = _videoService.GetLocalSnapshot(FilterJunkDirectories);
            SyncBadgeText = "本地模式";
            SyncBadgeBackground = "#1E293B";
            RebuildAllViews();
        }
        else if (IsRemoteSourceMode && !string.IsNullOrWhiteSpace(RemoteHostUrlInput))
        {
            _ = ConnectAndLoadRemoteAsync();
        }
        else if (IsIisSourceMode && !string.IsNullOrWhiteSpace(IisRootUrlInput))
        {
            _ = LoadIisPathAsync(string.Empty);
        }
        else
        {
            DisplayedCards.Clear();
            RebuildAllViews();
        }
    }

    partial void OnIsJellyfinAggregatedViewChanged(bool value)
    {
        if (!_suppressSettingCallbacks)
        {
            _services.SettingsStore.Current.Video.JellyfinAggregatedView = value;
            _services.SettingsStore.Save(_services.SettingsStore.Current);
        }
        IsSeriesDetailOpen = false;
        RebuildAllViews();
    }

    partial void OnFilterJunkDirectoriesChanged(bool value)
    {
        if (!_suppressSettingCallbacks)
        {
            _services.SettingsStore.Current.Video.FilterJunkDirectories = value;
            _services.SettingsStore.Save(_services.SettingsStore.Current);
        }
        ReaggregateSnapshot();
        RebuildAllViews();
    }

    partial void OnEnableFfmpegThumbnailExtractionChanged(bool value)
    {
        if (_suppressSettingCallbacks) return;
        _services.SettingsStore.Current.Video.EnableFfmpegThumbnailExtraction = value;
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        UpdateToolHints();
        StatusMessage = value
            ? "已开启：本地 ffmpeg 离线抽帧封面缓存（下次扫描生效，全程零公网请求）。"
            : "已关闭：本地 ffmpeg 离线抽帧封面缓存。";
    }

    partial void OnSearchQueryChanged(string value) => RebuildCards();
    partial void OnSelectedFilterChanged(string value) => RebuildCards();
    partial void OnSelectedSortChanged(string value) => RebuildCards();

    [RelayCommand]
    private async Task PickAndAddLocalFolderAsync()
    {
        if (_services.PickFolderAsync is null)
        {
            StatusMessage = "当前平台不支持目录选择器，请手动输入路径后点击添加。";
            return;
        }

        string? folder = await _services.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
            return;

        await AddLocalFolderCoreAsync(folder);
    }

    [RelayCommand]
    private async Task AddTypedLocalFolderAsync()
    {
        string folder = (NewFolderPathInput ?? string.Empty).Trim().Trim('"');
        if (folder.Length == 0)
        {
            StatusMessage = "请先输入本地视频目录路径（如 D:\\Movies）。";
            return;
        }
        await AddLocalFolderCoreAsync(folder);
    }

    private async Task AddLocalFolderCoreAsync(string rawPath)
    {
        if (!Directory.Exists(rawPath))
        {
            StatusMessage = $"目录不存在：{rawPath}";
            return;
        }

        string fullPath = Path.GetFullPath(rawPath);
        List<string> dirs = _services.SettingsStore.Current.Video.LocalLibraryDirectories;
        if (!dirs.Any(d => string.Equals(d, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            dirs.Add(fullPath);
            _services.SettingsStore.Save(_services.SettingsStore.Current);
            RebuildFolderChips();
        }
        NewFolderPathInput = string.Empty;
        await ScanOrRefreshAsync();
    }

    private void RemoveLocalFolder(string folderPath)
    {
        _services.SettingsStore.Current.Video.LocalLibraryDirectories
            .RemoveAll(d => string.Equals(d, folderPath, StringComparison.OrdinalIgnoreCase));
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        RebuildFolderChips();
        _ = ScanOrRefreshAsync();
    }

    [RelayCommand]
    private async Task ScanOrRefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (IsLocalSourceMode)
            {
                StatusMessage = "正在扫描本地视频目录与海报/.nfo/字幕…";
                VideoScanResponseDto res = await _videoService.ScanLocalLibraryAsync();
                _currentSnapshot = _videoService.GetLocalSnapshot(FilterJunkDirectories);
                StatusMessage = res.Message ?? "本地片库扫描完成。";
                RebuildAllViews();
            }
            else if (IsRemoteSourceMode)
            {
                await ConnectAndLoadRemoteCoreAsync();
            }
            else if (IsIisSourceMode)
            {
                await LoadIisPathCoreAsync(_rawBrowseRelPath);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载片库失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ConnectAndLoadRemoteAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await ConnectAndLoadRemoteCoreAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"连接远端片库失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ConnectAndLoadRemoteCoreAsync()
    {
        string url = (RemoteHostUrlInput ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            StatusMessage = "请输入远端 Homealo Host 地址（如 http://10.240.0.2:7080）。";
            return;
        }

        _services.SettingsStore.Current.Network.RemoteHostUrl = url;
        _services.SettingsStore.Save(_services.SettingsStore.Current);

        StatusMessage = $"正在拉取远端片库 ({url})…";
        VideoLibrarySnapshot? snap = await _videoService.LoadRemoteHostLibraryAsync(url);
        if (snap is null)
        {
            StatusMessage = "远端 Host 未返回有效片库数据。";
            return;
        }

        _currentSnapshot = snap;
        await _videoService.ConnectRemoteSyncAsync(url);
        StatusMessage = $"已载入远端片库：{snap.Series.Count} 部剧集 · {snap.Movies.Count} 部电影（已开启跨设备实时续播同步）";
        RebuildAllViews();
    }

    [RelayCommand]
    private async Task LoadIisRootAsync()
    {
        string url = (IisRootUrlInput ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            StatusMessage = "请输入 IIS 视频目录地址（例如 http://10.240.0.2/video/）。";
            return;
        }

        _services.SettingsStore.Current.Video.IisVideoRootUrl = url;
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        await LoadIisPathAsync(string.Empty);
    }

    private async Task LoadIisPathAsync(string relPath)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await LoadIisPathCoreAsync(relPath);
        }
        catch (Exception ex)
        {
            StatusMessage = $"读取 IIS 目录失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadIisPathCoreAsync(string relPath)
    {
        string url = (IisRootUrlInput ?? string.Empty).Trim();
        if (url.Length == 0) return;

        _rawBrowseRelPath = relPath.Trim('/');
        StatusMessage = $"正在解析 IIS 目录: {url}{_rawBrowseRelPath} …";
        _currentSnapshot = await _videoService.LoadIisDirectoryAsync(url, _rawBrowseRelPath, IisAggregateSubdirs);
        SyncBadgeText = "IIS 目录直连";
        SyncBadgeBackground = "#78350F";
        StatusMessage = $"已解析 IIS 目录：共 {_currentSnapshot.Items.Count} 项（{_currentSnapshot.Series.Count} 剧集 · {_currentSnapshot.Movies.Count} 单集/视频）";
        RebuildAllViews();
    }

    [RelayCommand]
    private void ToggleViewLayout() => IsCompactListView = !IsCompactListView;

    [RelayCommand]
    private void SaveToolPaths()
    {
        VideoSettings v = _services.SettingsStore.Current.Video;
        v.MpvPath = (MpvPathInput ?? string.Empty).Trim();
        v.FfmpegPath = (FfmpegPathInput ?? string.Empty).Trim();
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        UpdateToolHints();
        StatusMessage = "已保存 MPV / FFmpeg 路径配置。";
    }

    [RelayCommand]
    private void CopyRecommendedMpvConf()
    {
        _services.CopyTextToClipboard?.Invoke(RecommendedMpvConfText);
        StatusMessage = "✅ 已复制杜比视界防偏色 mpv.conf 片段。";
    }

    [RelayCommand]
    private async Task ExportCurrentM3u8Async()
    {
        List<VideoItem> videos = IsSeriesDetailOpen && _selectedSeries is not null
            ? [.. _selectedSeries.Episodes]
            : _currentSnapshot.Items.Where(static i => i.Kind == MediaEntryKind.Video && !i.IsJunk).ToList();

        if (videos.Count == 0)
        {
            StatusMessage = "当前视图没有可导出的视频。";
            return;
        }

        string? hostBase = ResolveActiveHttpBaseUrl();
        string m3u8 = VideoMediaHelpers.BuildM3u8Playlist(videos, hostBase);
        string suggested = IsSeriesDetailOpen && _selectedSeries is not null ? _selectedSeries.Title : "homealo-videos";

        if (_services.SaveTextFileAsync is not null)
        {
            string? savedPath = await _services.SaveTextFileAsync(suggested, m3u8);
            if (!string.IsNullOrWhiteSpace(savedPath))
                StatusMessage = $"✅ 已导出 {videos.Count} 部视频的 .m3u8 播放列表：{savedPath}";
            return;
        }

        _services.CopyTextToClipboard?.Invoke(m3u8);
        StatusMessage = $"✅ 已复制 {videos.Count} 部视频的 .m3u8 播放列表内容到剪贴板。";
    }

    [RelayCommand]
    private async Task ClearWatchHistoryAsync()
    {
        int removed = await _videoService.ClearProgressAsync();
        StatusMessage = removed > 0 ? $"已清空 {removed} 条观看进度记录。" : "暂无可清空的观看记录。";
    }

    [RelayCommand]
    private void CloseSeriesDetail()
    {
        IsSeriesDetailOpen = false;
        _selectedSeries = null;
        SeriesDetailPoster = null;
        HasSeriesDetailPoster = false;
    }

    [RelayCommand]
    private async Task PlayNextSeriesEpisodeAsync()
    {
        if (_selectedSeries is null || _selectedSeries.Episodes.Count == 0)
            return;

        VideoItem next = FindNextEpisodeToWatch(_selectedSeries);
        await PlayVideoItemAsync(next);
    }

    private void UpdateToolHints()
    {
        string? mpv = DesktopMpvLauncher.ResolveMpvExecutable(MpvPathInput);
        MpvDetectedHint = mpv is not null
            ? $"可用 MPV：{mpv}（完整保留你的 mpv.conf + 自动启用 JSON IPC 同步进度）"
            : "未自动检测到 mpv，可留空走 PATH 或手动指定 mpv.exe 完整路径";

        string? ffmpeg = FfmpegThumbnailService.ResolveFfmpegExecutable(FfmpegPathInput);
        FfmpegDetectedHint = ffmpeg is not null
            ? $"可用 FFmpeg：{ffmpeg}（离线本地抽帧，零公网请求；当前开关：{(EnableFfmpegThumbnailExtraction ? "开启" : "关闭")}）"
            : "未检测到 ffmpeg（仅在开启「离线抽帧封面」开关时需要；关闭时使用本地海报与质感文字封面卡）";
    }

    private void RebuildFolderChips()
    {
        LocalFolders.Clear();
        foreach (string dir in _services.SettingsStore.Current.Video.LocalLibraryDirectories)
            LocalFolders.Add(new VideoLibraryFolderChipViewModel(dir, RemoveLocalFolder));
    }

    private void ReaggregateSnapshot()
    {
        List<VideoProgressRecord> progress = _videoService.GetAllProgress();
        Dictionary<string, VideoProgressRecord> progMap = progress.ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);
        (List<VideoSeriesGroup> series, List<VideoItem> movies) = VideoLibraryAggregator.Aggregate(
            _currentSnapshot.Items, progMap, FilterJunkDirectories);

        _currentSnapshot.Series = series;
        _currentSnapshot.Movies = movies;
        _currentSnapshot.Progress = progress;
    }

    private void RebuildAllViews()
    {
        SourceSummaryText = string.IsNullOrWhiteSpace(_currentSnapshot.SourceSummary) ? SelectedSourceMode : _currentSnapshot.SourceSummary;
        RebuildContinueWatching();
        RebuildBreadcrumbs();
        RebuildCards();

        if (IsSeriesDetailOpen && _selectedSeries is not null)
        {
            VideoSeriesGroup? refreshed = _currentSnapshot.Series.FirstOrDefault(s =>
                string.Equals(s.SeriesKey, _selectedSeries.SeriesKey, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
                OpenSeriesDetail(refreshed, preserveSeason: true);
            else
                CloseSeriesDetail();
        }
    }

    private void RebuildContinueWatching()
    {
        List<VideoProgressRecord> all = _videoService.GetAllProgress();
        var recent = all.Where(static p => p.IsInProgress).OrderByDescending(static p => p.UpdatedAtUtc).Take(8).ToList();

        ContinueWatchingItems.Clear();
        foreach (VideoProgressRecord rec in recent)
            ContinueWatchingItems.Add(new VideoContinueItemViewModel(rec, ResumeContinueItemAsync, RemoveContinueItemAsync));
        HasContinueWatching = ContinueWatchingItems.Count > 0;
    }

    private void RebuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        bool show = !IsJellyfinAggregatedView || IsIisSourceMode;
        ShowBreadcrumbs = show;
        if (!show) return;

        string rootLabel = IsIisSourceMode ? "📁 IIS 根目录" : "📁 片库根目录";
        Breadcrumbs.Add(new VideoBreadcrumbItemViewModel(rootLabel, string.Empty, string.IsNullOrEmpty(_rawBrowseRelPath), NavigateRawDirectory));

        if (!string.IsNullOrEmpty(_rawBrowseRelPath))
        {
            string[] segs = _rawBrowseRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string acc = string.Empty;
            for (int i = 0; i < segs.Length; i++)
            {
                acc = acc.Length == 0 ? segs[i] : $"{acc}/{segs[i]}";
                string pathCopy = acc;
                Breadcrumbs.Add(new VideoBreadcrumbItemViewModel(segs[i], pathCopy, i == segs.Length - 1, NavigateRawDirectory));
            }
        }
    }

    private void NavigateRawDirectory(string relPath)
    {
        string normalized = relPath.Trim('/');
        if (IsIisSourceMode)
        {
            _ = LoadIisPathAsync(normalized);
            return;
        }

        _rawBrowseRelPath = normalized;
        RebuildBreadcrumbs();
        RebuildCards();
    }

    private void RebuildCards()
    {
        Dictionary<string, VideoProgressRecord> progMap = _videoService
            .GetAllProgress()
            .ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);

        string query = (SearchQuery ?? string.Empty).Trim();
        var cards = new List<VideoCardViewModel>();

        if (IsJellyfinAggregatedView)
        {
            foreach (VideoSeriesGroup series in _currentSnapshot.Series)
            {
                if (!MatchesSeriesFilter(series, query))
                    continue;
                cards.Add(new VideoCardViewModel(series, progMap, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
            }

            foreach (VideoItem movie in _currentSnapshot.Movies)
            {
                progMap.TryGetValue(movie.ProgressKey, out VideoProgressRecord? prog);
                if (!MatchesItemFilter(movie, prog, query))
                    continue;
                cards.Add(new VideoCardViewModel(movie, prog, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
            }
        }
        else
        {
            BuildRawDirectoryCards(cards, progMap, query);
        }

        SortCards(cards);

        DisplayedCards.Clear();
        foreach (VideoCardViewModel card in cards)
        {
            DisplayedCards.Add(card);
            SchedulePosterLoad(card);
        }

        IsEmptyState = DisplayedCards.Count == 0;
        if (IsEmptyState)
        {
            if (!string.IsNullOrEmpty(query) || SelectedFilter != "全部")
            {
                EmptyStateTitle = "没有符合筛选条件的视频";
                EmptyStateHint = "试试清空搜索关键词、切换筛选条件或关闭「过滤杂项目录」。";
            }
            else if (IsLocalSourceMode && LocalFolders.Count == 0)
            {
                EmptyStateTitle = "尚未添加本地片库目录";
                EmptyStateHint = "点击上方「+ 选择目录」添加硬盘中的电影或剧集目录，支持本地海报、.nfo、外挂字幕与 HTTP Range 串流。";
            }
            else if (IsRemoteSourceMode)
            {
                EmptyStateTitle = "尚未连接远端 Homealo Host";
                EmptyStateHint = "填入局域网或 WG 内网中运行了 Homealo Host 的主机地址（如 http://10.240.0.2:7080）后点击「拉取并同步」。";
            }
            else if (IsIisSourceMode)
            {
                EmptyStateTitle = "尚未加载 IIS 视频目录";
                EmptyStateHint = "填入开启了目录浏览的 IIS 视频根地址（如 http://10.240.0.2/video/）后点击「加载 IIS 目录」。";
            }
            else
            {
                EmptyStateTitle = "当前目录暂无视频文件";
                EmptyStateHint = "点击「扫描 / 刷新」重新扫描，或切换回「原始目录树」查看全部文件。";
            }
        }

        int seriesCount = cards.Count(static c => c.IsSeries);
        int videoCount = cards.Count(static c => c.IsVideo);
        int dirCount = cards.Count(static c => c.IsDirectory);
        CountSummaryText = IsJellyfinAggregatedView
            ? $"显示 {seriesCount} 部剧集 · {videoCount} 部电影/单集"
            : $"显示 {dirCount} 文件夹 · {videoCount} 视频";
    }

    private void BuildRawDirectoryCards(
        List<VideoCardViewModel> cards,
        Dictionary<string, VideoProgressRecord> progMap,
        string query)
    {
        if (IsIisSourceMode)
        {
            foreach (VideoItem item in _currentSnapshot.Items)
            {
                if (FilterJunkDirectories && item.IsJunk)
                    continue;
                if (item.Kind == MediaEntryKind.Directory)
                {
                    if (query.Length > 0 && !item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase))
                        continue;
                    cards.Add(new VideoCardViewModel(item.FileName, item.RelativePath.Trim('/'), 0, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
                }
                else if (item.Kind == MediaEntryKind.Video)
                {
                    progMap.TryGetValue(item.ProgressKey, out VideoProgressRecord? prog);
                    if (!MatchesItemFilter(item, prog, query))
                        continue;
                    cards.Add(new VideoCardViewModel(item, prog, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
                }
            }
            return;
        }

        // Virtual folder browsing for Local / Remote Host items
        string prefix = _rawBrowseRelPath.Trim('/');
        var childDirCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (VideoItem item in _currentSnapshot.Items)
        {
            if (item.Kind != MediaEntryKind.Video) continue;
            if (FilterJunkDirectories && item.IsJunk) continue;

            string fullRel = string.IsNullOrEmpty(item.LibraryRootName)
                ? item.RelativePath.Trim('/')
                : $"{item.LibraryRootName}/{item.RelativePath.Trim('/')}";

            if (prefix.Length > 0)
            {
                if (!fullRel.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                    continue;
                fullRel = fullRel[(prefix.Length + 1)..];
            }

            int slash = fullRel.IndexOf('/');
            if (slash > 0)
            {
                string subName = fullRel[..slash];
                childDirCounts[subName] = childDirCounts.GetValueOrDefault(subName) + 1;
            }
            else
            {
                progMap.TryGetValue(item.ProgressKey, out VideoProgressRecord? prog);
                if (!MatchesItemFilter(item, prog, query))
                    continue;
                cards.Add(new VideoCardViewModel(item, prog, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
            }
        }

        foreach ((string dirName, int count) in childDirCounts)
        {
            if (query.Length > 0 && !dirName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            string nextRel = prefix.Length == 0 ? dirName : $"{prefix}/{dirName}";
            cards.Add(new VideoCardViewModel(dirName, nextRel, count, OnCardPrimaryActionAsync, CopyCardLink, ToggleCardWatchedAsync));
        }
    }

    private bool MatchesSeriesFilter(VideoSeriesGroup series, string query)
    {
        if (query.Length > 0)
        {
            bool textMatch = series.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             (series.Plot?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                             series.Episodes.Any(e => e.FileName.Contains(query, StringComparison.OrdinalIgnoreCase));
            if (!textMatch) return false;
        }

        return SelectedFilter switch
        {
            "剧集" => true,
            "电影/单集" => false,
            "杜比视界 / HDR" => series.BestTags.IsDolbyVision || series.BestTags.IsHdr,
            "有外挂字幕 (CC)" => series.BestTags.HasSubtitle,
            "未看完" => series.WatchedEpisodes < series.TotalEpisodes,
            "已看完" => series.TotalEpisodes > 0 && series.WatchedEpisodes >= series.TotalEpisodes,
            _ => true
        };
    }

    private bool MatchesItemFilter(VideoItem item, VideoProgressRecord? progress, string query)
    {
        if (query.Length > 0)
        {
            bool textMatch = item.CleanTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             (item.SeriesTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                             (item.Plot?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
            if (!textMatch) return false;
        }

        bool watched = progress?.IsWatched ?? false;
        return SelectedFilter switch
        {
            "剧集" => item.IsSeriesEpisode,
            "电影/单集" => !item.IsSeriesEpisode,
            "杜比视界 / HDR" => item.Tags.IsDolbyVision || item.Tags.IsHdr,
            "有外挂字幕 (CC)" => item.Tags.HasSubtitle,
            "未看完" => !watched,
            "已看完" => watched,
            _ => true
        };
    }

    private void SortCards(List<VideoCardViewModel> cards)
    {
        cards.Sort((a, b) =>
        {
            // Keep directories first in raw browse mode
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;

            return SelectedSort switch
            {
                "名称 Z→A" => StringComparer.CurrentCultureIgnoreCase.Compare(b.Title, a.Title),
                "最新修改" => b.SortTimestamp.CompareTo(a.SortTimestamp),
                "体积从大到小" => b.SortSizeBytes.CompareTo(a.SortSizeBytes),
                "最近观看" => b.SortLastWatched.CompareTo(a.SortLastWatched),
                _ => StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title)
            };
        });
    }

    private void SchedulePosterLoad(VideoCardViewModel card)
    {
        string? localPath = card.PosterLocalPath;
        string? url = VideoMediaHelpers.ResolvePosterUrl(card.PosterUrl, ResolveActiveHttpBaseUrl());
        string? cacheKey = !string.IsNullOrWhiteSpace(localPath) ? localPath : url;
        if (string.IsNullOrWhiteSpace(cacheKey))
            return;

        if (_posterCache.TryGetValue(cacheKey, out Bitmap? cached))
        {
            card.PosterBitmap = cached;
            return;
        }

        _ = Task.Run(async () =>
        {
            Bitmap? loaded = await LoadPosterBitmapAsync(localPath, url);
            if (loaded is null || _disposed) return;

            if (_posterCache.Count < MaxPosterCacheSize)
                _posterCache.TryAdd(cacheKey, loaded);

            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    card.PosterBitmap = loaded;
            });
        });
    }

    private async Task<Bitmap?> LoadPosterBitmapAsync(string? localPath, string? remoteUrl)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                await using FileStream fs = File.OpenRead(localPath);
                return Bitmap.DecodeToWidth(fs, 360);
            }

            if (!string.IsNullOrWhiteSpace(remoteUrl) && Uri.TryCreate(remoteUrl, UriKind.Absolute, out _))
            {
                byte[] bytes = await _posterHttp.GetByteArrayAsync(remoteUrl);
                using var ms = new MemoryStream(bytes);
                return Bitmap.DecodeToWidth(ms, 360);
            }
        }
        catch
        {
        }
        return null;
    }

    private async Task OnCardPrimaryActionAsync(VideoCardViewModel card)
    {
        if (card.IsSeries && card.Series is not null)
        {
            OpenSeriesDetail(card.Series, preserveSeason: false);
            return;
        }

        if (card.IsDirectory && card.DirectoryRelativePath is not null)
        {
            NavigateRawDirectory(card.DirectoryRelativePath);
            return;
        }

        if (card.Item is not null)
            await PlayVideoItemAsync(card.Item);
    }

    private void OpenSeriesDetail(VideoSeriesGroup series, bool preserveSeason)
    {
        _selectedSeries = series;
        SeriesDetailTitle = series.Title;
        string yearPart = series.Year is { } y ? $"{y} · " : string.Empty;
        string ratingPart = series.Rating is { } r ? $"★ {r:F1} · " : string.Empty;
        SeriesDetailMeta = $"{yearPart}{ratingPart}{series.Seasons.Length} 季 · 已看 {series.WatchedEpisodes}/{series.TotalEpisodes} 集 · {series.LibraryRootName}";
        SeriesDetailPlot = series.Plot ?? string.Empty;
        HasSeriesDetailPlot = !string.IsNullOrWhiteSpace(series.Plot);
        VideoCardViewModel.PopulateBadges(SeriesDetailBadges, series.BestTags);

        VideoItem nextEp = FindNextEpisodeToWatch(series);
        SeriesNextEpisodeButtonText = nextEp.SeasonNumber is { } ns && nextEp.EpisodeNumber is { } ne
            ? $"▶ 续播 S{ns:D2}E{ne:D2}"
            : $"▶ 播放 {nextEp.CleanTitle}";

        if (!preserveSeason || !series.Seasons.Contains(_selectedSeasonNumber))
            _selectedSeasonNumber = nextEp.SeasonNumber ?? (series.Seasons.Length > 0 ? series.Seasons[0] : 1);

        SeriesSeasonTabs.Clear();
        foreach (int s in series.Seasons)
            SeriesSeasonTabs.Add(new VideoSeasonTabViewModel(s, s == _selectedSeasonNumber, SelectSeriesSeason));

        RebuildSeriesEpisodes();
        IsSeriesDetailOpen = true;

        // Load series poster
        string? localPath = series.PosterLocalPath;
        string? url = VideoMediaHelpers.ResolvePosterUrl(series.PosterUrl, ResolveActiveHttpBaseUrl());
        string? cacheKey = !string.IsNullOrWhiteSpace(localPath) ? localPath : url;
        if (!string.IsNullOrWhiteSpace(cacheKey) && _posterCache.TryGetValue(cacheKey, out Bitmap? cached))
        {
            SeriesDetailPoster = cached;
            HasSeriesDetailPoster = true;
        }
        else
        {
            SeriesDetailPoster = null;
            HasSeriesDetailPoster = false;
            if (!string.IsNullOrWhiteSpace(cacheKey))
            {
                _ = Task.Run(async () =>
                {
                    Bitmap? bmp = await LoadPosterBitmapAsync(localPath, url);
                    if (bmp is null || _disposed) return;
                    if (_posterCache.Count < MaxPosterCacheSize)
                        _posterCache.TryAdd(cacheKey, bmp);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && _selectedSeries?.SeriesKey == series.SeriesKey)
                        {
                            SeriesDetailPoster = bmp;
                            HasSeriesDetailPoster = true;
                        }
                    });
                });
            }
        }
    }

    private void SelectSeriesSeason(int seasonNumber)
    {
        _selectedSeasonNumber = seasonNumber;
        foreach (VideoSeasonTabViewModel tab in SeriesSeasonTabs)
            tab.IsSelected = tab.SeasonNumber == seasonNumber;
        RebuildSeriesEpisodes();
    }

    private void RebuildSeriesEpisodes()
    {
        SeriesEpisodes.Clear();
        if (_selectedSeries is null) return;

        Dictionary<string, VideoProgressRecord> progMap = _videoService
            .GetAllProgress()
            .ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);

        foreach (VideoItem ep in _selectedSeries.Episodes)
        {
            if ((ep.SeasonNumber ?? 1) != _selectedSeasonNumber)
                continue;
            progMap.TryGetValue(ep.ProgressKey, out VideoProgressRecord? prog);
            SeriesEpisodes.Add(new VideoEpisodeRowViewModel(
                ep,
                prog,
                row => PlayVideoItemAsync(row.Item),
                row => CopyVideoLink(row.Item),
                row => ToggleItemWatchedAsync(row.Item)));
        }
    }

    private VideoItem FindNextEpisodeToWatch(VideoSeriesGroup series)
    {
        Dictionary<string, VideoProgressRecord> progMap = _videoService
            .GetAllProgress()
            .ToDictionary(static p => p.ProgressKey, StringComparer.OrdinalIgnoreCase);

        // Prefer most recently watched in-progress episode
        VideoItem? mostRecentInProgress = null;
        DateTimeOffset latestTs = DateTimeOffset.MinValue;
        foreach (VideoItem ep in series.Episodes)
        {
            if (progMap.TryGetValue(ep.ProgressKey, out VideoProgressRecord? p) && p.IsInProgress && p.UpdatedAtUtc > latestTs)
            {
                latestTs = p.UpdatedAtUtc;
                mostRecentInProgress = ep;
            }
        }
        if (mostRecentInProgress is not null)
            return mostRecentInProgress;

        // Otherwise first unwatched episode
        foreach (VideoItem ep in series.Episodes)
        {
            if (!progMap.TryGetValue(ep.ProgressKey, out VideoProgressRecord? p) || !p.IsWatched)
                return ep;
        }
        return series.Episodes[0];
    }

    private async Task PlayVideoItemAsync(VideoItem item, double? overrideStartSeconds = null)
    {
        string? hostBase = ResolveActiveHttpBaseUrl();
        (bool ok, string msg) = await _videoService.PlayItemAsync(item, hostBase, overrideStartSeconds);
        StatusMessage = ok ? $"▶ {msg}" : $"⚠ {msg}";
    }

    private async Task ResumeContinueItemAsync(VideoContinueItemViewModel vm)
    {
        VideoItem? matched = _currentSnapshot.Items.FirstOrDefault(i =>
            string.Equals(i.ProgressKey, vm.ProgressKey, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(vm.Record.ItemId) && string.Equals(i.Id, vm.Record.ItemId, StringComparison.OrdinalIgnoreCase)));

        if (matched is not null)
        {
            await PlayVideoItemAsync(matched);
            return;
        }

        if (!string.IsNullOrWhiteSpace(vm.Record.MediaUrl))
        {
            var synthetic = new VideoItem
            {
                Id = vm.Record.ItemId ?? vm.ProgressKey,
                ProgressKey = vm.ProgressKey,
                SourceKind = VideoSourceKind.RemoteHost,
                CleanTitle = vm.Title,
                FileName = vm.Title,
                StreamUrl = vm.Record.MediaUrl
            };
            await PlayVideoItemAsync(synthetic);
        }
        else
        {
            StatusMessage = "未找到该续播条目对应的片源，请先切换到对应片库。";
        }
    }

    private async Task RemoveContinueItemAsync(VideoContinueItemViewModel vm)
    {
        await _videoService.DeleteProgressAsync(vm.ProgressKey);
        StatusMessage = $"已移除续播记录：{vm.Title}";
    }

    private void CopyCardLink(VideoCardViewModel card)
    {
        if (card.Item is not null)
            CopyVideoLink(card.Item);
    }

    private void CopyVideoLink(VideoItem item)
    {
        string? url = VideoMediaHelpers.ResolvePlayableUrl(item, ResolveActiveHttpBaseUrl(), preferLocalFile: false);
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusMessage = "请先开启顶部「内嵌 Host」以生成局域网 / WG HTTP Range 串流直链。";
            return;
        }
        _services.CopyTextToClipboard?.Invoke(url);
        StatusMessage = $"✅ 已复制串流直链：{url}";
    }

    private async Task ToggleCardWatchedAsync(VideoCardViewModel card)
    {
        if (card.Item is not null)
            await ToggleItemWatchedAsync(card.Item);
    }

    private async Task ToggleItemWatchedAsync(VideoItem item)
    {
        VideoProgressRecord? existing = _videoService.Repository.GetProgress(item.ProgressKey);
        bool next = !(existing?.IsWatched ?? false);
        await _videoService.ToggleWatchedAsync(item, next);
        StatusMessage = next ? $"已标记「{item.CleanTitle}」为已看完 ✓" : $"已将「{item.CleanTitle}」重置为未看";
    }

    private string? ResolveActiveHttpBaseUrl()
    {
        if (IsRemoteSourceMode && !string.IsNullOrWhiteSpace(RemoteHostUrlInput))
            return VideoSyncClient.NormalizeHttpBase(RemoteHostUrlInput);

        EmbeddedHostStatus host = _services.HostController.GetStatus();
        if (host.IsRunning && host.BoundUrls.Length > 0)
        {
            // Prefer non-loopback WG/LAN URL for cross-device copy/m3u8
            string? lanUrl = host.BoundUrls.FirstOrDefault(static u =>
                !u.Contains("127.0.0.1", StringComparison.Ordinal) &&
                !u.Contains("localhost", StringComparison.OrdinalIgnoreCase));
            return (lanUrl ?? host.BoundUrls[0]).TrimEnd('/');
        }
        return null;
    }

    private void UpdateHostStreamHint(EmbeddedHostStatus status)
    {
        if (status.IsRunning && status.BoundUrls.Length > 0)
        {
            string? preferred = status.BoundUrls.FirstOrDefault(static u => !u.Contains("127.0.0.1", StringComparison.Ordinal))
                ?? status.BoundUrls[0];
            HostStreamHint = $"HTTP Range 串流已就绪：{preferred.TrimEnd('/')}/api/video/library · /media/stream/{{id}}";
        }
        else if (_services.HostController.IsSupported)
        {
            HostStreamHint = "本机播放直走本地文件；如需手机/另一台电脑通过 WG 串流本机片库，请先开启顶部「启停内嵌 Host」。";
        }
        else
        {
            HostStreamHint = "Android 客户端：请切换至「远端 Homealo Host」或「IIS 目录」模式，点击影片自动唤起 mpv-android。";
        }
    }

    private void OnProgressChanged(VideoProgressRecord _) =>
        Dispatcher.UIThread.Post(() =>
        {
            ReaggregateSnapshot();
            RebuildAllViews();
        });

    private void OnProgressDeleted(string _) =>
        Dispatcher.UIThread.Post(() =>
        {
            ReaggregateSnapshot();
            RebuildAllViews();
        });

    private void OnProgressCleared() =>
        Dispatcher.UIThread.Post(() =>
        {
            ReaggregateSnapshot();
            RebuildAllViews();
        });

    private void OnLibraryScanned(VideoScanResponseDto _) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (IsLocalSourceMode)
            {
                _currentSnapshot = _videoService.GetLocalSnapshot(FilterJunkDirectories);
                RebuildAllViews();
            }
        });

    private void OnPlaybackStateChanged(VideoPlaybackState state) =>
        Dispatcher.UIThread.Post(() =>
        {
            IsMpvPlaying = state.IsPlaying;
            MpvPlaybackBannerText = state.StatusText;
        });

    private void OnSyncStateChanged(VideoSyncState state, string? detail) =>
        Dispatcher.UIThread.Post(() =>
        {
            (SyncBadgeText, SyncBadgeBackground) = state switch
            {
                VideoSyncState.Connected => (detail ?? "已连接远端片库", "#14532D"),
                VideoSyncState.Connecting => (detail ?? "正在连接远端...", "#78350F"),
                _ => IsIisSourceMode ? ("IIS 目录直连", "#78350F") : ("本地模式", "#1E293B")
            };
        });

    private void OnExternalSettingsSaved(HomealoSettings settings) =>
        Dispatcher.UIThread.Post(() =>
        {
            _suppressSettingCallbacks = true;
            try
            {
                if (EnableFfmpegThumbnailExtraction != settings.Video.EnableFfmpegThumbnailExtraction)
                    EnableFfmpegThumbnailExtraction = settings.Video.EnableFfmpegThumbnailExtraction;
                if (MpvPathInput != settings.Video.MpvPath)
                    MpvPathInput = settings.Video.MpvPath;
                if (FfmpegPathInput != settings.Video.FfmpegPath)
                    FfmpegPathInput = settings.Video.FfmpegPath;
                UpdateToolHints();
            }
            finally
            {
                _suppressSettingCallbacks = false;
            }
        });

    private void OnHostStatusChanged(EmbeddedHostStatus status) =>
        Dispatcher.UIThread.Post(() => UpdateHostStreamHint(status));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _videoService.ProgressUpserted -= OnProgressChanged;
        _videoService.ProgressDeleted -= OnProgressDeleted;
        _videoService.ProgressCleared -= OnProgressCleared;
        _videoService.LibraryScanned -= OnLibraryScanned;
        _videoService.PlaybackStateChanged -= OnPlaybackStateChanged;
        _videoService.SyncStateChanged -= OnSyncStateChanged;
        _services.SettingsStore.SettingsSaved -= OnExternalSettingsSaved;
        _services.HostController.StatusChanged -= OnHostStatusChanged;

        foreach (Bitmap bmp in _posterCache.Values)
            bmp.Dispose();
        _posterCache.Clear();
        _posterHttp.Dispose();
    }
}
