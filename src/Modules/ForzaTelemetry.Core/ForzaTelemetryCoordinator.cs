using Homealo.Core;
using Homealo.Networking;

namespace ForzaTelemetry.Core;

public enum ForzaSourceMode
{
    LocalDirect,
    RemoteWebSocket
}

/// <summary>
/// Unified Forza telemetry session coordinator supporting both:
/// 1) Local Direct / Embedded Engine (zero JSON overhead, multi-NIC binding excluding sing-box ProxyTun, unthrottled consumption)
/// 2) Remote Host WebSocket (ClientWebSocket compatible with Homealo.Host &amp; legacy fh6-server)
/// </summary>
public sealed class ForzaTelemetryCoordinator : IAsyncDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly NetworkCoordinator _networkCoordinator;
    private readonly ForzaTelemetryEngine _localEngine;
    private readonly ForzaRemoteClient _remoteClient = new();
    private readonly TelemetryAnalyticsStore _store = new();
    private readonly SemaphoreSlim _modeGate = new(1, 1);

    private ForzaSourceMode _sourceMode = ForzaSourceMode.LocalDirect;
    private ServerInfoDto? _latestServerInfo;
    private DriversListEventDto? _latestDriversList;
    private NetworkDiagnosticsSnapshot? _latestNetworkDiagnostics;
    private bool _disposed;

    public TelemetryAnalyticsStore Store => _store;
    public ForzaTelemetryEngine LocalEngine => _localEngine;
    public ForzaSourceMode SourceMode => _sourceMode;
    public bool IsRemoteConnected => _sourceMode == ForzaSourceMode.RemoteWebSocket && _remoteClient.IsConnected;
    public string? RemoteEndpointUrl => _remoteClient.EndpointUrl;
    public ServerInfoDto? LatestServerInfo => _latestServerInfo;
    public DriversListEventDto? LatestDriversList => _latestDriversList;
    public NetworkDiagnosticsSnapshot? LatestNetworkDiagnostics => _latestNetworkDiagnostics;

    public event Action<ServerInfoDto>? ServerInfoChanged;
    public event Action<DriversListEventDto>? DriversListChanged;
    public event Action<string>? NotificationRaised;
    public event Action<ForzaSourceMode, bool, string>? ConnectionStatusChanged;
    public event Action<NetworkDiagnosticsSnapshot>? NetworkDiagnosticsUpdated;

    public ForzaTelemetryCoordinator(
        SettingsStore settingsStore,
        NetworkCoordinator networkCoordinator,
        ForzaTelemetryEngine localEngine)
    {
        _settingsStore = settingsStore;
        _networkCoordinator = networkCoordinator;
        _localEngine = localEngine;

        ForzaSettings fs = settingsStore.Current.Forza;
        _store.UseImperial = fs.UseImperialUnits;

        _localEngine.LiveTelemetryReceived += OnLocalLiveTelemetry;
        _localEngine.DriversListChanged += OnLocalDriversChanged;
        _localEngine.ServerInfoChanged += OnLocalServerInfoChanged;
        _localEngine.CaptureStateChanged += OnLocalCaptureChanged;

        _remoteClient.TelemetryReceived += OnRemoteTelemetry;
        _remoteClient.DriversListReceived += OnRemoteDriversChanged;
        _remoteClient.ServerInfoReceived += OnRemoteServerInfoChanged;
        _remoteClient.ControlDenied += OnRemoteControlDenied;
        _remoteClient.CaptureStateChanged += OnRemoteCaptureChanged;
        _remoteClient.ConnectionStateChanged += OnRemoteConnectionStateChanged;
        _networkCoordinator.NetworkChanged += OnSystemNetworkChanged;
    }

    private void OnSystemNetworkChanged()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try { await RefreshNetworkDiagnosticsAsync(); } catch { }
        });
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ForzaSettings fs = _settingsStore.Current.Forza;
        _localEngine.SetGameProfile(fs.GameProfile);
        _localEngine.SetWsTargetHz(fs.WsTargetHz);
        _localEngine.SetDemoHz(fs.DemoHz);

        await RefreshNetworkDiagnosticsAsync(ct);

        string remoteUrl = ResolveEffectiveRemoteUrl();
        if (fs.UseRemoteHost && !string.IsNullOrWhiteSpace(remoteUrl))
        {
            await SwitchToRemoteAsync(remoteUrl, ct);
        }
        else
        {
            await EnsureLocalUdpStartedAsync(ct);
        }
    }

    public string ResolveEffectiveRemoteUrl()
    {
        string forzaUrl = _settingsStore.Current.Forza.RemoteForzaUrl.Trim();
        if (forzaUrl.Length > 0)
            return forzaUrl;
        return _settingsStore.Current.Network.RemoteHostUrl.Trim();
    }

    public async Task<NetworkDiagnosticsSnapshot> RefreshNetworkDiagnosticsAsync(CancellationToken ct = default)
    {
        NetworkDiagnosticsSnapshot snap = await _networkCoordinator.InspectAsync(_settingsStore.Current.Network, ct);
        _latestNetworkDiagnostics = snap;
        NetworkDiagnosticsUpdated?.Invoke(snap);
        return snap;
    }

    public async Task EnsureLocalUdpStartedAsync(CancellationToken ct = default)
    {
        await _modeGate.WaitAsync(ct);
        try
        {
            await _remoteClient.DisconnectAsync();
            _sourceMode = ForzaSourceMode.LocalDirect;

            if (!_localEngine.IsStarted)
            {
                NetworkDiagnosticsSnapshot diag = _latestNetworkDiagnostics ?? await RefreshNetworkDiagnosticsAsync(ct);
                List<NetworkAdapterInfo> bindAdapters = NetworkAdapterClassifier.ResolveBindTargets(
                    diag.Adapters, _settingsStore.Current.Network, includeLoopback: true);

                try
                {
                    _localEngine.StartUdp(bindAdapters.Count > 0 ? bindAdapters : null, ct);
                }
                catch (Exception ex)
                {
                    NotificationRaised?.Invoke($"本地 UDP 绑定失败: {ex.Message}");
                }
            }

            _latestServerInfo = _localEngine.GetServerInfo();
            _latestDriversList = _localEngine.GetDriversList();
            _store.SetPrimaryDriverId(_latestDriversList.PrimaryDriverId);

            ServerInfoChanged?.Invoke(_latestServerInfo);
            DriversListChanged?.Invoke(_latestDriversList);

            string ports = _localEngine.ActiveUdpPorts.Length > 0
                ? string.Join('/', _localEngine.ActiveUdpPorts)
                : string.Join('/', _settingsStore.Current.Network.ForzaUdpPorts);
            ConnectionStatusChanged?.Invoke(_sourceMode, true, $"本机直收 UDP :{ports} (零序列化 · 不限频)");
        }
        finally
        {
            _modeGate.Release();
        }
    }

    public async Task RebindLocalUdpAsync(CancellationToken ct = default)
    {
        await _modeGate.WaitAsync(ct);
        try
        {
            NetworkDiagnosticsSnapshot diag = await RefreshNetworkDiagnosticsAsync(ct);
            List<NetworkAdapterInfo> bindAdapters = NetworkAdapterClassifier.ResolveBindTargets(
                diag.Adapters, _settingsStore.Current.Network, includeLoopback: true);

            int[] bound = await _localEngine.RebindUdpAsync(
                bindAdapters.Count > 0 ? bindAdapters : null,
                _settingsStore.Current.Network.ForzaUdpPorts,
                ct);

            _latestServerInfo = _localEngine.GetServerInfo();
            ServerInfoChanged?.Invoke(_latestServerInfo);
            NotificationRaised?.Invoke($"已按最新网卡策略重绑 Forza UDP: {string.Join('/', bound)}");
        }
        catch (Exception ex)
        {
            NotificationRaised?.Invoke($"重绑 UDP 失败: {ex.Message}");
        }
        finally
        {
            _modeGate.Release();
        }
    }

    public async Task SwitchToRemoteAsync(string remoteUrl, CancellationToken ct = default)
    {
        await _modeGate.WaitAsync(ct);
        try
        {
            _sourceMode = ForzaSourceMode.RemoteWebSocket;
            _settingsStore.Current.Forza.UseRemoteHost = true;
            _settingsStore.Current.Forza.RemoteForzaUrl = remoteUrl.Trim();
            _settingsStore.Save(_settingsStore.Current);

            await _remoteClient.ConnectAsync(remoteUrl, ResolveCurrentSubscription());
        }
        catch (Exception ex)
        {
            NotificationRaised?.Invoke($"连接远端遥测主机失败: {ex.Message}");
            ConnectionStatusChanged?.Invoke(_sourceMode, false, $"远端连接失败: {ex.Message}");
        }
        finally
        {
            _modeGate.Release();
        }
    }

    public async Task SwitchToLocalAsync(CancellationToken ct = default)
    {
        _settingsStore.Current.Forza.UseRemoteHost = false;
        _settingsStore.Save(_settingsStore.Current);
        await EnsureLocalUdpStartedAsync(ct);
    }

    public void UpdateRemoteSubscription(bool isDualPkMode)
    {
        if (_sourceMode != ForzaSourceMode.RemoteWebSocket)
            return;

        if (isDualPkMode)
        {
            var list = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(_store.PkDriverAId))
                list.Add(_store.PkDriverAId);
            if (!string.IsNullOrWhiteSpace(_store.PkDriverBId) &&
                !string.Equals(_store.PkDriverBId, _store.PkDriverAId, StringComparison.OrdinalIgnoreCase))
                list.Add(_store.PkDriverBId);
            _remoteClient.SendSubscribe([.. list]);
        }
        else if (!_store.AutoFollow && !string.IsNullOrWhiteSpace(_store.SelectedSingleDriverId))
        {
            _remoteClient.SendSubscribe([_store.SelectedSingleDriverId]);
        }
        else
        {
            _remoteClient.SendSubscribe([]);
        }
    }

    private string[] ResolveCurrentSubscription() =>
        !_store.AutoFollow && !string.IsNullOrWhiteSpace(_store.SelectedSingleDriverId)
            ? [_store.SelectedSingleDriverId]
            : [];

    public void SetDemoMode(bool enabled, bool dual)
    {
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
        {
            _remoteClient.SendDemoToggle(enabled, dual);
            return;
        }
        _localEngine.SetDemoMode(enabled, dual);
    }

    public void SetGameProfile(string profile)
    {
        string normalized = ForzaParser.NormalizeGameProfile(profile);
        _settingsStore.Current.Forza.GameProfile = normalized;
        _settingsStore.Save(_settingsStore.Current);

        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
        {
            _remoteClient.SendGameProfile(normalized);
            return;
        }
        _localEngine.SetGameProfile(normalized);
    }

    public void SetWsTargetHz(int targetHz)
    {
        int normalized = ForzaTelemetryEngine.NormalizeWsTargetHz(targetHz);
        _settingsStore.Current.Forza.WsTargetHz = normalized;
        _settingsStore.Save(_settingsStore.Current);

        _localEngine.SetWsTargetHz(normalized);
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
            _remoteClient.SendWsTargetHz(normalized);
    }

    public void SetDemoHz(int demoHz)
    {
        int normalized = ForzaTelemetryEngine.NormalizeDemoHz(demoHz);
        _settingsStore.Current.Forza.DemoHz = normalized;
        _settingsStore.Save(_settingsStore.Current);
        _localEngine.SetDemoHz(normalized);
    }

    public void ToggleRawCapture()
    {
        bool currentlyActive = _latestServerInfo?.Capture.Active ?? _localEngine.GetCaptureStatus().Active;
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
        {
            _remoteClient.SendCaptureToggle(!currentlyActive);
            return;
        }

        if (currentlyActive)
            _localEngine.StopCapture();
        else
            _localEngine.StartCapture();
    }

    public async Task<(bool Ok, string Message)> SaveCustomCarAsync(int ordinal, string name, CancellationToken ct = default)
    {
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
            return await _remoteClient.SaveCustomCarAsync(ordinal, name, ct);

        try
        {
            CarInfoDto info = _localEngine.SetCustomCar(ordinal, name);
            return (true, $"已保存自定义车型 #{info.Ordinal} -> {info.Name}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> ResetCustomCarAsync(int ordinal, CancellationToken ct = default)
    {
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
            return await _remoteClient.ResetCustomCarAsync(ordinal, ct);

        _localEngine.RemoveCustomCar(ordinal);
        return (true, $"已恢复车型 #{ordinal} 默认名称");
    }

    public async Task<(bool Ok, string Message)> SaveDriverAliasAsync(string driverId, string alias, CancellationToken ct = default)
    {
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
            return await _remoteClient.SaveDriverAliasAsync(driverId, alias, ct);

        try
        {
            (string id, string name, _) = _localEngine.SetDriverAlias(driverId, alias);
            return (true, $"已设置车手昵称 {id} -> {name}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> ResetDriverAliasAsync(string driverId, CancellationToken ct = default)
    {
        if (_sourceMode == ForzaSourceMode.RemoteWebSocket)
            return await _remoteClient.ResetDriverAliasAsync(driverId, ct);

        (string id, string name, _) = _localEngine.RemoveDriverAlias(driverId);
        return (true, $"已恢复车手 {id} 默认名称 ({name})");
    }

    private void OnLocalLiveTelemetry(string driverId, TelemetryPayloadDto payload, long nowMs)
    {
        if (_sourceMode != ForzaSourceMode.LocalDirect)
            return;
        _store.Ingest(payload, nowMs);
    }

    private void OnLocalDriversChanged(DriversListEventDto list)
    {
        if (_sourceMode != ForzaSourceMode.LocalDirect)
            return;
        _latestDriversList = list;
        _store.SetPrimaryDriverId(list.PrimaryDriverId);
        _store.AutoAssignPkDrivers(list.Drivers);
        DriversListChanged?.Invoke(list);
    }

    private void OnLocalServerInfoChanged(ServerInfoDto info)
    {
        if (_sourceMode != ForzaSourceMode.LocalDirect)
            return;
        _latestServerInfo = info;
        ServerInfoChanged?.Invoke(info);
    }

    private void OnLocalCaptureChanged(bool started, CaptureStatusDto status)
    {
        if (_sourceMode != ForzaSourceMode.LocalDirect)
            return;
        NotificationRaised?.Invoke(started
            ? $"开始录制原始 UDP -> {status.FileName}"
            : $"原始 UDP 录制已停止：{status.FileName}（{status.PacketCount} 包）");
    }

    private void OnRemoteTelemetry(TelemetryPayloadDto payload)
    {
        if (_sourceMode != ForzaSourceMode.RemoteWebSocket)
            return;
        _store.Ingest(payload);
    }

    private void OnRemoteDriversChanged(DriversListEventDto list)
    {
        if (_sourceMode != ForzaSourceMode.RemoteWebSocket)
            return;
        _latestDriversList = list;
        _store.SetPrimaryDriverId(list.PrimaryDriverId);
        _store.AutoAssignPkDrivers(list.Drivers);
        DriversListChanged?.Invoke(list);
    }

    private void OnRemoteServerInfoChanged(ServerInfoDto info)
    {
        if (_sourceMode != ForzaSourceMode.RemoteWebSocket)
            return;
        _latestServerInfo = info;
        ServerInfoChanged?.Invoke(info);
    }

    private void OnRemoteControlDenied(ControlDeniedDto denied) =>
        NotificationRaised?.Invoke(denied.Message);

    private void OnRemoteCaptureChanged(bool started, CaptureStatusDto status) =>
        NotificationRaised?.Invoke(started
            ? $"远端开始录制原始 UDP -> {status.FileName}"
            : $"远端原始 UDP 录制已停止：{status.FileName}（{status.PacketCount} 包）");

    private void OnRemoteConnectionStateChanged(ForzaRemoteConnectionState state)
    {
        if (_sourceMode != ForzaSourceMode.RemoteWebSocket)
            return;
        ConnectionStatusChanged?.Invoke(_sourceMode, state.IsConnected, state.StatusText);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _localEngine.LiveTelemetryReceived -= OnLocalLiveTelemetry;
        _localEngine.DriversListChanged -= OnLocalDriversChanged;
        _localEngine.ServerInfoChanged -= OnLocalServerInfoChanged;
        _localEngine.CaptureStateChanged -= OnLocalCaptureChanged;

        _remoteClient.TelemetryReceived -= OnRemoteTelemetry;
        _remoteClient.DriversListReceived -= OnRemoteDriversChanged;
        _remoteClient.ServerInfoReceived -= OnRemoteServerInfoChanged;
        _remoteClient.ControlDenied -= OnRemoteControlDenied;
        _remoteClient.CaptureStateChanged -= OnRemoteCaptureChanged;
        _remoteClient.ConnectionStateChanged -= OnRemoteConnectionStateChanged;
        _networkCoordinator.NetworkChanged -= OnSystemNetworkChanged;

        await _remoteClient.DisposeAsync();
        _modeGate.Dispose();
    }
}
