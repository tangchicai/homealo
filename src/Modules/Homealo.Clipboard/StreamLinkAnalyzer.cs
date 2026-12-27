using System.Globalization;
using System.Text.RegularExpressions;

namespace Homealo.Clipboard;

/// <summary>
/// Extracts media/stream URLs from clipboard text and decodes stream expiration timestamps across
/// decimal expire/t/volcTime, hex expire (8-digit hex), and Wangsu wsTime+keeptime hex pairs.
/// </summary>
public static partial class StreamLinkAnalyzer
{
    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstHttpUrlRegex();

    [GeneratedRegex(@"douyinliving\.com|douyincdn\.com|amemv\.com|douyin\.com", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DouyinHostRegex();

    [GeneratedRegex(@"\.(flv|m3u8|mp4|mkv|ts|webm|mov|m4v)(\?|#|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaExtensionRegex();

    [GeneratedRegex(@"/(stream|live|hls|thirdgame)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamPathRegex();

    public static string? ExtractFirstUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        Match m = FirstHttpUrlRegex().Match(text);
        return m.Success ? m.Value.TrimEnd(')', ']', '}', ',', ';') : null;
    }

    public static StreamLinkInfo Analyze(string? text, DateTimeOffset? nowUtc = null)
    {
        string? url = ExtractFirstUrl(text);
        if (string.IsNullOrWhiteSpace(url))
            return StreamLinkInfo.Empty;

        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        bool isDouyin = DouyinHostRegex().IsMatch(url);
        Match extMatch = MediaExtensionRegex().Match(url);
        bool isMedia = isDouyin || extMatch.Success || StreamPathRegex().IsMatch(url);

        string? protocolLabel = null;
        if (extMatch.Success)
            protocolLabel = extMatch.Groups[1].Value.ToUpperInvariant();
        else if (url.Contains("biz_protocol=flv", StringComparison.OrdinalIgnoreCase))
            protocolLabel = "FLV";
        else if (isDouyin)
            protocolLabel = "LIVE";

        Dictionary<string, string> query = ParseQueryParameters(url);
        (DateTimeOffset? expireAt, string? expireSource) = ExtractExpiration(query);

        bool isExpired = false;
        string? remainingText = null;
        if (expireAt is { } exp)
        {
            TimeSpan diff = exp - now;
            if (diff <= TimeSpan.Zero)
            {
                isExpired = true;
                remainingText = "已过期";
            }
            else
            {
                remainingText = FormatRemaining(diff);
            }
        }

        string? specSummary = BuildSpecSummary(query);

        return new StreamLinkInfo(
            Url: url,
            IsMedia: isMedia,
            IsDouyin: isDouyin,
            ProtocolLabel: protocolLabel,
            ExpireAtUtc: expireAt,
            ExpireSource: expireSource,
            IsExpired: isExpired,
            RemainingText: remainingText,
            SpecSummary: specSummary);
    }

    private static (DateTimeOffset? ExpireAt, string? Source) ExtractExpiration(Dictionary<string, string> query)
    {
        // 1. expire= (decimal seconds/ms OR 8-char hex Unix seconds)
        if (query.TryGetValue("expire", out string? rawExpire) && TryParseEpochFlexible(rawExpire, out DateTimeOffset exp1, out string fmt1))
            return (exp1, $"expire({fmt1})");

        // 2. Wangsu CDN: wsTime=<hex start> + optional keeptime=<hex duration seconds>
        if (query.TryGetValue("wsTime", out string? rawWsTime) && TryParseHexSeconds(rawWsTime, out long wsStartSec))
        {
            long totalSec = wsStartSec;
            string src = "wsTime(hex)";
            if (query.TryGetValue("keeptime", out string? rawKeep) && TryParseHexUInt(rawKeep, out long keepSec) && keepSec is > 0 and <= 31_536_000)
            {
                totalSec += keepSec;
                src = "wsTime+keeptime(hex)";
            }

            if (TryFromUnixSecondsSafe(totalSec, out DateTimeOffset expWs))
                return (expWs, src);
        }

        // 3. volcTime= (Volcengine CDN decimal/hex epoch)
        if (query.TryGetValue("volcTime", out string? rawVolc) && TryParseEpochFlexible(rawVolc, out DateTimeOffset expVolc, out string fmtVolc))
            return (expVolc, $"volcTime({fmtVolc})");

        // 4. t= (Generic CDN decimal/hex epoch, must look like a real post-2020 timestamp)
        if (query.TryGetValue("t", out string? rawT) && TryParseEpochFlexible(rawT, out DateTimeOffset expT, out string fmtT))
            return (expT, $"t({fmtT})");

        // 5. exp= / expires=
        if ((query.TryGetValue("exp", out string? rawExp) || query.TryGetValue("expires", out rawExp)) &&
            TryParseEpochFlexible(rawExp, out DateTimeOffset expGen, out string fmtGen))
            return (expGen, $"expires({fmtGen})");

        return (null, null);
    }

    private static bool TryParseEpochFlexible(string? raw, out DateTimeOffset result, out string format)
    {
        result = default;
        format = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();

        // Pure decimal: 9..10 digits = seconds, 12..13 digits = milliseconds
        if (IsAllAsciiDigits(s))
        {
            if (s.Length is >= 9 and <= 10 && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long sec) &&
                TryFromUnixSecondsSafe(sec, out result))
            {
                format = "dec";
                return true;
            }
            if (s.Length is >= 12 and <= 13 && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long ms) &&
                TryFromUnixSecondsSafe(ms / 1000, out result))
            {
                format = "dec-ms";
                return true;
            }
        }

        // 8-character hex Unix seconds (e.g., 6b18110c -> 1796739340)
        if (TryParseHexSeconds(s, out long hexSec) && TryFromUnixSecondsSafe(hexSec, out result))
        {
            format = "hex";
            return true;
        }

        return false;
    }

    private static bool TryParseHexSeconds(string? raw, out long seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(2);
        if (s.Length != 8)
            return false;

        return long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out seconds);
    }

    private static bool TryParseHexUInt(string? raw, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(2);
        return s.Length is >= 1 and <= 8 && long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryFromUnixSecondsSafe(long seconds, out DateTimeOffset result)
    {
        // Valid reasonable stream timestamps: between 2020-01-01 and 2100-01-01
        if (seconds is < 1_577_836_800L or > 4_102_444_800L)
        {
            result = default;
            return false;
        }

        result = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    private static bool IsAllAsciiDigits(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] is < '0' or > '9')
                return false;
        }
        return s.Length > 0;
    }

    private static Dictionary<string, string> ParseQueryParameters(string url)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = url.IndexOf('?');
        if (qIdx < 0 || qIdx >= url.Length - 1)
            return map;

        int hashIdx = url.IndexOf('#', qIdx + 1);
        ReadOnlySpan<char> querySpan = hashIdx > qIdx
            ? url.AsSpan().Slice(qIdx + 1, hashIdx - qIdx - 1)
            : url.AsSpan().Slice(qIdx + 1);

        while (!querySpan.IsEmpty)
        {
            int amp = querySpan.IndexOf('&');
            ReadOnlySpan<char> pair = amp >= 0 ? querySpan.Slice(0, amp) : querySpan;
            querySpan = amp >= 0 ? querySpan.Slice(amp + 1) : ReadOnlySpan<char>.Empty;

            int eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = pair.Slice(0, eq).ToString();
            string val = pair.Slice(eq + 1).ToString();
            map.TryAdd(key, val);
        }

        return map;
    }

    private static string FormatRemaining(TimeSpan diff)
    {
        if (diff.TotalDays >= 1.0)
        {
            int days = (int)diff.TotalDays;
            return $"有效中 · 剩 {days}天{diff.Hours}h";
        }
        if (diff.TotalHours >= 1.0)
        {
            int hrs = (int)diff.TotalHours;
            return $"有效中 · 剩 {hrs}h{diff.Minutes}m";
        }
        int mins = Math.Max(1, (int)Math.Ceiling(diff.TotalMinutes));
        return $"有效中 · 剩 {mins} 分钟";
    }

    private static string? BuildSpecSummary(Dictionary<string, string> query)
    {
        var parts = new List<string>(4);
        if (query.TryGetValue("biz_vcodec", out string? codec) && !string.IsNullOrWhiteSpace(codec))
            parts.Add(codec.ToUpperInvariant());
        if (query.TryGetValue("biz_resolution", out string? res) && !string.IsNullOrWhiteSpace(res))
            parts.Add(res);
        if (query.TryGetValue("biz_fps", out string? fps) && !string.IsNullOrWhiteSpace(fps))
            parts.Add($"{fps}fps");
        if (query.TryGetValue("biz_vbitrate", out string? brRaw) &&
            double.TryParse(brRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double bps) && bps > 100_000)
            parts.Add($"{(bps / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture)}Mbps");

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }
}
