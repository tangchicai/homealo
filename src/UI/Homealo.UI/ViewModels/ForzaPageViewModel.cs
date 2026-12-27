using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ForzaTelemetry.Core;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.UI.ViewModels;

public sealed record RateChoiceItem(int Hz, string Label)
{
    public override string ToString() => Label;
}

public sealed record HudLayoutChoiceItem(HudLayoutMode Mode, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class DriverPillViewModel : ObservableObject
{
    private readonly Action<DriverPillViewModel> _onSelect;

    public string Id { get; }
    public string Name { get; }
    public bool HasCustomName { get; }
    public bool IsDemo { get; }
    public bool Online { get; }
    public string CarText { get; }
    public string SpeedText { get; }
    public string DotColor => !Online ? "#64748B" : IsDemo ? "#F59E0B" : "#22C55E";
    public string PillBackground { get; }
    public string PillBorder { get; }

    public DriverPillViewModel(DriverSummaryDto dto, bool isActive, bool useImperial, Action<DriverPillViewModel> onSelect)
    {
        _onSelect = onSelect;
        Id = dto.Id;
        Name = dto.Name;
        HasCustomName = dto.HasCustomName;
        IsDemo = dto.IsDemo;
        Online = dto.Online;
        CarText = string.IsNullOrWhiteSpace(dto.CarName) ? (dto.Game ?? string.Empty) : dto.CarName;
        double spd = useImperial ? dto.SpeedMph : dto.Speed;
        SpeedText = dto.Online ? $"{Math.Round(spd):0} {(useImperial ? "mph" : "km/h")}" : "OFF";
        PillBackground = isActive ? "#0C4A6E" : "#0F172A";
        PillBorder = isActive ? "#38BDF8" : "#1E293B";
    }

    [RelayCommand]
    private void Select() => _onSelect(this);

    public override string ToString() => Name == Id ? Id : $"{Name} ({Id})";
}

public sealed partial class ForzaPageViewModel : ObservableObject, IDisposable
{
    private static readonly string[] ProfileCycle = ["auto", "fh6", "fh5", "fh4", "fm"];

    private readonly HomealoAppServices _services;
    private readonly ForzaTelemetryCoordinator _coordinator;
    private readonly Action? _onNavigateToNetwork;
    private readonly DispatcherTimer _headerTimer;
    private List<DriverSummaryDto> _latestDrivers = [];
    private double _latestVsyncFps;
    private double _latestDrawFps;
    private bool _suppressSelectionCallbacks;
    private bool _disposed;

    public TelemetryAnalyticsStore Store => _coordinator.Store;

    public ObservableCollection<DriverPillViewModel> DriverPills { get; } = [];
    public ObservableCollection<DriverPillViewModel> PkDriverOptions { get; } = [];

    public static RateChoiceItem[] WsRateOptions { get; } =
    [
        new(0, "WS 不限频 (跟随游戏)"),
        new(60, "WS 上限 60 Hz"),
        new(120, "WS 上限 120 Hz"),
        new(144, "WS 上限 144 Hz"),
        new(240, "WS 上限 240 Hz")
    ];

    public static RateChoiceItem[] DemoRateOptions { get; } =
    [
        new(60, "模拟 60 Hz"),
        new(120, "模拟 120 Hz"),
        new(144, "模拟 144 Hz"),
        new(240, "模拟 240 Hz")
    ];

    public static HudLayoutChoiceItem[] HudLayoutOptions { get; } =
    [
        new(HudLayoutMode.Standard, "标准全能 HUD"),
        new(HudLayoutMode.Compact, "紧凑竞速条"),
        new(HudLayoutMode.DualPk, "双车 PK HUD")
    ];

    // Top Car / Session Header (updated at 4Hz only when text changes)
    [ObservableProperty] private string _carClassText = "--";
    [ObservableProperty] private string _carPiText = "---";
    [ObservableProperty] private string _carClassBackground = "#334155";
    [ObservableProperty] private string _carTitle = "FORZA TELEMETRY";
    [ObservableProperty] private string _carSpecsText = "等待 Forza UDP (FH6 :5555 / FH5 :5300) 或点击模拟跑圈";
    [ObservableProperty] private string _racePosText = "--";
    [ObservableProperty] private string _lapText = "1";
    [ObservableProperty] private string _fuelText = "--%";
    [ObservableProperty] private string _distText = "0.00 km";

    // Live connection & frequency telemetry
    [ObservableProperty] private string _liveStatusText = "OFFLINE";
    [ObservableProperty] private string _liveStatusBackground = "#334155";
    [ObservableProperty] private string _rateBadgeText = "输入 0Hz · VSync --fps";
    [ObservableProperty] private string _connectionDetailText = "本机直收模式初始化中...";
    [ObservableProperty] private string _statusMessage = "遥测消费与 Skia 渲染均不限频，自动跟随游戏发包与显示器 VSync 刷新率。";

    // Route health badge (sing-box + WG multiplayer check)
    [ObservableProperty] private string _routeHealthText = "🌐 WG 路由待诊断";
    [ObservableProperty] private string _routeHealthBackground = "#1E293B";

    // Source mode (Local Direct vs Remote WS)
    [ObservableProperty] private bool _isRemoteMode;
    [ObservableProperty] private string _remoteUrlInput = string.Empty;

    // Rate & Toolbar Controls
    [ObservableProperty] private RateChoiceItem _selectedWsRate;
    [ObservableProperty] private RateChoiceItem _selectedDemoRate;
    [ObservableProperty] private string _profileButtonText = "AUTO";
    [ObservableProperty] private string _unitsButtonText = "KM/H";
    [ObservableProperty] private bool _isDemoActive;
    [ObservableProperty] private bool _isDualDemoActive;
    [ObservableProperty] private string _singleDemoButtonText = "单车模拟";
    [ObservableProperty] private string _dualDemoButtonText = "双车模拟 PK";
    [ObservableProperty] private bool _isRawCaptureActive;
    [ObservableProperty] private string _rawCaptureButtonText = "RAW 录制";
    [ObservableProperty] private bool _isCsvRecording;
    [ObservableProperty] private string _csvRecordButtonText = "CSV 录制";

    // View Modes (Single vs Dual PK, Right Panel mode, Chart window)
    [ObservableProperty] private bool _isSingleMode = true;
    [ObservableProperty] private bool _isDualPkMode;
    [ObservableProperty] private string _rightPanelMode = "split";
    [ObservableProperty] private bool _isRightSplit = true;
    [ObservableProperty] private bool _isRightMapOnly;
    [ObservableProperty] private bool _isRightChartOnly;
    [ObservableProperty] private bool _isRightPro;
    [ObservableProperty] private long _chartWindowMs = 60_000L;

    // Multi-driver state
    [ObservableProperty] private string _onlineDriversBadge = "0 在线";
    [ObservableProperty] private bool _isAutoFollow = true;
    [ObservableProperty] private DriverPillViewModel? _selectedPkDriverA;
    [ObservableProperty] private DriverPillViewModel? _selectedPkDriverB;

    // Transparent HUD controls
    [ObservableProperty] private bool _isHudSupported;
    [ObservableProperty] private bool _isHudVisible;
    [ObservableProperty] private bool _isHudLocked = true;
    [ObservableProperty] private double _hudOpacity = 0.88;
    [ObservableProperty] private HudLayoutChoiceItem _selectedHudLayout;
    [ObservableProperty] private bool _hudShowMiniMap = true;
    [ObservableProperty] private string _hudToggleButtonText = "开启透明 HUD";
    [ObservableProperty] private string _hudLockButtonText = "已锁定穿透 (Ctrl+Alt+L)";
    [ObservableProperty] private string _hudHotkeyHint = string.Empty;

    // Inline Edit Panels: Custom Car Name & Driver Alias
    [ObservableProperty] private bool _isEditingCar;
    [ObservableProperty] private string _editCarOrdinalText = string.Empty;
    [ObservableProperty] private string _editCarNameText = string.Empty;

    [ObservableProperty] private bool _isEditingDriver;
    [ObservableProperty] private string _editDriverIdText = string.Empty;
    [ObservableProperty] private string _editDriverAliasText = string.Empty;

    public ForzaPageViewModel(HomealoAppServices services, Action? onNavigateToNetwork = null)
    {
        _services = services;
        _coordinator = services.ForzaCoordinator;
        _onNavigateToNetwork = onNavigateToNetwork;

        ForzaSettings fs = services.SettingsStore.Current.Forza;
        _remoteUrlInput = _coordinator.ResolveEffectiveRemoteUrl();
        _isRemoteMode = fs.UseRemoteHost;
        _profileButtonText = ForzaParser.NormalizeGameProfile(fs.GameProfile).ToUpperInvariant();
        _unitsButtonText = fs.UseImperialUnits ? "MPH" : "KM/H";

        _selectedWsRate = FindRateChoice(WsRateOptions, ForzaTelemetryEngine.NormalizeWsTargetHz(fs.WsTargetHz));
        _selectedDemoRate = FindRateChoice(DemoRateOptions, ForzaTelemetryEngine.NormalizeDemoHz(fs.DemoHz));
        _selectedHudLayout = FindHudLayoutChoice(fs.HudLayoutMode);

        _coordinator.ServerInfoChanged += OnServerInfoChanged;
        _coordinator.DriversListChanged += OnDriversListChanged;
        _coordinator.NotificationRaised += OnNotificationRaised;
        _coordinator.ConnectionStatusChanged += OnConnectionStatusChanged;
        _coordinator.NetworkDiagnosticsUpdated += OnNetworkDiagnosticsUpdated;

        _services.HudController.StatusChanged += OnHudStatusChanged;
        ApplyHudStatus(_services.HudController.GetStatus());

        _headerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _headerTimer.Tick += (_, _) => RefreshHeaderReadouts();
    }

    public void SetPageActive(bool isActive)
    {
        if (_disposed) return;
        if (isActive)
        {
            RefreshHeaderReadouts();
            if (!_headerTimer.IsEnabled)
                _headerTimer.Start();
        }
        else if (_headerTimer.IsEnabled)
        {
            _headerTimer.Stop();
        }
    }

    public async Task InitializeAsync()
    {
        await _coordinator.InitializeAsync();
    }

    public void UpdateRenderFps(double vsyncFps, double activeDrawFps)
    {
        _latestVsyncFps = vsyncFps;
        _latestDrawFps = activeDrawFps;
    }

    partial void OnSelectedWsRateChanged(RateChoiceItem value)
    {
        if (_suppressSelectionCallbacks || value is null) return;
        _coordinator.SetWsTargetHz(value.Hz);
        StatusMessage = value.Hz == 0
            ? "WebSocket 推流已设为「不限频」：按游戏动态发包频率直接透传（原生 Skia 消费始终不限频）。"
            : $"WebSocket 推流上限已设为 {value.Hz} Hz（原生 Skia 渲染仍按显示器 VSync 自适应）。";
    }

    partial void OnSelectedDemoRateChanged(RateChoiceItem value)
    {
        if (_suppressSelectionCallbacks || value is null) return;
        _coordinator.SetDemoHz(value.Hz);
        StatusMessage = $"内置模拟器发包频率已切换至 {value.Hz} Hz。";
    }

    partial void OnSelectedPkDriverAChanged(DriverPillViewModel? value)
    {
        if (_suppressSelectionCallbacks || value is null) return;
        Store.SetPkDrivers(value.Id, Store.PkDriverBId);
        _coordinator.UpdateRemoteSubscription(isDualPkMode: IsDualPkMode);
    }

    partial void OnSelectedPkDriverBChanged(DriverPillViewModel? value)
    {
        if (_suppressSelectionCallbacks || value is null) return;
        Store.SetPkDrivers(Store.PkDriverAId, value.Id);
        _coordinator.UpdateRemoteSubscription(isDualPkMode: IsDualPkMode);
    }

    partial void OnHudOpacityChanged(double value)
    {
        if (_suppressSelectionCallbacks) return;
        _services.HudController.SetOpacity(value);
    }

    partial void OnSelectedHudLayoutChanged(HudLayoutChoiceItem value)
    {
        if (_suppressSelectionCallbacks || value is null) return;
        _services.HudController.SetLayoutMode(value.Mode);
    }

    partial void OnHudShowMiniMapChanged(bool value)
    {
        if (_suppressSelectionCallbacks) return;
        _services.HudController.SetShowTrackMiniMap(value);
    }

    [RelayCommand]
    private void SetViewModeSingle()
    {
        IsSingleMode = true;
        IsDualPkMode = false;
        _coordinator.UpdateRemoteSubscription(isDualPkMode: false);
    }

    [RelayCommand]
    private void SetViewModeDualPk()
    {
        IsSingleMode = false;
        IsDualPkMode = true;
        Store.AutoAssignPkDrivers(_latestDrivers);
        SyncPkDropdownSelections();
        _coordinator.UpdateRemoteSubscription(isDualPkMode: true);
    }

    [RelayCommand]
    private void SetRightMode(string mode)
    {
        RightPanelMode = mode;
        IsRightSplit = mode == "split";
        IsRightMapOnly = mode == "map";
        IsRightChartOnly = mode == "chart";
        IsRightPro = mode == "pro";
    }

    [RelayCommand]
    private void SetChartWindowMinutes(string minsText)
    {
        if (int.TryParse(minsText, out int mins) && mins is > 0 and <= 10)
            ChartWindowMs = mins * 60_000L;
    }

    [RelayCommand]
    private void ToggleSingleDemo()
    {
        bool next = !(IsDemoActive && !IsDualDemoActive);
        _coordinator.SetDemoMode(next, dual: false);
        StatusMessage = next ? $"已启动单车模拟跑圈（{SelectedDemoRate.Hz} Hz，零限频 Skia 渲染）。" : "已停止模拟跑圈。";
    }

    [RelayCommand]
    private void ToggleDualDemo()
    {
        bool next = !(IsDemoActive && IsDualDemoActive);
        if (next)
        {
            IsSingleMode = false;
            IsDualPkMode = true;
            Store.SetPkDrivers("demo-1", "demo-2");
        }
        _coordinator.SetDemoMode(next, dual: next);
        if (next)
            _coordinator.UpdateRemoteSubscription(isDualPkMode: true);
        StatusMessage = next
            ? $"已启动双车同屏 PK 模拟（GT3 RS vs Huracan STO · {SelectedDemoRate.Hz} Hz）。"
            : "已停止双车模拟 PK。";
    }

    [RelayCommand]
    private void CycleGameProfile()
    {
        string current = ProfileButtonText.ToLowerInvariant();
        int idx = Array.IndexOf(ProfileCycle, current);
        string next = ProfileCycle[(idx + 1) % ProfileCycle.Length];
        _coordinator.SetGameProfile(next);
        ProfileButtonText = next.ToUpperInvariant();
        StatusMessage = $"已切换游戏配置为 {ProfileButtonText}。";
    }

    [RelayCommand]
    private void ToggleUnits()
    {
        bool next = !Store.UseImperial;
        Store.UseImperial = next;
        _services.SettingsStore.Current.Forza.UseImperialUnits = next;
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        UnitsButtonText = next ? "MPH" : "KM/H";
        RebuildDriverLists(_latestDrivers);
    }

    [RelayCommand]
    private void ToggleRawCapture()
    {
        _coordinator.ToggleRawCapture();
    }

    [RelayCommand]
    private void ToggleCsvRecording()
    {
        if (!Store.IsCsvRecording)
        {
            Store.StartCsvRecording();
            IsCsvRecording = true;
            CsvRecordButtonText = "停止 CSV";
            StatusMessage = "开始录制 CSV 遥测帧（再次点击保存至 recordings 目录）。";
        }
        else
        {
            (bool saved, string? path, int rows) = Store.StopCsvRecordingAndSave(_services.Paths.RecordingsDirectory);
            IsCsvRecording = false;
            CsvRecordButtonText = "CSV 录制";
            StatusMessage = saved && path is not null
                ? $"已导出 {rows} 帧 CSV 遥测：{Path.GetFileName(path)}"
                : "CSV 录制已停止（未采集到行驶中的数据帧）。";
        }
    }

    [RelayCommand]
    private void ResetStats()
    {
        Store.ResetSessionStats(clearTrace: false);
        StatusMessage = "已重置最高时速、峰值 G、漂移峰值与轨迹地图。";
    }

    [RelayCommand]
    private void ClearTracks()
    {
        if (IsDualPkMode) Store.ClearPkTracks();
        else Store.ClearAllTracks();
        StatusMessage = "已清空赛道轨迹。";
    }

    [RelayCommand]
    private void SwapPkDrivers()
    {
        Store.SwapPkDrivers();
        SyncPkDropdownSelections();
        _coordinator.UpdateRemoteSubscription(isDualPkMode: true);
    }

    [RelayCommand]
    private void SelectAutoFollowDriver()
    {
        IsAutoFollow = true;
        Store.SelectSingleDriver(null, autoFollow: true);
        _coordinator.UpdateRemoteSubscription(isDualPkMode: false);
        RebuildDriverLists(_latestDrivers);
        StatusMessage = "已切回自动跟随主车手。";
    }

    [RelayCommand]
    private async Task ConnectRemoteAsync()
    {
        string url = RemoteUrlInput.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            StatusMessage = "请输入远端 Homealo Host 或 fh6-server 地址（例如 http://10.240.0.2:7080）。";
            return;
        }
        IsRemoteMode = true;
        await _coordinator.SwitchToRemoteAsync(url);
    }

    [RelayCommand]
    private async Task SwitchToLocalDirectAsync()
    {
        IsRemoteMode = false;
        await _coordinator.SwitchToLocalAsync();
    }

    [RelayCommand]
    private async Task RebindLocalUdpAsync()
    {
        await _coordinator.RebindLocalUdpAsync();
    }

    [RelayCommand]
    private async Task CheckRouteHealthAsync()
    {
        NetworkDiagnosticsSnapshot snap = await _coordinator.RefreshNetworkDiagnosticsAsync();
        StatusMessage = snap.AnyHijackedByProxyTun
            ? "⚠️ 检测到好友 WG 节点路由正经过 sing-box TUN，建议前往「网络与路由」一键应用旁路主机路由！"
            : "✅ WG / 多网卡路由检测完成，未发现 sing-box 劫持。";
    }

    [RelayCommand]
    private void OpenNetworkPage() => _onNavigateToNetwork?.Invoke();

    // HUD Commands
    [RelayCommand]
    private void ToggleHudVisible() => _services.HudController.ToggleVisible();

    [RelayCommand]
    private void ToggleHudLock() => _services.HudController.ToggleClickThroughLocked();

    [RelayCommand]
    private void ResetHudPosition()
    {
        _services.HudController.ResetPosition();
        StatusMessage = "已重置悬浮 HUD 窗口位置与尺寸。";
    }

    // Inline Custom Car Editor
    [RelayCommand]
    private void OpenCarEditor()
    {
        TelemetryPayloadDto? t = Store.GetSingleSnapshot().Payload ?? Store.GetDualPkSnapshot().PayloadA;
        EditCarOrdinalText = t?.CarOrdinal > 0 ? t.CarOrdinal.ToString(CultureInfo.InvariantCulture) : string.Empty;
        EditCarNameText = t?.CarName ?? string.Empty;
        IsEditingDriver = false;
        IsEditingCar = true;
    }

    [RelayCommand]
    private void CancelCarEditor() => IsEditingCar = false;

    [RelayCommand]
    private async Task SaveCarNameAsync()
    {
        if (!int.TryParse(EditCarOrdinalText.Trim(), out int ordinal) || ordinal <= 0)
        {
            StatusMessage = "请输入有效的 CarOrdinal 正整数编号。";
            return;
        }
        if (string.IsNullOrWhiteSpace(EditCarNameText))
        {
            StatusMessage = "请输入车辆型号名称。";
            return;
        }
        (bool ok, string msg) = await _coordinator.SaveCustomCarAsync(ordinal, EditCarNameText.Trim());
        StatusMessage = msg;
        if (ok) IsEditingCar = false;
    }

    [RelayCommand]
    private async Task ResetCarNameAsync()
    {
        if (!int.TryParse(EditCarOrdinalText.Trim(), out int ordinal) || ordinal <= 0)
            return;
        (bool ok, string msg) = await _coordinator.ResetCustomCarAsync(ordinal);
        StatusMessage = msg;
        if (ok) IsEditingCar = false;
    }

    // Inline Driver Nickname Editor
    [RelayCommand]
    private void OpenDriverEditor()
    {
        string targetId = Store.SelectedSingleDriverId
            ?? Store.GetSingleSnapshot().DriverId
            ?? _coordinator.LatestDriversList?.PrimaryDriverId
            ?? "127.0.0.1";
        EditDriverIdText = targetId;
        DriverSummaryDto? meta = _latestDrivers.Find(d => string.Equals(d.Id, targetId, StringComparison.OrdinalIgnoreCase));
        EditDriverAliasText = meta is { HasCustomName: true } ? meta.Name : string.Empty;
        IsEditingCar = false;
        IsEditingDriver = true;
    }

    [RelayCommand]
    private void CancelDriverEditor() => IsEditingDriver = false;

    [RelayCommand]
    private async Task SaveDriverAliasAsync()
    {
        string id = EditDriverIdText.Trim();
        string alias = EditDriverAliasText.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(alias))
        {
            StatusMessage = "请输入车手 IP/ID 与昵称。";
            return;
        }
        (bool ok, string msg) = await _coordinator.SaveDriverAliasAsync(id, alias);
        StatusMessage = msg;
        if (ok) IsEditingDriver = false;
    }

    [RelayCommand]
    private async Task ResetDriverAliasAsync()
    {
        string id = EditDriverIdText.Trim();
        if (string.IsNullOrWhiteSpace(id)) return;
        (bool ok, string msg) = await _coordinator.ResetDriverAliasAsync(id);
        StatusMessage = msg;
        if (ok) IsEditingDriver = false;
    }

    private void OnDriverPillSelected(DriverPillViewModel pill)
    {
        IsAutoFollow = false;
        Store.SelectSingleDriver(pill.Id, autoFollow: false);
        _coordinator.UpdateRemoteSubscription(isDualPkMode: false);
        RebuildDriverLists(_latestDrivers);
        StatusMessage = $"已锁定监控车手：{pill.Name} ({pill.Id})";
    }

    private void RefreshHeaderReadouts()
    {
        SingleDriverSnapshot snap = Store.GetSingleSnapshot();
        TelemetryPayloadDto? t = snap.Payload;
        bool imp = snap.UseImperial;

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long ageMs = snap.LastReceivedEpochMs > 0 ? Math.Max(0, nowMs - snap.LastReceivedEpochMs) : long.MaxValue;

        if (t is null || ageMs > 4500)
        {
            LiveStatusText = IsRemoteMode && !_coordinator.IsRemoteConnected ? "DISCONNECTED" : "AWAITING UDP";
            LiveStatusBackground = "#334155";
        }
        else if (t.IsDemo)
        {
            LiveStatusText = t.Game.Length > 0 ? t.Game : "DEMO";
            LiveStatusBackground = "#B45309";
        }
        else if (t.IsRaceOn)
        {
            LiveStatusText = t.Game.Length > 0 ? $"LIVE · {t.Game}" : "LIVE";
            LiveStatusBackground = "#15803D";
        }
        else
        {
            LiveStatusText = "PAUSED";
            LiveStatusBackground = "#0369A1";
        }

        double inHz = ageMs < 2500
            ? (snap.MeasuredInputHz > 0.5 ? snap.MeasuredInputHz : (t?.Hz ?? 0))
            : 0;
        string vsyncPart = _latestVsyncFps > 1 ? $"{Math.Round(_latestVsyncFps):0}fps VSync" : "VSync --";
        string drawPart = _latestDrawFps > 1 ? $" (绘制 {Math.Round(_latestDrawFps):0}fps)" : string.Empty;
        RateBadgeText = string.Create(CultureInfo.InvariantCulture, $"输入 {Math.Round(inHz):0}Hz · {vsyncPart}{drawPart}");

        if (t is not null)
        {
            CarClassText = !string.IsNullOrWhiteSpace(t.CarClass) && t.CarClass != "-" ? t.CarClass : "--";
            CarPiText = t.CarPerformanceIndex > 0 ? t.CarPerformanceIndex.ToString(CultureInfo.InvariantCulture) : "---";
            CarClassBackground = ClassToHex(CarClassText);
            CarTitle = !string.IsNullOrWhiteSpace(t.CarName)
                ? t.CarName
                : (t.CarOrdinal > 0 ? $"{t.Game} #{t.CarOrdinal}" : "FORZA TELEMETRY");

            var specParts = new List<string>(5);
            if (!string.IsNullOrWhiteSpace(t.DriverName)) specParts.Add(t.DriverName);
            if (!string.IsNullOrWhiteSpace(t.Game)) specParts.Add(t.Game);
            if (!string.IsNullOrWhiteSpace(t.Drivetrain) && t.Drivetrain != "-") specParts.Add(t.Drivetrain);
            if (t.NumOfCylinders > 0) specParts.Add($"{t.NumOfCylinders} CYL");
            if (t.CarOrdinal > 0) specParts.Add($"#{t.CarOrdinal}");
            CarSpecsText = specParts.Count > 0 ? string.Join(" · ", specParts) : "LIVE TELEMETRY";

            RacePosText = t.RacePosition > 0 ? $"P{t.RacePosition}" : "--";
            LapText = (t.LapNumber + 1).ToString(CultureInfo.InvariantCulture);
            FuelText = string.Create(CultureInfo.InvariantCulture, $"{t.Fuel:F0}%");
            DistText = imp
                ? string.Create(CultureInfo.InvariantCulture, $"{t.DistanceTraveled / 1609.344:F2} mi")
                : string.Create(CultureInfo.InvariantCulture, $"{t.DistanceTraveled / 1000.0:F2} km");
        }

        if (Store.IsCsvRecording)
            CsvRecordButtonText = $"停止 CSV ({Store.CsvRecordedRows})";
    }

    private void OnServerInfoChanged(ServerInfoDto info) =>
        Dispatcher.UIThread.Post(() =>
        {
            IsDemoActive = info.DemoActive;
            IsDualDemoActive = info.DemoDual;
            SingleDemoButtonText = info.DemoActive && !info.DemoDual ? "⏹ 停止模拟" : "▶ 单车模拟";
            DualDemoButtonText = info.DemoActive && info.DemoDual ? "⏹ 停止双车 PK" : "⚔ 双车模拟 PK";
            ProfileButtonText = info.GameProfile.ToUpperInvariant();
            IsRawCaptureActive = info.Capture.Active;
            RawCaptureButtonText = info.Capture.Active ? $"停止 RAW ({info.Capture.PacketCount})" : "RAW 录制";

            _suppressSelectionCallbacks = true;
            try
            {
                SelectedWsRate = FindRateChoice(WsRateOptions, ForzaTelemetryEngine.NormalizeWsTargetHz(info.TargetHz));
            }
            finally
            {
                _suppressSelectionCallbacks = false;
            }
        });

    private void OnDriversListChanged(DriversListEventDto list) =>
        Dispatcher.UIThread.Post(() =>
        {
            _latestDrivers = list.Drivers;
            int onlineCount = 0;
            foreach (DriverSummaryDto d in list.Drivers)
            {
                if (d.Online) onlineCount++;
            }
            OnlineDriversBadge = $"{onlineCount} 在线";
            RebuildDriverLists(list.Drivers);
        });

    private void RebuildDriverLists(List<DriverSummaryDto> drivers)
    {
        bool imp = Store.UseImperial;
        string? activeSingleId = IsAutoFollow
            ? (Store.GetSingleSnapshot().DriverId ?? _coordinator.LatestDriversList?.PrimaryDriverId)
            : Store.SelectedSingleDriverId;

        DriverPills.Clear();
        PkDriverOptions.Clear();
        foreach (DriverSummaryDto d in drivers)
        {
            bool active = string.Equals(d.Id, activeSingleId, StringComparison.OrdinalIgnoreCase);
            var vm = new DriverPillViewModel(d, active, imp, OnDriverPillSelected);
            DriverPills.Add(vm);
            PkDriverOptions.Add(vm);
        }

        SyncPkDropdownSelections();
    }

    private void SyncPkDropdownSelections()
    {
        _suppressSelectionCallbacks = true;
        try
        {
            SelectedPkDriverA = FindOption(PkDriverOptions, Store.PkDriverAId);
            SelectedPkDriverB = FindOption(PkDriverOptions, Store.PkDriverBId);
        }
        finally
        {
            _suppressSelectionCallbacks = false;
        }
    }

    private static DriverPillViewModel? FindOption(ObservableCollection<DriverPillViewModel> options, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (DriverPillViewModel item in options)
        {
            if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    private void OnNotificationRaised(string message) =>
        Dispatcher.UIThread.Post(() => StatusMessage = message);

    private void OnConnectionStatusChanged(ForzaSourceMode mode, bool connected, string detail) =>
        Dispatcher.UIThread.Post(() =>
        {
            IsRemoteMode = mode == ForzaSourceMode.RemoteWebSocket;
            ConnectionDetailText = detail;
        });

    private void OnNetworkDiagnosticsUpdated(NetworkDiagnosticsSnapshot snap) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (snap.AnyHijackedByProxyTun)
            {
                RouteHealthText = "⚠️ WG 好友流量误走 sing-box";
                RouteHealthBackground = "#991B1B";
            }
            else if (snap.HasProxyTunActive)
            {
                RouteHealthText = "✅ sing-box 共存 · WG 直连";
                RouteHealthBackground = "#14532D";
            }
            else if (snap.Diagnoses.Count > 0)
            {
                RouteHealthText = "✅ 好友 WG 路由健康";
                RouteHealthBackground = "#14532D";
            }
            else
            {
                RouteHealthText = "🌐 多网卡绑定就绪";
                RouteHealthBackground = "#1E293B";
            }
        });

    private void OnHudStatusChanged(HudOverlayStatus status) =>
        Dispatcher.UIThread.Post(() => ApplyHudStatus(status));

    private void ApplyHudStatus(HudOverlayStatus status)
    {
        _suppressSelectionCallbacks = true;
        try
        {
            IsHudSupported = status.IsSupported;
            IsHudVisible = status.IsVisible;
            IsHudLocked = status.IsClickThroughLocked;
            HudOpacity = status.Opacity;
            HudShowMiniMap = status.ShowTrackMiniMap;
            SelectedHudLayout = FindHudLayoutChoice(status.LayoutMode);
            HudToggleButtonText = status.IsVisible ? "关闭透明 HUD" : "开启透明 HUD";
            HudLockButtonText = status.IsClickThroughLocked
                ? "🔓 解锁拖拽布局 (Ctrl+Alt+L)"
                : "🔒 锁定鼠标穿透 (Ctrl+Alt+L)";
            HudHotkeyHint = status.HotkeyHint;
        }
        finally
        {
            _suppressSelectionCallbacks = false;
        }
    }

    private static RateChoiceItem FindRateChoice(RateChoiceItem[] items, int hz)
    {
        foreach (RateChoiceItem item in items)
        {
            if (item.Hz == hz) return item;
        }
        return items[0];
    }

    private static HudLayoutChoiceItem FindHudLayoutChoice(HudLayoutMode mode)
    {
        foreach (HudLayoutChoiceItem item in HudLayoutOptions)
        {
            if (item.Mode == mode) return item;
        }
        return HudLayoutOptions[0];
    }

    private static string ClassToHex(string cls) => cls switch
    {
        "D" => "#0284C7",
        "C" => "#CA8A04",
        "B" => "#EA580C",
        "A" => "#DC2626",
        "S1" => "#9333EA",
        "S2" => "#2563EB",
        "R" => "#DB2777",
        "X" => "#16A34A",
        _ => "#334155"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _headerTimer.Stop();
        _coordinator.ServerInfoChanged -= OnServerInfoChanged;
        _coordinator.DriversListChanged -= OnDriversListChanged;
        _coordinator.NotificationRaised -= OnNotificationRaised;
        _coordinator.ConnectionStatusChanged -= OnConnectionStatusChanged;
        _coordinator.NetworkDiagnosticsUpdated -= OnNetworkDiagnosticsUpdated;
        _services.HudController.StatusChanged -= OnHudStatusChanged;
    }
}
