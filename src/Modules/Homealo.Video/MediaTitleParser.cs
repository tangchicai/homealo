using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Homealo.Video;

public static partial class MediaTitleParser
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "webm", "mkv", "mov", "m4v", "avi", "wmv", "flv", "ts", "m2ts", "ogv"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "vtt", "srt", "ass", "ssa"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "png", "webp", "gif", "bmp", "avif"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "flac", "wav", "m4a", "aac", "ogg", "opus", "wma"
    };

    private static readonly HashSet<string> HeavyContainers = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "ts", "m2ts", "avi", "wmv"
    };

    private static readonly HashSet<string> JunkDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "extras", "extra", "featurettes", "featurette", "behind the scenes", "deleted scenes",
        "interviews", "trailers", "trailer", "sample", "samples", "subs", "subtitles", "subtitle",
        "bdmv", "certificate", "@eadir", "__macosx", "$recycle.bin", "system volume information",
        "bonus", "bonus features", "making of", "ost", "soundtrack", "artwork", "scans",
        "花絮", "预告", "预告片", "特典", "字幕", "幕后花絮"
    };

    private static readonly string[] ChineseDigits = ["零", "一", "二", "三", "四", "五", "六", "七", "八", "九", "十"];

    public static string GetExtensionNoDot(string name)
    {
        int idx = name.LastIndexOf('.');
        return idx > 0 && idx < name.Length - 1 ? name.AsSpan(idx + 1).ToString().ToLowerInvariant() : string.Empty;
    }

    public static string GetBaseNameNoExt(string name)
    {
        int idx = name.LastIndexOf('.');
        return idx > 0 ? name[..idx] : name;
    }

    public static MediaEntryKind ClassifyExtension(string name, bool isDirectory)
    {
        if (isDirectory) return MediaEntryKind.Directory;
        string ext = GetExtensionNoDot(name);
        if (VideoExtensions.Contains(ext)) return MediaEntryKind.Video;
        if (SubtitleExtensions.Contains(ext)) return MediaEntryKind.Subtitle;
        if (ImageExtensions.Contains(ext)) return MediaEntryKind.Image;
        if (AudioExtensions.Contains(ext)) return MediaEntryKind.Audio;
        return MediaEntryKind.Other;
    }

    public static bool IsVideoExtension(string extensionNoDot) => VideoExtensions.Contains(extensionNoDot);
    public static bool IsSubtitleExtension(string extensionNoDot) => SubtitleExtensions.Contains(extensionNoDot);
    public static bool IsImageExtension(string extensionNoDot) => ImageExtensions.Contains(extensionNoDot);

    public static bool IsJunkDirectoryName(string? directoryName)
    {
        if (string.IsNullOrWhiteSpace(directoryName))
            return false;

        string trimmed = directoryName.Trim();
        if (trimmed.StartsWith('.') || trimmed.StartsWith('$'))
            return true;

        return JunkDirectoryNames.Contains(trimmed);
    }

    public static bool IsJunkVideoFile(string fileName, long sizeBytes = -1)
    {
        string stem = GetBaseNameNoExt(fileName);
        if (SampleOrTrailerRegex().IsMatch(stem))
        {
            // Keep large full movies whose title happens to contain "sample" (> 250 MB)
            if (sizeBytes < 0 || sizeBytes < 250L * 1024 * 1024)
                return true;
        }
        return false;
    }

    public static VideoMediaTags DetectMediaTags(string name, string extensionNoDot, bool hasSubtitle = false)
    {
        string ext = extensionNoDot.TrimStart('.').ToLowerInvariant();
        bool isDv = DolbyVisionRegex().IsMatch(name);
        bool isHdr10Plus = Hdr10PlusRegex().IsMatch(name);
        bool isHdr = isHdr10Plus || HdrRegex().IsMatch(name);

        string? resolution = null;
        if (Res8KRegex().IsMatch(name)) resolution = "8K";
        else if (Res4KRegex().IsMatch(name)) resolution = "4K";
        else if (Res1440Regex().IsMatch(name)) resolution = "1440p";
        else if (Res1080Regex().IsMatch(name)) resolution = "1080p";
        else if (Res720Regex().IsMatch(name)) resolution = "720p";

        bool isAtmos = AtmosRegex().IsMatch(name);
        bool isTrueHd = TrueHdRegex().IsMatch(name);
        bool isDts = DtsRegex().IsMatch(name);
        bool hasSpecialAudio = isAtmos || isTrueHd || isDts || SpecialAudioRegex().IsMatch(name);
        bool isHeavyContainer = HeavyContainers.Contains(ext);
        bool preferMpv = isDv || isHdr || isHeavyContainer || hasSpecialAudio;

        return new VideoMediaTags(
            IsDolbyVision: isDv,
            IsHdr10Plus: isHdr10Plus,
            IsHdr: isHdr,
            Resolution: resolution,
            IsAtmos: isAtmos,
            IsTrueHd: isTrueHd,
            IsDts: isDts,
            IsHeavyContainer: isHeavyContainer,
            HasSpecialAudio: hasSpecialAudio,
            HasSubtitle: hasSubtitle,
            PreferMpv: preferMpv);
    }

    public static ParsedMediaInfo Parse(
        string fileName,
        string? parentFolderName = null,
        string? grandParentFolderName = null,
        bool hasSubtitle = false)
    {
        string ext = GetExtensionNoDot(fileName);
        string stem = GetBaseNameNoExt(fileName);
        VideoMediaTags tags = DetectMediaTags(fileName, ext, hasSubtitle);

        int? folderSeason = TryParseSeasonFolderName(parentFolderName);
        string? folderSeriesHint = folderSeason is not null
            ? CleanRawTitle(grandParentFolderName)
            : CleanRawTitle(parentFolderName);

        int? season = null;
        int? episode = null;
        int? episodeEnd = null;
        string? seriesRaw = null;
        string? episodeTitleRaw = null;

        // 1. S01E02 / S1E2 / S01.E02 / S01E02-E03
        Match m = SeasonEpisodeRegex().Match(stem);
        if (m.Success)
        {
            season = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            if (m.Groups["e2"].Success)
                episodeEnd = int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture);
            seriesRaw = stem[..m.Index];
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        // 2. 1x02
        else if ((m = AltSeasonEpisodeRegex().Match(stem)).Success)
        {
            season = int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            seriesRaw = stem[..m.Index];
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        // 3. Chinese: 第2季 第03集 / 第二季第3话
        else if ((m = ChineseSeasonEpisodeRegex().Match(stem)).Success)
        {
            season = ParseChineseOrArabicNumber(m.Groups["s"].Value);
            episode = ParseChineseOrArabicNumber(m.Groups["e"].Value);
            seriesRaw = stem[..m.Index];
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        // 4. Chinese episode only: 第03集 / 第3话 / 第03期 (explicitly excluding 全12集)
        else if ((m = ChineseEpisodeOnlyRegex().Match(stem)).Success)
        {
            season = folderSeason ?? TryExtractSeasonFromText(stem[..m.Index]) ?? 1;
            episode = ParseChineseOrArabicNumber(m.Groups["e"].Value);
            seriesRaw = StripChineseSeasonToken(stem[..m.Index]);
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        // 5. EP01 / Ep.03 / E05 / Episode 04
        else if ((m = EpOnlyRegex().Match(stem)).Success)
        {
            season = folderSeason ?? TryExtractSeasonFromText(stem[..m.Index]) ?? 1;
            episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            seriesRaw = StripChineseSeasonToken(stem[..m.Index]);
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        // 6. Anime bracket or dash episode: [01] / - 04 / pure numeric file inside Season folder
        else if ((m = AnimeEpisodeRegex().Match(stem)).Success && IsPlausibleEpisodeNumber(m.Groups["e"].Value))
        {
            season = folderSeason ?? TryExtractSeasonFromText(stem[..m.Index]) ?? 1;
            episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            seriesRaw = stem[..m.Index];
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }
        else if (folderSeason is not null && (m = LeadingNumberEpisodeRegex().Match(stem)).Success && IsPlausibleEpisodeNumber(m.Groups["e"].Value))
        {
            season = folderSeason;
            episode = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            seriesRaw = folderSeriesHint;
            episodeTitleRaw = stem[(m.Index + m.Length)..];
        }

        int? year = ExtractYear(stem) ?? ExtractYear(parentFolderName);
        bool isSeriesEpisode = episode is not null;

        if (isSeriesEpisode)
        {
            string cleanedSeries = CleanRawTitle(seriesRaw);
            if (string.IsNullOrWhiteSpace(cleanedSeries) || IsGenericEpisodePrefix(cleanedSeries))
                cleanedSeries = !string.IsNullOrWhiteSpace(folderSeriesHint) ? folderSeriesHint : CleanRawTitle(stem);

            // Remove trailing season token if left inside series title
            cleanedSeries = StripTrailingSeasonFromSeries(cleanedSeries);
            if (string.IsNullOrWhiteSpace(cleanedSeries))
                cleanedSeries = CleanRawTitle(stem);

            string? cleanedEpTitle = CleanEpisodeTitle(episodeTitleRaw);
            string formattedEp = $"S{season ?? 1:D2}E{episode:D2}";
            string displayTitle = !string.IsNullOrWhiteSpace(cleanedEpTitle)
                ? $"{formattedEp} · {cleanedEpTitle}"
                : $"{cleanedSeries} {formattedEp}";

            return new ParsedMediaInfo(
                CleanTitle: displayTitle,
                SeriesTitle: cleanedSeries,
                SeasonNumber: season ?? 1,
                EpisodeNumber: episode,
                EpisodeEndNumber: episodeEnd,
                EpisodeTitle: cleanedEpTitle,
                Year: year,
                IsSeriesEpisode: true,
                Tags: tags);
        }

        string cleanMovieTitle = CleanRawTitle(stem);
        if (string.IsNullOrWhiteSpace(cleanMovieTitle))
            cleanMovieTitle = stem;

        return new ParsedMediaInfo(
            CleanTitle: cleanMovieTitle,
            SeriesTitle: null,
            SeasonNumber: null,
            EpisodeNumber: null,
            EpisodeEndNumber: null,
            EpisodeTitle: null,
            Year: year,
            IsSeriesEpisode: false,
            Tags: tags);
    }

    public static int? TryParseSeasonFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            return null;

        Match m = SeasonFolderRegex().Match(folderName.Trim());
        if (m.Success)
            return int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture);

        Match cn = ChineseSeasonOnlyRegex().Match(folderName.Trim());
        if (cn.Success && cn.Value.Length == folderName.Trim().Length)
            return ParseChineseOrArabicNumber(cn.Groups["s"].Value);

        return null;
    }

    public static NfoMetadata? TryParseNfoFile(string nfoFilePath)
    {
        if (!File.Exists(nfoFilePath))
            return null;

        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true
            };
            using XmlReader reader = XmlReader.Create(nfoFilePath, settings);
            XDocument doc = XDocument.Load(reader);
            XElement? root = doc.Root;
            if (root is null)
                return null;

            string? title = ReadTrimmedElement(root, "title");
            string? showTitle = ReadTrimmedElement(root, "showtitle");
            string? plot = ReadTrimmedElement(root, "plot") ?? ReadTrimmedElement(root, "outline");

            int? year = null;
            if (int.TryParse(ReadTrimmedElement(root, "year"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && y is >= 1900 and <= 2100)
                year = y;

            double? rating = null;
            if (double.TryParse(ReadTrimmedElement(root, "rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out double r) && r is > 0 and <= 10)
                rating = Math.Round(r, 1);

            int? season = int.TryParse(ReadTrimmedElement(root, "season"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ? s : null;
            int? episode = int.TryParse(ReadTrimmedElement(root, "episode"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ep) ? ep : null;

            // Strictly offline: ignore remote http/https <thumb> links, only accept local filenames
            string? localThumb = null;
            foreach (XElement thumbEl in root.Elements("thumb"))
            {
                string val = thumbEl.Value.Trim();
                if (val.Length == 0) continue;
                if (val.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    val.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    val.Contains("..", StringComparison.Ordinal))
                    continue;
                localThumb = val;
                break;
            }

            return new NfoMetadata(title, showTitle, plot, year, rating, season, episode, localThumb);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadTrimmedElement(XElement root, string name)
    {
        string? val = root.Element(name)?.Value.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static int? ExtractYear(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        Match m = YearRegex().Match(text);
        if (!m.Success)
            return null;

        if (int.TryParse(m.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year) &&
            year is >= 1920 and <= 2099)
            return year;

        return null;
    }

    private static int? TryExtractSeasonFromText(string text)
    {
        Match cn = ChineseSeasonOnlyRegex().Match(text);
        if (cn.Success)
            return ParseChineseOrArabicNumber(cn.Groups["s"].Value);

        Match en = SeasonTokenInTextRegex().Match(text);
        if (en.Success)
            return int.Parse(en.Groups["s"].Value, CultureInfo.InvariantCulture);

        return null;
    }

    private static string StripChineseSeasonToken(string text) =>
        ChineseSeasonOnlyRegex().Replace(text, " ");

    private static string StripTrailingSeasonFromSeries(string title)
    {
        string s = TrailingSeasonSuffixRegex().Replace(title, string.Empty).Trim();
        return s.Trim('-', '_', '.', ' ');
    }

    private static int? ParseChineseOrArabicNumber(string raw)
    {
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric))
            return numeric;

        string s = raw.Trim();
        if (s.Length == 0) return null;
        if (s == "十") return 10;

        int tenIdx = s.IndexOf('十');
        if (tenIdx >= 0)
        {
            int tens = tenIdx == 0 ? 1 : IndexOfChineseDigit(s[..tenIdx]);
            int ones = tenIdx == s.Length - 1 ? 0 : IndexOfChineseDigit(s[(tenIdx + 1)..]);
            if (tens >= 0 && ones >= 0)
                return tens * 10 + ones;
        }

        int single = IndexOfChineseDigit(s);
        return single >= 0 ? single : null;
    }

    private static int IndexOfChineseDigit(string s)
    {
        for (int i = 0; i < ChineseDigits.Length; i++)
        {
            if (s == ChineseDigits[i])
                return i;
        }
        return -1;
    }

    private static bool IsPlausibleEpisodeNumber(string raw)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            return false;
        if (n <= 0 || n > 1999)
            return false;
        // Avoid resolutions and years
        if (n is 264 or 265 or 480 or 720 or 1080 or 1440 or 2160)
            return false;
        if (n >= 1920)
            return false;
        return true;
    }

    private static bool IsGenericEpisodePrefix(string title) =>
        title.Equals("episode", StringComparison.OrdinalIgnoreCase) ||
        title.Equals("ep", StringComparison.OrdinalIgnoreCase) ||
        title.Equals("e", StringComparison.OrdinalIgnoreCase);

    internal static string CleanRawTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string s = raw.Trim();
        // Strip leading fansub group tag like [SubGroup]
        s = LeadingBracketTagRegex().Replace(s, " ");

        // Cut everything from first technical release marker onward (2160p, WEB-DL, BluRay, x265, DV, HDR, etc.)
        Match cut = ReleaseCutPointRegex().Match(s);
        if (cut.Success && cut.Index > 0)
            s = s[..cut.Index];

        // Remove year tokens in parentheses or trailing standalone year
        s = YearWrapRegex().Replace(s, " ");
        s = EmptyBracketsRegex().Replace(s, " ");
        s = s.Replace('.', ' ').Replace('_', ' ');
        s = MultiWhitespaceRegex().Replace(s, " ").Trim(' ', '-', '·', '[', ']', '(', ')');
        return s;
    }

    private static string? CleanEpisodeTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        Match cut = ReleaseCutPointRegex().Match(trimmed);
        if (cut.Success && cut.Index == 0)
            return null;

        string cleaned = CleanRawTitle(trimmed);
        if (cleaned.Length == 0)
            return null;
        // Discard pure release-group residuals like "FLUX" or "10bit"
        if (cleaned.Length <= 2 && cleaned.All(static c => char.IsAsciiLetterOrDigit(c)))
            return null;
        return cleaned;
    }

    // Source-generated regexes
    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(dv|dovi|dolby[\s._\-]?vision|dvh1|dvhe)(?:$|[\s._\-\]\)])|杜比视界", RegexOptions.IgnoreCase)]
    private static partial Regex DolbyVisionRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])hdr10\+(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Hdr10PlusRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(hdr10|hdr|hlg)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex HdrRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(4320p|8k)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Res8KRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(2160p|4k|uhd)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Res4KRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(1440p|2k)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Res1440Regex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(1080p|1080i|fhd)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Res1080Regex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(720p|hd)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex Res720Regex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])atmos(?:$|[\s._\-\]\)])|全景声", RegexOptions.IgnoreCase)]
    private static partial Regex AtmosRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])truehd(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex TrueHdRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])dts(?:[\-._:]?(?:hd|x|ma))?(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex DtsRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(eac3|ddp\d*(?:\.\d)?|dd\+|ac3|flac)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialAudioRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(sample|trailer|preview|teaser|ncop|nced)(?:$|[\s._\-\]\)])|预告片?", RegexOptions.IgnoreCase)]
    private static partial Regex SampleOrTrailerRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])S(?<s>\d{1,2})[\s._\-]?E(?<e>\d{1,3})(?:[\-_]?E(?<e2>\d{1,3}))?(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisodeRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(?<s>\d{1,2})x(?<e>\d{2,3})(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex AltSeasonEpisodeRegex();

    [GeneratedRegex(@"第(?<s>\d{1,2}|[一二三四五六七八九十]{1,3})季[\s._\-]*第(?<e>\d{1,3}|[一二三四五六七八九十]{1,3})[集话話期]")]
    private static partial Regex ChineseSeasonEpisodeRegex();

    [GeneratedRegex(@"(?<!全)第(?<e>\d{1,3}|[一二三四五六七八九十]{1,3})[集话話期]")]
    private static partial Regex ChineseEpisodeOnlyRegex();

    [GeneratedRegex(@"第(?<s>\d{1,2}|[一二三四五六七八九十]{1,3})季")]
    private static partial Regex ChineseSeasonOnlyRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(?:EP|Episode|E)\.?[\s]?(?<e>\d{1,3})(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex EpOnlyRegex();

    [GeneratedRegex(@"(?:\[(?<e>\d{2,3})(?:v\d)?\]|\s-\s(?<e>\d{2,3})(?:v\d)?(?:$|[\s._\-\[\(]))", RegexOptions.IgnoreCase)]
    private static partial Regex AnimeEpisodeRegex();

    [GeneratedRegex(@"^(?<e>\d{1,3})(?:$|[\s._\-])")]
    private static partial Regex LeadingNumberEpisodeRegex();

    [GeneratedRegex(@"^(?:Season[\s._\-]?|S)(?<s>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolderRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(?:Season[\s._\-]?|S)(?<s>\d{1,2})(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonTokenInTextRegex();

    [GeneratedRegex(@"(?:[\s._\-]+(?:Season[\s._\-]?\d{1,2}|S\d{1,2}|第(?:\d{1,2}|[一二三四五六七八九十]{1,3})季))+$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingSeasonSuffixRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(?<y>(?:19|20)\d{2})(?:$|[\s._\-\]\)])")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"[\(\[\s._\-]+(?:19|20)\d{2}[\)\]\s._\-]*$")]
    private static partial Regex YearWrapRegex();

    [GeneratedRegex(@"^(?:\[[^\]]+\]\s*)+")]
    private static partial Regex LeadingBracketTagRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(?:2160p|4320p|1440p|1080p|1080i|720p|480p|4K|8K|UHD|BluRay|Blu\-Ray|BDRip|BRRip|REMUX|WEB\-DL|WEBDL|WEBRip|HDTV|DVDRip|ATVP|NF|DSNP|AMZN|HMAX|x264|x265|H\.?264|H\.?265|HEVC|AVC|AV1|10bit|8bit|DV|DoVi|Dolby[\s._\-]?Vision|HDR10\+|HDR10|HDR|HLG|SDR|Atmos|TrueHD|DTS(?:[\-._:]?(?:HD|MA|X))?|EAC3|DDP\d*(?:\.\d)?|DD\+|AC3|AAC|FLAC|PROPER|REPACK|IMAX|杜比视界|全景声|高码|国粤双语|中英双字|内封简繁|简繁中字)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseCutPointRegex();

    [GeneratedRegex(@"\[\s*\]|\(\s*\)")]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiWhitespaceRegex();
}
