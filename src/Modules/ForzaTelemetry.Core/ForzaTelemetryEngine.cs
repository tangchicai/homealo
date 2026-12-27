using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Homealo.Networking;

namespace ForzaTelemetry.Core;

/// <summary>
/// Pure-domain Forza telemetry ingestion & multi-driver state engine (zero ASP.NET Core / UI dependencies).
/// Supports both explicit multi-NIC binding (excluding sing-box ProxyTun) and direct in-process UI consumption.
/// </summary>
public sealed class ForzaTelemetryEngine : IAsyncDisposable
{
    public const int MinWsTargetHz = 10;
    public const int MaxWsTargetHz = 240;

    private readonly TelemetryServerOptions _options;
    private readonly string _appRoot;
    private readonly string _recordingsDir;
    private readonly CarDatabase _carDb;
    private readonly DriverRegistry _driverRegistry;

    private readonly ConcurrentDictionary<string, DriverBucket> _drivers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UdpClient> _wildcardUdpClients = [];
    private readonly List<Task> _wildcardUdpLoops = [];
    private MultiInterfaceUdpHost? _multiNicUdpHost;
    private readonly Lock _stateLock = new();
    private readonly Lock _captureLock = new();
    private readonly Lock _demoLock = new();

    private CancellationTokenSource? _cts;
    private Timer? _housekeepingTimer;
    private CancellationTokenSource? _demoCts;
    private Task? _demoLoopTask;
    private TelemetrySimulator? _demoSimA;
    private TelemetrySimulator? _demoSimB;

    private UdpRecorder? _udpRecorder;
    private string _gameProfile;
    private int _wsTargetHz;
    private double _emitMinIntervalMs;
    private int _demoHz;
    private int[] _udpPortsActive = [];
    private long _udpPacketsTotal;
    private int _udpPacketsInWindow;
    private int _udpHz;
    private long _lastUdpAtMs;
    private int? _lastUdpPort;
    private string? _lastFormat;
    private string? _lastDetectedGame;
    private string? _lastSource;
    private bool _demoActive;
    private bool _demoDual;
    private bool _started;
    private bool _disposed;

    public Func<bool>? HasActiveConsumers { get; set; }
    public Func<int>? ResolveWebPort { get; set; }

    /// <summary>
    /// Unthrottled live telemetry stream firing for every valid in-order packet at the game's dynamic UDP rate.
    /// Consumed directly by in-process native Skia dashboards and transparent HUD without any 60Hz cap.
    /// </summary>
    public event Action<string, TelemetryPayloadDto, long>? LiveTelemetryReceived;

    /// <summary>
    /// WebSocket broadcast telemetry stream respecting <see cref="WsTargetHz"/> (0 = unlimited pass-through, or 10..240 Hz).
    /// </summary>
    public event Action<string, TelemetryPayloadDto, long>? TelemetryEmitted;
    public event Action<DriversListEventDto>? DriversListChanged;
    public event Action<ServerInfoDto>? ServerInfoChanged;
    public event Action<CarUpdatedEventDto>? CarUpdated;
    public event Action<bool, CaptureStatusDto>? CaptureStateChanged;

    public static int NormalizeWsTargetHz(int hz) => hz <= 0 ? 0 : Math.Clamp(hz, MinWsTargetHz, MaxWsTargetHz);
    public static int NormalizeDemoHz(int hz) => Math.Clamp(hz <= 0 ? 120 : hz, MinWsTargetHz, MaxWsTargetHz);

    public int[] ActiveUdpPorts => [.. _udpPortsActive];
    public long UdpPacketsTotal => Interlocked.Read(ref _udpPacketsTotal);
    public string? LastSource { get { lock (_stateLock) return _lastSource; } }
    public bool DemoActive { get { lock (_stateLock) return _demoActive; } }
    public bool DemoDual { get { lock (_stateLock) return _demoDual; } }
    public string GameProfile { get { lock (_stateLock) return _gameProfile; } }
    public int WsTargetHz { get { lock (_stateLock) return _wsTargetHz; } }
    public int DemoHz { get { lock (_stateLock) return _demoHz; } }
    public bool IsStarted { get { lock (_stateLock) return _started; } }
    public CarDatabase CarDb => _carDb;
    public DriverRegistry Drivers => _driverRegistry;
    public string RecordingsDir => _recordingsDir;

    public TelemetryPayloadDto? LatestPayload
    {
        get
        {
            string? primary = ResolvePrimaryDriverId(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (primary is not null && _drivers.TryGetValue(primary, out DriverBucket? bucket))
                return bucket.LatestPayload;
            foreach (DriverBucket b in _drivers.Values)
            {
                if (b.LatestPayload is not null)
                    return b.LatestPayload;
            }
            return null;
        }
    }

    public TelemetryPayloadDto? GetDriverLatestPayload(string driverId)
    {
        string normalized = DriverRegistry.NormalizeDriverId(driverId);
        return _drivers.TryGetValue(normalized, out DriverBucket? bucket) ? bucket.LatestPayload : null;
    }

    public ForzaTelemetryEngine(TelemetryServerOptions? options = null)
    {
        _options = options ?? new TelemetryServerOptions();
        _appRoot = CliOptions.ResolveAppRoot(_options.AppRoot);
        _recordingsDir = _options.RecordingsDir ?? Path.Combine(_appRoot, "recordings");
        _carDb = _options.CarDb ?? new CarDatabase(
            Path.Combine(_appRoot, "data", "cars.json"),
            Path.Combine(_appRoot, "data", "custom-cars.json"));
        _driverRegistry = _options.DriverRegistry ?? new DriverRegistry(
            Path.Combine(_appRoot, "data", "drivers.json"),
            _options.EnvDriverAliases);

        _gameProfile = ForzaParser.NormalizeGameProfile(_options.InitialProfile);
        _wsTargetHz = NormalizeWsTargetHz(_options.TargetHz);
        _emitMinIntervalMs = _wsTargetHz == 0 ? 0.0 : 1000.0 / _wsTargetHz;
        _demoHz = NormalizeDemoHz(_options.DemoHz);
    }

    private void Log(string msg) { if (!_options.Quiet) Console.WriteLine(msg); }
    private void Warn(string msg) { if (!_options.Quiet) Console.WriteLine(msg); }
    private void LogError(string msg) { if (!_options.Quiet) Console.Error.WriteLine(msg); }

    private bool CheckHasWsConsumers() =>
        TelemetryEmitted is not null || (HasActiveConsumers?.Invoke() ?? false);

    private bool CheckHasAnyConsumers() =>
        LiveTelemetryReceived is not null || CheckHasWsConsumers();

    private static double GetMonotonicMs() => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

    public int SetWsTargetHz(int targetHz)
    {
        int next = NormalizeWsTargetHz(targetHz);
        lock (_stateLock)
        {
            _wsTargetHz = next;
            _emitMinIntervalMs = next == 0 ? 0.0 : 1000.0 / next;
        }
        ServerInfoChanged?.Invoke(GetServerInfo());
        return next;
    }

    public int SetDemoHz(int demoHz)
    {
        int next = NormalizeDemoHz(demoHz);
        lock (_stateLock)
            _demoHz = next;
        return next;
    }

    public async Task<int[]> RebindUdpAsync(IReadOnlyList<NetworkAdapterInfo>? bindAdapters = null, int[]? udpPorts = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await StopUdpSocketsOnlyAsync();

        if (udpPorts is { Length: > 0 })
            _udpPortsActive = [];

        return StartUdpCore(bindAdapters, udpPorts, cancellationToken);
    }

    private async Task StopUdpSocketsOnlyAsync()
    {
        CancellationTokenSource? oldCts;
        MultiInterfaceUdpHost? oldMulti;
        List<UdpClient> oldWildcards;
        List<Task> oldLoops;

        lock (_stateLock)
        {
            if (!_started)
                return;
            _started = false;
            oldCts = _cts;
            _cts = null;
            oldMulti = _multiNicUdpHost;
            _multiNicUdpHost = null;
            oldWildcards = [.. _wildcardUdpClients];
            _wildcardUdpClients.Clear();
            oldLoops = [.. _wildcardUdpLoops];
            _wildcardUdpLoops.Clear();
            _udpPortsActive = [];
        }

        _housekeepingTimer?.Dispose();
        _housekeepingTimer = null;

        if (oldCts is not null)
        {
            await oldCts.CancelAsync();
            oldCts.Dispose();
        }

        if (oldMulti is not null)
            await oldMulti.DisposeAsync();

        foreach (UdpClient udp in oldWildcards)
        {
            try { udp.Dispose(); } catch { }
        }

        if (oldLoops.Count > 0)
        {
            try { await Task.WhenAll(oldLoops).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    public int[] StartUdp(IReadOnlyList<NetworkAdapterInfo>? bindAdapters = null, CancellationToken cancellationToken = default) =>
        StartUdpCore(bindAdapters, null, cancellationToken);

    private int[] StartUdpCore(IReadOnlyList<NetworkAdapterInfo>? bindAdapters, int[]? overridePorts, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_stateLock)
        {
            if (_started)
                return [.. _udpPortsActive];
            _started = true;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int[] requestedUdp = overridePorts is { Length: > 0 }
            ? overridePorts
            : _options.UdpPorts.Length > 0 ? _options.UdpPorts : [5555, 5300];
        IReadOnlyList<NetworkAdapterInfo>? explicitAdapters = bindAdapters ?? _options.UdpBindAdapters;

        var boundPortSet = new HashSet<int>();
        var boundPorts = new List<int>();

        if (explicitAdapters is { Count: > 0 })
        {
            _multiNicUdpHost = new MultiInterfaceUdpHost();
            _multiNicUdpHost.Start(
                explicitAdapters,
                requestedUdp,
                dgram =>
                {
                    string sourceIp = DriverRegistry.NormalizeIpAddress(dgram.RemoteEndPoint.Address);
                    HandleUdpDatagram(dgram.Payload.Span, sourceIp, dgram.RemoteEndPoint.Port, dgram.LocalEndpoint.Port);
                },
                onWarning: Warn,
                cancellationToken: _cts.Token);

            foreach (BoundUdpEndpoint ep in _multiNicUdpHost.ActiveEndpoints)
            {
                if (boundPortSet.Add(ep.Port))
                    boundPorts.Add(ep.Port);
                Log($"[udp] listening on {ep.LocalAddress}:{ep.Port} ({ep.InterfaceName})");
            }
        }
        else
        {
            foreach (int port in requestedUdp)
            {
                if (TryBindWildcardUdpPort(port, out int actualPort, out UdpClient? client))
                {
                    if (boundPortSet.Add(actualPort))
                        boundPorts.Add(actualPort);
                    _wildcardUdpClients.Add(client);
                    _wildcardUdpLoops.Add(RunWildcardUdpReceiveLoopAsync(client, actualPort, _cts.Token));
                }
            }
        }

        if (boundPorts.Count == 0)
            throw new InvalidOperationException("Failed to bind any Forza UDP port.");

        _udpPortsActive = [.. boundPorts];
        _housekeepingTimer = new Timer(HousekeepingTick, null, _options.DriverHousekeepingIntervalMs, _options.DriverHousekeepingIntervalMs);

        if (_options.Record is { Enabled: true } rec)
            StartCapture(rec.Path);

        if (_options.StartWithDemo)
            SetDemoMode(true, _options.StartWithDualDemo);

        return [.. _udpPortsActive];
    }

    private bool TryBindWildcardUdpPort(int port, out int actualPort, [NotNullWhen(true)] out UdpClient? client)
    {
        actualPort = 0;
        client = null;
        UdpClient? sock = null;
        try
        {
            sock = new UdpClient(AddressFamily.InterNetwork);
            sock.Client.ReceiveBufferSize = 1024 * 1024;
            sock.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            if (sock.Client.LocalEndPoint is not IPEndPoint localEp)
            {
                sock.Dispose();
                return false;
            }
            actualPort = localEp.Port;
            Log($"[udp] listening on 0.0.0.0:{actualPort}");
            client = sock;
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            Warn($"[udp] Port {port} is already in use — skipping.");
            sock?.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            LogError($"[udp error on port {port}] {ex.Message}");
            sock?.Dispose();
            return false;
        }
    }

    private async Task RunWildcardUdpReceiveLoopAsync(UdpClient udp, int listenPort, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult res = await udp.ReceiveAsync(ct);
                string sourceIp = DriverRegistry.NormalizeIpAddress(res.RemoteEndPoint.Address);
                HandleUdpDatagram(res.Buffer, sourceIp, res.RemoteEndPoint.Port, listenPort);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
            }
            catch (Exception ex)
            {
                LogError($"[udp loop error] {ex.Message}");
            }
        }
    }

    public void HandleUdpDatagram(ReadOnlySpan<byte> msg, string rawSourceIp, int sourcePort, int listenPort, long? nowOverrideMs = null)
    {
        if (msg.Length < 232)
            return;

        long now = nowOverrideMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_captureLock)
        {
            if (_udpRecorder is { Active: true } rec)
                rec.Write(msg, listenPort, now);
        }

        try
        {
            string driverId = DriverRegistry.NormalizeDriverId(rawSourceIp);
            long totalPkts = Interlocked.Increment(ref _udpPacketsTotal);

            string activeProfile;
            double emitMinIntervalMs;
            bool wasDemo;
            lock (_stateLock)
            {
                _udpPacketsInWindow++;
                _lastUdpAtMs = now;
                _lastUdpPort = listenPort;
                _lastSource = $"{driverId}:{sourcePort}";
                activeProfile = _gameProfile;
                emitMinIntervalMs = _emitMinIntervalMs;
                wasDemo = _demoActive;
            }

            if (wasDemo)
                SetDemoMode(false, false);

            bool createdNew = false;
            DriverBucket bucket = _drivers.GetOrAdd(driverId, id =>
            {
                createdNew = true;
                return new DriverBucket(id, isDemo: false, now, activeProfile == "fh6", OnBucketFlush);
            });

            bool transitionedOnline = bucket.RecordArrivalAndCheckFirstOnline(now, listenPort, _options.DriverOfflineTimeoutMs);

            bool hasAnyConsumers = CheckHasAnyConsumers();
            if (!hasAnyConsumers && bucket.PacketsTotal > 1 && (totalPkts % 15 != 1))
                return;

            ParsedTelemetry parsed = ForzaParser.Parse(msg, activeProfile, bucket.StickyFh6);
            bucket.UpdateParsedMetadata(parsed);

            lock (_stateLock)
            {
                _lastFormat = parsed.Format;
                _lastDetectedGame = parsed.DetectedGame;
            }

            if (bucket.ShouldDropOutOfOrder(parsed.TimeStampMs, parsed.IsRaceOn))
                return;

            TelemetryPayloadDto payload = BuildPayload(parsed, driverId, isDemo: false, bucket.UdpHz, activeProfile, demoGameName: null);

            // 1. Unthrottled native in-process delivery (follows dynamic game UDP rate without any 60Hz cap)
            LiveTelemetryReceived?.Invoke(driverId, payload, now);

            // 2. WebSocket stream delivery (0 = unlimited pass-through, or capped up to 240 Hz)
            bool hasWsConsumers = CheckHasWsConsumers();
            double clockMs = nowOverrideMs.HasValue ? nowOverrideMs.Value : GetMonotonicMs();
            bool emitNow = bucket.TryScheduleBroadcast(payload, clockMs, emitMinIntervalMs, hasWsConsumers, clockIsEpoch: nowOverrideMs.HasValue);
            if (emitNow)
                TelemetryEmitted?.Invoke(driverId, payload, now);

            if (createdNew || transitionedOnline)
            {
                DriversListChanged?.Invoke(GetDriversList(now));
                ServerInfoChanged?.Invoke(GetServerInfo());
            }
        }
        catch (Exception ex)
        {
            LogError($"[udp parse error] {ex.Message}");
        }
    }

    private void OnBucketFlush(DriverBucket bucket, TelemetryPayloadDto payload)
    {
        if (_disposed || !CheckHasWsConsumers())
            return;
        TelemetryEmitted?.Invoke(bucket.Id, payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public (bool DemoActive, bool DemoDual) SetDemoMode(bool enabled, bool dual = false)
    {
        CancellationTokenSource? prevDemoCts = null;
        lock (_demoLock)
        {
            bool targetDual = enabled && dual;
            lock (_stateLock)
            {
                bool changed = enabled != _demoActive || targetDual != _demoDual;
                if (!changed)
                    return (_demoActive, _demoDual);
                _demoActive = enabled;
                _demoDual = targetDual;
            }

            prevDemoCts = _demoCts;
            _demoCts = null;
            _demoLoopTask = null;
            _demoSimA = null;
            _demoSimB = null;

            RemoveDemoBuckets();

            if (enabled)
            {
                string simProfile = ResolvedDemoProfile();
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _demoSimA = new TelemetrySimulator(simProfile, TelemetrySimulator.DefaultGt3Rs);
                _drivers["demo-1"] = new DriverBucket("demo-1", isDemo: true, now, simProfile == "fh6", OnBucketFlush);

                if (targetDual)
                {
                    _demoSimB = new TelemetrySimulator(simProfile, TelemetrySimulator.RivalHuracanSto);
                    _drivers["demo-2"] = new DriverBucket("demo-2", isDemo: true, now, simProfile == "fh6", OnBucketFlush);
                }

                var demoCts = new CancellationTokenSource();
                _demoCts = demoCts;
                _demoLoopTask = Task.Factory.StartNew(
                    () => RunDemoLoopAsync(demoCts.Token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap();
                Log($"[demo] {simProfile.ToUpperInvariant()} {(targetDual ? "DUAL PK " : "")}simulator started ({DemoHz} Hz)");
            }
            else
            {
                Log("[demo] simulator stopped");
            }
        }

        if (prevDemoCts is not null)
        {
            try { prevDemoCts.Cancel(); } catch { }
            prevDemoCts.Dispose();
        }

        ServerInfoChanged?.Invoke(GetServerInfo());
        DriversListChanged?.Invoke(GetDriversList());
        return (DemoActive, DemoDual);
    }

    private void RemoveDemoBuckets()
    {
        foreach (string key in new[] { "demo-1", "demo-2" })
        {
            if (_drivers.TryRemove(key, out DriverBucket? b))
                b.Dispose();
        }
    }

    private string ResolvedDemoProfile() =>
        GameProfile is "fh5" or "fh4" ? "fh5" : "fh6";

    private async Task RunDemoLoopAsync(CancellationToken ct)
    {
        byte[] pktBuf = new byte[324];
        using var pacer = new HighResFramePacer();
        long lastTick = Stopwatch.GetTimestamp();
        long nextTick = lastTick;

        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                int currentDemoHz;
                string activeProfile;
                double emitMinIntervalMs;
                lock (_stateLock)
                {
                    currentDemoHz = _demoHz;
                    activeProfile = _gameProfile;
                    emitMinIntervalMs = _emitMinIntervalMs;
                }

                await pacer.WaitUntilAsync(nextTick, ct);

                long nowTs = Stopwatch.GetTimestamp();
                double periodTicks = Stopwatch.Frequency / (double)currentDemoHz;
                double dt = Math.Min(0.1, Math.Max(0.0005, (double)(nowTs - lastTick) / Stopwatch.Frequency));
                lastTick = nowTs;
                nextTick += (long)periodTicks;
                if (nextTick < nowTs - Stopwatch.Frequency / 10)
                    nextTick = nowTs + (long)periodTicks;

                TelemetrySimulator? simA;
                TelemetrySimulator? simB;
                lock (_demoLock)
                {
                    simA = _demoSimA;
                    simB = _demoSimB;
                }
                if (simA is null)
                    break;

                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                double clockMs = nowTs * (1000.0 / Stopwatch.Frequency);
                StepAndEmitDemoCar("demo-1", simA, pktBuf, dt, nowMs, clockMs, currentDemoHz, activeProfile, emitMinIntervalMs);
                if (simB is not null)
                    StepAndEmitDemoCar("demo-2", simB, pktBuf, dt, nowMs, clockMs, currentDemoHz, activeProfile, emitMinIntervalMs);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogError($"[demo loop error] {ex.Message}");
        }
    }

    private void StepAndEmitDemoCar(string driverId, TelemetrySimulator sim, Span<byte> pktBuf, double dt, long nowMs, double clockMs, int demoHz, string activeProfile, double emitMinIntervalMs)
    {
        if (!_drivers.TryGetValue(driverId, out DriverBucket? bucket))
            return;

        sim.StepInto(pktBuf, dt);
        ParsedTelemetry parsed = ForzaParser.Parse(pktBuf, sim.Profile);
        bucket.SetDemoArrival(nowMs, demoHz);
        string demoGameName = sim.Profile == "fh5" ? "FH5 DEMO" : "FH6 DEMO";
        TelemetryPayloadDto payload = BuildPayload(parsed, driverId, isDemo: true, demoHz, activeProfile, demoGameName);

        LiveTelemetryReceived?.Invoke(driverId, payload, nowMs);

        bool emitNow = bucket.TryScheduleBroadcast(payload, clockMs, emitMinIntervalMs, CheckHasWsConsumers(), clockIsEpoch: false);
        if (emitNow)
            TelemetryEmitted?.Invoke(driverId, payload, nowMs);
    }

    public string SetGameProfile(string? profile)
    {
        string next = ForzaParser.NormalizeGameProfile(profile);
        lock (_stateLock)
            _gameProfile = next;

        foreach (DriverBucket bucket in _drivers.Values)
            bucket.StickyFh6 = next == "fh6";

        lock (_demoLock)
        {
            string desired = next is "fh5" or "fh4" ? "fh5" : "fh6";
            if (_demoSimA is not null) _demoSimA.Profile = desired;
            if (_demoSimB is not null) _demoSimB.Profile = desired;
        }

        ServerInfoChanged?.Invoke(GetServerInfo());
        return next;
    }

    public CarInfoDto SetCustomCar(int ordinal, string? name)
    {
        CarInfoDto info = _carDb.SetCustom(ordinal, name);
        ApplyCarUpdateToDrivers(info.Ordinal, info);
        return info;
    }

    public CarInfoDto? RemoveCustomCar(int ordinal)
    {
        CarInfoDto? info = _carDb.RemoveCustom(ordinal);
        ApplyCarUpdateToDrivers(ordinal, info);
        return info;
    }

    public (string Id, string Name, bool HasCustomName) SetDriverAlias(string? rawId, string? rawName)
    {
        (string id, string name, bool hasCustom) = _driverRegistry.SetAlias(rawId, rawName);
        if (_drivers.TryGetValue(id, out DriverBucket? bucket))
            bucket.UpdateDriverName(name);
        DriversListChanged?.Invoke(GetDriversList());
        return (id, name, hasCustom);
    }

    public (string Id, string Name, bool HasCustomName) RemoveDriverAlias(string? rawId)
    {
        (string id, string name, bool hasCustom) = _driverRegistry.RemoveAlias(rawId);
        if (_drivers.TryGetValue(id, out DriverBucket? bucket))
            bucket.UpdateDriverName(name);
        DriversListChanged?.Invoke(GetDriversList());
        return (id, name, hasCustom);
    }

    private void ApplyCarUpdateToDrivers(int ordinal, CarInfoDto? info)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (DriverBucket bucket in _drivers.Values)
        {
            if (bucket.UpdateCarOverride(ordinal, info, out TelemetryPayloadDto? updated) && updated is not null)
            {
                LiveTelemetryReceived?.Invoke(bucket.Id, updated, now);
                TelemetryEmitted?.Invoke(bucket.Id, updated, now);
            }
        }
        CarUpdated?.Invoke(new CarUpdatedEventDto(ordinal, info, _carDb.GetStats()));
        DriversListChanged?.Invoke(GetDriversList(now));
    }

    public CaptureStatusDto GetCaptureStatus()
    {
        lock (_captureLock)
        {
            return _udpRecorder is not null
                ? _udpRecorder.GetStatus()
                : new CaptureStatusDto(false, null, 0, 0, 0);
        }
    }

    public CaptureStatusDto StartCapture(string? targetPath = null)
    {
        CaptureStatusDto status;
        string resolved;
        lock (_captureLock)
        {
            if (_udpRecorder is { Active: true })
                return _udpRecorder.GetStatus();

            resolved = string.IsNullOrWhiteSpace(targetPath)
                ? UdpRecorder.DefaultCapturePath(_recordingsDir)
                : Path.GetFullPath(targetPath);

            _udpRecorder = new UdpRecorder(resolved, onError: err =>
            {
                LogError($"[capture error] {err.Message}");
                ServerInfoChanged?.Invoke(GetServerInfo());
            });
            status = _udpRecorder.GetStatus();
        }

        ServerInfoChanged?.Invoke(GetServerInfo());
        CaptureStateChanged?.Invoke(true, status);
        return status;
    }

    public CaptureStatusDto StopCapture()
    {
        UdpRecorder? rec;
        lock (_captureLock)
        {
            rec = _udpRecorder;
            _udpRecorder = null;
        }

        if (rec is null)
            return new CaptureStatusDto(false, null, 0, 0, 0);

        CaptureStatusDto status = rec.Stop();
        ServerInfoChanged?.Invoke(GetServerInfo());
        CaptureStateChanged?.Invoke(false, status);
        return status;
    }

    public void RunHousekeepingNow(long? nowOverrideMs = null)
    {
        long now = nowOverrideMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_stateLock)
        {
            _udpHz = _udpPacketsInWindow;
            _udpPacketsInWindow = 0;
        }

        bool anyRemovedOrChanged = false;
        foreach (KeyValuePair<string, DriverBucket> kv in _drivers)
        {
            (_, bool statusChanged, bool expired) = kv.Value.TickHousekeeping(now, _options.DriverOfflineTimeoutMs, _options.DriverEvictionTimeoutMs);
            if (expired && _drivers.TryRemove(kv.Key, out DriverBucket? removed))
            {
                removed.Dispose();
                anyRemovedOrChanged = true;
            }
            else if (statusChanged)
            {
                anyRemovedOrChanged = true;
            }
        }

        if (!_drivers.IsEmpty || anyRemovedOrChanged)
            DriversListChanged?.Invoke(GetDriversList(now));

        if (anyRemovedOrChanged)
            ServerInfoChanged?.Invoke(GetServerInfo());
    }

    private void HousekeepingTick(object? state)
    {
        if (!_disposed)
            RunHousekeepingNow();
    }

    public string? ResolvePrimaryDriverId(long nowMs)
    {
        if (_drivers.IsEmpty)
            return null;

        if (_drivers.TryGetValue("demo-1", out DriverBucket? demo1) && demo1.IsOnline(nowMs, _options.DriverOfflineTimeoutMs))
            return "demo-1";

        if (_drivers.TryGetValue("127.0.0.1", out DriverBucket? local) && local.IsOnline(nowMs, _options.DriverOfflineTimeoutMs))
            return "127.0.0.1";

        string? bestOnlineId = null;
        long bestOnlineAt = long.MinValue;
        string? bestAnyId = null;
        long bestAnyAt = long.MinValue;

        foreach (DriverBucket b in _drivers.Values)
        {
            long ts = b.LastUdpAtMs;
            if (b.IsOnline(nowMs, _options.DriverOfflineTimeoutMs) && ts > bestOnlineAt)
            {
                bestOnlineAt = ts;
                bestOnlineId = b.Id;
            }
            if (ts > bestAnyAt)
            {
                bestAnyAt = ts;
                bestAnyId = b.Id;
            }
        }

        return bestOnlineId ?? bestAnyId;
    }

    public DriversListEventDto GetDriversList(long? nowOverrideMs = null)
    {
        long now = nowOverrideMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var list = new List<DriverSummaryDto>(_drivers.Count);
        foreach (DriverBucket bucket in _drivers.Values)
        {
            (string name, bool hasCustom) = _driverRegistry.ResolveName(bucket.Id, bucket.IsDemo);
            list.Add(bucket.ToSummary(now, _options.DriverOfflineTimeoutMs, name, hasCustom));
        }

        list.Sort(static (a, b) =>
        {
            int onlineCmp = b.Online.CompareTo(a.Online);
            if (onlineCmp != 0) return onlineCmp;
            int localCmp = (b.Id == "127.0.0.1").CompareTo(a.Id == "127.0.0.1");
            if (localCmp != 0) return localCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
        });

        return new DriversListEventDto(list, ResolvePrimaryDriverId(now), _driverRegistry.GetAllAliases());
    }

    public ServerInfoDto GetServerInfo()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int[] activePorts = _udpPortsActive.Length > 0 ? _udpPortsActive : _options.UdpPorts;
        int webPort = ResolveWebPort?.Invoke() ?? _options.WebPort;
        int udpHz;
        bool udpActive;
        int? lastUdpPort;
        string? lastFormat;
        string? lastGame;
        string profile;
        bool demoActive;
        bool demoDual;

        int wsTargetHz;
        lock (_stateLock)
        {
            wsTargetHz = _wsTargetHz;
            udpHz = _udpHz;
            udpActive = (now - _lastUdpAtMs) < 3000;
            lastUdpPort = _lastUdpPort;
            lastFormat = _lastFormat;
            lastGame = _lastDetectedGame;
            profile = _gameProfile;
            demoActive = _demoActive;
            demoDual = _demoDual;
        }

        int onlineCount = 0;
        foreach (DriverBucket b in _drivers.Values)
        {
            if (b.IsOnline(now, _options.DriverOfflineTimeoutMs))
                onlineCount++;
        }

        return new ServerInfoDto(
            UdpPort: activePorts[0],
            UdpPorts: [.. activePorts],
            WebPort: webPort,
            TargetHz: wsTargetHz,
            UdpHz: udpHz,
            UdpActive: udpActive,
            LastUdpPort: lastUdpPort,
            LastFormat: lastFormat,
            LastDetectedGame: lastGame,
            GameProfile: profile,
            AvailableProfiles: ForzaParser.GameProfiles,
            DemoActive: demoActive,
            DemoDual: demoDual,
            LanControl: _options.AllowLanControl,
            Capture: GetCaptureStatus(),
            CarDb: _carDb.GetStats(),
            LanUrls: CliOptions.GetLanUrls(webPort),
            DriverCount: _drivers.Count,
            OnlineDriverCount: onlineCount,
            PrimaryDriverId: ResolvePrimaryDriverId(now));
    }

    private static double R1(double v) { double r = Math.Round(v, 1, MidpointRounding.AwayFromZero); return r == 0 ? 0 : r; }
    private static double R2(double v) { double r = Math.Round(v, 2, MidpointRounding.AwayFromZero); return r == 0 ? 0 : r; }
    private static double R3(double v) { double r = Math.Round(v, 3, MidpointRounding.AwayFromZero); return r == 0 ? 0 : r; }

    public TelemetryPayloadDto BuildPayload(ParsedTelemetry p, string driverId, bool isDemo, int hz, string gameProfile, string? demoGameName)
    {
        CarInfoDto? carInfo = _carDb.Lookup(p.Ordinal);
        (string driverName, _) = _driverRegistry.ResolveName(driverId, isDemo);

        return new TelemetryPayloadDto
        {
            DriverId = driverId,
            DriverName = driverName,

            IsRaceOn = p.IsRaceOn,
            IsDemo = isDemo,
            GameProfile = gameProfile,
            Game = isDemo ? (demoGameName ?? "FH6 DEMO") : p.DetectedGame,
            Format = isDemo ? "DEMO" : p.Format,
            Hz = hz,
            TimeStampMS = p.TimeStampMs,

            Rpm = (int)Math.Round(p.CurrentEngineRpm, MidpointRounding.AwayFromZero),
            MaxRpm = (int)Math.Round(p.EngineMaxRpm, MidpointRounding.AwayFromZero),
            IdleRpm = (int)Math.Round(p.EngineIdleRpm, MidpointRounding.AwayFromZero),

            Speed = R1(p.SpeedKph),
            SpeedMps = R2(p.Speed),
            SpeedMph = R1(p.SpeedMph),

            Power = (int)Math.Round(p.Power, MidpointRounding.AwayFromZero),
            PowerKw = R1(p.PowerKw),
            PowerHp = (int)Math.Round(p.PowerHp, MidpointRounding.AwayFromZero),
            Torque = (int)Math.Round(p.Torque, MidpointRounding.AwayFromZero),
            Boost = R2(p.Boost),
            BoostBar = R2(p.BoostBar),
            Fuel = R2(p.Fuel * 100.0),

            DistanceTraveled = R1(p.DistanceTraveled),
            BestLap = R3(p.BestLap),
            LastLap = R3(p.LastLap),
            CurrentLap = R3(p.CurrentLap),
            CurrentRaceTime = R3(p.CurrentRaceTime),
            LapNumber = p.LapNumber,
            RacePosition = p.RacePosition,

            Throttle = R3(p.Throttle),
            Brake = R3(p.Brake),
            Clutch = R3(p.Clutch),
            Handbrake = R3(p.Handbrake),

            Gear = p.GearText,
            GearRaw = p.GearRaw,
            Steer = R3(p.Steer),

            G = new GForceDto(R2(p.GForceLat), R2(p.GForceLong), R2(p.GForceVert)),
            Driving = new DrivingDto(R1(p.DriftAngleDeg), R2(p.HandlingBalance), R2(p.NormalizedDrivingLine), R2(p.NormalizedAIBrakeDifference), p.AbsLock, p.WheelSpin),
            Attitude = new AttitudeDto(R1(p.PitchDeg), R1(p.RollDeg), p.IsAirborne),
            Surface = new SurfaceDto(
                [
                    p.WheelOnRumbleStripFrontLeft != 0 ? 1 : 0,
                    p.WheelOnRumbleStripFrontRight != 0 ? 1 : 0,
                    p.WheelOnRumbleStripRearLeft != 0 ? 1 : 0,
                    p.WheelOnRumbleStripRearRight != 0 ? 1 : 0
                ],
                [
                    R2(p.WheelInPuddleDepthFrontLeft),
                    R2(p.WheelInPuddleDepthFrontRight),
                    R2(p.WheelInPuddleDepthRearLeft),
                    R2(p.WheelInPuddleDepthRearRight)
                ],
                p.OnRumbleStrip,
                R2(p.MaxPuddleDepth),
                [
                    R2(p.SurfaceRumbleFrontLeft),
                    R2(p.SurfaceRumbleFrontRight),
                    R2(p.SurfaceRumbleRearLeft),
                    R2(p.SurfaceRumbleRearRight)
                ]),
            TrackOrdinal = p.TrackOrdinal,
            Tires = new TiresDto(
                [R1(p.TireTempCFrontLeft), R1(p.TireTempCFrontRight), R1(p.TireTempCRearLeft), R1(p.TireTempCRearRight)],
                [R1(p.TireTempFrontLeft), R1(p.TireTempFrontRight), R1(p.TireTempRearLeft), R1(p.TireTempRearRight)],
                [R2(p.TireCombinedSlipFrontLeft), R2(p.TireCombinedSlipFrontRight), R2(p.TireCombinedSlipRearLeft), R2(p.TireCombinedSlipRearRight)],
                [R2(p.TireSlipRatioFrontLeft), R2(p.TireSlipRatioFrontRight), R2(p.TireSlipRatioRearLeft), R2(p.TireSlipRatioRearRight)],
                [R2(p.TireSlipAngleFrontLeft), R2(p.TireSlipAngleFrontRight), R2(p.TireSlipAngleRearLeft), R2(p.TireSlipAngleRearRight)],
                [R1(p.WheelRotationSpeedFrontLeft), R1(p.WheelRotationSpeedFrontRight), R1(p.WheelRotationSpeedRearLeft), R1(p.WheelRotationSpeedRearRight)],
                [R2(p.NormalizedSuspensionTravelFrontLeft), R2(p.NormalizedSuspensionTravelFrontRight), R2(p.NormalizedSuspensionTravelRearLeft), R2(p.NormalizedSuspensionTravelRearRight)],
                p.TireWearFrontLeft is { } wfl
                    ? [R3(wfl), R3(p.TireWearFrontRight ?? 0), R3(p.TireWearRearLeft ?? 0), R3(p.TireWearRearRight ?? 0)]
                    : null),
            Pos = new PositionDto(R1(p.PositionX), R1(p.PositionY), R1(p.PositionZ), R3(p.Yaw)),

            CarGroup = p.CarGroup,
            Smash = new SmashDto(R2(p.SmashableVelDiff), R1(p.SmashableMass)),

            CarOrdinal = p.Ordinal,
            CarName = carInfo?.Name,
            CarNameCustom = carInfo is { IsCustom: true },
            CarClass = p.CarClassText,
            CarClassRaw = p.CarClass,
            CarPerformanceIndex = p.CarPerformanceIndex,
            Drivetrain = ForzaParser.DrivetrainToText(p.DrivetrainType),
            NumOfCylinders = p.NumOfCylinders
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _housekeepingTimer?.Dispose();
        _housekeepingTimer = null;

        CancellationTokenSource? demoCts;
        Task? demoTask;
        lock (_demoLock)
        {
            demoCts = _demoCts;
            _demoCts = null;
            demoTask = _demoLoopTask;
            _demoLoopTask = null;
        }

        if (demoCts is not null)
        {
            try { await demoCts.CancelAsync(); } catch { }
            if (demoTask is not null)
            {
                try { await demoTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
            demoCts.Dispose();
        }

        if (_cts is not null)
            await _cts.CancelAsync();

        if (_multiNicUdpHost is not null)
        {
            await _multiNicUdpHost.DisposeAsync();
            _multiNicUdpHost = null;
        }

        foreach (UdpClient udp in _wildcardUdpClients)
        {
            try { udp.Dispose(); } catch { }
        }
        _wildcardUdpClients.Clear();

        if (_wildcardUdpLoops.Count > 0)
        {
            try { await Task.WhenAll(_wildcardUdpLoops).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _wildcardUdpLoops.Clear();
        }

        foreach (DriverBucket bucket in _drivers.Values)
            bucket.Dispose();
        _drivers.Clear();

        StopCapture();

        _cts?.Dispose();
        _cts = null;
    }
}
