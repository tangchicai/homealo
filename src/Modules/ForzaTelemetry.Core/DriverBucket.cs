using System.Diagnostics;

namespace ForzaTelemetry.Core;

/// <summary>
/// Isolated per-driver telemetry state bucket keyed by normalized UDP source IP (or demo ID).
/// </summary>
public sealed class DriverBucket : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Timer _flushTimer;
    private readonly Action<DriverBucket, TelemetryPayloadDto> _onFlush;

    public string Id { get; }
    public bool IsDemo { get; }

    private bool _stickyFh6;
    private long _packetsTotal;
    private int _packetsInWindow;
    private int _udpHz;
    private long _lastUdpAtMs;
    private int? _lastUdpPort;
    private string? _lastFormat;
    private string? _lastDetectedGame;
    private uint? _lastUdpTimeStampMs;
    private bool? _lastUdpRaceOn;
    private TelemetryPayloadDto? _latestPayload;
    private double _topSpeedKph;
    private double _bestLap;
    private bool _wasOnline = true;

    private double _lastEmitClockMs = double.NegativeInfinity;
    private bool _lastClockWasEpoch;
    private TelemetryPayloadDto? _pendingPayload;
    private bool _flushScheduled;
    private bool _disposed;

    public DriverBucket(string id, bool isDemo, long createdAtMs, bool initialStickyFh6, Action<DriverBucket, TelemetryPayloadDto> onFlush)
    {
        Id = id;
        IsDemo = isDemo;
        _lastUdpAtMs = createdAtMs;
        _stickyFh6 = initialStickyFh6;
        _onFlush = onFlush;
        _flushTimer = new Timer(FlushCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool StickyFh6
    {
        get { lock (_gate) return _stickyFh6; }
        set { lock (_gate) _stickyFh6 = value; }
    }

    public long PacketsTotal { get { lock (_gate) return _packetsTotal; } }
    public int UdpHz { get { lock (_gate) return _udpHz; } }
    public long LastUdpAtMs { get { lock (_gate) return _lastUdpAtMs; } }
    public TelemetryPayloadDto? LatestPayload { get { lock (_gate) return _latestPayload; } }

    public bool RecordArrivalAndCheckFirstOnline(long nowMs, int listenPort, long offlineTimeoutMs)
    {
        lock (_gate)
        {
            bool transitionedOnline = !_wasOnline;
            _wasOnline = true;
            _packetsTotal++;
            _packetsInWindow++;
            _lastUdpAtMs = nowMs;
            _lastUdpPort = listenPort;
            return transitionedOnline;
        }
    }

    public bool ShouldDropOutOfOrder(uint timeStampMs, bool isRaceOn)
    {
        lock (_gate)
        {
            if (_lastUdpTimeStampMs is { } prevTs && _lastUdpRaceOn == isRaceOn && timeStampMs != 0)
            {
                long diff = (long)timeStampMs - prevTs;
                if (diff < 0 && diff > -2000)
                    return true;
            }
            _lastUdpTimeStampMs = timeStampMs;
            _lastUdpRaceOn = isRaceOn;
            return false;
        }
    }

    public void UpdateParsedMetadata(ParsedTelemetry parsed)
    {
        lock (_gate)
        {
            if (parsed.DetectedGame == "FH6")
                _stickyFh6 = true;
            _lastFormat = parsed.Format;
            _lastDetectedGame = parsed.DetectedGame;
            if (parsed.IsRaceOn && parsed.SpeedKph > _topSpeedKph)
                _topSpeedKph = parsed.SpeedKph;
            if (parsed.BestLap > 0 && (_bestLap == 0 || parsed.BestLap < _bestLap))
                _bestLap = parsed.BestLap;
        }
    }

    public void SetDemoArrival(long nowMs, int demoHz)
    {
        lock (_gate)
        {
            _wasOnline = true;
            _lastUdpAtMs = nowMs;
            _udpHz = demoHz;
        }
    }

    /// <summary>
    /// Stores the latest payload and decides whether to emit immediately or coalesce to targetHz.
    /// When <paramref name="emitMinIntervalMs"/> is &lt;= 0 (unlimited mode), every frame is emitted immediately without timer coalescing.
    /// </summary>
    public bool TryScheduleBroadcast(TelemetryPayloadDto payload, double nowClockMs, double emitMinIntervalMs, bool hasSubscribers, bool clockIsEpoch = false)
    {
        lock (_gate)
        {
            _latestPayload = payload;
            if (payload.IsRaceOn && payload.Speed > _topSpeedKph)
                _topSpeedKph = payload.Speed;
            if (payload.BestLap > 0 && (_bestLap == 0 || payload.BestLap < _bestLap))
                _bestLap = payload.BestLap;

            if (!hasSubscribers || _disposed)
            {
                _pendingPayload = null;
                return false;
            }

            if (emitMinIntervalMs <= 0.0)
            {
                if (_flushScheduled)
                {
                    _flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    _flushScheduled = false;
                }
                _pendingPayload = null;
                _lastEmitClockMs = nowClockMs;
                _lastClockWasEpoch = clockIsEpoch;
                return true;
            }

            double elapsed = _lastClockWasEpoch == clockIsEpoch
                ? nowClockMs - _lastEmitClockMs
                : emitMinIntervalMs;
            if (elapsed >= emitMinIntervalMs)
            {
                if (_flushScheduled)
                {
                    _flushTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    _flushScheduled = false;
                }
                _pendingPayload = null;
                _lastEmitClockMs = nowClockMs;
                _lastClockWasEpoch = clockIsEpoch;
                return true;
            }

            _pendingPayload = payload;
            if (!_flushScheduled)
            {
                int delayMs = Math.Max(1, (int)Math.Ceiling(emitMinIntervalMs - elapsed));
                _flushScheduled = true;
                _flushTimer.Change(delayMs, Timeout.Infinite);
            }
            return false;
        }
    }

    public bool UpdateCarOverride(int ordinal, CarInfoDto? info, out TelemetryPayloadDto? updatedPayload)
    {
        lock (_gate)
        {
            if (_latestPayload is not null && _latestPayload.CarOrdinal == ordinal)
            {
                _latestPayload.CarName = info?.Name;
                _latestPayload.CarNameCustom = info is { IsCustom: true };
                updatedPayload = _latestPayload;
                return true;
            }
            updatedPayload = null;
            return false;
        }
    }

    public void UpdateDriverName(string name)
    {
        lock (_gate)
        {
            if (_latestPayload is not null)
                _latestPayload.DriverName = name;
        }
    }

    public (bool Online, bool StatusChanged, bool Expired) TickHousekeeping(long nowMs, long offlineTimeoutMs, long evictionTimeoutMs)
    {
        lock (_gate)
        {
            if (!IsDemo)
            {
                _udpHz = _packetsInWindow;
                _packetsInWindow = 0;
            }

            long ageMs = Math.Max(0, nowMs - _lastUdpAtMs);
            bool online = IsDemo || ageMs <= offlineTimeoutMs;
            bool changed = online != _wasOnline;
            _wasOnline = online;
            bool expired = !IsDemo && ageMs > evictionTimeoutMs;
            return (online, changed, expired);
        }
    }

    public bool IsOnline(long nowMs, long offlineTimeoutMs)
    {
        lock (_gate)
            return IsDemo || (nowMs - _lastUdpAtMs) <= offlineTimeoutMs;
    }

    public DriverSummaryDto ToSummary(long nowMs, long offlineTimeoutMs, string name, bool hasCustomName)
    {
        lock (_gate)
        {
            long ageMs = Math.Max(0, nowMs - _lastUdpAtMs);
            bool online = IsDemo || ageMs <= offlineTimeoutMs;
            TelemetryPayloadDto? p = _latestPayload;
            return new DriverSummaryDto(
                Id: Id,
                Name: name,
                HasCustomName: hasCustomName,
                IsDemo: IsDemo,
                Online: online,
                IsRaceOn: p?.IsRaceOn ?? false,
                Game: p?.Game ?? _lastDetectedGame,
                Format: p?.Format ?? _lastFormat,
                CarOrdinal: p?.CarOrdinal ?? 0,
                CarName: p?.CarName,
                CarClass: p?.CarClass ?? "-",
                CarPerformanceIndex: p?.CarPerformanceIndex ?? 0,
                Speed: p?.Speed ?? 0,
                SpeedMph: p?.SpeedMph ?? 0,
                Gear: p?.Gear ?? "N",
                LapNumber: p?.LapNumber ?? 0,
                BestLap: Math.Round(_bestLap, 3, MidpointRounding.AwayFromZero),
                TopSpeed: Math.Round(_topSpeedKph, 1, MidpointRounding.AwayFromZero),
                Hz: online ? _udpHz : 0,
                LastSeenAgoMs: ageMs);
        }
    }

    private void FlushCallback(object? state)
    {
        TelemetryPayloadDto? toSend;
        lock (_gate)
        {
            _flushScheduled = false;
            if (_disposed || _pendingPayload is null)
                return;
            toSend = _pendingPayload;
            _pendingPayload = null;
            _lastEmitClockMs = _lastClockWasEpoch
                ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                : Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
        }
        _onFlush(this, toSend);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingPayload = null;
        }
        _flushTimer.Dispose();
    }
}
