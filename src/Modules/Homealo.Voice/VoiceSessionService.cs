using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Concentus;
using Homealo.Core;
using Homealo.Networking;

namespace Homealo.Voice;

/// <summary>
/// Full C# P2P + automatic Host-Relay voice room session engine.
/// Combines MultiInterfaceUdpHost (excluding sing-box ProxyTun), 16B UDP/ChaCha20Poly1305 framing,
/// per-peer adaptive JitterBuffer + Concentus Opus + independent 0..200% volume, WebRTC APM AEC/NS/AGC,
/// and 1.5s automatic failover from Direct P2P to Host UDP Relay.
/// </summary>
public sealed class VoiceSessionService : IAsyncDisposable
{
    public const int DirectFallbackTimeoutMs = 1500;
    private const int DirectProbeIntervalMs = 500;
    private const int MetricsHistoryCapacity = 60;

    private sealed class RemotePeerChannel
    {
        public uint PeerId { get; }
        public string Name { get; set; }
        public string ObservedIp { get; set; }
        public List<VoiceEndpointCandidateDto> Candidates { get; set; } = [];
        public bool RemoteMuted { get; set; }
        public bool RemoteSpeaking { get; set; }

        public bool LocalMuted { get; set; }
        public double LocalVolume { get; set; } = 1.0;

        public AdaptiveJitterBuffer JitterBuffer { get; } = new();
        public IOpusDecoder Decoder { get; } = VoiceDspPipeline.CreateStereoOpusDecoder();
        public float[] DecodeScratch { get; } = new float[VoiceDspPipeline.StereoFrameSamples];
        public byte[] PopScratch { get; } = new byte[6144];
        public byte[] LosslessAssembleBuf { get; } = new byte[2 + VoiceDspPipeline.LosslessPcm24StereoFrameBytes];
        public bool HasPendingLossless { get; set; }
        public ushort PendingLosslessSeq { get; set; }
        public ushort PendingLosslessTs16 { get; set; }
        public byte PendingLosslessFormat { get; set; }
        public byte PendingLosslessTotalParts { get; set; }
        public int PendingLosslessMask { get; set; }
        public long RxWindowBytes;
        public double RxBitrateKbps { get; set; }
        public string RxCodecLabel { get; set; } = string.Empty;

        public long JoinedAtMs { get; }
        public long LastDirectRxMs { get; set; }
        public long LastRelayedRxMs { get; set; }
        public IPEndPoint? DirectEndPoint { get; set; }
        public BoundUdpEndpoint? DirectLocalBind { get; set; }
        public VoiceTransportPath TransportPath { get; set; } = VoiceTransportPath.Probing;
        public double RttMs { get; set; }
        public float AudioLevelRms { get; set; }
        public long LastAudioHeardMs { get; set; }

        public RemotePeerChannel(uint peerId, string name, string observedIp, long nowMs, double initialVolume)
        {
            PeerId = peerId;
            Name = name;
            ObservedIp = observedIp;
            JoinedAtMs = nowMs;
            LocalVolume = Math.Clamp(initialVolume, 0.0, 2.0);
        }
    }

    private readonly SettingsStore _settingsStore;
    private readonly NetworkCoordinator _networkCoordinator;
    private readonly IVoiceAudioDevice _audioDevice;
    private readonly IGlobalPttService _pttService;
    private readonly IVoiceForegroundService _foregroundService;
    private readonly VoiceSignalingClient _signaling = new();
    private readonly VoiceDspPipeline _dsp;

    private readonly ConcurrentDictionary<uint, RemotePeerChannel> _peers = new();
    private readonly Lock _metricsLock = new();
    private readonly VoiceMetricsPoint[] _metricsHistory = new VoiceMetricsPoint[MetricsHistoryCapacity];
    private int _metricsStart;
    private int _metricsCount;
    private long _metricsGeneration;

    private readonly Lock _audioTxLock = new();
    private readonly Lock _udpRxLock = new();
    private readonly float[] _captureInputStereoScratch = new float[VoiceDspPipeline.StereoFrameSamples];
    private readonly float[] _captureProcessedStereoBuf = new float[VoiceDspPipeline.StereoFrameSamples];
    private readonly float[] _playbackStereoScratch = new float[VoiceDspPipeline.StereoFrameSamples];
    private readonly byte[] _encodePayloadBuf = new byte[6144];
    private readonly byte[] _losslessFragScratch = new byte[VoiceDspPipeline.LosslessFragmentPayloadBytes];
    private readonly byte[] _udpTxBuf = new byte[2200];
    private readonly byte[] _udpRxPayloadBuf = new byte[2200];

    private MultiInterfaceUdpHost? _udpHost;
    private List<NetworkAdapterInfo> _activeAdapters = [];
    private NetworkDiagnosticsSnapshot? _latestNetDiag;
    private CancellationTokenSource? _sessionCts;
    private Task? _probeLoopTask;

    private string _roomId = string.Empty;
    private string _displayName = string.Empty;
    private uint _selfPeerId;
    private int _localUdpPort;
    private IPEndPoint? _hostRelayEndPoint;
    private byte[]? _roomKey;
    private ushort _txSeq;
    private uint _nonceCounter;
    private long _txAudioPackets;
    private long _rxAudioPackets;
    private long _txWindowBytes;
    private long _lastBitrateSampleMs;
    private double _txBitrateKbps;
    private long _lastRelayRegisterMs;
    private string _activeCaptureDeviceName = string.Empty;
    private string _activePlaybackDeviceName = string.Empty;
    private string? _lastUdpError;

    private bool _isJoined;
    private bool _isConnecting;
    private bool _isMicMuted;
    private bool _isDeafened;
    private bool _isTransmitting;
    private float _micLevelRms;
    private double _micLevelDb = -90.0;
    private string _statusText = "未加入语音房间";
    private bool _disposed;

    public bool ForceRelayForTesting { get; set; }
    public bool IsJoined => _isJoined;
    public bool IsWebRtcApmActive => _dsp.IsWebRtcApmActive;
    public long MetricsGeneration => Interlocked.Read(ref _metricsGeneration);
    public string AudioDeviceStatus => _audioDevice.StatusMessage;

    public event Action<VoiceSessionSnapshot>? SnapshotChanged;
    public event Action<string>? NotificationRaised;

    public VoiceSessionService(
        SettingsStore settingsStore,
        NetworkCoordinator networkCoordinator,
        IVoiceAudioDevice? audioDevice = null,
        IGlobalPttService? pttService = null,
        IVoiceForegroundService? foregroundService = null)
    {
        _settingsStore = settingsStore;
        _networkCoordinator = networkCoordinator;
        _audioDevice = audioDevice ?? new SoundFlowVoiceAudioDevice();
        _pttService = pttService ?? new NullGlobalPttService();
        _foregroundService = foregroundService ?? new NullVoiceForegroundService();
        _dsp = new VoiceDspPipeline(BuildDspOptions(settingsStore.Current.Voice));

        _signaling.WelcomeReceived += OnSignalingWelcome;
        _signaling.PeersReceived += OnSignalingPeers;
        _signaling.ErrorReceived += OnSignalingError;
        _signaling.ConnectionChanged += OnSignalingConnectionChanged;
        _pttService.PttStateChanged += OnGlobalPttChanged;
        _networkCoordinator.NetworkChanged += OnSystemNetworkChanged;
    }

    public (List<AudioDeviceOption> CaptureDevices, List<AudioDeviceOption> PlaybackDevices) EnumerateAudioDevices() =>
        _audioDevice.EnumerateDevices();

    public Task<VoiceRoomsResponseDto?> FetchRoomsAsync(string hostUrl, CancellationToken ct = default) =>
        _signaling.FetchRoomsAsync(hostUrl, ct);

    public void ApplyAudioSettingsFromStore()
    {
        VoiceSettings vs = _settingsStore.Current.Voice;
        _dsp.UpdateOptions(BuildDspOptions(vs));
        _pttService.SetBinding(vs.PttKeyCode);
        _pttService.SetEnabled(_isJoined && vs.UsePushToTalk);

        if (_isJoined &&
            (!string.Equals(_activeCaptureDeviceName, vs.SelectedCaptureDeviceName, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(_activePlaybackDeviceName, vs.SelectedPlaybackDeviceName, StringComparison.OrdinalIgnoreCase)))
        {
            StartAudioWithCurrentSettings();
            NotifySnapshotChanged();
        }
    }

    private void StartAudioWithCurrentSettings()
    {
        VoiceSettings vs = _settingsStore.Current.Voice;
        _activeCaptureDeviceName = vs.SelectedCaptureDeviceName;
        _activePlaybackDeviceName = vs.SelectedPlaybackDeviceName;
        _audioDevice.StartAudio(
            _activeCaptureDeviceName,
            _activePlaybackDeviceName,
            OnLocalCaptureFrame960,
            OnPullPlaybackMix960);
    }

    public void SetMicMuted(bool muted)
    {
        _isMicMuted = muted;
        if (_isJoined)
            _signaling.SendPeerState(_isMicMuted, false);
        NotifySnapshotChanged();
    }

    public void SetDeafened(bool deafened)
    {
        _isDeafened = deafened;
        if (deafened)
            _isMicMuted = true;
        if (_isJoined)
            _signaling.SendPeerState(_isMicMuted, false);
        NotifySnapshotChanged();
    }

    public void SetUiPttHeld(bool held) => _dsp.IsPttHeld = held;

    public void SetPeerVolume(uint peerId, double volume)
    {
        double clamped = Math.Clamp(volume, 0.0, 2.0);
        if (_peers.TryGetValue(peerId, out RemotePeerChannel? peer))
        {
            peer.LocalVolume = clamped;
            _settingsStore.Current.Voice.PeerVolumes[peer.Name] = clamped;
            _settingsStore.Save(_settingsStore.Current);
            NotifySnapshotChanged();
        }
    }

    public void SetPeerMuted(uint peerId, bool muted)
    {
        if (_peers.TryGetValue(peerId, out RemotePeerChannel? peer))
        {
            peer.LocalMuted = muted;
            NotifySnapshotChanged();
        }
    }

    public async Task JoinRoomAsync(string hostUrl, string roomId, string displayName, string? roomPsk = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await LeaveRoomAsync();

        _isConnecting = true;
        _roomId = string.IsNullOrWhiteSpace(roomId) ? "homealo-room" : roomId.Trim();
        _displayName = string.IsNullOrWhiteSpace(displayName) ? Environment.MachineName : displayName.Trim();
        _roomKey = VoicePacketCodec.DeriveRoomKey(_roomId, roomPsk);
        _statusText = $"正在加入房间 \"{_roomId}\"...";
        NotifySnapshotChanged();

        try
        {
            _latestNetDiag = await _networkCoordinator.InspectAsync(_settingsStore.Current.Network, ct);
            _activeAdapters = NetworkAdapterClassifier.ResolveBindTargets(_latestNetDiag.Adapters, _settingsStore.Current.Network, includeLoopback: true);

            // On Android (where SELinux restricts getifaddrs and OS VpnService manages routing) or when no non-loopback
            // adapter is discovered without explicit loopback-only pinning, bind wildcard 0.0.0.0:0 so UDP can reach LAN/WG.
            bool explicitLoopbackOnly = _settingsStore.Current.Network.SelectedBindIps.Count > 0
                && _settingsStore.Current.Network.SelectedBindIps.All(static ip => IPAddress.TryParse(ip, out IPAddress? parsed) && IPAddress.IsLoopback(parsed));
            bool hasNonLoopback = _activeAdapters.Any(static a => !IPAddress.IsLoopback(a.IPv4Address));

            List<NetworkAdapterInfo> udpBindAdapters;
            if (OperatingSystem.IsAndroid() || (!hasNonLoopback && !explicitLoopbackOnly))
            {
                udpBindAdapters =
                [
                    new NetworkAdapterInfo(
                        "any", "Any", "Wildcard IPv4 UDP", NetworkAdapterKind.Other,
                        false, true, false, 0, IPAddress.Any, IPAddress.Any, null, null,
                        System.Net.NetworkInformation.NetworkInterfaceType.Unknown)
                ];
            }
            else if (_activeAdapters.Count == 0)
            {
                udpBindAdapters =
                [
                    new NetworkAdapterInfo(
                        "loopback", "Loopback", "Fallback Loopback", NetworkAdapterKind.Loopback,
                        false, true, false, 1, IPAddress.Loopback, IPAddress.Parse("255.0.0.0"), null, null,
                        System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                ];
            }
            else
            {
                udpBindAdapters = _activeAdapters;
            }

            // Bind ephemeral UDP port per selected adapter (never ProxyTun!)
            var udpHost = new MultiInterfaceUdpHost();
            udpHost.Start(udpBindAdapters, [0], HandleUdpDatagram, cancellationToken: ct);
            _udpHost = udpHost;
            _localUdpPort = udpHost.ActiveEndpoints.Count > 0 ? udpHost.ActiveEndpoints[0].Port : 0;
            Interlocked.Exchange(ref _txAudioPackets, 0);
            Interlocked.Exchange(ref _rxAudioPackets, 0);
            Interlocked.Exchange(ref _txWindowBytes, 0);
            _txBitrateKbps = 0;
            _lastBitrateSampleMs = Environment.TickCount64;
            Interlocked.Exchange(ref _lastRelayRegisterMs, 0);
            _lastUdpError = null;

            List<VoiceEndpointCandidateDto> candidates = BuildCandidateList(udpHost.ActiveEndpoints, _activeAdapters);

            // Resolve host IP for fallback UDP Relay
            (_, Uri httpUri) = VoiceSignalingClient.NormalizeEndpoints(hostUrl, _roomId, _displayName);
            IPAddress? hostIp = await ResolveHostIpAsync(httpUri.Host, ct);
            _hostRelayEndPoint = hostIp is not null ? new IPEndPoint(hostIp, _settingsStore.Current.Network.VoiceUdpPort) : null;

            ApplyAudioSettingsFromStore();
            StartAudioWithCurrentSettings();

            _sessionCts = new CancellationTokenSource();
            _probeLoopTask = Task.Run(() => RunProbeAndMetricsLoopAsync(_sessionCts.Token), CancellationToken.None);

            await _signaling.ConnectAsync(hostUrl, _roomId, _displayName, candidates);
            _isJoined = true;
            _pttService.SetEnabled(_settingsStore.Current.Voice.UsePushToTalk);
            _foregroundService.StartCallService(_roomId);
            NotifySnapshotChanged();
        }
        catch (Exception ex)
        {
            _isConnecting = false;
            _statusText = $"加入房间失败: {ex.Message}";
            NotificationRaised?.Invoke(_statusText);
            await LeaveRoomAsync();
        }
    }

    public async Task LeaveRoomAsync()
    {
        _isJoined = false;
        _isConnecting = false;
        _isTransmitting = false;
        _selfPeerId = 0;
        _pttService.SetEnabled(false);
        _foregroundService.StopCallService();

        CancellationTokenSource? cts = _sessionCts;
        _sessionCts = null;
        Task? probeTask = _probeLoopTask;
        _probeLoopTask = null;

        if (cts is not null)
        {
            try { await cts.CancelAsync(); } catch { }
            if (probeTask is not null)
            {
                try { await probeTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
            cts.Dispose();
        }

        await _signaling.DisconnectAsync();
        _audioDevice.StopAudio();

        if (_udpHost is not null)
        {
            await _udpHost.DisposeAsync();
            _udpHost = null;
        }

        _peers.Clear();
        _localUdpPort = 0;
        _hostRelayEndPoint = null;
        _statusText = "已退出语音房间";
        NotifySnapshotChanged();
    }

    public int CopyMetricsHistory(Span<VoiceMetricsPoint> destination)
    {
        lock (_metricsLock)
        {
            int count = Math.Min(_metricsCount, destination.Length);
            if (count == 0) return 0;
            int skip = _metricsCount - count;
            int srcStart = (_metricsStart + skip) % MetricsHistoryCapacity;
            int first = Math.Min(count, MetricsHistoryCapacity - srcStart);
            _metricsHistory.AsSpan(srcStart, first).CopyTo(destination);
            if (first < count)
                _metricsHistory.AsSpan(0, count - first).CopyTo(destination.Slice(first));
            return count;
        }
    }

    public VoiceSessionSnapshot GetSnapshot()
    {
        long nowMs = Environment.TickCount64;
        var peerList = new List<VoicePeerRuntimeSnapshot>(_peers.Count);
        double rttSum = 0;
        int rttCount = 0;
        double jitterSum = 0;
        double lossSum = 0;
        double totalRxBitrateKbps = 0;

        foreach (RemotePeerChannel peer in _peers.Values)
        {
            bool heardRecently = (nowMs - peer.LastAudioHeardMs) < 350;
            (string routeLabel, bool hijacked) = InspectPeerRouteHealth(peer.ObservedIp);
            if (peer.RttMs > 0)
            {
                rttSum += peer.RttMs;
                rttCount++;
            }
            jitterSum += peer.JitterBuffer.JitterMs;
            lossSum += peer.JitterBuffer.LossPercent2s;
            totalRxBitrateKbps += peer.RxBitrateKbps;

            peerList.Add(new VoicePeerRuntimeSnapshot(
                PeerId: peer.PeerId,
                Name: peer.Name,
                ObservedIp: peer.ObservedIp,
                ActiveEndpoint: peer.TransportPath == VoiceTransportPath.HostRelay
                    ? (_hostRelayEndPoint is not null ? $"Relay {_hostRelayEndPoint}" : "Relay")
                    : peer.DirectEndPoint?.ToString() ?? peer.ObservedIp,
                TransportPath: peer.TransportPath,
                RttMs: Math.Round(peer.RttMs, 1),
                JitterMs: Math.Round(peer.JitterBuffer.JitterMs, 1),
                LossPercent2s: Math.Round(peer.JitterBuffer.LossPercent2s, 1),
                TargetJitterBufferMs: peer.JitterBuffer.TargetDepthMs,
                RemoteMuted: peer.RemoteMuted,
                IsSpeaking: peer.RemoteSpeaking || heardRecently,
                LocalMuted: peer.LocalMuted,
                LocalVolume: peer.LocalVolume,
                AudioLevelRms: heardRecently ? peer.AudioLevelRms : 0f,
                RouteStatusLabel: routeLabel,
                RouteHijackedByProxyTun: hijacked,
                RxCodecLabel: peer.RxCodecLabel,
                RxBitrateKbps: Math.Round(peer.RxBitrateKbps, 1)));
        }

        peerList.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        int nPeers = Math.Max(1, peerList.Count);
        string statusText = _statusText;
        if (!string.IsNullOrWhiteSpace(_lastUdpError) && _isJoined)
            statusText = $"{_statusText} · UDP提示: {_lastUdpError}";

        return new VoiceSessionSnapshot(
            IsConnected: _isJoined && _signaling.IsConnected,
            IsConnecting: _isConnecting,
            RoomId: _roomId,
            DisplayName: _displayName,
            SelfPeerId: _selfPeerId,
            LocalUdpPort: _localUdpPort,
            HostRelayUdpPort: _hostRelayEndPoint?.Port ?? 0,
            IsEncryptedLan: _roomKey is not null,
            IsMicMuted: _isMicMuted,
            IsDeafened: _isDeafened,
            IsTransmitting: _isTransmitting,
            MicLevelRms: _micLevelRms,
            MicLevelDb: Math.Round(_micLevelDb, 1),
            AvgRttMs: rttCount > 0 ? Math.Round(rttSum / rttCount, 1) : 0,
            AvgJitterMs: peerList.Count > 0 ? Math.Round(jitterSum / nPeers, 1) : 0,
            AvgLossPercent2s: peerList.Count > 0 ? Math.Round(lossSum / nPeers, 1) : 0,
            StatusText: statusText,
            Peers: peerList,
            AudioDeviceStatus: _audioDevice.StatusMessage,
            TxAudioPackets: Interlocked.Read(ref _txAudioPackets),
            RxAudioPackets: Interlocked.Read(ref _rxAudioPackets),
            TxCodecLabel: _dsp.CurrentTxCodecLabel,
            TxBitrateKbps: Math.Round(_txBitrateKbps, 1),
            TotalRxBitrateKbps: Math.Round(totalRxBitrateKbps, 1));
    }

    private void OnLocalCaptureFrame960(ReadOnlySpan<float> rawMicFrame)
    {
        if (!_isJoined || _selfPeerId == 0 || _udpHost is null)
            return;

        try
        {
            bool encoded;
            int encodedLen;
            byte losslessFormat;
            float rms;
            double db;
            bool gateOpen;

            lock (_audioTxLock)
            {
                ReadOnlySpan<float> stereoIn;
                if (rawMicFrame.Length >= VoiceDspPipeline.StereoFrameSamples)
                {
                    stereoIn = rawMicFrame.Slice(0, VoiceDspPipeline.StereoFrameSamples);
                }
                else if (rawMicFrame.Length >= VoiceDspPipeline.FrameSamples)
                {
                    // Legacy mono source (e.g., mono unit-test device): upmix into interleaved stereo
                    for (int i = 0; i < VoiceDspPipeline.FrameSamples; i++)
                    {
                        float s = rawMicFrame[i];
                        _captureInputStereoScratch[i * 2] = s;
                        _captureInputStereoScratch[i * 2 + 1] = s;
                    }
                    stereoIn = _captureInputStereoScratch;
                }
                else
                {
                    return;
                }

                encoded = _dsp.ProcessAndEncodeStereoCapture(
                    stereoIn,
                    _captureProcessedStereoBuf,
                    _encodePayloadBuf,
                    _isMicMuted || _isDeafened,
                    out encodedLen,
                    out losslessFormat,
                    out rms,
                    out db,
                    out gateOpen);

                _micLevelRms = rms;
                _micLevelDb = db;
                bool wasTx = _isTransmitting;
                _isTransmitting = gateOpen;
                if (wasTx != gateOpen)
                    _signaling.SendPeerState(_isMicMuted, gateOpen);

                if (!encoded || encodedLen <= 2 || _peers.IsEmpty)
                    return;

                ushort seq = ++_txSeq;
                ushort ts16 = unchecked((ushort)Environment.TickCount64);
                uint nonceBase = Interlocked.Increment(ref _nonceCounter);
                ReadOnlySpan<byte> key = _roomKey is not null ? _roomKey : ReadOnlySpan<byte>.Empty;

                if (losslessFormat != 0)
                {
                    int chunkBytes = VoiceDspPipeline.LosslessChunkBytes;
                    int totalParts = encodedLen / chunkBytes;
                    if (totalParts is < 1 or > 15 || totalParts * chunkBytes != encodedLen)
                        return;

                    for (int part = 0; part < totalParts; part++)
                    {
                        _losslessFragScratch[0] = losslessFormat;
                        _losslessFragScratch[1] = (byte)((totalParts << 4) | (part & 0x0F));
                        _encodePayloadBuf.AsSpan(part * chunkBytes, chunkBytes)
                            .CopyTo(_losslessFragScratch.AsSpan(VoiceDspPipeline.LosslessFragmentHeaderBytes, chunkBytes));

                        foreach (RemotePeerChannel peer in _peers.Values)
                        {
                            bool useRelay = ForceRelayForTesting || peer.TransportPath == VoiceTransportPath.HostRelay || peer.DirectEndPoint is null;
                            VoicePacketOptions flags = VoicePacketOptions.LosslessPcm16 | (useRelay ? VoicePacketOptions.Relayed : VoicePacketOptions.None);
                            uint targetId = useRelay ? peer.PeerId : 0;

                            int packetLen = VoicePacketCodec.WritePacket(
                                _udpTxBuf,
                                VoicePacketType.Audio,
                                flags,
                                _selfPeerId,
                                targetId,
                                seq,
                                ts16,
                                _losslessFragScratch,
                                key,
                                nonceCounter: nonceBase ^ peer.PeerId ^ ((uint)part << 24));

                            byte[] wire = _udpTxBuf.AsSpan(0, packetLen).ToArray();
                            if (useRelay && _hostRelayEndPoint is not null)
                            {
                                SendViaBestAdapter(_hostRelayEndPoint, wire, preferredLocal: null);
                                Interlocked.Increment(ref _txAudioPackets);
                                Interlocked.Add(ref _txWindowBytes, packetLen);
                            }
                            else if (peer.DirectEndPoint is not null)
                            {
                                SendViaBestAdapter(peer.DirectEndPoint, wire, peer.DirectLocalBind);
                                Interlocked.Increment(ref _txAudioPackets);
                                Interlocked.Add(ref _txWindowBytes, packetLen);
                            }
                        }
                    }
                }
                else
                {
                    ReadOnlySpan<byte> opusSlice = _encodePayloadBuf.AsSpan(0, encodedLen);
                    foreach (RemotePeerChannel peer in _peers.Values)
                    {
                        bool useRelay = ForceRelayForTesting || peer.TransportPath == VoiceTransportPath.HostRelay || peer.DirectEndPoint is null;
                        VoicePacketOptions flags = VoicePacketOptions.HasFec | (useRelay ? VoicePacketOptions.Relayed : VoicePacketOptions.None);
                        uint targetId = useRelay ? peer.PeerId : 0;

                        int packetLen = VoicePacketCodec.WritePacket(
                            _udpTxBuf,
                            VoicePacketType.Audio,
                            flags,
                            _selfPeerId,
                            targetId,
                            seq,
                            ts16,
                            opusSlice,
                            key,
                            nonceCounter: nonceBase ^ peer.PeerId);

                        byte[] wire = _udpTxBuf.AsSpan(0, packetLen).ToArray();
                        if (useRelay && _hostRelayEndPoint is not null)
                        {
                            SendViaBestAdapter(_hostRelayEndPoint, wire, preferredLocal: null);
                            Interlocked.Increment(ref _txAudioPackets);
                            Interlocked.Add(ref _txWindowBytes, packetLen);
                        }
                        else if (peer.DirectEndPoint is not null)
                        {
                            SendViaBestAdapter(peer.DirectEndPoint, wire, peer.DirectLocalBind);
                            Interlocked.Increment(ref _txAudioPackets);
                            Interlocked.Add(ref _txWindowBytes, packetLen);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _lastUdpError = ex.Message;
        }
    }

    private void OnPullPlaybackMix960(Span<float> mixOut)
    {
        mixOut.Clear();
        bool callerWantsStereo = mixOut.Length >= VoiceDspPipeline.StereoFrameSamples;
        Span<float> stereoMix = callerWantsStereo
            ? mixOut.Slice(0, VoiceDspPipeline.StereoFrameSamples)
            : _playbackStereoScratch.AsSpan(0, VoiceDspPipeline.StereoFrameSamples);
        stereoMix.Clear();

        if (!_isJoined || _isDeafened)
        {
            try { _dsp.FeedStereoPlaybackReference(stereoMix); } catch { }
            return;
        }

        try
        {
            long nowMs = Environment.TickCount64;
            bool anyAudio = false;

            foreach (RemotePeerChannel peer in _peers.Values)
            {
                JitterPopStatus status = peer.JitterBuffer.PopNext(peer.PopScratch, out int len);
                if (status == JitterPopStatus.Empty)
                {
                    peer.AudioLevelRms *= 0.6f;
                    continue;
                }

                int decodedStereoFloats = SafeDecodePeerStereoFrame(peer.Decoder, status, peer.PopScratch, len, peer.DecodeScratch);
                if (decodedStereoFloats <= 0)
                    continue;

                float peerRms = VoiceDspPipeline.ComputeRms(peer.DecodeScratch.AsSpan(0, decodedStereoFloats));
                peer.AudioLevelRms = peerRms;
                if (peerRms > 0.008f)
                    peer.LastAudioHeardMs = nowMs;

                if (peer.LocalMuted || peer.LocalVolume <= 0.001)
                    continue;

                float gain = (float)peer.LocalVolume;
                int count = Math.Min(decodedStereoFloats, stereoMix.Length);
                for (int i = 0; i < count; i++)
                    stereoMix[i] += peer.DecodeScratch[i] * gain;
                anyAudio = true;
            }

            if (anyAudio)
            {
                float masterGain = (float)Math.Clamp(_settingsStore.Current.Voice.MasterOutputVolume, 0.0, 2.0);
                VoiceDspPipeline.ApplyMasterGainAndSoftLimit(stereoMix, masterGain);
            }

            if (!callerWantsStereo && mixOut.Length >= VoiceDspPipeline.FrameSamples)
            {
                for (int i = 0; i < VoiceDspPipeline.FrameSamples; i++)
                    mixOut[i] = 0.5f * (stereoMix[i * 2] + stereoMix[i * 2 + 1]);
            }

            // Feed exact rendered speaker stereo audio back into WebRTC APM for Acoustic Echo Cancellation!
            _dsp.FeedStereoPlaybackReference(stereoMix);
        }
        catch (Exception ex)
        {
            mixOut.Clear();
            _lastUdpError = ex.Message;
        }
    }

    internal static int SafeDecodePeerStereoFrame(
        IOpusDecoder stereoDecoder,
        JitterPopStatus status,
        ReadOnlySpan<byte> payloadBuf,
        int payloadLen,
        Span<float> stereoOut1920)
    {
        try
        {
            // 1. New lossless framed payload: [LosslessJitterMarker (0xFE), formatCode (0x11|0x12|0x22), PCM bytes...]
            if (payloadLen > 2 && payloadBuf.Length >= payloadLen && payloadBuf[0] == VoiceDspPipeline.LosslessJitterMarker)
            {
                if (status != JitterPopStatus.FrameReady)
                {
                    stereoOut1920.Clear();
                    return 0;
                }

                byte fmt = payloadBuf[1];
                if (fmt == VoiceDspPipeline.LosslessFormatPcm24Stereo && payloadLen == 2 + VoiceDspPipeline.LosslessPcm24StereoFrameBytes)
                    return VoiceDspPipeline.DecodePcm24(payloadBuf.Slice(2, VoiceDspPipeline.LosslessPcm24StereoFrameBytes), stereoOut1920);

                if (fmt == VoiceDspPipeline.LosslessFormatPcm16Stereo && payloadLen == 2 + VoiceDspPipeline.LosslessPcm16StereoFrameBytes)
                    return VoiceDspPipeline.DecodePcm16(payloadBuf.Slice(2, VoiceDspPipeline.LosslessPcm16StereoFrameBytes), stereoOut1920);

                if (fmt == VoiceDspPipeline.LosslessFormatPcm16Mono && payloadLen == 2 + VoiceDspPipeline.LosslessFrameBytes)
                {
                    Span<float> monoTmp = stackalloc float[VoiceDspPipeline.FrameSamples];
                    int n = VoiceDspPipeline.DecodePcm16(payloadBuf.Slice(2, VoiceDspPipeline.LosslessFrameBytes), monoTmp);
                    for (int i = 0; i < n; i++)
                    {
                        stereoOut1920[i * 2] = monoTmp[i];
                        stereoOut1920[i * 2 + 1] = monoTmp[i];
                    }
                    return n * 2;
                }

                // Legacy v0.1.4 16-bit mono format: [0xFE] + 1920B PCM16 (no format byte)
                if (payloadLen == 1 + VoiceDspPipeline.LosslessFrameBytes)
                {
                    Span<float> monoTmp = stackalloc float[VoiceDspPipeline.FrameSamples];
                    int n = VoiceDspPipeline.DecodePcm16(payloadBuf.Slice(1, VoiceDspPipeline.LosslessFrameBytes), monoTmp);
                    for (int i = 0; i < n; i++)
                    {
                        stereoOut1920[i * 2] = monoTmp[i];
                        stereoOut1920[i * 2 + 1] = monoTmp[i];
                    }
                    return n * 2;
                }

                stereoOut1920.Clear();
                return 0;
            }

            // 2. Opus path (Stereo OpusDecoder automatically outputs 960 stereo frames = 1920 interleaved floats for BOTH mono & stereo packets!)
            if (status is JitterPopStatus.FrameReady or JitterPopStatus.UseInbandFec && payloadLen <= 2)
                return stereoDecoder.Decode(ReadOnlySpan<byte>.Empty, stereoOut1920, VoiceDspPipeline.FrameSamples, decode_fec: false) * VoiceDspPipeline.StereoChannels;

            int frames = status switch
            {
                JitterPopStatus.FrameReady => stereoDecoder.Decode(payloadBuf.Slice(0, payloadLen), stereoOut1920, VoiceDspPipeline.FrameSamples, decode_fec: false),
                JitterPopStatus.UseInbandFec => stereoDecoder.Decode(payloadBuf.Slice(0, payloadLen), stereoOut1920, VoiceDspPipeline.FrameSamples, decode_fec: true),
                _ => stereoDecoder.Decode(ReadOnlySpan<byte>.Empty, stereoOut1920, VoiceDspPipeline.FrameSamples, decode_fec: false)
            };
            return frames > 0 ? frames * VoiceDspPipeline.StereoChannels : 0;
        }
        catch (OpusException)
        {
            try
            {
                int plcFrames = stereoDecoder.Decode(ReadOnlySpan<byte>.Empty, stereoOut1920, VoiceDspPipeline.FrameSamples, decode_fec: false);
                return plcFrames > 0 ? plcFrames * VoiceDspPipeline.StereoChannels : 0;
            }
            catch
            {
                stereoOut1920.Clear();
                return 0;
            }
        }
        catch
        {
            stereoOut1920.Clear();
            return 0;
        }
    }

    internal static int SafeDecodePeerFrame(
        IOpusDecoder decoder,
        JitterPopStatus status,
        ReadOnlySpan<byte> payloadBuf,
        int payloadLen,
        Span<float> decodeScratch)
    {
        try
        {
            if (payloadLen == 1 + VoiceDspPipeline.LosslessFrameBytes
                && payloadBuf.Length >= payloadLen
                && payloadBuf[0] == VoiceDspPipeline.LosslessJitterMarker)
            {
                if (status == JitterPopStatus.FrameReady)
                    return VoiceDspPipeline.DecodePcm16(payloadBuf.Slice(1, VoiceDspPipeline.LosslessFrameBytes), decodeScratch);

                decodeScratch.Clear();
                return 0;
            }

            if (status is JitterPopStatus.FrameReady or JitterPopStatus.UseInbandFec && payloadLen <= 2)
                return decoder.Decode(ReadOnlySpan<byte>.Empty, decodeScratch, VoiceDspPipeline.FrameSamples, decode_fec: false);

            return status switch
            {
                JitterPopStatus.FrameReady => decoder.Decode(payloadBuf.Slice(0, payloadLen), decodeScratch, VoiceDspPipeline.FrameSamples, decode_fec: false),
                JitterPopStatus.UseInbandFec => decoder.Decode(payloadBuf.Slice(0, payloadLen), decodeScratch, VoiceDspPipeline.FrameSamples, decode_fec: true),
                _ => decoder.Decode(ReadOnlySpan<byte>.Empty, decodeScratch, VoiceDspPipeline.FrameSamples, decode_fec: false)
            };
        }
        catch (OpusException)
        {
            try
            {
                return decoder.Decode(ReadOnlySpan<byte>.Empty, decodeScratch, VoiceDspPipeline.FrameSamples, decode_fec: false);
            }
            catch
            {
                decodeScratch.Clear();
                return 0;
            }
        }
        catch
        {
            decodeScratch.Clear();
            return 0;
        }
    }

    private void HandleUdpDatagram(UdpDatagramReceived dgram)
    {
        if (!_isJoined || _selfPeerId == 0)
            return;

        lock (_udpRxLock)
        {
            ReadOnlySpan<byte> key = _roomKey is not null ? _roomKey : ReadOnlySpan<byte>.Empty;
            if (!VoicePacketCodec.TryDecodePayload(dgram.Payload.Span, _udpRxPayloadBuf, key, out VoicePacketHeader header, out int payloadLen))
                return;

            long nowMs = Environment.TickCount64;
            bool isRelayed = (header.Options & VoicePacketOptions.Relayed) != 0;

            if (header.Type == VoicePacketType.Ping)
            {
                // Reply with Pong echoing the exact timestamp payload
                byte[] pong = new byte[VoicePacketCodec.HeaderSize + payloadLen];
                VoicePacketOptions pongFlags = isRelayed ? VoicePacketOptions.Relayed : VoicePacketOptions.None;
                VoicePacketCodec.WritePacket(
                    pong,
                    VoicePacketType.Pong,
                    pongFlags,
                    senderPeerId: _selfPeerId,
                    targetPeerId: isRelayed ? header.SenderPeerId : 0,
                    sequence: header.Sequence,
                    timestampMs16: header.TimestampMs16,
                    payload: _udpRxPayloadBuf.AsSpan(0, payloadLen));
                if (_udpHost is { } h)
                    FireAndForget(h.SendFromAsync(dgram.LocalEndpoint.LocalAddress, dgram.LocalEndpoint.Port, dgram.RemoteEndPoint, pong));

                if (!isRelayed && !ForceRelayForTesting && _peers.TryGetValue(header.SenderPeerId, out RemotePeerChannel? pingPeer))
                {
                    pingPeer.DirectEndPoint = dgram.RemoteEndPoint;
                    pingPeer.DirectLocalBind = dgram.LocalEndpoint;
                    pingPeer.LastDirectRxMs = nowMs;
                    pingPeer.TransportPath = VoiceTransportPath.DirectP2P;
                }
                return;
            }

            if (header.Type == VoicePacketType.Pong)
            {
                if (payloadLen >= 8 && _peers.TryGetValue(header.SenderPeerId, out RemotePeerChannel? pongPeer))
                {
                    long sentTs = BinaryPrimitives.ReadInt64BigEndian(_udpRxPayloadBuf.AsSpan(0, 8));
                    double rttMs = Math.Clamp((Stopwatch.GetTimestamp() - sentTs) * 1000.0 / Stopwatch.Frequency, 0.1, 2000.0);
                    pongPeer.RttMs = pongPeer.RttMs <= 0.1 ? rttMs : pongPeer.RttMs * 0.7 + rttMs * 0.3;

                    if (!isRelayed && !ForceRelayForTesting)
                    {
                        pongPeer.DirectEndPoint = dgram.RemoteEndPoint;
                        pongPeer.DirectLocalBind = dgram.LocalEndpoint;
                        pongPeer.LastDirectRxMs = nowMs;
                        pongPeer.TransportPath = VoiceTransportPath.DirectP2P;
                    }
                    else
                    {
                        pongPeer.LastRelayedRxMs = nowMs;
                    }
                }
                return;
            }

            if (header.Type == VoicePacketType.Audio && _peers.TryGetValue(header.SenderPeerId, out RemotePeerChannel? peer))
            {
                Interlocked.Increment(ref _rxAudioPackets);
                Interlocked.Add(ref peer.RxWindowBytes, dgram.Payload.Length);

                if (!isRelayed && !ForceRelayForTesting)
                {
                    peer.DirectEndPoint = dgram.RemoteEndPoint;
                    peer.DirectLocalBind = dgram.LocalEndpoint;
                    peer.LastDirectRxMs = nowMs;
                    peer.TransportPath = VoiceTransportPath.DirectP2P;
                }
                else
                {
                    peer.LastRelayedRxMs = nowMs;
                    if (peer.TransportPath == VoiceTransportPath.Probing)
                        peer.TransportPath = VoiceTransportPath.HostRelay;
                }

                if ((header.Options & VoicePacketOptions.LosslessPcm16) != 0)
                {
                    IngestLosslessFragment(peer, header.Sequence, header.TimestampMs16, _udpRxPayloadBuf.AsSpan(0, payloadLen), nowMs);
                }
                else
                {
                    if (payloadLen > 0)
                    {
                        // RFC 6716 Section 3.1: TOC byte bit 2 (0x04) is the Opus stereo flag
                        bool opusStereo = (_udpRxPayloadBuf[0] & 0x04) != 0;
                        peer.RxCodecLabel = opusStereo ? "Opus 立体声" : "Opus 单声道";
                    }
                    peer.JitterBuffer.Push(header.Sequence, header.TimestampMs16, _udpRxPayloadBuf.AsSpan(0, payloadLen), nowMs);
                }
            }
        }
    }

    private static void IngestLosslessFragment(RemotePeerChannel peer, ushort seq, ushort ts16, ReadOnlySpan<byte> payload, long nowMs)
    {
        byte formatCode;
        int partIndex;
        int totalParts;
        int pcmOffset;
        int chunkBytes = VoiceDspPipeline.LosslessChunkBytes;

        if (payload.Length == VoiceDspPipeline.LosslessFragmentPayloadBytes)
        {
            formatCode = payload[0];
            byte partMeta = payload[1];
            totalParts = (partMeta >> 4) & 0x0F;
            partIndex = partMeta & 0x0F;
            pcmOffset = VoiceDspPipeline.LosslessFragmentHeaderBytes;
        }
        else if (payload.Length == VoiceDspPipeline.LosslessHalfPayloadBytes && payload[0] <= 1)
        {
            // Legacy v0.1.4 16-bit mono 2-half compatibility
            formatCode = VoiceDspPipeline.LosslessFormatPcm16Mono;
            totalParts = 2;
            partIndex = payload[0];
            pcmOffset = 1;
        }
        else
        {
            return;
        }

        int expectedParts = formatCode switch
        {
            VoiceDspPipeline.LosslessFormatPcm24Stereo => 6,
            VoiceDspPipeline.LosslessFormatPcm16Stereo => 4,
            VoiceDspPipeline.LosslessFormatPcm16Mono => 2,
            _ => 0
        };
        if (expectedParts == 0 || totalParts != expectedParts || partIndex < 0 || partIndex >= totalParts)
            return;

        peer.RxCodecLabel = formatCode switch
        {
            VoiceDspPipeline.LosslessFormatPcm24Stereo => "24-bit 立体声无损",
            VoiceDspPipeline.LosslessFormatPcm16Stereo => "16-bit 立体声无损",
            _ => "16-bit 单声道无损"
        };

        int fullFramePayloadLen = 2 + expectedParts * chunkBytes;
        if (peer.HasPendingLossless && (peer.PendingLosslessSeq != seq || peer.PendingLosslessFormat != formatCode))
        {
            int prevLen = 2 + peer.PendingLosslessTotalParts * chunkBytes;
            if (prevLen <= peer.LosslessAssembleBuf.Length)
                peer.JitterBuffer.Push(peer.PendingLosslessSeq, peer.PendingLosslessTs16, peer.LosslessAssembleBuf.AsSpan(0, prevLen), nowMs);
            peer.HasPendingLossless = false;
            peer.PendingLosslessMask = 0;
        }

        if (!peer.HasPendingLossless)
        {
            peer.LosslessAssembleBuf[0] = VoiceDspPipeline.LosslessJitterMarker;
            peer.LosslessAssembleBuf[1] = formatCode;
            peer.LosslessAssembleBuf.AsSpan(2, expectedParts * chunkBytes).Clear();
            peer.PendingLosslessSeq = seq;
            peer.PendingLosslessTs16 = ts16;
            peer.PendingLosslessFormat = formatCode;
            peer.PendingLosslessTotalParts = (byte)expectedParts;
            peer.PendingLosslessMask = 0;
            peer.HasPendingLossless = true;
        }

        payload.Slice(pcmOffset, chunkBytes).CopyTo(peer.LosslessAssembleBuf.AsSpan(2 + partIndex * chunkBytes, chunkBytes));
        peer.PendingLosslessMask |= 1 << partIndex;

        int completeMask = (1 << expectedParts) - 1;
        if (peer.PendingLosslessMask == completeMask)
        {
            peer.JitterBuffer.Push(peer.PendingLosslessSeq, peer.PendingLosslessTs16, peer.LosslessAssembleBuf.AsSpan(0, fullFramePayloadLen), nowMs);
            peer.HasPendingLossless = false;
            peer.PendingLosslessMask = 0;
        }
    }

    private void SendRelayRegisterImmediate()
    {
        if (_selfPeerId == 0 || _udpHost is null || _hostRelayEndPoint is null)
            return;

        long nowMs = Environment.TickCount64;
        Interlocked.Exchange(ref _lastRelayRegisterMs, nowMs);
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, Stopwatch.GetTimestamp());
        byte[] reg = new byte[VoicePacketCodec.HeaderSize + 8];
        int regLen = VoicePacketCodec.WritePacket(
            reg,
            VoicePacketType.RelayRegister,
            VoicePacketOptions.Relayed,
            _selfPeerId,
            targetPeerId: 0,
            sequence: 0,
            timestampMs16: unchecked((ushort)nowMs),
            payload: payload);
        SendViaBestAdapter(_hostRelayEndPoint, reg.AsSpan(0, regLen).ToArray(), null);
    }

    private async Task RunProbeAndMetricsLoopAsync(CancellationToken ct)
    {
        byte[] pingPayload = new byte[8];
        byte[] packetBuf = new byte[VoicePacketCodec.HeaderSize + 8];
        int tick = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                tick++;
                long nowMs = Environment.TickCount64;
                long nowTs = Stopwatch.GetTimestamp();
                BinaryPrimitives.WriteInt64BigEndian(pingPayload, nowTs);

                if (_selfPeerId != 0 && _udpHost is not null)
                {
                    // 1. Register/heartbeat with Host UDP Relay immediately and every 1.5s
                    long lastReg = Interlocked.Read(ref _lastRelayRegisterMs);
                    if (_hostRelayEndPoint is not null && (lastReg == 0 || (nowMs - lastReg) >= 1500))
                    {
                        Interlocked.Exchange(ref _lastRelayRegisterMs, nowMs);
                        int regLen = VoicePacketCodec.WritePacket(
                            packetBuf,
                            VoicePacketType.RelayRegister,
                            VoicePacketOptions.Relayed,
                            _selfPeerId,
                            targetPeerId: 0,
                            sequence: (ushort)tick,
                            timestampMs16: unchecked((ushort)nowMs),
                            payload: pingPayload);
                        SendViaBestAdapter(_hostRelayEndPoint, packetBuf.AsSpan(0, regLen).ToArray(), null);
                    }

                    // 2. Direct P2P reachability probe & 1.5s automatic Host-Relay fallback per peer
                    foreach (RemotePeerChannel peer in _peers.Values)
                    {
                        bool directAlive = peer.LastDirectRxMs > 0 && (nowMs - peer.LastDirectRxMs) < 3500;
                        if (ForceRelayForTesting || (!directAlive && (nowMs - peer.JoinedAtMs) >= DirectFallbackTimeoutMs))
                        {
                            if (_hostRelayEndPoint is not null)
                                peer.TransportPath = VoiceTransportPath.HostRelay;
                        }

                        // Send direct Ping (every 500ms while probing/direct; every 3s while on relay to auto-recover P2P)
                        bool shouldProbeDirect = !ForceRelayForTesting && (peer.TransportPath != VoiceTransportPath.HostRelay || tick % 6 == 0);
                        if (shouldProbeDirect)
                        {
                            int pingLen = VoicePacketCodec.WritePacket(
                                packetBuf,
                                VoicePacketType.Ping,
                                VoicePacketOptions.None,
                                _selfPeerId,
                                targetPeerId: peer.PeerId,
                                sequence: (ushort)tick,
                                timestampMs16: unchecked((ushort)nowMs),
                                payload: pingPayload);
                            byte[] pingBytes = packetBuf.AsSpan(0, pingLen).ToArray();

                            if (peer.DirectEndPoint is not null)
                            {
                                SendViaBestAdapter(peer.DirectEndPoint, pingBytes, peer.DirectLocalBind);
                            }
                            else
                            {
                                bool peerIsLoopback = IPAddress.TryParse(peer.ObservedIp, out IPAddress? obsIp) && IPAddress.IsLoopback(obsIp);
                                foreach (VoiceEndpointCandidateDto cand in peer.Candidates)
                                {
                                    if (!IPAddress.TryParse(cand.Ip, out IPAddress? ip) || cand.Port is <= 0 or > 65535)
                                        continue;
                                    if (ip.Equals(IPAddress.Any))
                                        continue;
                                    if (IPAddress.IsLoopback(ip) && !peerIsLoopback)
                                        continue;
                                    SendViaBestAdapter(new IPEndPoint(ip, cand.Port), pingBytes, null);
                                }
                            }
                        }

                        // When on Host Relay, also probe RTT through the relay so user always sees live RTT
                        if (peer.TransportPath == VoiceTransportPath.HostRelay && _hostRelayEndPoint is not null)
                        {
                            int relayPingLen = VoicePacketCodec.WritePacket(
                                packetBuf,
                                VoicePacketType.Ping,
                                VoicePacketOptions.Relayed,
                                _selfPeerId,
                                targetPeerId: peer.PeerId,
                                sequence: (ushort)tick,
                                timestampMs16: unchecked((ushort)nowMs),
                                payload: pingPayload);
                            SendViaBestAdapter(_hostRelayEndPoint, packetBuf.AsSpan(0, relayPingLen).ToArray(), null);
                        }
                    }
                }

                // 3. Measure actual TX / RX UDP bitrates (kbps) over elapsed window
                long elapsedMs = Math.Max(100, nowMs - _lastBitrateSampleMs);
                _lastBitrateSampleMs = nowMs;
                long txBytes = Interlocked.Exchange(ref _txWindowBytes, 0);
                _txBitrateKbps = txBytes * 8.0 / elapsedMs;
                foreach (RemotePeerChannel peer in _peers.Values)
                {
                    long rxBytes = Interlocked.Exchange(ref peer.RxWindowBytes, 0);
                    peer.RxBitrateKbps = rxBytes * 8.0 / elapsedMs;
                }

                // 4. Push metrics history sample for Skia chart & notify UI
                VoiceSessionSnapshot snap = GetSnapshot();
                PushMetricsPoint(new VoiceMetricsPoint(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), snap.AvgRttMs, snap.AvgLossPercent2s, snap.AvgJitterMs, snap.MicLevelRms));
                SnapshotChanged?.Invoke(snap);

                await Task.Delay(DirectProbeIntervalMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PushMetricsPoint(VoiceMetricsPoint pt)
    {
        lock (_metricsLock)
        {
            if (_metricsCount < MetricsHistoryCapacity)
            {
                _metricsHistory[(_metricsStart + _metricsCount) % MetricsHistoryCapacity] = pt;
                _metricsCount++;
            }
            else
            {
                _metricsHistory[_metricsStart] = pt;
                _metricsStart = (_metricsStart + 1) % MetricsHistoryCapacity;
            }
        }
        Interlocked.Increment(ref _metricsGeneration);
    }

    private void SendViaBestAdapter(IPEndPoint remote, byte[] datagram, BoundUdpEndpoint? preferredLocal)
    {
        MultiInterfaceUdpHost? host = _udpHost;
        if (host is null || host.ActiveEndpoints.Count == 0)
            return;

        BoundUdpEndpoint? chosen = preferredLocal ?? ChooseLocalEndpointForRemote(host.ActiveEndpoints, _activeAdapters, remote.Address);
        if (chosen is null)
            return;

        FireAndForget(host.SendFromAsync(chosen.Value.LocalAddress, chosen.Value.Port, remote, datagram));
    }

    private void FireAndForget(ValueTask<bool> task)
    {
        if (task.IsCompletedSuccessfully)
            return;

        _ = ObserveSendAsync(task);
    }

    private async Task ObserveSendAsync(ValueTask<bool> task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
        {
            _lastUdpError = ex.Message;
        }
    }

    internal static BoundUdpEndpoint? ChooseLocalEndpointForRemote(
        IReadOnlyList<BoundUdpEndpoint> endpoints,
        IReadOnlyList<NetworkAdapterInfo> adapters,
        IPAddress targetIp)
    {
        if (endpoints.Count == 0)
            return null;

        if (IPAddress.IsLoopback(targetIp))
        {
            foreach (BoundUdpEndpoint ep in endpoints)
            {
                if (IPAddress.IsLoopback(ep.LocalAddress))
                    return ep;
            }
            foreach (BoundUdpEndpoint ep in endpoints)
            {
                if (ep.LocalAddress.Equals(IPAddress.Any))
                    return ep;
            }
            return endpoints[0];
        }

        // 1. Exact subnet match (e.g. WG 10.240.0.x -> WG adapter, LAN 192.168.x.x -> LAN adapter)
        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (IPAddress.IsLoopback(ep.LocalAddress) || ep.LocalAddress.Equals(IPAddress.Any))
                continue;
            foreach (NetworkAdapterInfo a in adapters)
            {
                if (a.IPv4Address.Equals(ep.LocalAddress) && a.SubnetMask is not null && SameSubnet(targetIp, a.IPv4Address, a.SubnetMask))
                    return ep;
            }
        }

        // 2. Prefer WireGuard adapter, then PhysicalLan, then wildcard 0.0.0.0; never send non-loopback traffic from 127.0.0.1!
        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (adapters.Any(a => a.IPv4Address.Equals(ep.LocalAddress) && a.Kind == NetworkAdapterKind.WireGuardTun))
                return ep;
        }
        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (adapters.Any(a => a.IPv4Address.Equals(ep.LocalAddress) && a.Kind == NetworkAdapterKind.PhysicalLan))
                return ep;
        }
        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (ep.LocalAddress.Equals(IPAddress.Any))
                return ep;
        }
        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (!IPAddress.IsLoopback(ep.LocalAddress))
                return ep;
        }
        return null;
    }

    private static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        uint ua = CidrRange.ToHostOrderUInt32(a);
        uint ub = CidrRange.ToHostOrderUInt32(b);
        uint um = CidrRange.ToHostOrderUInt32(mask);
        return (ua & um) == (ub & um);
    }

    private static List<VoiceEndpointCandidateDto> BuildCandidateList(
        IReadOnlyList<BoundUdpEndpoint> endpoints,
        IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        var list = new List<VoiceEndpointCandidateDto>(endpoints.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (BoundUdpEndpoint ep in endpoints)
        {
            if (ep.LocalAddress.Equals(IPAddress.Any))
            {
                bool addedReal = false;
                foreach (NetworkAdapterInfo a in adapters)
                {
                    if (!a.IsUp || a.Kind == NetworkAdapterKind.ProxyTun || IPAddress.IsLoopback(a.IPv4Address))
                        continue;
                    string ipStr = a.IPv4Address.ToString();
                    if (seen.Add($"{ipStr}:{ep.Port}"))
                    {
                        list.Add(new VoiceEndpointCandidateDto(ipStr, ep.Port, a.Kind.ToString()));
                        addedReal = true;
                    }
                }

                // Always carry the bound port via 0.0.0.0 if no real local IPv4 was enumerated so the Hub's ObservedIp pairs with it
                if (!addedReal && seen.Add($"0.0.0.0:{ep.Port}"))
                    list.Add(new VoiceEndpointCandidateDto("0.0.0.0", ep.Port, "Any"));
                continue;
            }

            NetworkAdapterInfo? info = adapters.FirstOrDefault(a => a.IPv4Address.Equals(ep.LocalAddress));
            string kind = info?.Kind.ToString() ?? "Unknown";
            string addr = ep.LocalAddress.ToString();
            if (seen.Add($"{addr}:{ep.Port}"))
                list.Add(new VoiceEndpointCandidateDto(addr, ep.Port, kind));
        }

        // Prioritize WireGuardTun > PhysicalLan > Loopback
        list.Sort(static (a, b) => Priority(a.AdapterKind).CompareTo(Priority(b.AdapterKind)));
        return list;

        static int Priority(string kind) => kind switch
        {
            nameof(NetworkAdapterKind.WireGuardTun) => 0,
            nameof(NetworkAdapterKind.PhysicalLan) => 1,
            nameof(NetworkAdapterKind.Loopback) => 2,
            _ => 3
        };
    }

    private (string Label, bool Hijacked) InspectPeerRouteHealth(string peerIp)
    {
        if (string.IsNullOrWhiteSpace(peerIp) || !IPAddress.TryParse(peerIp, out IPAddress? parsed))
            return ("未知", false);
        if (IPAddress.IsLoopback(parsed))
            return ("本机回环", false);

        NetworkDiagnosticsSnapshot? diag = _latestNetDiag;
        if (diag is null)
            return ("待诊断", false);

        foreach (RouteDiagnosisResult d in diag.Diagnoses)
        {
            if (string.Equals(d.TargetIp, peerIp, StringComparison.OrdinalIgnoreCase))
            {
                return d.Status switch
                {
                    RouteDiagnosisStatus.HijackedByProxyTun => ("⚠️ 误走 sing-box", true),
                    RouteDiagnosisStatus.Healthy => ("✅ WG/直连正常", false),
                    RouteDiagnosisStatus.WrongInterface => ("⚡ 网卡偏差", false),
                    _ => ("ℹ️ 路由未知", false)
                };
            }
        }

        // Direct on-demand check via GetBestRoute2 (no elevation needed!)
        BestRouteLookup probe = _networkCoordinator.RouteManager.QueryBestRoute(parsed, diag.Adapters);
        if (probe.Success)
        {
            NetworkAdapterInfo? hit = diag.Adapters.FirstOrDefault(a => a.InterfaceIndex == probe.InterfaceIndex);
            if (hit is { Kind: NetworkAdapterKind.ProxyTun })
                return ("⚠️ 误走 sing-box", true);
            if (hit is { Kind: NetworkAdapterKind.WireGuardTun })
                return ("✅ WireGuard 直连", false);
            if (hit is { Kind: NetworkAdapterKind.PhysicalLan })
                return ("✅ 物理局域网", false);
        }

        return ("🌐 已连接", false);
    }

    private void OnSignalingWelcome(VoiceWelcomeDto welcome)
    {
        _selfPeerId = welcome.SelfPeerId;
        _isConnecting = false;
        if (welcome.HostUdpRelayPort > 0 && _hostRelayEndPoint is not null)
            _hostRelayEndPoint = new IPEndPoint(_hostRelayEndPoint.Address, welcome.HostUdpRelayPort);

        _statusText = $"已在房间 \"{welcome.RoomId}\" ({welcome.Name}) · 本地 UDP :{_localUdpPort}" +
            (_roomKey is not null ? " · LAN ChaCha20 加密" : " · WG/明文低延迟");

        SyncPeers(welcome.Peers);
        SendRelayRegisterImmediate();
        NotifySnapshotChanged();
    }

    private void OnSignalingPeers(VoicePeersEventDto evt)
    {
        SyncPeers(evt.Peers);
        NotifySnapshotChanged();
    }

    private void OnSignalingError(string error)
    {
        _statusText = $"信令提示: {error}";
        NotificationRaised?.Invoke(error);
        NotifySnapshotChanged();
    }

    private void OnSignalingConnectionChanged(bool connected, string status)
    {
        _isConnecting = !connected && _isJoined;
        _statusText = status;
        NotifySnapshotChanged();
    }

    private void OnGlobalPttChanged(bool pressed) => _dsp.IsPttHeld = pressed;

    private void OnSystemNetworkChanged()
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            try
            {
                _latestNetDiag = await _networkCoordinator.InspectAsync(_settingsStore.Current.Network);
                NotifySnapshotChanged();
            }
            catch { }
        });
    }

    private void SyncPeers(List<VoicePeerDto> incomingPeers)
    {
        long nowMs = Environment.TickCount64;
        var seen = new HashSet<uint>();
        Dictionary<string, double> savedVolumes = _settingsStore.Current.Voice.PeerVolumes;

        foreach (VoicePeerDto dto in incomingPeers)
        {
            if (dto.PeerId == _selfPeerId)
                continue;
            seen.Add(dto.PeerId);

            double initVol = savedVolumes.TryGetValue(dto.Name, out double v) ? v : 1.0;
            RemotePeerChannel peer = _peers.GetOrAdd(dto.PeerId, id => new RemotePeerChannel(id, dto.Name, dto.ObservedIp, nowMs, initVol));
            peer.Name = dto.Name;
            peer.ObservedIp = dto.ObservedIp;
            peer.RemoteMuted = dto.IsMuted;
            peer.RemoteSpeaking = dto.IsSpeaking;
            // Pair signaling-observed IP with the peer's announced UDP port and drop placeholder 0.0.0.0 entries
            int fallbackPort = dto.UdpCandidates.Count > 0 ? dto.UdpCandidates[0].Port : 0;
            List<VoiceEndpointCandidateDto> cleaned = [];
            foreach (VoiceEndpointCandidateDto cand in dto.UdpCandidates)
            {
                if (!string.Equals(cand.Ip, "0.0.0.0", StringComparison.Ordinal))
                    cleaned.Add(cand);
            }
            if (fallbackPort is > 0 and <= 65535 && !string.IsNullOrWhiteSpace(dto.ObservedIp) &&
                !cleaned.Any(c => string.Equals(c.Ip, dto.ObservedIp, StringComparison.OrdinalIgnoreCase)))
            {
                cleaned.Add(new VoiceEndpointCandidateDto(dto.ObservedIp, fallbackPort, "Observed"));
            }
            peer.Candidates = cleaned;
        }

        foreach (uint existingId in _peers.Keys)
        {
            if (!seen.Contains(existingId))
                _peers.TryRemove(existingId, out _);
        }
    }

    private static async Task<IPAddress?> ResolveHostIpAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? ip))
            return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;

        try
        {
            IPAddress[] addrs = await Dns.GetHostAddressesAsync(host, ct);
            foreach (IPAddress a in addrs)
            {
                if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    return a;
            }
        }
        catch { }
        return null;
    }

    private static VoiceDspOptions BuildDspOptions(VoiceSettings vs) => new(
        EnableAec: vs.EnableAec,
        EnableNs: vs.EnableNs,
        EnableAgc: vs.EnableAgc,
        EnablePostAecDenoiser: vs.EnablePostAecDenoiser,
        NsLevel: vs.NsLevel,
        BitrateKbps: vs.BitrateKbps,
        UsePushToTalk: vs.UsePushToTalk,
        VadThresholdDb: vs.VadThresholdDb,
        VadHangoverMs: vs.VadHangoverMs);

    private void NotifySnapshotChanged() => SnapshotChanged?.Invoke(GetSnapshot());

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _signaling.WelcomeReceived -= OnSignalingWelcome;
        _signaling.PeersReceived -= OnSignalingPeers;
        _signaling.ErrorReceived -= OnSignalingError;
        _signaling.ConnectionChanged -= OnSignalingConnectionChanged;
        _pttService.PttStateChanged -= OnGlobalPttChanged;
        _networkCoordinator.NetworkChanged -= OnSystemNetworkChanged;

        await LeaveRoomAsync();
        await _signaling.DisposeAsync();
        _audioDevice.Dispose();
        _dsp.Dispose();
    }
}
