using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ForzaTelemetry.Core;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.UI.ViewModels;

public sealed record NavModuleItem(string Key, string Icon, string Title, string ShortTitle, string PhaseTag, string Description);

public sealed partial class MainShellViewModel : ObservableObject, IDisposable
{
    private readonly HomealoAppServices _services;
    private bool _disposed;

    public ObservableCollection<NavModuleItem> Modules { get; } =
    [
        new("network", "🌐", "网络与路由", "网络", "Phase 0", "多网卡绑定、sing-box TUN 识别、WG 好友旁路主机路由与实时诊断"),
        new("clipboard", "📋", "跨设备剪贴板", "剪贴板", "Phase 1", "局域网/WG 实时双向同步、抖音直播流过期倒计时与一键 MPV 播放"),
        new("forza", "🏎️", "FH6/5 遥测", "遥测", "Phase 2", "无 60Hz 限制自适应 VSync Skia 仪表、双车 PK、统一双轨迹地图与透明穿透 HUD"),
        new("voice", "🎙️", "P2P 语音", "语音", "Phase 3", "全 C# UDP + Opus 语音房间、WebRTC APM 防回声、全局 PTT 按键说话"),
        new("video", "🎬", "视频库", "视频", "Phase 4", "仿 Jellyfin 剧集聚合、本地 HTTP Range 流 + IIS 兼容、无损 MPV 杜比视界"),
        new("games", "♟️", "象棋与小游戏", "象棋", "Phase 5", "弈界象棋三模式并行 PIMC + 高一档 AI 辅助 + WG 防作弊双人联机")
    ];

    public NetworkPageViewModel NetworkPage { get; }
    public ClipboardPageViewModel ClipboardPage { get; }
    public ForzaPageViewModel ForzaPage { get; }
    public VoicePageViewModel VoicePage { get; }
    public VideoPageViewModel VideoPage { get; }
    public GamesPageViewModel GamesPage { get; }

    [ObservableProperty]
    private NavModuleItem _selectedModule;

    [ObservableProperty]
    private bool _isNetworkPageActive = true;

    [ObservableProperty]
    private bool _isClipboardPageActive;

    [ObservableProperty]
    private bool _isForzaPageActive;

    [ObservableProperty]
    private bool _isVoicePageActive;

    [ObservableProperty]
    private bool _isVideoPageActive;

    [ObservableProperty]
    private bool _isGamesPageActive;

    [ObservableProperty]
    private bool _isPlaceholderPageActive;

    [ObservableProperty]
    private bool _isHostSupported;

    [ObservableProperty]
    private bool _isHostRunning;

    [ObservableProperty]
    private bool _isHostBusy;

    [ObservableProperty]
    private string _hostStatusText = "内嵌 Host 未启动";

    [ObservableProperty]
    private string _hostUrlsSummary = string.Empty;

    [ObservableProperty]
    private string _routeHealthBadge = "路由待诊断";

    [ObservableProperty]
    private bool _isCompactLayout;

    [ObservableProperty]
    private string _forzaCoreSummary = string.Empty;

    public MainShellViewModel(HomealoAppServices services)
    {
        _services = services;
        _selectedModule = Modules[0];
        IsHostSupported = services.HostController.IsSupported;
        NetworkPage = new NetworkPageViewModel(services, OnRouteHealthUpdated);
        ClipboardPage = new ClipboardPageViewModel(services);
        ForzaPage = new ForzaPageViewModel(services, () => SelectedModule = Modules[0]);
        VoicePage = new VoicePageViewModel(services, () => SelectedModule = Modules[0]);
        VideoPage = new VideoPageViewModel(services);
        GamesPage = new GamesPageViewModel(services);

        CarDbStatsDto stats = services.CarDatabase.GetStats();
        ForzaCoreSummary = $"ForzaTelemetry.Core · 内置 {stats.BuiltinCount} / 自定义 {stats.CustomCount} 车型 · VSync 自适应渲染";

        services.HostController.StatusChanged += OnHostStatusChanged;
        ApplyHostStatus(services.HostController.GetStatus());
        ForzaPage.SetPageActive(IsForzaPageActive);
    }

    partial void OnSelectedModuleChanged(NavModuleItem value)
    {
        IsNetworkPageActive = value.Key == "network";
        IsClipboardPageActive = value.Key == "clipboard";
        IsForzaPageActive = value.Key == "forza";
        IsVoicePageActive = value.Key == "voice";
        IsVideoPageActive = value.Key == "video";
        IsGamesPageActive = value.Key == "games";
        IsPlaceholderPageActive = !IsNetworkPageActive && !IsClipboardPageActive && !IsForzaPageActive && !IsVoicePageActive && !IsVideoPageActive && !IsGamesPageActive;
        ForzaPage.SetPageActive(IsForzaPageActive);
        GamesPage.SetPageActive(IsGamesPageActive);
    }

    public async Task InitializeAsync()
    {
        await NetworkPage.RefreshDiagnosticsAsync();
        await ForzaPage.InitializeAsync();
        if (_services.SettingsStore.Current.AutoStartEmbeddedHost && IsHostSupported && !IsHostRunning)
            await ToggleHostAsync();
        await VoicePage.InitializeAsync();
        await VideoPage.InitializeAsync();
    }

    [RelayCommand]
    private async Task ToggleHostAsync()
    {
        if (!IsHostSupported || IsHostBusy)
            return;

        IsHostBusy = true;
        try
        {
            EmbeddedHostStatus next = IsHostRunning
                ? await _services.HostController.StopAsync()
                : await _services.HostController.StartAsync();
            ApplyHostStatus(next);
        }
        finally
        {
            IsHostBusy = false;
        }
    }

    private void OnRouteHealthUpdated(bool hasProxyTun, bool anyHijacked, int diagnosisCount)
    {
        RouteHealthBadge = anyHijacked
            ? "⚠️ 检测到 WG 流量误走 sing-box"
            : hasProxyTun
                ? "✅ sing-box 共存 · 旁路路由正常"
                : diagnosisCount > 0
                    ? "✅ 路由正常"
                    : "🌐 网卡就绪";
    }

    private void OnHostStatusChanged(EmbeddedHostStatus status)
    {
        Dispatcher.UIThread.Post(() => ApplyHostStatus(status));
    }

    private void ApplyHostStatus(EmbeddedHostStatus status)
    {
        IsHostRunning = status.IsRunning;
        if (!IsHostSupported)
        {
            HostStatusText = "客户端模式";
            HostUrlsSummary = "Android 仅作为客户端接入主机";
            return;
        }

        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            HostStatusText = $"Host 异常: {status.LastError}";
            HostUrlsSummary = string.Empty;
            return;
        }

        if (status.IsRunning)
        {
            string udpText = status.ActiveForzaUdpPorts.Length > 0
                ? $" · Forza UDP {string.Join('/', status.ActiveForzaUdpPorts)}"
                : string.Empty;
            HostStatusText = $"内嵌 Host 运行中 (:{status.HttpPort}{udpText})";
            HostUrlsSummary = string.Join("  |  ", status.BoundUrls);
        }
        else
        {
            HostStatusText = "内嵌 Host 未启动";
            HostUrlsSummary = "点击右侧按钮可一键开启本机局域网/WG 宿主";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.HostController.StatusChanged -= OnHostStatusChanged;
        NetworkPage.Dispose();
        ClipboardPage.Dispose();
        ForzaPage.Dispose();
        VoicePage.Dispose();
        VideoPage.Dispose();
        GamesPage.Dispose();
    }
}
