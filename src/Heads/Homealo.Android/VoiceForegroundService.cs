using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Homealo.Core;

namespace Homealo.Android;

/// <summary>
/// Android 11+ (API 30+) Microphone Foreground Service keeping voice capture &amp; UDP session alive when screen locks or app backgrounds.
/// </summary>
[Service(
    Name = "com.homealo.app.VoiceForegroundService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class VoiceForegroundService : Service
{
    public const string ChannelId = "homealo_voice_call";
    public const string ExtraRoomName = "room_name";
    private const int NotificationId = 0x3011;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        string roomName = intent?.GetStringExtra(ExtraRoomName) ?? "语音房间";
        EnsureNotificationChannel();

        var builder = new Notification.Builder(this, ChannelId)
            .SetContentTitle("Homealo 语音通话进行中")
            .SetContentText($"房间：{roomName}（后台保持麦克风连接）")
            .SetSmallIcon(global::Android.Resource.Drawable.IcButtonSpeakNow)
            .SetOngoing(true);

        Notification notification = builder.Build();
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
        else
            StartForeground(NotificationId, notification);

        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        StopForeground(StopForegroundFlags.Remove);
        base.OnDestroy();
    }

    private void EnsureNotificationChannel()
    {
        if (GetSystemService(NotificationService) is not NotificationManager manager)
            return;

        if (manager.GetNotificationChannel(ChannelId) is not null)
            return;

        var channel = new NotificationChannel(ChannelId, "Homealo 语音通话", NotificationImportance.Low)
        {
            Description = "保持锁屏与后台语音通话不断麦"
        };
        manager.CreateNotificationChannel(channel);
    }
}

public sealed class AndroidVoiceForegroundController(Context context) : IVoiceForegroundService
{
    public void StartCallService(string roomName)
    {
        try
        {
            var intent = new Intent(context, typeof(VoiceForegroundService));
            intent.PutExtra(VoiceForegroundService.ExtraRoomName, roomName);
            context.StartForegroundService(intent);
        }
        catch
        {
        }
    }

    public void StopCallService()
    {
        try
        {
            var intent = new Intent(context, typeof(VoiceForegroundService));
            context.StopService(intent);
        }
        catch
        {
        }
    }
}
