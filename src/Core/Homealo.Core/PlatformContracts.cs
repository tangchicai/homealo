namespace Homealo.Core;

public sealed record EmbeddedHostStatus(
    bool IsRunning,
    int HttpPort,
    string[] BoundUrls,
    int[] ActiveForzaUdpPorts,
    string? LastError);

/// <summary>
/// Platform/Host bridge allowing Homealo.UI to control the optional embedded Kestrel Host without referencing ASP.NET Core directly.
/// </summary>
public interface IEmbeddedHostController
{
    bool IsSupported { get; }
    EmbeddedHostStatus GetStatus();
    Task<EmbeddedHostStatus> StartAsync(CancellationToken cancellationToken = default);
    Task<EmbeddedHostStatus> StopAsync(CancellationToken cancellationToken = default);
    event Action<EmbeddedHostStatus>? StatusChanged;
}

public sealed class NullEmbeddedHostController : IEmbeddedHostController
{
    public bool IsSupported => false;
    public event Action<EmbeddedHostStatus>? StatusChanged { add { } remove { } }

    public EmbeddedHostStatus GetStatus() => new(false, 0, [], [], "当前平台仅作为客户端运行（不支持内嵌 Host）");
    public Task<EmbeddedHostStatus> StartAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
    public Task<EmbeddedHostStatus> StopAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetStatus());
}

public sealed record MpvLaunchRequest(
    string MediaUrl,
    string? Title = null,
    string? SubtitleUrl = null,
    double? StartSeconds = null,
    string? IpcServerName = null);

public interface IMpvLauncher
{
    Task<(bool Launched, string Message)> LaunchAsync(MpvLaunchRequest request, CancellationToken cancellationToken = default);
}

public sealed record HudOverlayStatus(
    bool IsSupported,
    bool SupportsClickThrough,
    bool IsVisible,
    bool IsClickThroughLocked,
    double Opacity,
    HudLayoutMode LayoutMode,
    bool ShowTrackMiniMap,
    string HotkeyHint);

/// <summary>
/// Platform bridge for the always-on-top transparent click-through telemetry HUD overlay.
/// Implemented in Homealo.Desktop (Windows Win32 click-through + global hotkeys, Linux transparent topmost)
/// and stubbed on Android.
/// </summary>
public interface IHudOverlayController
{
    bool IsSupported { get; }
    bool SupportsClickThrough { get; }
    HudOverlayStatus GetStatus();
    void Show();
    void Hide();
    void ToggleVisible();
    void SetClickThroughLocked(bool locked);
    void ToggleClickThroughLocked();
    void SetOpacity(double opacity);
    void SetLayoutMode(HudLayoutMode mode);
    void SetShowTrackMiniMap(bool show);
    void ResetPosition();
    event Action<HudOverlayStatus>? StatusChanged;
}

public sealed class NullHudOverlayController : IHudOverlayController
{
    public bool IsSupported => false;
    public bool SupportsClickThrough => false;
    public event Action<HudOverlayStatus>? StatusChanged { add { } remove { } }

    public HudOverlayStatus GetStatus() => new(false, false, false, true, 0.88, HudLayoutMode.Standard, true, "当前平台不支持透明穿透 HUD 悬浮窗");
    public void Show() { }
    public void Hide() { }
    public void ToggleVisible() { }
    public void SetClickThroughLocked(bool locked) { }
    public void ToggleClickThroughLocked() { }
    public void SetOpacity(double opacity) { }
    public void SetLayoutMode(HudLayoutMode mode) { }
    public void SetShowTrackMiniMap(bool show) { }
    public void ResetPosition() { }
}

/// <summary>
/// Platform global Push-to-Talk hotkey service (SharpHook on Desktop; no-op on Android).
/// </summary>
public interface IGlobalPttService : IDisposable
{
    bool IsSupported { get; }
    bool IsPressed { get; }
    string ActiveBinding { get; }
    string StatusHint { get; }
    void SetBinding(string keyName);
    void SetEnabled(bool enabled);
    event Action<bool>? PttStateChanged;
    event Action<string>? StatusChanged;
}

public sealed class NullGlobalPttService : IGlobalPttService
{
    public bool IsSupported => false;
    public bool IsPressed => false;
    public string ActiveBinding { get; private set; } = "VcRightControl";
    public string StatusHint => "当前平台不支持全局键盘 PTT（请使用界面按住说话按钮或 VAD 语音激活）";
    public event Action<bool>? PttStateChanged { add { } remove { } }
    public event Action<string>? StatusChanged { add { } remove { } }
    public void SetBinding(string keyName) => ActiveBinding = keyName;
    public void SetEnabled(bool enabled) { }
    public void Dispose() { }
}

/// <summary>
/// Android 11+ microphone foreground service bridge (no-op on Desktop).
/// </summary>
public interface IVoiceForegroundService
{
    void StartCallService(string roomName);
    void StopCallService();
}

public sealed class NullVoiceForegroundService : IVoiceForegroundService
{
    public void StartCallService(string roomName) { }
    public void StopCallService() { }
}
