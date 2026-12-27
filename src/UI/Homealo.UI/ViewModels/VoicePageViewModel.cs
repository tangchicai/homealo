using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Homealo.Core;
using Homealo.Networking;
using Homealo.Voice;

namespace Homealo.UI.ViewModels;

public sealed record PttBindingChoice(string KeyCode, string Label)
{
    public override string ToString() => Label;
}

public sealed record IntChoiceItem(int Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class VoicePeerCardViewModel : ObservableObject
{
    private readonly Action<uint, double> _onVolumeChanged;
    private readonly Action<uint, bool> _onMuteToggled;
    private bool _suppressCallbacks;

    public uint PeerId { get; }
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _observedIp;
    [ObservableProperty] private string _transportBadge;
    [ObservableProperty] private string _transportBadgeBackground;
    [ObservableProperty] private string _routeBadge;
    [ObservableProperty] private string _routeBadgeBackground;
    [ObservableProperty] private string _codecBadge;
    [ObservableProperty] private string _codecBadgeBackground;
    [ObservableProperty] private bool _hasCodecBadge;
    [ObservableProperty] private string _metricsSummary;
    [ObservableProperty] private string _cardBorderBrush;
    [ObservableProperty] private string _muteButtonText;
    [ObservableProperty] private bool _isLocalMuted;
    [ObservableProperty] private double _volumePercent;
    [ObservableProperty] private string _volumeText;
    [ObservableProperty] private bool _isSpeaking;
    [ObservableProperty] private bool _isRemoteMuted;

    public VoicePeerCardViewModel(VoicePeerRuntimeSnapshot snap, Action<uint, double> onVolumeChanged, Action<uint, bool> onMuteToggled)
    {
        PeerId = snap.PeerId;
        _onVolumeChanged = onVolumeChanged;
        _onMuteToggled = onMuteToggled;
        _name = snap.Name;
        _observedIp = snap.ObservedIp;
        _transportBadge = string.Empty;
        _transportBadgeBackground = "#334155";
        _routeBadge = string.Empty;
        _routeBadgeBackground = "#1E293B";
        _codecBadge = string.Empty;
        _codecBadgeBackground = "#1E293B";
        _metricsSummary = string.Empty;
        _cardBorderBrush = "#1E293B";
        _muteButtonText = "静音TA";
        _volumeText = "100%";
        UpdateFrom(snap);
    }

    public void UpdateFrom(VoicePeerRuntimeSnapshot snap)
    {
        _suppressCallbacks = true;
        try
        {
            Name = snap.Name;
            ObservedIp = snap.ObservedIp;
            IsSpeaking = snap.IsSpeaking;
            IsRemoteMuted = snap.RemoteMuted;
            IsLocalMuted = snap.LocalMuted;
            MuteButtonText = snap.LocalMuted ? "取消静音" : "静音TA";

            int pct = (int)Math.Round(snap.LocalVolume * 100.0);
            VolumePercent = pct;
            VolumeText = $"{pct}%";

            (TransportBadge, TransportBadgeBackground) = snap.TransportPath switch
            {
                VoiceTransportPath.DirectP2P => ("⚡ P2P 直连", "#14532D"),
                VoiceTransportPath.HostRelay => ("🔁 Host 中继", "#92400E"),
                _ => ("⏳ P2P 探测中", "#334155")
            };

            RouteBadge = snap.RouteStatusLabel;
            RouteBadgeBackground = snap.RouteHijackedByProxyTun ? "#991B1B" : "#1E293B";

            if (!string.IsNullOrWhiteSpace(snap.RxCodecLabel))
            {
                HasCodecBadge = true;
                bool isLossless = snap.RxCodecLabel.Contains("无损", StringComparison.Ordinal);
                CodecBadge = snap.RxBitrateKbps >= 1.0
                    ? string.Create(CultureInfo.InvariantCulture, $"🎵 收: {snap.RxCodecLabel} · {snap.RxBitrateKbps:F0} kbps")
                    : $"🎵 收: {snap.RxCodecLabel}";
                CodecBadgeBackground = isLossless ? "#6B21A8" : "#0369A1";
            }
            else
            {
                HasCodecBadge = false;
                CodecBadge = string.Empty;
            }

            CardBorderBrush = snap.RouteHijackedByProxyTun
                ? "#EF4444"
                : snap.IsSpeaking
                    ? "#22C55E"
                    : "#1E293B";

            MetricsSummary = string.Create(CultureInfo.InvariantCulture,
                $"RTT {snap.RttMs:F1}ms · 抖动 {snap.JitterMs:F1}ms · 2s丢包 {snap.LossPercent2s:F1}% · JB {snap.TargetJitterBufferMs}ms · {snap.ActiveEndpoint}");
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    partial void OnVolumePercentChanged(double value)
    {
        int pct = (int)Math.Round(Math.Clamp(value, 0, 200));
        VolumeText = $"{pct}%";
        if (!_suppressCallbacks)
            _onVolumeChanged(PeerId, pct / 100.0);
    }

    [RelayCommand]
    private void ToggleLocalMute()
    {
        bool next = !IsLocalMuted;
        IsLocalMuted = next;
        MuteButtonText = next ? "取消静音" : "静音TA";
        _onMuteToggled(PeerId, next);
    }
}

public sealed partial class VoicePageViewModel : ObservableObject, IDisposable
{
    private readonly HomealoAppServices _services;
    private readonly VoiceSessionService _voice;
    private readonly Action? _onNavigateToNetwork;
    private bool _suppressSettingWrites;
    private bool _disposed;

    public VoiceSessionService VoiceService => _voice;

    public ObservableCollection<VoicePeerCardViewModel> Peers { get; } = [];
    public ObservableCollection<VoiceRoomSummaryDto> ActiveRooms { get; } = [];
    public ObservableCollection<AudioDeviceOption> CaptureDevices { get; } = [];
    public ObservableCollection<AudioDeviceOption> PlaybackDevices { get; } = [];

    public static PttBindingChoice[] PttBindings { get; } =
    [
        new("VcRightControl", "Right Ctrl"),
        new("VcLeftControl", "Left Ctrl"),
        new("VcRightAlt", "Right Alt"),
        new("VcF9", "F9"),
        new("VcV", "V"),
        new("VcCapsLock", "CapsLock"),
        new("MouseButton4", "鼠标侧键 4"),
        new("MouseButton5", "鼠标侧键 5")
    ];

    public static IntChoiceItem[] NsLevelChoices { get; } =
    [
        new(0, "低 (Low)"),
        new(1, "中 (Moderate)"),
        new(2, "高 (High)"),
        new(3, "极高 (VeryHigh)")
    ];

    public static IntChoiceItem[] BitrateChoices { get; } =
    [
        new(32, "32 kbps (省流语音 · 单声道)"),
        new(64, "64 kbps (标准语音 · 单声道)"),
        new(128, "128 kbps (高清全频 · 立体声 Opus)"),
        new(192, "192 kbps (高保真 · 立体声 Opus)"),
        new(256, "256 kbps (发烧全频 · 立体声 Opus)"),
        new(384, "384 kbps (母带全频 · 立体声 Opus)"),
        new(510, "510 kbps (Opus 极限 · 立体声)"),
        new(VoiceDspPipeline.Lossless16BitrateKbps, "无损 PCM 16-bit 立体声 (1536 kbps · 48kHz)"),
        new(VoiceDspPipeline.Lossless24BitrateKbps, "无损 PCM 24-bit 立体声 (2304 kbps · Hi-Res)")
    ];

    // Room & Connection
    [ObservableProperty] private string _signalingHostUrl = string.Empty;
    [ObservableProperty] private string _roomName = "homealo-room";
    [ObservableProperty] private string _displayName = Environment.MachineName;
    [ObservableProperty] private string _roomPsk = string.Empty;
    [ObservableProperty] private VoiceRoomSummaryDto? _selectedQuickRoom;

    [ObservableProperty] private bool _isJoined;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _joinLeaveButtonText = "加入语音房间";
    [ObservableProperty] private string _connectionBadgeText = "未连接";
    [ObservableProperty] private string _connectionBadgeBackground = "#334155";
    [ObservableProperty] private string _statusMessage = "全 C# UDP + Opus 语音就绪（48kHz 20ms · WebRTC APM 防回声 · 自动 P2P/中继切换）";
    [ObservableProperty] private string _audioEngineBadge = string.Empty;
    [ObservableProperty] private string _routeHealthBadge = "🌐 WG 路由待诊断";
    [ObservableProperty] private string _routeHealthBackground = "#1E293B";
    [ObservableProperty] private bool _anyPeerHijacked;

    // Call Controls & PTT / VAD
    [ObservableProperty] private bool _isMicMuted;
    [ObservableProperty] private bool _isDeafened;
    [ObservableProperty] private string _micMuteButtonText = "🎤 静音麦克风";
    [ObservableProperty] private string _deafenButtonText = "🔊 关闭耳机";
    [ObservableProperty] private bool _usePushToTalk;
    [ObservableProperty] private PttBindingChoice _selectedPttBinding;
    [ObservableProperty] private string _pttStatusHint = string.Empty;
    [ObservableProperty] private double _vadThresholdDb = -42.0;
    [ObservableProperty] private string _vadThresholdText = "-42 dB";
    [ObservableProperty] private double _masterVolumePercent = 100.0;
    [ObservableProperty] private string _masterVolumeText = "100%";

    // DSP & Device Controls
    [ObservableProperty] private bool _enableAec = true;
    [ObservableProperty] private bool _enableNs = true;
    [ObservableProperty] private bool _enableAgc = true;
    [ObservableProperty] private bool _enablePostAecDenoiser;
    [ObservableProperty] private IntChoiceItem _selectedNsLevel;
    [ObservableProperty] private IntChoiceItem _selectedBitrate;
    [ObservableProperty] private AudioDeviceOption? _selectedCaptureDevice;
    [ObservableProperty] private AudioDeviceOption? _selectedPlaybackDevice;
    [ObservableProperty] private bool _minimizeToTrayOnClose;
    [ObservableProperty] private bool _isDesktopTraySupported;
    [ObservableProperty] private bool _hasPeers;

    public VoicePageViewModel(HomealoAppServices services, Action? onNavigateToNetwork = null)
    {
        _services = services;
        _voice = services.VoiceService;
        _onNavigateToNetwork = onNavigateToNetwork;
        _isDesktopTraySupported = services.HostController.IsSupported;

        VoiceSettings vs = services.SettingsStore.Current.Voice;
        _suppressSettingWrites = true;
        try
        {
            _signalingHostUrl = ResolveDefaultSignalingUrl();
            _roomName = string.IsNullOrWhiteSpace(vs.RoomName) ? "homealo-room" : vs.RoomName;
            _displayName = string.IsNullOrWhiteSpace(vs.DisplayName) ? services.SettingsStore.Current.DeviceName : vs.DisplayName;
            _roomPsk = vs.RoomPsk;
            _usePushToTalk = vs.UsePushToTalk;
            _selectedPttBinding = FindPttBinding(vs.PttKeyCode);
            _vadThresholdDb = vs.VadThresholdDb;
            _vadThresholdText = $"{vs.VadThresholdDb:F0} dB";
            _masterVolumePercent = Math.Round(Math.Clamp(vs.MasterOutputVolume, 0.0, 2.0) * 100.0);
            _masterVolumeText = $"{_masterVolumePercent:0}%";
            _enableAec = vs.EnableAec;
            _enableNs = vs.EnableNs;
            _enableAgc = vs.EnableAgc;
            _enablePostAecDenoiser = vs.EnablePostAecDenoiser;
            _selectedNsLevel = FindIntChoice(NsLevelChoices, vs.NsLevel, 2);
            _selectedBitrate = FindIntChoice(BitrateChoices, vs.BitrateKbps, 128);
            _minimizeToTrayOnClose = vs.MinimizeToTrayOnClose;
        }
        finally
        {
            _suppressSettingWrites = false;
        }

        _pttStatusHint = services.GlobalPttService.StatusHint;
        _audioEngineBadge = _voice.IsWebRtcApmActive
            ? "✅ WebRTC APM (AEC + NS + AGC) 已启用 · Concentus Opus 48kHz"
            : "ℹ️ Concentus Opus 48kHz 已启用（当前平台 WebRTC APM 原生库不可用）";

        _voice.SnapshotChanged += OnVoiceSnapshotChanged;
        _voice.NotificationRaised += OnVoiceNotification;
        _services.GlobalPttService.StatusChanged += OnPttStatusChanged;

        RefreshAudioDevices();
    }

    public async Task InitializeAsync()
    {
        Dispatcher.UIThread.Post(RefreshAudioDevices);
        await RefreshRouteHealthAsync();
        await RefreshRoomsAsync();
    }

    private string ResolveDefaultSignalingUrl()
    {
        EmbeddedHostStatus host = _services.HostController.GetStatus();
        if (host.IsRunning && host.HttpPort > 0)
            return $"http://127.0.0.1:{host.HttpPort}";

        string remote = _services.SettingsStore.Current.Network.RemoteHostUrl.Trim();
        if (remote.Length > 0)
            return remote;

        return $"http://127.0.0.1:{_services.SettingsStore.Current.Network.HostPort}";
    }

    public void SetHoldPtt(bool pressed) => _voice.SetUiPttHeld(pressed);

    partial void OnSelectedQuickRoomChanged(VoiceRoomSummaryDto? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(value.RoomId))
            RoomName = value.RoomId;
    }

    partial void OnUsePushToTalkChanged(bool value) => PersistAndApplyAudioSettings();
    partial void OnSelectedPttBindingChanged(PttBindingChoice value) => PersistAndApplyAudioSettings();
    partial void OnEnableAecChanged(bool value) => PersistAndApplyAudioSettings();
    partial void OnEnableNsChanged(bool value) => PersistAndApplyAudioSettings();
    partial void OnEnableAgcChanged(bool value) => PersistAndApplyAudioSettings();
    partial void OnEnablePostAecDenoiserChanged(bool value) => PersistAndApplyAudioSettings();
    partial void OnSelectedNsLevelChanged(IntChoiceItem value) => PersistAndApplyAudioSettings();
    partial void OnSelectedBitrateChanged(IntChoiceItem value) => PersistAndApplyAudioSettings();
    partial void OnSelectedCaptureDeviceChanged(AudioDeviceOption? value)
    {
        if (value is null && CaptureDevices.Count > 0)
            return;
        PersistAndApplyAudioSettings();
    }

    partial void OnSelectedPlaybackDeviceChanged(AudioDeviceOption? value)
    {
        if (value is null && PlaybackDevices.Count > 0)
            return;
        PersistAndApplyAudioSettings();
    }
    partial void OnMinimizeToTrayOnCloseChanged(bool value) => PersistAndApplyAudioSettings();

    partial void OnVadThresholdDbChanged(double value)
    {
        VadThresholdText = $"{value:F0} dB";
        PersistAndApplyAudioSettings();
    }

    partial void OnMasterVolumePercentChanged(double value)
    {
        MasterVolumeText = $"{Math.Round(value):0}%";
        PersistAndApplyAudioSettings();
    }

    private void PersistAndApplyAudioSettings()
    {
        if (_suppressSettingWrites) return;
        VoiceSettings vs = _services.SettingsStore.Current.Voice;
        vs.UsePushToTalk = UsePushToTalk;
        vs.PttKeyCode = SelectedPttBinding?.KeyCode ?? "VcRightControl";
        vs.VadThresholdDb = VadThresholdDb;
        vs.MasterOutputVolume = Math.Clamp(MasterVolumePercent / 100.0, 0.0, 2.0);
        vs.EnableAec = EnableAec;
        vs.EnableNs = EnableNs;
        vs.EnableAgc = EnableAgc;
        vs.EnablePostAecDenoiser = EnablePostAecDenoiser;
        vs.NsLevel = SelectedNsLevel?.Value ?? 2;
        vs.BitrateKbps = SelectedBitrate?.Value ?? 128;
        vs.SelectedCaptureDeviceName = SelectedCaptureDevice?.Name ?? string.Empty;
        vs.SelectedPlaybackDeviceName = SelectedPlaybackDevice?.Name ?? string.Empty;
        vs.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        _services.SettingsStore.Save(_services.SettingsStore.Current);

        _voice.ApplyAudioSettingsFromStore();
        RefreshAudioEngineBadge();
    }

    private void RefreshAudioEngineBadge(string? deviceStatus = null, double txKbps = 0)
    {
        string codecLabel = VoiceDspPipeline.DescribeBitrateMode(SelectedBitrate?.Value ?? 128);
        string txPart = txKbps >= 1.0
            ? string.Create(CultureInfo.InvariantCulture, $" (实测发 {txKbps:F0} kbps)")
            : string.Empty;
        string apmPrefix = _voice.IsWebRtcApmActive && (EnableAec || EnableNs || EnableAgc)
            ? $"✅ WebRTC APM · {codecLabel}{txPart}"
            : $"🎵 原声直通 (无压缩/降噪) · {codecLabel}{txPart}";
        string devStatus = !string.IsNullOrWhiteSpace(deviceStatus) ? deviceStatus : _voice.AudioDeviceStatus;
        AudioEngineBadge = !string.IsNullOrWhiteSpace(devStatus)
            ? $"{apmPrefix} · {devStatus}"
            : apmPrefix;
    }

    [RelayCommand]
    private async Task ToggleJoinRoomAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (_voice.IsJoined)
            {
                await _voice.LeaveRoomAsync();
                IsJoined = false;
                JoinLeaveButtonText = "加入语音房间";
                return;
            }

            string targetHost = SignalingHostUrl.Trim();
            if (string.IsNullOrWhiteSpace(targetHost))
            {
                // Auto-start embedded host if supported and user left URL blank!
                if (_services.HostController.IsSupported)
                {
                    EmbeddedHostStatus st = _services.HostController.GetStatus();
                    if (!st.IsRunning)
                        st = await _services.HostController.StartAsync();
                    if (st.IsRunning && st.HttpPort > 0)
                    {
                        targetHost = $"http://127.0.0.1:{st.HttpPort}";
                        SignalingHostUrl = targetHost;
                    }
                }
            }
            else if (targetHost.Contains("127.0.0.1", StringComparison.Ordinal) && _services.HostController.IsSupported)
            {
                EmbeddedHostStatus st = _services.HostController.GetStatus();
                if (!st.IsRunning)
                {
                    st = await _services.HostController.StartAsync();
                    if (st.IsRunning && st.HttpPort > 0)
                    {
                        targetHost = $"http://127.0.0.1:{st.HttpPort}";
                        SignalingHostUrl = targetHost;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(targetHost))
            {
                StatusMessage = "请先填写局域网/WG 信令主机地址（如 http://10.240.0.2:7080）。";
                return;
            }

            VoiceSettings vs = _services.SettingsStore.Current.Voice;
            vs.RoomName = string.IsNullOrWhiteSpace(RoomName) ? "homealo-room" : RoomName.Trim();
            vs.DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? _services.SettingsStore.Current.DeviceName : DisplayName.Trim();
            vs.RoomPsk = RoomPsk;
            _services.SettingsStore.Save(_services.SettingsStore.Current);

            await _voice.JoinRoomAsync(targetHost, vs.RoomName, vs.DisplayName, vs.RoomPsk);
            IsJoined = _voice.IsJoined;
            JoinLeaveButtonText = IsJoined ? "退出语音房间" : "加入语音房间";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshRoomsAsync()
    {
        string url = string.IsNullOrWhiteSpace(SignalingHostUrl) ? ResolveDefaultSignalingUrl() : SignalingHostUrl.Trim();
        VoiceRoomsResponseDto? resp = await _voice.FetchRoomsAsync(url);
        ActiveRooms.Clear();
        if (resp?.Rooms is { Count: > 0 })
        {
            foreach (VoiceRoomSummaryDto r in resp.Rooms)
                ActiveRooms.Add(r);
        }
    }

    [RelayCommand]
    private void ApplyHiFiLosslessPreset()
    {
        _suppressSettingWrites = true;
        try
        {
            SelectedBitrate = FindIntChoice(BitrateChoices, VoiceDspPipeline.Lossless24BitrateKbps, VoiceDspPipeline.Lossless24BitrateKbps);
            EnableAec = false;
            EnableNs = false;
            EnableAgc = false;
            EnablePostAecDenoiser = false;
        }
        finally
        {
            _suppressSettingWrites = false;
        }
        PersistAndApplyAudioSettings();
        StatusMessage = "已切换为「24-bit 立体声 Hi-Res 无损原声」：48kHz 24-bit 立体声 PCM (2304 kbps) + 关闭语音压缩/降噪（建议佩戴耳机）";
    }

    [RelayCommand]
    private void ToggleMicMute()
    {
        _voice.SetMicMuted(!IsMicMuted);
    }

    [RelayCommand]
    private void ToggleDeafen()
    {
        _voice.SetDeafened(!IsDeafened);
    }

    [RelayCommand]
    private void RefreshAudioDevices()
    {
        (List<AudioDeviceOption> caps, List<AudioDeviceOption> plays) = _voice.EnumerateAudioDevices();
        _suppressSettingWrites = true;
        try
        {
            CaptureDevices.Clear();
            foreach (AudioDeviceOption c in caps) CaptureDevices.Add(c);
            PlaybackDevices.Clear();
            foreach (AudioDeviceOption p in plays) PlaybackDevices.Add(p);

            VoiceSettings vs = _services.SettingsStore.Current.Voice;
            SelectedCaptureDevice = PickDevice(CaptureDevices, vs.SelectedCaptureDeviceName);
            SelectedPlaybackDevice = PickDevice(PlaybackDevices, vs.SelectedPlaybackDeviceName);
        }
        finally
        {
            _suppressSettingWrites = false;
        }
    }

    [RelayCommand]
    private async Task RefreshRouteHealthAsync()
    {
        NetworkDiagnosticsSnapshot snap = await _services.NetworkCoordinator.InspectAsync(_services.SettingsStore.Current.Network);
        if (snap.AnyHijackedByProxyTun)
        {
            RouteHealthBadge = "⚠️ WG 好友流量误走 sing-box（点击一键修复）";
            RouteHealthBackground = "#991B1B";
        }
        else if (snap.HasProxyTunActive)
        {
            RouteHealthBadge = "✅ sing-box 共存 · WG 旁路正常";
            RouteHealthBackground = "#14532D";
        }
        else
        {
            RouteHealthBadge = "✅ 多网卡直连就绪";
            RouteHealthBackground = "#14532D";
        }
    }

    [RelayCommand]
    private void OpenNetworkPage() => _onNavigateToNetwork?.Invoke();

    private void OnVoiceSnapshotChanged(VoiceSessionSnapshot snap) =>
        Dispatcher.UIThread.Post(() => ApplySnapshot(snap));

    private void OnVoiceNotification(string msg) =>
        Dispatcher.UIThread.Post(() => StatusMessage = msg);

    private void OnPttStatusChanged(string hint) =>
        Dispatcher.UIThread.Post(() => PttStatusHint = hint);

    private void ApplySnapshot(VoiceSessionSnapshot snap)
    {
        IsJoined = _voice.IsJoined;
        JoinLeaveButtonText = IsJoined ? "退出语音房间" : "加入语音房间";
        IsMicMuted = snap.IsMicMuted;
        IsDeafened = snap.IsDeafened;
        MicMuteButtonText = snap.IsMicMuted ? "🔇 已静音麦克风" : "🎤 麦克风开启";
        DeafenButtonText = snap.IsDeafened ? "🔇 已关闭耳机" : "🔊 耳机开启";
        StatusMessage = snap.IsConnected
            ? string.Create(CultureInfo.InvariantCulture,
                $"{snap.StatusText} · 实测发 {snap.TxBitrateKbps:F0} kbps ({snap.TxCodecLabel}) / 收 {snap.TotalRxBitrateKbps:F0} kbps (UDP {snap.TxAudioPackets}/{snap.RxAudioPackets})")
            : snap.StatusText;

        RefreshAudioEngineBadge(snap.AudioDeviceStatus, snap.TxBitrateKbps);

        if (snap.IsConnected)
        {
            ConnectionBadgeText = snap.IsEncryptedLan ? $"通话中 · {snap.RoomId} (加密)" : $"通话中 · {snap.RoomId}";
            ConnectionBadgeBackground = "#15803D";
        }
        else if (snap.IsConnecting)
        {
            ConnectionBadgeText = "连接中...";
            ConnectionBadgeBackground = "#B45309";
        }
        else
        {
            ConnectionBadgeText = "未连接";
            ConnectionBadgeBackground = "#334155";
        }

        bool anyHijacked = false;
        var incomingById = new Dictionary<uint, VoicePeerRuntimeSnapshot>(snap.Peers.Count);
        foreach (VoicePeerRuntimeSnapshot p in snap.Peers)
        {
            incomingById[p.PeerId] = p;
            if (p.RouteHijackedByProxyTun)
                anyHijacked = true;
        }
        AnyPeerHijacked = anyHijacked;

        // Remove departed peers
        for (int i = Peers.Count - 1; i >= 0; i--)
        {
            if (!incomingById.ContainsKey(Peers[i].PeerId))
                Peers.RemoveAt(i);
        }

        // Update existing or add new peers
        foreach (VoicePeerRuntimeSnapshot p in snap.Peers)
        {
            VoicePeerCardViewModel? existing = null;
            foreach (VoicePeerCardViewModel vm in Peers)
            {
                if (vm.PeerId == p.PeerId)
                {
                    existing = vm;
                    break;
                }
            }

            if (existing is not null)
                existing.UpdateFrom(p);
            else
                Peers.Add(new VoicePeerCardViewModel(p, _voice.SetPeerVolume, _voice.SetPeerMuted));
        }

        HasPeers = Peers.Count > 0;
    }

    private static AudioDeviceOption? PickDevice(ObservableCollection<AudioDeviceOption> list, string preferred)
    {
        if (list.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            foreach (AudioDeviceOption d in list)
            {
                if (string.Equals(d.Name, preferred, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }
        foreach (AudioDeviceOption d in list)
        {
            if (d.IsDefault) return d;
        }
        return list[0];
    }

    private static PttBindingChoice FindPttBinding(string keyCode)
    {
        foreach (PttBindingChoice b in PttBindings)
        {
            if (string.Equals(b.KeyCode, keyCode, StringComparison.OrdinalIgnoreCase))
                return b;
        }
        return PttBindings[0];
    }

    private static IntChoiceItem FindIntChoice(IntChoiceItem[] items, int value, int fallback)
    {
        foreach (IntChoiceItem i in items)
        {
            if (i.Value == value) return i;
        }
        foreach (IntChoiceItem i in items)
        {
            if (i.Value == fallback) return i;
        }
        return items[0];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _voice.SnapshotChanged -= OnVoiceSnapshotChanged;
        _voice.NotificationRaised -= OnVoiceNotification;
        _services.GlobalPttService.StatusChanged -= OnPttStatusChanged;
    }
}
