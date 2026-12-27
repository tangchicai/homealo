using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ForzaTelemetry.Core;

public readonly record struct TrackSample(float X, float Z, float SpeedKph);
public readonly record struct GForceSample(float Lateral, float Longitudinal);
public readonly record struct TraceSample(long TimestampMs, float SpeedKph, float RpmNorm);

public enum AccelTimerPhase
{
    Idle,
    Ready,
    Running,
    Done
}

public readonly record struct TrackBounds(float MinX, float MaxX, float MinZ, float MaxZ, bool Valid)
{
    public static TrackBounds Empty => new(float.PositiveInfinity, float.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity, false);

    public TrackBounds Expand(float x, float z) => new(
        MathF.Min(MinX, x),
        MathF.Max(MaxX, x),
        MathF.Min(MinZ, z),
        MathF.Max(MaxZ, z),
        true);

    public TrackBounds Merge(TrackBounds other)
    {
        if (!other.Valid) return this;
        if (!Valid) return other;
        return new TrackBounds(
            MathF.Min(MinX, other.MinX),
            MathF.Max(MaxX, other.MaxX),
            MathF.Min(MinZ, other.MinZ),
            MathF.Max(MaxZ, other.MaxZ),
            true);
    }
}

public readonly record struct SingleDriverSnapshot(
    string? DriverId,
    TelemetryPayloadDto? Payload,
    long LastReceivedEpochMs,
    double MeasuredInputHz,
    double TopSpeedKph,
    double PeakG,
    double PeakDriftDeg,
    double AirCurrentSec,
    double AirBestSec,
    AccelTimerPhase AccelPhase,
    double? AccelResultSec,
    string? ImpactText,
    bool ImpactActive,
    bool UseImperial,
    TrackBounds TrackBounds,
    int TrackPointCount);

public readonly record struct DualPkSnapshot(
    string? DriverAId,
    string? DriverBId,
    TelemetryPayloadDto? PayloadA,
    TelemetryPayloadDto? PayloadB,
    long LastReceivedAMs,
    long LastReceivedBMs,
    double MeasuredHzA,
    double MeasuredHzB,
    double TopSpeedAKph,
    double TopSpeedBKph,
    double SpeedDeltaDisp,
    double? CarSpacingMeters,
    bool UseImperial,
    TrackBounds UnifiedBounds,
    int TrackCountA,
    int TrackCountB);

internal sealed class FixedRingBuffer<T>(int capacity)
{
    private readonly T[] _buffer = new T[capacity];
    private int _start;
    private int _count;

    public int Count => _count;
    public int Capacity => _buffer.Length;

    public void Push(T item)
    {
        if (_count < _buffer.Length)
        {
            _buffer[(_start + _count) % _buffer.Length] = item;
            _count++;
        }
        else
        {
            _buffer[_start] = item;
            _start = (_start + 1) % _buffer.Length;
        }
    }

    public bool TryGetLast(out T item)
    {
        if (_count == 0)
        {
            item = default!;
            return false;
        }
        item = _buffer[(_start + _count - 1) % _buffer.Length];
        return true;
    }

    public int CopyTo(Span<T> destination)
    {
        int toCopy = Math.Min(_count, destination.Length);
        if (toCopy == 0) return 0;

        int skip = _count - toCopy;
        int srcStart = (_start + skip) % _buffer.Length;
        int firstChunk = Math.Min(toCopy, _buffer.Length - srcStart);
        _buffer.AsSpan(srcStart, firstChunk).CopyTo(destination);
        if (firstChunk < toCopy)
            _buffer.AsSpan(0, toCopy - firstChunk).CopyTo(destination.Slice(firstChunk));
        return toCopy;
    }

    public void Clear()
    {
        _start = 0;
        _count = 0;
    }
}

internal sealed class DriverTelemetryTrackState
{
    public const int MaxTrackPoints = 4000;
    public const int MaxGTrailPoints = 36;
    public const int MaxTracePoints = 7200; // 12 min @ 10 Hz

    public string DriverId { get; }
    public TelemetryPayloadDto? Latest { get; set; }
    public long LastReceivedEpochMs { get; set; }

    // Real-time monotonic rate measurement (measures exact dynamic game packet rate without 60Hz assumption)
    private long _rateWindowStartTs;
    private int _rateWindowCount;
    public double MeasuredInputHz { get; private set; }

    public double TopSpeedKph { get; set; }
    public double PeakG { get; set; }
    public double PeakDriftDeg { get; set; }

    public long AirStartMs { get; set; }
    public double AirCurrentSec { get; set; }
    public double AirBestSec { get; set; }

    public AccelTimerPhase AccelPhase { get; set; } = AccelTimerPhase.Idle;
    public long AccelStartMs { get; set; }
    public double? AccelResultSec { get; set; }

    public long ImpactUntilMs { get; set; }
    public string? ImpactText { get; set; }

    public long LastTracePushMs { get; set; }

    public FixedRingBuffer<TrackSample> Track { get; } = new(MaxTrackPoints);
    public TrackBounds TrackBounds { get; set; } = TrackBounds.Empty;
    public FixedRingBuffer<GForceSample> GTrail { get; } = new(MaxGTrailPoints);
    public FixedRingBuffer<TraceSample> Trace { get; } = new(MaxTracePoints);

    public DriverTelemetryTrackState(string driverId)
    {
        DriverId = driverId;
    }

    public void RecordRateSample(long nowStopwatchTs)
    {
        if (_rateWindowStartTs == 0)
        {
            _rateWindowStartTs = nowStopwatchTs;
            _rateWindowCount = 1;
            return;
        }

        _rateWindowCount++;
        double elapsedSec = (double)(nowStopwatchTs - _rateWindowStartTs) / Stopwatch.Frequency;
        if (elapsedSec >= 0.5)
        {
            double instantHz = _rateWindowCount / elapsedSec;
            MeasuredInputHz = MeasuredInputHz <= 0.1
                ? instantHz
                : MeasuredInputHz * 0.35 + instantHz * 0.65;
            _rateWindowStartTs = nowStopwatchTs;
            _rateWindowCount = 0;
        }
    }

    public void ClearTrack()
    {
        Track.Clear();
        TrackBounds = TrackBounds.Empty;
    }

    public void ResetStats(bool clearTrace)
    {
        TopSpeedKph = 0;
        PeakG = 0;
        PeakDriftDeg = 0;
        AirStartMs = 0;
        AirCurrentSec = 0;
        AirBestSec = 0;
        AccelPhase = AccelTimerPhase.Idle;
        AccelStartMs = 0;
        AccelResultSec = null;
        ImpactUntilMs = 0;
        ImpactText = null;
        GTrail.Clear();
        ClearTrack();
        if (clearTrace)
        {
            Trace.Clear();
            LastTracePushMs = 0;
        }
    }

    public void RecomputeBounds()
    {
        if (Track.Count == 0)
        {
            TrackBounds = TrackBounds.Empty;
            return;
        }
        TrackSample[] tmp = new TrackSample[Track.Count];
        int n = Track.CopyTo(tmp);
        TrackBounds b = TrackBounds.Empty;
        for (int i = 0; i < n; i++)
            b = b.Expand(tmp[i].X, tmp[i].Z);
        TrackBounds = b;
    }
}

/// <summary>
/// High-frequency, low-contention analytics & trajectory store backing adaptive-VSync Skia rendering.
/// Accepts dynamic unthrottled telemetry (60..360+ Hz), maintains pre-allocated ring buffers,
/// single-car & dual-car PK unified trajectory bounds, and optional CSV recording.
/// </summary>
public sealed class TelemetryAnalyticsStore
{
    public const int MaxTrackPoints = DriverTelemetryTrackState.MaxTrackPoints;
    public const int MaxGTrailPoints = DriverTelemetryTrackState.MaxGTrailPoints;
    public const int MaxTracePoints = DriverTelemetryTrackState.MaxTracePoints;

    private const int MaxCsvRows = 360_000;
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    private static readonly string CsvHeader =
        "timestamp_ms,elapsed_s,driver_id,driver_name,game,car_ordinal,car_name,car_class,pi," +
        "lap,race_pos,current_lap_s,speed_kph,rpm,max_rpm,gear," +
        "throttle,brake,clutch,handbrake,steer," +
        "g_lat,g_long,g_vert," +
        "drift_deg,handling_balance,driving_line,ai_brake_diff,abs_lock,wheel_spin," +
        "pitch_deg,roll_deg,airborne," +
        "power_kw,torque_nm,boost_bar,fuel_pct," +
        "pos_x,pos_y,pos_z,yaw_rad," +
        "temp_fl_c,temp_fr_c,temp_rl_c,temp_rr_c," +
        "susp_fl,susp_fr,susp_rl,susp_rr," +
        "slip_fl,slip_fr,slip_rl,slip_rr," +
        "on_rumble,max_puddle,wear_fl,wear_fr,wear_rl,wear_rr,track_ordinal";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DriverTelemetryTrackState> _tracks = new(StringComparer.OrdinalIgnoreCase);

    private long _generation;
    private bool _useImperial;
    private bool _autoFollow = true;
    private string? _primaryDriverId;
    private string? _selectedSingleDriverId;
    private string? _activeSingleDriverId;
    private string? _pkDriverAId;
    private string? _pkDriverBId;

    // CSV recording state
    private bool _csvRecording;
    private long _csvStartMs;
    private readonly List<string> _csvRows = [];
    private string? _csvGameTag;
    private string? _csvCarTag;

    public long Generation => Interlocked.Read(ref _generation);

    public bool UseImperial
    {
        get { lock (_gate) return _useImperial; }
        set
        {
            lock (_gate)
            {
                if (_useImperial == value) return;
                _useImperial = value;
            }
            BumpGeneration();
        }
    }

    public bool AutoFollow { get { lock (_gate) return _autoFollow; } }
    public string? SelectedSingleDriverId { get { lock (_gate) return _selectedSingleDriverId; } }
    public string? PkDriverAId { get { lock (_gate) return _pkDriverAId; } }
    public string? PkDriverBId { get { lock (_gate) return _pkDriverBId; } }
    public bool IsCsvRecording { get { lock (_gate) return _csvRecording; } }
    public int CsvRecordedRows { get { lock (_gate) return _csvRows.Count; } }

    private void BumpGeneration() => Interlocked.Increment(ref _generation);

    public void SetPrimaryDriverId(string? driverId)
    {
        lock (_gate)
        {
            _primaryDriverId = string.IsNullOrWhiteSpace(driverId) ? null : DriverRegistry.NormalizeDriverId(driverId);
        }
        BumpGeneration();
    }

    public void SelectSingleDriver(string? driverId, bool autoFollow)
    {
        lock (_gate)
        {
            _autoFollow = autoFollow;
            _selectedSingleDriverId = string.IsNullOrWhiteSpace(driverId) ? null : DriverRegistry.NormalizeDriverId(driverId);
            if (!autoFollow && _selectedSingleDriverId is not null)
                _activeSingleDriverId = _selectedSingleDriverId;
        }
        BumpGeneration();
    }

    public void SetPkDrivers(string? driverA, string? driverB)
    {
        lock (_gate)
        {
            _pkDriverAId = string.IsNullOrWhiteSpace(driverA) ? null : DriverRegistry.NormalizeDriverId(driverA);
            _pkDriverBId = string.IsNullOrWhiteSpace(driverB) ? null : DriverRegistry.NormalizeDriverId(driverB);
        }
        BumpGeneration();
    }

    public void SwapPkDrivers()
    {
        lock (_gate)
        {
            (_pkDriverAId, _pkDriverBId) = (_pkDriverBId, _pkDriverAId);
        }
        BumpGeneration();
    }

    public void AutoAssignPkDrivers(IReadOnlyList<DriverSummaryDto> drivers)
    {
        if (drivers.Count == 0)
            return;

        lock (_gate)
        {
            var ids = new List<string>(drivers.Count);
            foreach (DriverSummaryDto d in drivers)
                ids.Add(d.Id);

            if (_pkDriverAId is null || !ids.Contains(_pkDriverAId, StringComparer.OrdinalIgnoreCase))
                _pkDriverAId = ids[0];

            if (_pkDriverBId is null || !ids.Contains(_pkDriverBId, StringComparer.OrdinalIgnoreCase))
            {
                _pkDriverBId = FindOther(ids, _pkDriverAId) ?? ids[0];
            }
            else if (string.Equals(_pkDriverAId, _pkDriverBId, StringComparison.OrdinalIgnoreCase) && ids.Count >= 2)
            {
                string? other = FindOther(ids, _pkDriverAId);
                if (other is not null)
                    _pkDriverBId = other;
            }
        }
        BumpGeneration();
    }

    private static string? FindOther(List<string> ids, string? exclude)
    {
        foreach (string id in ids)
        {
            if (!string.Equals(id, exclude, StringComparison.OrdinalIgnoreCase))
                return id;
        }
        return null;
    }

    public void Ingest(TelemetryPayloadDto payload, long? nowEpochMsOverride = null, long? nowStopwatchTsOverride = null)
    {
        long nowMs = nowEpochMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long nowTs = nowStopwatchTsOverride ?? Stopwatch.GetTimestamp();
        string driverId = DriverRegistry.NormalizeDriverId(payload.DriverId);

        lock (_gate)
        {
            if (!_tracks.TryGetValue(driverId, out DriverTelemetryTrackState? track))
            {
                track = new DriverTelemetryTrackState(driverId);
                _tracks[driverId] = track;
            }

            if (_autoFollow)
            {
                if (_primaryDriverId is null || string.Equals(driverId, _primaryDriverId, StringComparison.OrdinalIgnoreCase))
                    _activeSingleDriverId = driverId;
                else if (_activeSingleDriverId is null)
                    _activeSingleDriverId = driverId;
            }
            else if (string.Equals(driverId, _selectedSingleDriverId, StringComparison.OrdinalIgnoreCase))
            {
                _activeSingleDriverId = driverId;
            }

            if (_pkDriverAId is null)
                _pkDriverAId = driverId;
            else if (_pkDriverBId is null && !string.Equals(driverId, _pkDriverAId, StringComparison.OrdinalIgnoreCase))
                _pkDriverBId = driverId;

            track.Latest = payload;
            track.LastReceivedEpochMs = nowMs;
            track.RecordRateSample(nowTs);

            double speedKph = Math.Max(0.0, payload.Speed);
            if (payload.IsRaceOn && speedKph > track.TopSpeedKph)
                track.TopSpeedKph = speedKph;

            if (payload.IsRaceOn && payload.Smash is { } smash && (smash.VelDiff > 0.25 || smash.Mass > 0.5))
            {
                track.ImpactUntilMs = nowMs + 1500;
                string dv = smash.VelDiff > 0 ? $"{smash.VelDiff:F1}m/s" : "";
                string mass = smash.Mass > 0 ? $"{Math.Round(smash.Mass)}kg" : "";
                track.ImpactText = (dv.Length > 0 && mass.Length > 0)
                    ? $"IMPACT {dv} · {mass}"
                    : $"IMPACT {dv}{mass}";
            }

            if (payload.IsRaceOn && payload.Driving is { } drv)
            {
                double absDrift = Math.Abs(drv.Drift);
                if (absDrift > track.PeakDriftDeg && absDrift <= 90.0)
                    track.PeakDriftDeg = absDrift;
            }

            if (payload.IsRaceOn && payload.Attitude is { } att)
            {
                if (att.Airborne)
                {
                    if (track.AirStartMs == 0)
                        track.AirStartMs = nowMs;
                    track.AirCurrentSec = Math.Max(0.0, (nowMs - track.AirStartMs) / 1000.0);
                    if (track.AirCurrentSec > track.AirBestSec)
                        track.AirBestSec = track.AirCurrentSec;
                }
                else
                {
                    track.AirStartMs = 0;
                    track.AirCurrentSec = 0;
                }
            }

            // 0-100 km/h or 0-60 mph timer
            double targetKph = _useImperial ? 96.5606 : 100.0;
            if (payload.IsRaceOn)
            {
                if (speedKph < 1.2)
                {
                    if (track.AccelPhase != AccelTimerPhase.Running)
                        track.AccelPhase = AccelTimerPhase.Ready;
                }
                else if (track.AccelPhase == AccelTimerPhase.Ready && speedKph >= 1.5 && payload.Throttle > 0.2)
                {
                    track.AccelPhase = AccelTimerPhase.Running;
                    track.AccelStartMs = nowMs;
                }
                else if (track.AccelPhase == AccelTimerPhase.Running)
                {
                    if (speedKph >= targetKph)
                    {
                        track.AccelResultSec = Math.Max(0.01, (nowMs - track.AccelStartMs) / 1000.0);
                        track.AccelPhase = AccelTimerPhase.Done;
                    }
                    else if (nowMs - track.AccelStartMs > 25_000)
                    {
                        track.AccelPhase = AccelTimerPhase.Idle;
                    }
                }
            }

            // G-Force trail
            if (payload.IsRaceOn && payload.G is { } g)
            {
                float lat = (float)Math.Clamp(g.Lat, -3.5, 3.5);
                float lon = (float)Math.Clamp(g.Long, -3.5, 3.5);
                double totalG = double.Hypot(lat, lon);
                if (totalG > track.PeakG && totalG < 5.0)
                    track.PeakG = totalG;
                track.GTrail.Push(new GForceSample(lat, lon));
            }

            // Speed & RPM trace (sampled at ~100ms intervals for smooth 1m/5m/10m history)
            if (nowMs - track.LastTracePushMs >= 100)
            {
                track.LastTracePushMs = nowMs;
                float rpmNorm = payload.MaxRpm > 0
                    ? (float)Math.Clamp((double)payload.Rpm / payload.MaxRpm, 0.0, 1.05)
                    : 0f;
                track.Trace.Push(new TraceSample(nowMs, (float)speedKph, rpmNorm));
            }

            // Track trajectory
            if (payload.IsRaceOn && payload.Pos is { } pos && (pos.X != 0 || pos.Z != 0))
            {
                float x = (float)pos.X;
                float z = (float)pos.Z;
                bool hasLast = track.Track.TryGetLast(out TrackSample last);
                float dist = hasLast ? float.Hypot(x - last.X, z - last.Z) : float.PositiveInfinity;

                if (hasLast && dist > 250f)
                {
                    track.ClearTrack();
                    hasLast = false;
                }

                if (!hasLast || dist >= 2.5f)
                {
                    bool wasFull = track.Track.Count == track.Track.Capacity;
                    track.Track.Push(new TrackSample(x, z, (float)speedKph));
                    if (wasFull)
                        track.RecomputeBounds();
                    else
                        track.TrackBounds = track.TrackBounds.Expand(x, z);
                }
            }

            // Optional CSV recording for the active single driver
            if (_csvRecording && payload.IsRaceOn && string.Equals(driverId, ResolveActiveSingleDriverIdLocked(), StringComparison.OrdinalIgnoreCase))
            {
                AppendCsvRowLocked(payload, nowMs);
            }
        }

        BumpGeneration();
    }

    public void ClearAllTracks()
    {
        lock (_gate)
        {
            foreach (DriverTelemetryTrackState track in _tracks.Values)
                track.ClearTrack();
        }
        BumpGeneration();
    }

    public void ClearPkTracks()
    {
        lock (_gate)
        {
            if (_pkDriverAId is not null && _tracks.TryGetValue(_pkDriverAId, out DriverTelemetryTrackState? a))
                a.ClearTrack();
            if (_pkDriverBId is not null && _tracks.TryGetValue(_pkDriverBId, out DriverTelemetryTrackState? b))
                b.ClearTrack();
        }
        BumpGeneration();
    }

    public void ResetSessionStats(bool clearTrace = false)
    {
        lock (_gate)
        {
            foreach (DriverTelemetryTrackState track in _tracks.Values)
                track.ResetStats(clearTrace);
        }
        BumpGeneration();
    }

    public SingleDriverSnapshot GetSingleSnapshot(long? nowEpochMsOverride = null)
    {
        long nowMs = nowEpochMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            string? id = ResolveActiveSingleDriverIdLocked();
            if (id is null || !_tracks.TryGetValue(id, out DriverTelemetryTrackState? t))
            {
                return new SingleDriverSnapshot(
                    id, null, 0, 0, 0, 0, 0, 0, 0,
                    AccelTimerPhase.Idle, null, null, false, _useImperial, TrackBounds.Empty, 0);
            }

            bool impactActive = t.ImpactUntilMs > nowMs && !string.IsNullOrEmpty(t.ImpactText);
            return new SingleDriverSnapshot(
                t.DriverId,
                t.Latest,
                t.LastReceivedEpochMs,
                t.MeasuredInputHz,
                t.TopSpeedKph,
                t.PeakG,
                t.PeakDriftDeg,
                t.AirCurrentSec,
                t.AirBestSec,
                t.AccelPhase,
                t.AccelResultSec,
                impactActive ? t.ImpactText : null,
                impactActive,
                _useImperial,
                t.TrackBounds,
                t.Track.Count);
        }
    }

    public DualPkSnapshot GetDualPkSnapshot()
    {
        lock (_gate)
        {
            DriverTelemetryTrackState? a = _pkDriverAId is not null && _tracks.TryGetValue(_pkDriverAId, out DriverTelemetryTrackState? ta) ? ta : null;
            DriverTelemetryTrackState? b = _pkDriverBId is not null && _tracks.TryGetValue(_pkDriverBId, out DriverTelemetryTrackState? tb) ? tb : null;

            double speedA = a?.Latest is { } pa ? (_useImperial ? pa.SpeedMph : pa.Speed) : 0.0;
            double speedB = b?.Latest is { } pb ? (_useImperial ? pb.SpeedMph : pb.Speed) : 0.0;

            double? spacing = null;
            if (a?.Latest?.Pos is { } posA && b?.Latest?.Pos is { } posB &&
                (posA.X != 0 || posA.Z != 0) && (posB.X != 0 || posB.Z != 0))
            {
                spacing = double.Hypot(posA.X - posB.X, posA.Z - posB.Z);
            }

            TrackBounds bounds = (a?.TrackBounds ?? TrackBounds.Empty).Merge(b?.TrackBounds ?? TrackBounds.Empty);
            if (a?.Latest?.Pos is { } curA && (curA.X != 0 || curA.Z != 0))
                bounds = bounds.Expand((float)curA.X, (float)curA.Z);
            if (b?.Latest?.Pos is { } curB && (curB.X != 0 || curB.Z != 0))
                bounds = bounds.Expand((float)curB.X, (float)curB.Z);

            return new DualPkSnapshot(
                _pkDriverAId,
                _pkDriverBId,
                a?.Latest,
                b?.Latest,
                a?.LastReceivedEpochMs ?? 0,
                b?.LastReceivedEpochMs ?? 0,
                a?.MeasuredInputHz ?? 0,
                b?.MeasuredInputHz ?? 0,
                a?.TopSpeedKph ?? 0,
                b?.TopSpeedKph ?? 0,
                speedA - speedB,
                spacing,
                _useImperial,
                bounds,
                a?.Track.Count ?? 0,
                b?.Track.Count ?? 0);
        }
    }

    public int CopySingleGTrail(Span<GForceSample> destination)
    {
        lock (_gate)
        {
            string? id = ResolveActiveSingleDriverIdLocked();
            if (id is null || !_tracks.TryGetValue(id, out DriverTelemetryTrackState? t))
                return 0;
            return t.GTrail.CopyTo(destination);
        }
    }

    public int CopySingleTrack(Span<TrackSample> destination, out TrackBounds bounds, out PositionDto? latestPos)
    {
        lock (_gate)
        {
            string? id = ResolveActiveSingleDriverIdLocked();
            if (id is null || !_tracks.TryGetValue(id, out DriverTelemetryTrackState? t))
            {
                bounds = TrackBounds.Empty;
                latestPos = null;
                return 0;
            }
            bounds = t.TrackBounds;
            latestPos = t.Latest?.Pos;
            return t.Track.CopyTo(destination);
        }
    }

    public void CopyDualTracks(
        Span<TrackSample> destA,
        Span<TrackSample> destB,
        out int countA,
        out int countB,
        out TrackBounds unifiedBounds,
        out PositionDto? posA,
        out PositionDto? posB,
        out string labelA,
        out string labelB)
    {
        lock (_gate)
        {
            DriverTelemetryTrackState? a = _pkDriverAId is not null && _tracks.TryGetValue(_pkDriverAId, out DriverTelemetryTrackState? ta) ? ta : null;
            DriverTelemetryTrackState? b = _pkDriverBId is not null && _tracks.TryGetValue(_pkDriverBId, out DriverTelemetryTrackState? tb) ? tb : null;

            countA = a is not null ? a.Track.CopyTo(destA) : 0;
            countB = b is not null ? b.Track.CopyTo(destB) : 0;
            posA = a?.Latest?.Pos;
            posB = b?.Latest?.Pos;
            labelA = a?.Latest?.DriverName ?? _pkDriverAId ?? "A";
            labelB = b?.Latest?.DriverName ?? _pkDriverBId ?? "B";

            TrackBounds bounds = (a?.TrackBounds ?? TrackBounds.Empty).Merge(b?.TrackBounds ?? TrackBounds.Empty);
            if (posA is not null && (posA.X != 0 || posA.Z != 0))
                bounds = bounds.Expand((float)posA.X, (float)posA.Z);
            if (posB is not null && (posB.X != 0 || posB.Z != 0))
                bounds = bounds.Expand((float)posB.X, (float)posB.Z);
            unifiedBounds = bounds;
        }
    }

    public int CopySingleTrace(Span<TraceSample> destination)
    {
        lock (_gate)
        {
            string? id = ResolveActiveSingleDriverIdLocked();
            if (id is null || !_tracks.TryGetValue(id, out DriverTelemetryTrackState? t))
                return 0;
            return t.Trace.CopyTo(destination);
        }
    }

    public void StartCsvRecording()
    {
        lock (_gate)
        {
            _csvRecording = true;
            _csvStartMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _csvRows.Clear();
            _csvGameTag = null;
            _csvCarTag = null;
        }
        BumpGeneration();
    }

    public (bool Saved, string? FilePath, int RowCount) StopCsvRecordingAndSave(string recordingsDirectory)
    {
        List<string> rowsSnapshot;
        string gameTag;
        string carTag;

        lock (_gate)
        {
            _csvRecording = false;
            rowsSnapshot = [.. _csvRows];
            _csvRows.Clear();
            gameTag = _csvGameTag ?? "Forza";
            carTag = _csvCarTag ?? "Telemetry";
        }

        BumpGeneration();
        if (rowsSnapshot.Count == 0)
            return (false, null, 0);

        Directory.CreateDirectory(recordingsDirectory);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string fileName = $"forza_{SanitizeFileToken(gameTag)}_{SanitizeFileToken(carTag)}_{stamp}.csv";
        string fullPath = Path.Combine(recordingsDirectory, fileName);

        var sb = new StringBuilder(rowsSnapshot.Count * 180 + CsvHeader.Length + 8);
        sb.Append(CsvHeader).Append("\r\n");
        foreach (string row in rowsSnapshot)
            sb.Append(row).Append("\r\n");

        File.WriteAllText(fullPath, sb.ToString(), Utf8Bom);
        return (true, fullPath, rowsSnapshot.Count);
    }

    private string? ResolveActiveSingleDriverIdLocked()
    {
        if (!_autoFollow && _selectedSingleDriverId is not null)
            return _selectedSingleDriverId;
        if (_primaryDriverId is not null && _tracks.ContainsKey(_primaryDriverId))
            return _primaryDriverId;
        if (_activeSingleDriverId is not null && _tracks.ContainsKey(_activeSingleDriverId))
            return _activeSingleDriverId;
        foreach (string key in _tracks.Keys)
            return key;
        return null;
    }

    private void AppendCsvRowLocked(TelemetryPayloadDto t, long nowMs)
    {
        if (_csvRows.Count >= MaxCsvRows)
            return;

        _csvGameTag ??= string.IsNullOrWhiteSpace(t.Game) ? "Forza" : t.Game;
        _csvCarTag ??= !string.IsNullOrWhiteSpace(t.CarName) ? t.CarName : (t.CarOrdinal > 0 ? $"Car-{t.CarOrdinal}" : "Unknown");

        double elapsed = Math.Max(0.0, (nowMs - _csvStartMs) / 1000.0);
        double[] tc = t.Tires.TempC.Length >= 4 ? t.Tires.TempC : [0, 0, 0, 0];
        double[] susp = t.Tires.Susp.Length >= 4 ? t.Tires.Susp : [0, 0, 0, 0];
        double[] slip = t.Tires.Slip.Length >= 4 ? t.Tires.Slip : [0, 0, 0, 0];
        double[]? wear = t.Tires.Wear is { Length: >= 4 } ? t.Tires.Wear : null;

        string row = string.Create(CultureInfo.InvariantCulture,
            $"{t.TimeStampMS},{elapsed:F3},{CsvEsc(t.DriverId)},{CsvEsc(t.DriverName)},{CsvEsc(t.Game)},{t.CarOrdinal},{CsvEsc(t.CarName)},{CsvEsc(t.CarClass)},{t.CarPerformanceIndex}," +
            $"{t.LapNumber + 1},{t.RacePosition},{t.CurrentLap},{t.Speed},{t.Rpm},{t.MaxRpm},{CsvEsc(t.Gear)}," +
            $"{t.Throttle},{t.Brake},{t.Clutch},{t.Handbrake},{t.Steer}," +
            $"{t.G.Lat},{t.G.Long},{t.G.Vert}," +
            $"{t.Driving.Drift},{t.Driving.Balance},{t.Driving.Line},{t.Driving.AiBrake},{(t.Driving.AbsLock ? 1 : 0)},{(t.Driving.WheelSpin ? 1 : 0)}," +
            $"{t.Attitude.Pitch},{t.Attitude.Roll},{(t.Attitude.Airborne ? 1 : 0)}," +
            $"{t.PowerKw},{t.Torque},{t.BoostBar},{t.Fuel}," +
            $"{t.Pos.X},{t.Pos.Y},{t.Pos.Z},{t.Pos.Yaw}," +
            $"{tc[0]},{tc[1]},{tc[2]},{tc[3]}," +
            $"{susp[0]},{susp[1]},{susp[2]},{susp[3]}," +
            $"{slip[0]},{slip[1]},{slip[2]},{slip[3]}," +
            $"{(t.Surface.OnRumble ? 1 : 0)},{t.Surface.MaxPuddle}," +
            $"{(wear is not null ? wear[0].ToString(CultureInfo.InvariantCulture) : "")},{(wear is not null ? wear[1].ToString(CultureInfo.InvariantCulture) : "")},{(wear is not null ? wear[2].ToString(CultureInfo.InvariantCulture) : "")},{(wear is not null ? wear[3].ToString(CultureInfo.InvariantCulture) : "")}," +
            $"{(t.TrackOrdinal.HasValue ? t.TrackOrdinal.Value.ToString(CultureInfo.InvariantCulture) : "")}");

        _csvRows.Add(row);
    }

    private static string CsvEsc(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.AsSpan().IndexOfAny(",\"\r\n") < 0) return value;
        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static string SanitizeFileToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        string s = sb.ToString().Trim('-');
        return s.Length > 0 ? s : "Forza";
    }
}
