using Homealo.Core;

namespace Homealo.Modules.Tests;

public sealed class DesktopMpvLauncherTests
{
    [Test]
    public async Task BuildsLosslessMpvArgumentsWithoutOverridingUserMpvConf()
    {
        var req = new MpvLaunchRequest(
            MediaUrl: "https://pull-flv-f11.douyinliving.com/thirdgame/stream-1.flv?expire=1799999999",
            Title: "抖音直播\n测试标题",
            SubtitleUrl: "http://10.240.0.2/video/test.srt",
            StartSeconds: 125.8);

        List<string> args = DesktopMpvLauncher.BuildArguments(req);

        await Assert.That(args).Contains("--force-window=immediate");
        await Assert.That(args).Contains("--force-media-title=抖音直播 测试标题");
        await Assert.That(args).Contains("--sub-file=http://10.240.0.2/video/test.srt");
        await Assert.That(args).Contains("--start=125");
        await Assert.That(args[^2]).IsEqualTo("--");
        await Assert.That(args[^1]).IsEqualTo(req.MediaUrl);

        // Must never override user's mpv.conf quality/DV settings
        await Assert.That(args.Any(static a => a.StartsWith("--no-config", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That(args.Any(static a => a.StartsWith("--vo=", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That(args.Any(static a => a.StartsWith("--hwdec=", StringComparison.OrdinalIgnoreCase))).IsFalse();
    }

    [Test]
    public async Task RejectsUnsafeNonMediaSchemes()
    {
        await Assert.That(DesktopMpvLauncher.IsAllowedMediaTarget("javascript:alert(1)")).IsFalse();
        await Assert.That(DesktopMpvLauncher.IsAllowedMediaTarget("cmd.exe /c calc")).IsFalse();
        await Assert.That(DesktopMpvLauncher.IsAllowedMediaTarget("file:///C:/Windows/System32/cmd.exe")).IsFalse();
        await Assert.That(DesktopMpvLauncher.IsAllowedMediaTarget("https://example.com/live.m3u8")).IsTrue();
        await Assert.That(DesktopMpvLauncher.IsAllowedMediaTarget("rtmp://10.240.0.2/live/stream")).IsTrue();

        await Assert.That(() => DesktopMpvLauncher.BuildArguments(new MpvLaunchRequest("javascript:alert(1)")))
            .Throws<ArgumentException>();
    }
}
