using System.Text.Json.Serialization;

namespace Homealo.Video;

[JsonConverter(typeof(JsonStringEnumConverter<VideoSourceKind>))]
public enum VideoSourceKind
{
    Local,
    RemoteHost,
    Iis
}

[JsonConverter(typeof(JsonStringEnumConverter<MediaEntryKind>))]
public enum MediaEntryKind
{
    Directory,
    Video,
    Subtitle,
    Image,
    Audio,
    Other
}

public sealed record VideoMediaTags(
    bool IsDolbyVision,
    bool IsHdr10Plus,
    bool IsHdr,
    string? Resolution,
    bool IsAtmos,
    bool IsTrueHd,
    bool IsDts,
    bool IsHeavyContainer,
    bool HasSpecialAudio,
    bool HasSubtitle,
    bool PreferMpv)
{
    public static VideoMediaTags Empty { get; } = new(false, false, false, null, false, false, false, false, false, false, false);

    public string[] GetDisplayBadges()
    {
        var list = new List<string>(6);
        if (IsDolbyVision) list.Add("DV");
        else if (IsHdr10Plus) list.Add("HDR10+");
        else if (IsHdr) list.Add("HDR");

        if (!string.IsNullOrWhiteSpace(Resolution)) list.Add(Resolution);
        if (IsAtmos) list.Add("Atmos");
        else if (IsTrueHd) list.Add("TrueHD");
        else if (IsDts) list.Add("DTS");

        if (HasSubtitle) list.Add("CC");
        return [.. list];
    }

    public static VideoMediaTags MergeBest(VideoMediaTags a, VideoMediaTags b)
    {
        string? res = PickHigherResolution(a.Resolution, b.Resolution);
        bool dv = a.IsDolbyVision || b.IsDolbyVision;
        bool hdr10Plus = a.IsHdr10Plus || b.IsHdr10Plus;
        bool hdr = a.IsHdr || b.IsHdr;
        bool atmos = a.IsAtmos || b.IsAtmos;
        bool trueHd = a.IsTrueHd || b.IsTrueHd;
        bool dts = a.IsDts || b.IsDts;
        bool heavy = a.IsHeavyContainer || b.IsHeavyContainer;
        bool specialAudio = a.HasSpecialAudio || b.HasSpecialAudio;
        bool sub = a.HasSubtitle || b.HasSubtitle;
        return new VideoMediaTags(dv, hdr10Plus, hdr, res, atmos, trueHd, dts, heavy, specialAudio, sub, a.PreferMpv || b.PreferMpv);
    }

    private static string? PickHigherResolution(string? a, string? b)
    {
        int ra = ResolutionRank(a);
        int rb = ResolutionRank(b);
        return rb > ra ? b : a;
    }

    private static int ResolutionRank(string? res) => res switch
    {
        "8K" => 5,
        "4K" => 4,
        "1440p" => 3,
        "1080p" => 2,
        "720p" => 1,
        _ => 0
    };
}

public sealed record ParsedMediaInfo(
    string CleanTitle,
    string? SeriesTitle,
    int? SeasonNumber,
    int? EpisodeNumber,
    int? EpisodeEndNumber,
    string? EpisodeTitle,
    int? Year,
    bool IsSeriesEpisode,
    VideoMediaTags Tags);

public sealed record NfoMetadata(
    string? Title,
    string? ShowTitle,
    string? Plot,
    int? Year,
    double? Rating,
    int? Season,
    int? Episode,
    string? LocalThumbFileName);

public sealed record VideoSubtitleTrack(
    string Id,
    string FileName,
    string Extension,
    string? LanguageTag,
    [property: JsonIgnore] string? LocalPath,
    string? RelativeUrl);

public sealed class VideoItem
{
    public string Id { get; set; } = string.Empty;
    public string ProgressKey { get; set; } = string.Empty;
    public VideoSourceKind SourceKind { get; set; } = VideoSourceKind.Local;
    public string LibraryRootName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string ParentRelativePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public MediaEntryKind Kind { get; set; } = MediaEntryKind.Video;
    public long SizeBytes { get; set; }
    public DateTimeOffset LastModifiedUtc { get; set; }

    public string CleanTitle { get; set; } = string.Empty;
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? Year { get; set; }
    public string? Plot { get; set; }
    public double? Rating { get; set; }
    public bool IsSeriesEpisode { get; set; }
    public bool IsJunk { get; set; }
    public VideoMediaTags Tags { get; set; } = VideoMediaTags.Empty;

    [JsonIgnore]
    public string? LocalFilePath { get; set; }

    [JsonIgnore]
    public string? PosterLocalPath { get; set; }

    public bool HasPoster { get; set; }
    public string? StreamUrl { get; set; }
    public string? SubtitleUrl { get; set; }
    public string? SubtitleName { get; set; }
    public string? PosterUrl { get; set; }
    public VideoSubtitleTrack[] Subtitles { get; set; } = [];
}

public sealed class VideoProgressRecord
{
    public const double WatchedRatioThreshold = 0.92;

    public string ProgressKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? SeriesTitle { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? ItemId { get; set; }
    public string? MediaUrl { get; set; }
    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public bool IsWatched { get; set; }
    public DateTimeOffset? MpvPlayedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string SourceDevice { get; set; } = string.Empty;

    [JsonIgnore]
    public double ProgressPercent =>
        DurationSeconds > 0 && PositionSeconds > 0
            ? Math.Clamp(PositionSeconds / DurationSeconds * 100.0, 0.0, 100.0)
            : 0.0;

    [JsonIgnore]
    public bool IsInProgress =>
        !IsWatched &&
        ((PositionSeconds >= 5.0 && (DurationSeconds <= 0 || PositionSeconds / DurationSeconds < WatchedRatioThreshold)) ||
         MpvPlayedAtUtc is not null);

    public static bool ComputeWatched(double positionSeconds, double durationSeconds, bool explicitWatched = false) =>
        explicitWatched || (durationSeconds > 10.0 && positionSeconds / durationSeconds >= WatchedRatioThreshold);
}

public sealed class VideoSeriesGroup
{
    public string SeriesKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string LibraryRootName { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string? Plot { get; set; }
    public double? Rating { get; set; }
    public string? PosterUrl { get; set; }

    [JsonIgnore]
    public string? PosterLocalPath { get; set; }

    public VideoMediaTags BestTags { get; set; } = VideoMediaTags.Empty;
    public int TotalEpisodes { get; set; }
    public int WatchedEpisodes { get; set; }
    public int[] Seasons { get; set; } = [];
    public DateTimeOffset LatestModifiedUtc { get; set; }
    public List<VideoItem> Episodes { get; set; } = [];
}

public sealed class VideoLibrarySnapshot
{
    public DateTimeOffset ScannedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public VideoSourceKind SourceKind { get; set; } = VideoSourceKind.Local;
    public string SourceSummary { get; set; } = string.Empty;
    public string CurrentRelativePath { get; set; } = string.Empty;
    public List<VideoItem> Items { get; set; } = [];
    public List<VideoSeriesGroup> Series { get; set; } = [];
    public List<VideoItem> Movies { get; set; } = [];
    public List<VideoProgressRecord> Progress { get; set; } = [];
}

public interface IVideoSourceProvider
{
    VideoSourceKind Kind { get; }
    Task<List<VideoItem>> LoadItemsAsync(string? relativePath = null, CancellationToken cancellationToken = default);
}

// REST / WebSocket DTOs (source-generated JSON, zero reflection)

public sealed record VideoLibraryResponseDto(
    bool Ok,
    DateTimeOffset ScannedAtUtc,
    VideoSourceKind SourceKind,
    string SourceSummary,
    List<VideoItem> Items,
    List<VideoSeriesGroup> Series,
    List<VideoItem> Movies,
    List<VideoProgressRecord> Progress,
    string? Error = null);

public sealed record VideoScanResponseDto(bool Ok, int VideoCount, int SeriesCount, int MovieCount, string? Message = null);

public sealed record VideoProgressListDto(bool Ok, List<VideoProgressRecord> Progress);

public sealed record VideoProgressUpsertRequest(
    string ProgressKey,
    string? Title = null,
    string? SeriesTitle = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null,
    string? ItemId = null,
    string? MediaUrl = null,
    double PositionSeconds = 0,
    double DurationSeconds = 0,
    bool? IsWatched = null,
    bool MarkMpvPlayed = false,
    string? SourceDevice = null);

public sealed record VideoProgressMutationResponseDto(
    bool Ok,
    VideoProgressRecord? Record,
    int AffectedCount,
    string? Error = null);

public sealed record VideoWsEnvelope<T>(string Type, T Data);

public sealed class VideoWsInboundMessage
{
    public string Type { get; set; } = string.Empty;
    public VideoProgressUpsertRequest? Progress { get; set; }
    public string? ProgressKey { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(VideoMediaTags))]
[JsonSerializable(typeof(VideoSubtitleTrack))]
[JsonSerializable(typeof(VideoSubtitleTrack[]))]
[JsonSerializable(typeof(VideoItem))]
[JsonSerializable(typeof(List<VideoItem>))]
[JsonSerializable(typeof(VideoProgressRecord))]
[JsonSerializable(typeof(List<VideoProgressRecord>))]
[JsonSerializable(typeof(VideoSeriesGroup))]
[JsonSerializable(typeof(List<VideoSeriesGroup>))]
[JsonSerializable(typeof(VideoLibrarySnapshot))]
[JsonSerializable(typeof(VideoLibraryResponseDto))]
[JsonSerializable(typeof(VideoScanResponseDto))]
[JsonSerializable(typeof(VideoProgressListDto))]
[JsonSerializable(typeof(VideoProgressUpsertRequest))]
[JsonSerializable(typeof(VideoProgressMutationResponseDto))]
[JsonSerializable(typeof(VideoWsInboundMessage))]
[JsonSerializable(typeof(VideoWsEnvelope<List<VideoProgressRecord>>))]
[JsonSerializable(typeof(VideoWsEnvelope<VideoProgressRecord>))]
[JsonSerializable(typeof(VideoWsEnvelope<string>))]
[JsonSerializable(typeof(VideoWsEnvelope<VideoScanResponseDto>))]
public sealed partial class VideoJsonContext : JsonSerializerContext;
