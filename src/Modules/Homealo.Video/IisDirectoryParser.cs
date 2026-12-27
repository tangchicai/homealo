using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Homealo.Video;

/// <summary>
/// Faithful C# port of video.html's IIS Directory Browsing HTML parser (Chinese & English date formats,
/// &lt;dir&gt; and byte-size extraction, parent-directory filtering, and automatic subtitle pairing).
/// </summary>
public static partial class IisDirectoryParser
{
    public static List<VideoItem> ParseDirectoryHtml(string html, string baseUrl, string? currentRelativePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        if (string.IsNullOrWhiteSpace(html))
            return [];

        if (!Uri.TryCreate(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute, out Uri? baseUri))
            throw new ArgumentException($"无效的 IIS 目录地址: '{baseUrl}'", nameof(baseUrl));

        // Prefer <pre> block emitted by IIS/Apache; fall back to full document
        string scope = html;
        Match preMatch = PreBlockRegex().Match(html);
        if (preMatch.Success)
            scope = preMatch.Groups["body"].Value;

        var parsedEntries = new List<VideoItem>();
        MatchCollection anchors = AnchorRegex().Matches(scope);

        for (int i = 0; i < anchors.Count; i++)
        {
            Match a = anchors[i];
            string rawHref = WebUtility.HtmlDecode(a.Groups["href"].Value).Trim();
            string label = StripHtmlTags(WebUtility.HtmlDecode(a.Groups["label"].Value)).Trim();

            if (rawHref.Length == 0 || rawHref.StartsWith('?') || rawHref.StartsWith('#'))
                continue;
            if (ParentLabelRegex().IsMatch(label) || rawHref == "../" || rawHref == "..")
                continue;

            if (!Uri.TryCreate(baseUri, rawHref, out Uri? resolved))
                continue;
            if (!resolved.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                !resolved.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(resolved.AbsolutePath, baseUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                continue;

            // Read IIS metadata immediately preceding <a href> on the same line (after previous </a> or <br> or newline)
            int lineStart = i > 0 ? anchors[i - 1].Index + anchors[i - 1].Length : 0;
            string metaChunk = scope.Substring(lineStart, a.Index - lineStart);
            string metaBefore = ExtractTrailingLineMeta(metaChunk);

            bool isDir = rawHref.EndsWith('/') || DirMarkerRegex().IsMatch(metaBefore);
            long size = -1;
            string dateRaw = string.Empty;

            if (metaBefore.Length > 0)
            {
                Match dirMatch = MetaDirRegex().Match(metaBefore);
                if (dirMatch.Success)
                {
                    isDir = true;
                    dateRaw = dirMatch.Groups["date"].Value.Trim();
                }
                else
                {
                    Match sizeMatch = MetaSizeRegex().Match(metaBefore);
                    if (sizeMatch.Success)
                    {
                        dateRaw = sizeMatch.Groups["date"].Value.Trim();
                        string digits = sizeMatch.Groups["size"].Value.Replace(",", string.Empty, StringComparison.Ordinal);
                        if (long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSize))
                            size = parsedSize;
                    }
                    else
                    {
                        dateRaw = metaBefore;
                    }
                }
            }

            DateTimeOffset mtime = ParseIisDate(dateRaw);

            string name = label;
            if (name.Length == 0)
            {
                string trimmedPath = resolved.AbsolutePath.TrimEnd('/');
                int slash = trimmedPath.LastIndexOf('/');
                string seg = slash >= 0 ? trimmedPath[(slash + 1)..] : trimmedPath;
                name = SafeUnescape(seg);
            }
            if (name.EndsWith('/'))
                name = name[..^1];
            if (name.Length == 0 || name is "." or "..")
                continue;

            MediaEntryKind kind = MediaTitleParser.ClassifyExtension(name, isDir);
            string ext = isDir ? "DIR" : MediaTitleParser.GetExtensionNoDot(name);
            string absUrl = resolved.AbsoluteUri;
            string relPath = ComputeRelativePath(resolved.AbsolutePath, currentRelativePath, name, isDir);
            string? parentFolder = ExtractParentFolderName(currentRelativePath);

            ParsedMediaInfo parsed = kind == MediaEntryKind.Video
                ? MediaTitleParser.Parse(name, parentFolderName: parentFolder)
                : new ParsedMediaInfo(name, null, null, null, null, null, null, false, VideoMediaTags.Empty);

            bool isJunk = isDir
                ? MediaTitleParser.IsJunkDirectoryName(name)
                : kind == MediaEntryKind.Video && MediaTitleParser.IsJunkVideoFile(name, size);

            string id = ComputeStableId("iis", absUrl);
            parsedEntries.Add(new VideoItem
            {
                Id = id,
                ProgressKey = $"iis:{resolved.AbsolutePath}",
                SourceKind = VideoSourceKind.Iis,
                LibraryRootName = "IIS",
                RelativePath = relPath,
                ParentRelativePath = (currentRelativePath ?? string.Empty).Trim('/'),
                FileName = name,
                Extension = ext,
                Kind = kind,
                SizeBytes = size,
                LastModifiedUtc = mtime,
                CleanTitle = parsed.CleanTitle,
                SeriesTitle = parsed.SeriesTitle,
                SeasonNumber = parsed.SeasonNumber,
                EpisodeNumber = parsed.EpisodeNumber,
                Year = parsed.Year,
                IsSeriesEpisode = parsed.IsSeriesEpisode,
                IsJunk = isJunk,
                Tags = parsed.Tags,
                StreamUrl = isDir ? null : absUrl
            });
        }

        PairSubtitlesInDirectory(parsedEntries);
        return parsedEntries;
    }

    private static void PairSubtitlesInDirectory(List<VideoItem> entries)
    {
        var subsByStem = new Dictionary<string, List<VideoSubtitleTrack>>(StringComparer.OrdinalIgnoreCase);
        foreach (VideoItem it in entries)
        {
            if (it.Kind != MediaEntryKind.Subtitle || string.IsNullOrWhiteSpace(it.StreamUrl))
                continue;

            string stem = MediaTitleParser.GetBaseNameNoExt(it.FileName);
            string baseStem = StripSubtitleLanguageSuffix(stem, out string? lang);
            var track = new VideoSubtitleTrack(it.Id, it.FileName, it.Extension, lang, null, it.StreamUrl);

            AddSubKey(subsByStem, stem, track);
            if (!string.Equals(baseStem, stem, StringComparison.OrdinalIgnoreCase))
                AddSubKey(subsByStem, baseStem, track);
        }

        foreach (VideoItem it in entries)
        {
            if (it.Kind != MediaEntryKind.Video)
                continue;

            string stem = MediaTitleParser.GetBaseNameNoExt(it.FileName);
            if (!subsByStem.TryGetValue(stem, out List<VideoSubtitleTrack>? matches) || matches.Count == 0)
                continue;

            VideoSubtitleTrack[] ordered =
            [
                .. matches
                    .DistinctBy(static t => t.RelativeUrl, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static t => SubtitlePriority(t.Extension))
            ];

            it.Subtitles = ordered;
            it.SubtitleUrl = ordered[0].RelativeUrl;
            it.SubtitleName = ordered[0].FileName;
            it.Tags = it.Tags with { HasSubtitle = true };
        }
    }

    internal static int SubtitlePriority(string ext) => ext.ToLowerInvariant() switch
    {
        "ass" => 0,
        "srt" => 1,
        "vtt" => 2,
        "ssa" => 3,
        _ => 9
    };

    internal static string StripSubtitleLanguageSuffix(string stem, out string? languageTag)
    {
        languageTag = null;
        int dot = stem.LastIndexOf('.');
        if (dot <= 0 || dot >= stem.Length - 1)
            return stem;

        string suffix = stem[(dot + 1)..];
        if (suffix.Length is >= 2 and <= 8 && SubtitleLangRegex().IsMatch(suffix))
        {
            languageTag = suffix;
            return stem[..dot];
        }
        return stem;
    }

    private static void AddSubKey(Dictionary<string, List<VideoSubtitleTrack>> map, string key, VideoSubtitleTrack track)
    {
        if (!map.TryGetValue(key, out List<VideoSubtitleTrack>? list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(track);
    }

    internal static DateTimeOffset ParseIisDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DateTimeOffset.MinValue;

        string cleaned = raw.Trim()
            .Replace("年", "/", StringComparison.Ordinal)
            .Replace("月", "/", StringComparison.Ordinal)
            .Replace("日", string.Empty, StringComparison.Ordinal);
        cleaned = WhitespaceCollapseRegex().Replace(cleaned, " ");

        string[] formats =
        [
            "yyyy/M/d H:mm",
            "yyyy/M/d H:mm:ss",
            "yyyy-M-d H:mm",
            "yyyy-M-d H:mm:ss",
            "M/d/yyyy h:mm tt",
            "M/d/yyyy h:mm:ss tt",
            "M/d/yyyy H:mm",
            "d/M/yyyy H:mm",
            "yyyy/M/d tt h:mm"
        ];

        if (DateTime.TryParseExact(cleaned, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
            return new DateTimeOffset(dt).ToUniversalTime();

        if (DateTime.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dt))
            return new DateTimeOffset(dt).ToUniversalTime();

        if (DateTime.TryParse(cleaned, CultureInfo.GetCultureInfo("zh-CN"), DateTimeStyles.AssumeLocal, out dt))
            return new DateTimeOffset(dt).ToUniversalTime();

        return DateTimeOffset.MinValue;
    }

    internal static string ComputeStableId(string prefix, string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{prefix}:{key}"));
        return Convert.ToHexStringLower(hash.AsSpan().Slice(0, 8));
    }

    private static string ExtractTrailingLineMeta(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return string.Empty;

        // Cut at last <br> or newline so we only inspect the current listing line
        int cut = chunk.LastIndexOf('\n');
        Match br = LastBrRegex().Match(chunk);
        if (br.Success && br.Index + br.Length > cut)
            cut = br.Index + br.Length;

        string tail = cut >= 0 && cut < chunk.Length ? chunk[cut..] : chunk;
        // Preserve literal <dir> before stripping any other tags
        tail = tail.Replace("<dir>", "__IIS_DIR__", StringComparison.OrdinalIgnoreCase);
        tail = StripHtmlTags(tail);
        tail = WebUtility.HtmlDecode(tail).Replace('\u00a0', ' ').Replace("__IIS_DIR__", "<dir>", StringComparison.Ordinal).Trim();
        return tail;
    }

    private static string StripHtmlTags(string s) => HtmlTagRegex().Replace(s, string.Empty);

    private static string SafeUnescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch { return value; }
    }

    private static string ComputeRelativePath(string resolvedPath, string? currentRel, string name, bool isDir)
    {
        string prefix = (currentRel ?? string.Empty).Trim('/');
        if (prefix.Length == 0)
            return isDir ? $"{name}/" : name;
        return isDir ? $"{prefix}/{name}/" : $"{prefix}/{name}";
    }

    private static string? ExtractParentFolderName(string? currentRel)
    {
        if (string.IsNullOrWhiteSpace(currentRel))
            return null;
        string trimmed = currentRel.Trim('/');
        int slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    [GeneratedRegex(@"<pre\b[^>]*>(?<body>.*?)</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PreBlockRegex();

    [GeneratedRegex(@"<a\s+[^>]*href\s*=\s*(?:""(?<href>[^""]*)""|'(?<href>[^']*)'|(?<href>[^\s>]+))[^>]*>(?<label>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"^\[?\s*(to parent directory|转到父目录|parent directory)\s*\]?$", RegexOptions.IgnoreCase)]
    private static partial Regex ParentLabelRegex();

    [GeneratedRegex(@"<dir>", RegexOptions.IgnoreCase)]
    private static partial Regex DirMarkerRegex();

    [GeneratedRegex(@"^(?<date>.*?)\s*<dir>\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex MetaDirRegex();

    [GeneratedRegex(@"^(?<date>.*?)\s+(?<size>[\d,]+)\s*$")]
    private static partial Regex MetaSizeRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.RightToLeft)]
    private static partial Regex LastBrRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceCollapseRegex();

    [GeneratedRegex(@"^(zh|chs|cht|sc|tc|cn|en|eng|jp|jpn|ja|ko|kor|chi|zho|zh-cn|zh-tw|zh-hans|zh-hant|default|forced)$", RegexOptions.IgnoreCase)]
    private static partial Regex SubtitleLangRegex();
}

/// <summary>
/// Live IIS Directory Browsing source provider.
/// </summary>
public sealed class IisDirectorySourceProvider : IVideoSourceProvider, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public VideoSourceKind Kind => VideoSourceKind.Iis;
    public string RootUrl { get; set; }

    public IisDirectorySourceProvider(string rootUrl, HttpClient? httpClient = null)
    {
        RootUrl = rootUrl;
        _ownsHttpClient = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<List<VideoItem>> LoadItemsAsync(string? relativePath = null, CancellationToken cancellationToken = default)
    {
        string normalizedRoot = NormalizeRootUrl(RootUrl);
        string cleanRel = (relativePath ?? string.Empty).Trim('/');
        string targetUrl = cleanRel.Length == 0
            ? normalizedRoot
            : normalizedRoot + string.Join('/', cleanRel.Split('/').Select(Uri.EscapeDataString)) + "/";

        using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
        req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoStore = true, NoCache = true };

        using HttpResponseMessage res = await _http.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        string html = await res.Content.ReadAsStringAsync(cancellationToken);
        return IisDirectoryParser.ParseDirectoryHtml(html, targetUrl, cleanRel);
    }

    public static string NormalizeRootUrl(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);
        string trimmed = raw.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            trimmed = "http://" + trimmed;
        if (!trimmed.EndsWith('/'))
            trimmed += "/";
        return trimmed;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
