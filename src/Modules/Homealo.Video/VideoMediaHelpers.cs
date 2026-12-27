using System.Text;
using System.Text.RegularExpressions;

namespace Homealo.Video;

public static partial class VideoMediaHelpers
{
    public const string RecommendedDolbyVisionMpvConf = """
        vo=gpu-next
        hwdec=auto-safe
        tone-mapping=auto
        # 如果你的显示器开启了 Windows HDR，可取消下面这行注释：
        # target-colorspace-hint=yes
        """;

    public static string BuildM3u8Playlist(IEnumerable<VideoItem> items, string? hostBaseUrl = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        foreach (VideoItem item in items)
        {
            if (item.Kind != MediaEntryKind.Video)
                continue;

            string? url = ResolvePlayableUrl(item, hostBaseUrl, preferLocalFile: false);
            if (string.IsNullOrWhiteSpace(url))
                continue;

            string title = (string.IsNullOrWhiteSpace(item.CleanTitle) ? item.FileName : item.CleanTitle)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
            sb.Append("#EXTINF:-1,").AppendLine(title);
            sb.AppendLine(url);
        }
        return sb.ToString();
    }

    public static string? ResolvePlayableUrl(VideoItem item, string? hostBaseUrl, bool preferLocalFile)
    {
        if (preferLocalFile && !string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath))
            return item.LocalFilePath;

        if (string.IsNullOrWhiteSpace(item.StreamUrl))
            return item.LocalFilePath;

        if (Uri.TryCreate(item.StreamUrl, UriKind.Absolute, out _))
            return item.StreamUrl;

        if (!string.IsNullOrWhiteSpace(hostBaseUrl))
            return hostBaseUrl.TrimEnd('/') + "/" + item.StreamUrl.TrimStart('/');

        return item.LocalFilePath;
    }

    public static string? ResolveSubtitleTarget(VideoItem item, string? hostBaseUrl, bool preferLocalFile)
    {
        if (preferLocalFile && item.Subtitles.Length > 0 &&
            !string.IsNullOrWhiteSpace(item.Subtitles[0].LocalPath) &&
            File.Exists(item.Subtitles[0].LocalPath))
            return item.Subtitles[0].LocalPath;

        if (string.IsNullOrWhiteSpace(item.SubtitleUrl))
            return null;

        if (Uri.TryCreate(item.SubtitleUrl, UriKind.Absolute, out _))
            return item.SubtitleUrl;

        if (!string.IsNullOrWhiteSpace(hostBaseUrl))
            return hostBaseUrl.TrimEnd('/') + "/" + item.SubtitleUrl.TrimStart('/');

        return null;
    }

    public static string? ResolvePosterUrl(string? posterUrl, string? hostBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(posterUrl))
            return null;
        if (Uri.TryCreate(posterUrl, UriKind.Absolute, out _))
            return posterUrl;
        if (!string.IsNullOrWhiteSpace(hostBaseUrl))
            return hostBaseUrl.TrimEnd('/') + "/" + posterUrl.TrimStart('/');
        return null;
    }

    public static string ConvertSrtToWebVtt(string srtContent)
    {
        if (string.IsNullOrWhiteSpace(srtContent))
            return "WEBVTT\n\n";

        string normalized = srtContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        normalized = SrtTimestampRegex().Replace(normalized, "$1.$2");
        return normalized.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : "WEBVTT\n\n" + normalized;
    }

    public static string GetMimeTypeForExtension(string extNoDot) => extNoDot.TrimStart('.').ToLowerInvariant() switch
    {
        "mp4" or "m4v" => "video/mp4",
        "mkv" => "video/x-matroska",
        "webm" => "video/webm",
        "mov" => "video/quicktime",
        "avi" => "video/x-msvideo",
        "wmv" => "video/x-ms-wmv",
        "flv" => "video/x-flv",
        "ts" or "m2ts" => "video/mp2t",
        "ogv" => "video/ogg",
        "vtt" => "text/vtt; charset=utf-8",
        "srt" => "application/x-subrip; charset=utf-8",
        "ass" or "ssa" => "text/plain; charset=utf-8",
        "jpg" or "jpeg" => "image/jpeg",
        "png" => "image/png",
        "webp" => "image/webp",
        "gif" => "image/gif",
        _ => "application/octet-stream"
    };

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) return "-";
        if (bytes < 1024) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double v = bytes / 1024.0;
        int i = 0;
        while (v >= 1024.0 && i < units.Length - 1)
        {
            v /= 1024.0;
            i++;
        }
        return v >= 100 ? $"{v:F0} {units[i]}" : v >= 10 ? $"{v:F1} {units[i]}" : $"{v:F2} {units[i]}";
    }

    [GeneratedRegex(@"(\d{2}:\d{2}:\d{2}),(\d{3})")]
    private static partial Regex SrtTimestampRegex();
}
