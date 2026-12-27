using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.UI.ViewModels;

public sealed partial class AdapterItemViewModel : ObservableObject
{
    public NetworkAdapterInfo Info { get; }
    private readonly Action<AdapterItemViewModel> _onChanged;

    public string Name => Info.Name;
    public string Description => Info.Description;
    public string KindBadge => Info.KindBadge;
    public string CidrText => Info.CidrText;
    public string GatewayText => Info.DefaultGateway?.ToString() ?? "-";
    public string InterfaceIndexText => $"If#{Info.InterfaceIndex}";
    public bool IsUp => Info.IsUp;
    public bool IsProxyTun => Info.Kind == NetworkAdapterKind.ProxyTun;

    public string BadgeBackground => Info.Kind switch
    {
        NetworkAdapterKind.ProxyTun => "#7F1D1D",
        NetworkAdapterKind.WireGuardTun => "#0E7490",
        NetworkAdapterKind.PhysicalLan => "#14532D",
        NetworkAdapterKind.Loopback => "#334155",
        _ => "#3F3F46"
    };

    public static string[] RoleOverrideOptions { get; } = ["自动识别", "PhysicalLan", "WireGuardTun", "ProxyTun", "VirtualBridge"];

    [ObservableProperty]
    private bool _isSelectedForBind;

    [ObservableProperty]
    private string _selectedRoleOverride;

    public AdapterItemViewModel(NetworkAdapterInfo info, bool isSelected, string roleOverride, Action<AdapterItemViewModel> onChanged)
    {
        Info = info;
        _isSelectedForBind = isSelected;
        _selectedRoleOverride = roleOverride;
        _onChanged = onChanged;
    }

    partial void OnIsSelectedForBindChanged(bool value) => _onChanged(this);
    partial void OnSelectedRoleOverrideChanged(string value) => _onChanged(this);
}

public sealed partial class WgPeerItemViewModel : ObservableObject
{
    private readonly Func<WgPeerItemViewModel, Task> _onRemove;

    public WgPeerConfig Model { get; }
    public string Id => Model.Id;
    public string Name => string.IsNullOrWhiteSpace(Model.Name) ? "(未命名好友)" : Model.Name;
    public string WgTunnelIp => string.IsNullOrWhiteSpace(Model.WgTunnelIp) ? "-" : Model.WgTunnelIp;
    public string EndpointDisplay => string.IsNullOrWhiteSpace(Model.WgEndpointHost) ? "-" : $"{Model.WgEndpointHost}:{Model.WgEndpointPort}";
    public string BypassBadge => Model.BypassSingBox ? "绕过 sing-box" : "不加路由";

    public WgPeerItemViewModel(WgPeerConfig model, Func<WgPeerItemViewModel, Task> onRemove)
    {
        Model = model;
        _onRemove = onRemove;
    }

    [RelayCommand]
    private Task RemoveAsync() => _onRemove(this);
}

public sealed class DiagnosisItemViewModel(RouteDiagnosisResult result)
{
    public RouteDiagnosisResult Result { get; } = result;
    public string TargetLabel => Result.TargetLabel;
    public string TargetIp => Result.TargetIp;
    public string RouteSummary => $"{Result.ActualInterfaceName} (GW {Result.ActualNextHop})";
    public string Detail => Result.Detail;

    public string StatusBadge => Result.Status switch
    {
        RouteDiagnosisStatus.Healthy => "✅ 正常",
        RouteDiagnosisStatus.HijackedByProxyTun => "⚠️ 误走 sing-box",
        RouteDiagnosisStatus.WrongInterface => "⚡ 网卡偏差",
        RouteDiagnosisStatus.Unreachable => "❌ 不可达",
        _ => "ℹ️ 未知"
    };

    public string StatusBackground => Result.Status switch
    {
        RouteDiagnosisStatus.Healthy => "#14532D",
        RouteDiagnosisStatus.HijackedByProxyTun => "#991B1B",
        RouteDiagnosisStatus.WrongInterface => "#78350F",
        RouteDiagnosisStatus.Unreachable => "#7F1D1D",
        _ => "#334155"
    };
}

public sealed partial class NetworkPageViewModel : ObservableObject, IDisposable
{
    private readonly HomealoAppServices _services;
    private readonly Action<bool, bool, int> _onRouteHealthUpdated;
    private RouteBypassPlan? _latestPlan;
    private bool _suppressAdapterCallbacks;
    private bool _disposed;

    public ObservableCollection<AdapterItemViewModel> Adapters { get; } = [];
    public ObservableCollection<WgPeerItemViewModel> WgPeers { get; } = [];
    public ObservableCollection<DiagnosisItemViewModel> Diagnoses { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private string _singBoxSnippet = string.Empty;
    [ObservableProperty] private string _managedRouteCountText = "已托管旁路路由: 0 条";
    [ObservableProperty] private string _elevationHint = string.Empty;

    // Settings fields
    [ObservableProperty] private int _hostPort;
    [ObservableProperty] private string _wgCidrsText = "10.240.0.0/16";
    [ObservableProperty] private bool _injectOverlayWgSubnetRoutes = true;
    [ObservableProperty] private bool _cleanupRoutesOnExit;
    [ObservableProperty] private bool _enableFfmpegThumbnailExtraction;

    // Add peer form fields
    [ObservableProperty] private string _newPeerName = string.Empty;
    [ObservableProperty] private string _newPeerTunnelIp = string.Empty;
    [ObservableProperty] private string _newPeerEndpointHost = string.Empty;
    [ObservableProperty] private bool _newPeerBypassSingBox = true;

    // WG conf paste import
    [ObservableProperty] private string _wgConfPasteText = string.Empty;

    public NetworkPageViewModel(HomealoAppServices services, Action<bool, bool, int> onRouteHealthUpdated)
    {
        _services = services;
        _onRouteHealthUpdated = onRouteHealthUpdated;

        LoadSettingsIntoForm(services.SettingsStore.Current);
        ElevationHint = services.NetworkCoordinator.RouteManager.CanModifyRoutesDirectly
            ? "当前为管理员权限，可直接写入/清理系统路由。"
            : services.NetworkCoordinator.RouteManager.SupportsElevatedHelper
                ? "当前为普通用户权限（可免提权诊断路由）；点击「应用/清理旁路路由」时将按需发起 UAC 授权。"
                : "当前平台不支持直接修改系统路由，请复制下方 sing-box 排除规则。";

        services.NetworkCoordinator.NetworkChanged += OnSystemNetworkChanged;
        services.SettingsStore.SettingsSaved += OnExternalSettingsSaved;
    }

    private void LoadSettingsIntoForm(HomealoSettings settings)
    {
        HostPort = settings.Network.HostPort;
        WgCidrsText = string.Join(", ", settings.Network.WireGuardCidrs);
        InjectOverlayWgSubnetRoutes = settings.Network.InjectOverlayWgSubnetRoutes;
        CleanupRoutesOnExit = settings.Network.CleanupRoutesOnExit;
        EnableFfmpegThumbnailExtraction = settings.Video.EnableFfmpegThumbnailExtraction;

        WgPeers.Clear();
        foreach (WgPeerConfig peer in settings.Network.WgPeers)
            WgPeers.Add(new WgPeerItemViewModel(peer, RemovePeerAsync));
    }

    private void SaveSettingsFromForm()
    {
        HomealoSettings settings = _services.SettingsStore.Current;
        settings.Network.HostPort = HostPort is >= 1024 and <= 65535 ? HostPort : 7080;
        settings.Network.InjectOverlayWgSubnetRoutes = InjectOverlayWgSubnetRoutes;
        settings.Network.CleanupRoutesOnExit = CleanupRoutesOnExit;
        settings.Video.EnableFfmpegThumbnailExtraction = EnableFfmpegThumbnailExtraction;

        var cidrs = new List<string>();
        foreach (string part in WgCidrsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (CidrRange.TryParse(part, out CidrRange parsed))
                cidrs.Add(parsed.ToString());
        }
        if (cidrs.Count > 0)
            settings.Network.WireGuardCidrs = cidrs;

        _services.SettingsStore.Save(settings);
    }

    partial void OnEnableFfmpegThumbnailExtractionChanged(bool value)
    {
        if (_services.SettingsStore.Current.Video.EnableFfmpegThumbnailExtraction == value)
            return;
        _services.SettingsStore.Current.Video.EnableFfmpegThumbnailExtraction = value;
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        StatusMessage = value ? "已开启：本地 ffmpeg 离线视频抽帧缓存开关" : "已关闭：本地 ffmpeg 离线视频抽帧缓存开关";
    }

    private void OnExternalSettingsSaved(HomealoSettings settings)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (EnableFfmpegThumbnailExtraction != settings.Video.EnableFfmpegThumbnailExtraction)
                EnableFfmpegThumbnailExtraction = settings.Video.EnableFfmpegThumbnailExtraction;
        });
    }

    [RelayCommand]
    public async Task RefreshDiagnosticsAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            SaveSettingsFromForm();
            NetworkDiagnosticsSnapshot snap = await _services.NetworkCoordinator.InspectAsync(_services.SettingsStore.Current.Network);
            ApplySnapshot(snap);
            StatusMessage = $"诊断已更新（{DateTime.Now:HH:mm:ss}）· 共检测到 {snap.Adapters.Count} 个 IPv4 接口";
        }
        catch (Exception ex)
        {
            StatusMessage = $"诊断失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddPeerAsync()
    {
        string endpoint = FakeIpSafeDnsResolver.StripPortIfPresent(NewPeerEndpointHost);
        string tunnelIp = NewPeerTunnelIp.Trim();
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(tunnelIp))
        {
            StatusMessage = "请至少填写好友的 WG 外层 Endpoint IP/域名 或 WG 内网 IP。";
            return;
        }

        var peer = new WgPeerConfig
        {
            Name = string.IsNullOrWhiteSpace(NewPeerName) ? (string.IsNullOrWhiteSpace(tunnelIp) ? endpoint : $"好友-{tunnelIp}") : NewPeerName.Trim(),
            WgTunnelIp = tunnelIp,
            WgEndpointHost = endpoint,
            BypassSingBox = NewPeerBypassSingBox,
            Enabled = true
        };

        _services.SettingsStore.Current.Network.WgPeers.Add(peer);
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        WgPeers.Add(new WgPeerItemViewModel(peer, RemovePeerAsync));

        NewPeerName = string.Empty;
        NewPeerTunnelIp = string.Empty;
        NewPeerEndpointHost = string.Empty;

        await RefreshDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task RemovePeerAsync(WgPeerItemViewModel? item)
    {
        if (item is null) return;
        _services.SettingsStore.Current.Network.WgPeers.RemoveAll(p => p.Id == item.Id);
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        WgPeers.Remove(item);
        await RefreshDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task ImportWgConfAsync()
    {
        if (string.IsNullOrWhiteSpace(WgConfPasteText))
        {
            StatusMessage = "请先粘贴 WireGuard .conf 中的 [Peer] 片段。";
            return;
        }

        List<WgPeerConfig> imported = WgConfigImporter.ParsePeersFromWireGuardConf(WgConfPasteText);
        if (imported.Count == 0)
        {
            StatusMessage = "未解析出有效的 [Peer] Endpoint / AllowedIPs。";
            return;
        }

        List<WgPeerConfig> peers = _services.SettingsStore.Current.Network.WgPeers;
        foreach (WgPeerConfig p in imported)
        {
            peers.Add(p);
            WgPeers.Add(new WgPeerItemViewModel(p, RemovePeerAsync));
        }
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        WgConfPasteText = string.Empty;
        StatusMessage = $"已导入 {imported.Count} 个 WG 节点。";
        await RefreshDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task ApplyBypassRoutesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (_latestPlan is null)
            {
                NetworkDiagnosticsSnapshot snap = await _services.NetworkCoordinator.InspectAsync(_services.SettingsStore.Current.Network);
                ApplySnapshot(snap);
            }

            RouteApplyResult res = await _services.NetworkCoordinator.ApplyBypassPlanAsync(_latestPlan!, allowElevatedPrompt: true);
            StatusMessage = string.Join(" | ", res.Messages);

            NetworkDiagnosticsSnapshot after = await _services.NetworkCoordinator.InspectAsync(_services.SettingsStore.Current.Network);
            ApplySnapshot(after);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CleanupBypassRoutesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            RouteApplyResult res = await _services.NetworkCoordinator.CleanupBypassRoutesAsync(allowElevatedPrompt: true);
            StatusMessage = string.Join(" | ", res.Messages);

            NetworkDiagnosticsSnapshot after = await _services.NetworkCoordinator.InspectAsync(_services.SettingsStore.Current.Network);
            ApplySnapshot(after);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CopySingBoxConfig()
    {
        if (string.IsNullOrWhiteSpace(SingBoxSnippet))
            return;
        _services.CopyTextToClipboard?.Invoke(SingBoxSnippet);
        StatusMessage = "已复制 sing-box route_exclude_address 配置到剪贴板。";
    }

    private void ApplySnapshot(NetworkDiagnosticsSnapshot snap)
    {
        _latestPlan = snap.BypassPlan;
        SingBoxSnippet = snap.BypassPlan.SingBoxConfigSnippet;
        ManagedRouteCountText = $"已托管旁路路由: {snap.ManagedRoutes.Count} 条 · 待下发计划: {snap.BypassPlan.DesiredRoutes.Count} 条";

        _suppressAdapterCallbacks = true;
        try
        {
            NetworkSettings net = _services.SettingsStore.Current.Network;
            bool hasManualBind = net.SelectedBindIps.Count > 0;
            var manualSet = new HashSet<string>(net.SelectedBindIps, StringComparer.OrdinalIgnoreCase);

            Adapters.Clear();
            foreach (NetworkAdapterInfo a in snap.Adapters)
            {
                bool isBound = a.Kind != NetworkAdapterKind.ProxyTun &&
                               (hasManualBind ? manualSet.Contains(a.IPv4Address.ToString()) : a.IsDefaultBindCandidate);
                string overrideVal = net.AdapterRoleOverrides.TryGetValue(a.Id, out string? ov) ? ov : "自动识别";
                Adapters.Add(new AdapterItemViewModel(a, isBound, overrideVal, OnAdapterItemChanged));
            }
        }
        finally
        {
            _suppressAdapterCallbacks = false;
        }

        Diagnoses.Clear();
        foreach (RouteDiagnosisResult d in snap.Diagnoses)
            Diagnoses.Add(new DiagnosisItemViewModel(d));

        Warnings.Clear();
        foreach (string w in snap.BypassPlan.Warnings)
            Warnings.Add(w);

        _onRouteHealthUpdated(snap.HasProxyTunActive, snap.AnyHijackedByProxyTun, snap.Diagnoses.Count);
    }

    private void OnAdapterItemChanged(AdapterItemViewModel changed)
    {
        if (_suppressAdapterCallbacks)
            return;

        NetworkSettings net = _services.SettingsStore.Current.Network;
        if (changed.SelectedRoleOverride == "自动识别")
            net.AdapterRoleOverrides.Remove(changed.Info.Id);
        else
            net.AdapterRoleOverrides[changed.Info.Id] = changed.SelectedRoleOverride;

        var selectedIps = new List<string>();
        foreach (AdapterItemViewModel item in Adapters)
        {
            if (item.IsSelectedForBind && !item.IsProxyTun)
                selectedIps.Add(item.Info.IPv4Address.ToString());
        }
        net.SelectedBindIps = selectedIps;
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        _ = RefreshDiagnosticsAsync();
    }

    private void OnSystemNetworkChanged()
    {
        Dispatcher.UIThread.Post(() => _ = RefreshDiagnosticsAsync());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.NetworkCoordinator.NetworkChanged -= OnSystemNetworkChanged;
        _services.SettingsStore.SettingsSaved -= OnExternalSettingsSaved;
    }
}
