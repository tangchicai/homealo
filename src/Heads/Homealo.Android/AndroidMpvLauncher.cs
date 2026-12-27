using Android.Content;
using Homealo.Core;
using AndroidNetUri = Android.Net.Uri;

namespace Homealo.Android;

/// <summary>
/// Android 11+ native Intent launcher targeting is.xyz.mpv (mpv-android), with automatic fallback to system chooser.
/// </summary>
public sealed class AndroidMpvLauncher(Context context) : IMpvLauncher
{
    private const string MpvPackage = "is.xyz.mpv";

    public Task<(bool Launched, string Message)> LaunchAsync(MpvLaunchRequest request, CancellationToken cancellationToken = default)
    {
        if (!DesktopMpvLauncher.IsAllowedMediaTarget(request.MediaUrl))
            return Task.FromResult((false, "不支持的媒体链接格式。"));

        try
        {
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(AndroidNetUri.Parse(request.MediaUrl.Trim()), "video/*");
            intent.SetPackage(MpvPackage);
            intent.AddFlags(ActivityFlags.NewTask);
            if (!string.IsNullOrWhiteSpace(request.Title))
                intent.PutExtra("title", request.Title.Trim());
            if (!string.IsNullOrWhiteSpace(request.SubtitleUrl) && DesktopMpvLauncher.IsAllowedMediaTarget(request.SubtitleUrl))
                intent.PutExtra("subs", new[] { request.SubtitleUrl.Trim() });
            if (request.StartSeconds is { } start && double.IsFinite(start) && start > 5.0)
                intent.PutExtra("position", (int)Math.Min(int.MaxValue, Math.Floor(start * 1000.0)));

            try
            {
                context.StartActivity(intent);
                return Task.FromResult((true, "已唤起 mpv-android 播放。"));
            }
            catch (ActivityNotFoundException)
            {
                intent.SetPackage(null);
                Intent? chooser = Intent.CreateChooser(intent, "选择视频播放器");
                chooser?.AddFlags(ActivityFlags.NewTask);
                context.StartActivity(chooser ?? intent);
                return Task.FromResult((true, "未检测到 mpv-android，已打开系统播放器选择。"));
            }
        }
        catch (Exception ex)
        {
            return Task.FromResult((false, $"唤起 Android 播放器失败: {ex.Message}"));
        }
    }
}
