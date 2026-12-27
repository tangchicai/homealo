using System.Text.Json;
using Homealo.Clipboard;

namespace Homealo.Modules.Tests;

public sealed class StreamLinkAnalyzerTests
{
    [Test]
    public async Task ParsesAllFourDouyinAndCdnExpiryTimestampFormatsAccurately()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1796500000);

        // 1. Decimal 10-digit expire= (active)
        StreamLinkInfo decActive = StreamLinkAnalyzer.Analyze(
            "https://pull-flv-f11.douyinliving.com/thirdgame/stream-120669723662222145.flv?expire=1798727355&biz_vcodec=h265&biz_resolution=1920x1080&biz_fps=60&biz_vbitrate=15000000",
            now);
        await Assert.That(decActive.IsDouyin).IsTrue();
        await Assert.That(decActive.IsMedia).IsTrue();
        await Assert.That(decActive.IsExpired).IsFalse();
        await Assert.That(decActive.ExpireAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(1798727355));
        await Assert.That(decActive.ExpireSource).IsEqualTo("expire(dec)");
        await Assert.That(decActive.SpecSummary).IsEqualTo("H265 · 1920x1080 · 60fps · 15.0Mbps");

        // 2. Hex 8-digit expire=6b18110c (0x6b18110c = 1796739340)
        StreamLinkInfo hexExpire = StreamLinkAnalyzer.Analyze(
            "https://pull-flv-f26.douyinliving.com/thirdgame/stream-120536357780063041.flv?expire=6b18110c&sign=abc",
            now);
        await Assert.That(hexExpire.ExpireAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(0x6b18110c));
        await Assert.That(hexExpire.ExpireSource).IsEqualTo("expire(hex)");
        await Assert.That(hexExpire.IsExpired).IsFalse();

        // 3. Wangsu wsTime + keeptime hex pair (0x6b1034d3 + 0x00093a80 = 1796224211 + 604800 = 1796829011)
        StreamLinkInfo wsPair = StreamLinkAnalyzer.Analyze(
            "https://pull-flv-q1.douyincdn.com/thirdgame/stream-408772534498493246.flv?keeptime=00093a80&wsSecret=1f22&wsTime=6b1034d3",
            now);
        await Assert.That(wsPair.ExpireAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(0x6b1034d3L + 0x00093a80L));
        await Assert.That(wsPair.ExpireSource).IsEqualTo("wsTime+keeptime(hex)");
        await Assert.That(wsPair.IsExpired).IsFalse();

        // 4. Generic t= decimal & expired detection
        StreamLinkInfo tParam = StreamLinkAnalyzer.Analyze(
            "https://pull-flv-q6.douyincdn.com/thirdgame/stream-408760937873670974.flv?k=81c463570b852cb0&t=1796655990",
            DateTimeOffset.FromUnixTimeSeconds(1796656000));
        await Assert.That(tParam.ExpireAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(1796655990));
        await Assert.That(tParam.ExpireSource).IsEqualTo("t(dec)");
        await Assert.That(tParam.IsExpired).IsTrue();
        await Assert.That(tParam.RemainingText).IsEqualTo("已过期");

        // 5. volcTime= decimal
        StreamLinkInfo volc = StreamLinkAnalyzer.Analyze(
            "https://pull-x0-q5.douyincdn.com/thirdgame/stream-1.flv?volcSecret=abc&volcTime=1795178466",
            now);
        await Assert.That(volc.ExpireAtUtc).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(1795178466));
        await Assert.That(volc.IsExpired).IsTrue();

        // 6. Plain text with no URL
        StreamLinkInfo plain = StreamLinkAnalyzer.Analyze("只是普通备忘录文本", now);
        await Assert.That(plain.Url).IsNull();
        await Assert.That(plain.IsMedia).IsFalse();
        await Assert.That(plain.ExpireAtUtc).IsNull();
    }

    [Test]
    public async Task RealLegacyHistoryJsonEntriesAllResolveExpiryCleanly()
    {
        // 真实历史记录属于个人数据，不随仓库提交；需要时用环境变量指向本地的 history.json
        string? legacyPath = Environment.GetEnvironmentVariable("HOMEALO_LEGACY_HISTORY_JSON");
        if (string.IsNullOrWhiteSpace(legacyPath) || !File.Exists(legacyPath))
            return;

        string json = await File.ReadAllTextAsync(legacyPath);
        List<LegacyHistoryJsonItem>? items = JsonSerializer.Deserialize(json, ClipboardJsonContext.Default.ListLegacyHistoryJsonItem);
        await Assert.That(items).IsNotNull();
        await Assert.That(items!.Count).IsGreaterThanOrEqualTo(15);

        foreach (LegacyHistoryJsonItem item in items)
        {
            StreamLinkInfo info = StreamLinkAnalyzer.Analyze(item.Text);
            await Assert.That(info.IsDouyin).IsTrue();
            await Assert.That(info.IsMedia).IsTrue();
            await Assert.That(info.ExpireAtUtc).IsNotNull();
        }
    }
}
