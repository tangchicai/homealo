using Android;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Homealo.Android;

[Activity(
    Label = "Homealo",
    Theme = "@style/Homealo.NoActionBar",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private const int RuntimePermissionRequestCode = 0x3012;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        RequestMissingRuntimePermissions();
    }

    private void RequestMissingRuntimePermissions()
    {
        List<string> missing = [];
        if (CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
            missing.Add(Manifest.Permission.RecordAudio);

        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            missing.Add(Manifest.Permission.PostNotifications);
        }

        if (missing.Count > 0)
            RequestPermissions([.. missing], RuntimePermissionRequestCode);
    }
}
