using System.Buffers.Binary;

namespace ForzaTelemetry.Core;

public sealed record SimulatorCarPreset(
    int CarOrdinal,
    int Fh6Class,
    int Fh6Pi,
    int Fh5Class,
    int Fh5Pi,
    int Drivetrain,
    int Cylinders,
    double MaxRpm,
    double IdleRpm,
    double TopSpeedMps,
    double MaxLatAccel,
    double AccelScale,
    double InitialTrackOffsetMeters,
    byte RacePosition,
    double LateralLineOffsetMeters);

/// <summary>
/// Generates realistic 324-byte Forza Horizon 5 / 6 Dash UDP packets on a closed-loop circuit.
/// Supports distinct car presets so Dual PK simulation runs two genuinely racing cars side-by-side.
/// </summary>
public sealed class TelemetrySimulator
{
    public static readonly SimulatorCarPreset DefaultGt3Rs = new(
        CarOrdinal: 3781, // 2023 Porsche 911 GT3 RS
        Fh6Class: 6, Fh6Pi: 968,
        Fh5Class: 5, Fh5Pi: 928,
        Drivetrain: 1, Cylinders: 6,
        MaxRpm: 9000, IdleRpm: 1150,
        TopSpeedMps: 88.0, MaxLatAccel: 16.2, AccelScale: 1.0,
        InitialTrackOffsetMeters: 0.0, RacePosition: 1, LateralLineOffsetMeters: 0.0);

    public static readonly SimulatorCarPreset RivalHuracanSto = new(
        CarOrdinal: 3672, // 2020 Lamborghini Huracan STO
        Fh6Class: 6, Fh6Pi: 964,
        Fh5Class: 5, Fh5Pi: 924,
        Drivetrain: 2, Cylinders: 10,
        MaxRpm: 8600, IdleRpm: 1100,
        TopSpeedMps: 90.5, MaxLatAccel: 15.6, AccelScale: 1.04,
        InitialTrackOffsetMeters: 18.0, RacePosition: 2, LateralLineOffsetMeters: 5.5);

    private static readonly double[] GearTopSpeed = [0, 21, 33, 45, 58, 71, 84, 96];

    private readonly record struct TrackPoint(double X, double Y, double Z, double S, double Yaw, double Curv);

    private readonly TrackPoint[] _track;
    private readonly double _totalLen;
    private readonly SimulatorCarPreset _preset;
    private readonly double[] _tireTempsF = [156, 156, 162, 162];

    public string Profile { get; set; }
    public double SimTime { get; private set; }
    public double LapTime { get; private set; }
    public double BestLap { get; private set; }
    public double LastLap { get; private set; }
    public int LapNumber { get; private set; }
    public double Distance { get; private set; }
    public double Speed { get; private set; }
    public double Rpm { get; private set; }
    public int Gear { get; private set; }

    private double _trackS;
    private double _shiftCooldown;
    private double _fuel;
    private double _prevSpeed;
    private double _prevSteer;
    private long _startTimestampMs;

    public TelemetrySimulator(string profile = "fh6", SimulatorCarPreset? preset = null)
    {
        Profile = string.Equals(profile, "fh5", StringComparison.OrdinalIgnoreCase) ? "fh5" : "fh6";
        _preset = preset ?? DefaultGt3Rs;
        (_track, _totalLen) = BuildTrack(400);
        Reset();
    }

    public void Reset()
    {
        SimTime = 0;
        LapTime = 0;
        BestLap = 0;
        LastLap = 0;
        LapNumber = 0;
        Distance = 0;
        _trackS = _preset.InitialTrackOffsetMeters;
        Speed = 0;
        Rpm = _preset.IdleRpm + 100;
        Gear = 1;
        _shiftCooldown = 0;
        _fuel = 0.88;
        _tireTempsF[0] = 156;
        _tireTempsF[1] = 156;
        _tireTempsF[2] = 162;
        _tireTempsF[3] = 162;
        _prevSpeed = 0;
        _prevSteer = 0;
        _startTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static (TrackPoint[] Points, double TotalLen) BuildTrack(int samples)
    {
        var pts = new TrackPoint[samples];
        var xs = new double[samples];
        var ys = new double[samples];
        var zs = new double[samples];
        var ss = new double[samples];
        var yaws = new double[samples];

        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / samples * Math.PI * 2.0;
            xs[i] = 420.0 * Math.Cos(t) + 110.0 * Math.Cos(2.0 * t - 0.4) + 55.0 * Math.Sin(3.0 * t + 0.8);
            zs[i] = 290.0 * Math.Sin(t) + 95.0 * Math.Sin(2.0 * t + 0.5) - 45.0 * Math.Cos(3.0 * t - 0.3);
            ys[i] = 185.0 + 14.0 * Math.Sin(t + 0.6) + 6.0 * Math.Cos(2.0 * t);
        }

        double totalLen = 0.0;
        for (int i = 0; i < samples; i++)
        {
            int next = (i + 1) % samples;
            ss[i] = totalLen;
            double dx = xs[next] - xs[i];
            double dz = zs[next] - zs[i];
            totalLen += Math.Sqrt(dx * dx + dz * dz);
            yaws[i] = Math.Atan2(dx, dz);
        }

        for (int i = 0; i < samples; i++)
        {
            int prev = (i - 2 + samples) % samples;
            int next = (i + 2) % samples;
            double dYaw = yaws[next] - yaws[prev];
            while (dYaw > Math.PI) dYaw -= Math.PI * 2.0;
            while (dYaw < -Math.PI) dYaw += Math.PI * 2.0;
            double dx = xs[next] - xs[prev];
            double dz = zs[next] - zs[prev];
            double ds = Math.Sqrt(dx * dx + dz * dz);
            if (ds <= 0.0) ds = 1.0;
            pts[i] = new TrackPoint(xs[i], ys[i], zs[i], ss[i], yaws[i], dYaw / ds);
        }

        return (pts, totalLen);
    }

    private TrackPoint SampleTrack(double s)
    {
        double wrapped = ((s % _totalLen) + _totalLen) % _totalLen;
        int n = _track.Length;
        int lo = 0;
        int hi = n - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_track[mid].S <= wrapped) lo = mid;
            else hi = mid - 1;
        }

        TrackPoint a = _track[lo];
        TrackPoint b = _track[(lo + 1) % n];
        double segLen = lo == n - 1 ? _totalLen - a.S : b.S - a.S;
        double frac = segLen > 0 ? (wrapped - a.S) / segLen : 0.0;

        double dYaw = b.Yaw - a.Yaw;
        while (dYaw > Math.PI) dYaw -= Math.PI * 2.0;
        while (dYaw < -Math.PI) dYaw += Math.PI * 2.0;

        return new TrackPoint(
            a.X + (b.X - a.X) * frac,
            a.Y + (b.Y - a.Y) * frac,
            a.Z + (b.Z - a.Z) * frac,
            wrapped,
            a.Yaw + dYaw * frac,
            a.Curv + (b.Curv - a.Curv) * frac);
    }

    public byte[] Step(double dt = 1.0 / 60.0)
    {
        byte[] buf = new byte[324];
        StepInto(buf, dt);
        return buf;
    }

    public void StepInto(Span<byte> buf, double dt = 1.0 / 60.0)
    {
        if (buf.Length < 324)
            throw new ArgumentException("Destination buffer must be at least 324 bytes", nameof(buf));

        buf.Slice(0, 324).Clear();

        double maxRpm = _preset.MaxRpm;
        double idleRpm = _preset.IdleRpm;

        SimTime += dt;
        LapTime += dt;

        TrackPoint cur = SampleTrack(_trackS);
        TrackPoint ahead1 = SampleTrack(_trackS + 55.0);
        TrackPoint ahead2 = SampleTrack(_trackS + 125.0);
        double maxUpcomingCurv = Math.Max(
            Math.Abs(cur.Curv),
            Math.Max(Math.Abs(ahead1.Curv) * 0.95, Math.Abs(ahead2.Curv) * 0.72));

        // Slight periodic pace modulation for rival cars so PK battles stay lively
        double paceWave = _preset.LateralLineOffsetMeters != 0.0
            ? 1.0 + 0.05 * Math.Sin(SimTime * 0.45)
            : 1.0;

        double targetSpeed = Math.Min(
            _preset.TopSpeedMps * paceWave,
            maxUpcomingCurv > 0.0012 ? Math.Sqrt(_preset.MaxLatAccel * paceWave / maxUpcomingCurv) : _preset.TopSpeedMps * paceWave);

        double throttle;
        double brake;
        double clutch = 0.0;
        const double handbrake = 0.0;

        double speedDiff = targetSpeed - Speed;
        if (speedDiff > 1.5)
        {
            throttle = Math.Min(1.0, 0.35 + speedDiff / 14.0);
            brake = 0.0;
        }
        else if (speedDiff < -2.0)
        {
            throttle = 0.0;
            brake = Math.Min(1.0, (-speedDiff) / 22.0);
        }
        else
        {
            throttle = 0.35;
            brake = 0.0;
        }

        if (SimTime < 0.45)
        {
            throttle = 0.0;
            brake = 0.25;
            Speed = 0.0;
        }

        double accelPower = throttle * (13.8 * _preset.AccelScale - Speed * 0.115);
        double drag = 0.00055 * Speed * Speed + 0.22;
        double brakeDecel = brake * 17.8;
        double accelLong = Math.Clamp(accelPower - drag - brakeDecel, -18.5, 13.5 * _preset.AccelScale);

        _prevSpeed = Speed;
        Speed = Math.Max(0.0, Speed + accelLong * dt);
        double actualAccelLong = (Speed - _prevSpeed) / Math.Max(dt, 1e-4);

        double ds = Speed * dt;
        Distance += ds;
        _trackS += ds;

        if (_trackS >= _totalLen)
        {
            _trackS -= _totalLen;
            LastLap = LapTime;
            if (BestLap == 0.0 || LastLap < BestLap)
                BestLap = LastLap;
            LapTime = 0.0;
            LapNumber++;
        }

        if (_shiftCooldown > 0.0) _shiftCooldown -= dt;

        double GearRatioRpm(int g)
        {
            double frac = Math.Min(1.03, Speed / GearTopSpeed[g]);
            return idleRpm + frac * (maxRpm - idleRpm);
        }

        double targetRpm = GearRatioRpm(Gear);
        if (_shiftCooldown <= 0.0)
        {
            if (targetRpm > maxRpm * 0.965 && Gear < 7 && throttle > 0.3)
            {
                Gear++;
                _shiftCooldown = 0.14;
                clutch = 0.35;
                targetRpm = GearRatioRpm(Gear);
            }
            else if (Gear > 1 && GearRatioRpm(Gear - 1) < maxRpm * 0.78 && Speed < GearTopSpeed[Gear - 1] * 0.85)
            {
                Gear--;
                _shiftCooldown = 0.18;
                clutch = 0.25;
                targetRpm = GearRatioRpm(Gear);
            }
        }

        double idleJitter = Speed < 0.2 ? Math.Sin(SimTime * 19.0) * 18.0 : 0.0;
        Rpm += (targetRpm + idleJitter - Rpm) * Math.Min(1.0, dt * 18.0);
        Rpm = Math.Clamp(Rpm, idleRpm * 0.9, maxRpm * 1.01);

        double rawSteer = Math.Clamp(cur.Curv * 95.0, -1.0, 1.0);
        double steer = _prevSteer + (rawSteer - _prevSteer) * Math.Min(1.0, dt * 10.0);
        _prevSteer = steer;
        double accelLat = Math.Clamp(cur.Curv * Speed * Speed, -18.0, 18.0);

        double rpmNorm = Math.Max(0.0, (Rpm - idleRpm) / (maxRpm - idleRpm));
        double torqueCurve = (320.0 + 185.0 * Math.Sin(Math.Min(1.0, rpmNorm * 1.1) * Math.PI * 0.82)) * _preset.AccelScale;
        double torque = throttle > 0.02 ? torqueCurve * throttle : -35.0 * Math.Min(1.0, Speed / 25.0);
        double power = torque * (Rpm * Math.PI / 30.0);
        double boostPsi = throttle > 0.15
            ? -6.0 + throttle * (12.0 + rpmNorm * 15.0)
            : -10.8 + rpmNorm * 2.5;

        _fuel = Math.Max(0.05, _fuel - (0.00018 + throttle * 0.00055) * dt);

        double loadLat = Math.Abs(accelLat) / 9.81;
        double loadLong = actualAccelLong / 9.81;
        double targetSlipBase = Math.Max(0.0, (loadLat - 1.15) * 0.7) + (brake > 0.85 ? 0.38 : 0.0) + (throttle > 0.92 && Gear <= 2 ? 0.32 : 0.0);

        Span<double> slips =
        [
            Math.Min(1.5, targetSlipBase * (steer > 0 ? 1.1 : 0.75) + brake * 0.22),
            Math.Min(1.5, targetSlipBase * (steer < 0 ? 1.1 : 0.75) + brake * 0.22),
            Math.Min(1.5, targetSlipBase * (steer > 0 ? 1.25 : 0.85) + (throttle > 0.85 && Gear <= 2 ? 0.45 : 0.0)),
            Math.Min(1.5, targetSlipBase * (steer < 0 ? 1.25 : 0.85) + (throttle > 0.85 && Gear <= 2 ? 0.45 : 0.0))
        ];

        double pitchTransfer = -loadLong * 0.14;
        double rollTransfer = accelLat / 9.81 * 0.12;
        double bump = Math.Sin(SimTime * 27.0) * 0.015;
        Span<double> susp =
        [
            Math.Clamp(0.46 + pitchTransfer - rollTransfer + bump, 0.08, 0.95),
            Math.Clamp(0.46 + pitchTransfer + rollTransfer - bump, 0.08, 0.95),
            Math.Clamp(0.48 - pitchTransfer - rollTransfer - bump, 0.08, 0.95),
            Math.Clamp(0.48 - pitchTransfer + rollTransfer + bump, 0.08, 0.95)
        ];

        for (int i = 0; i < 4; i++)
        {
            bool isRear = i >= 2;
            bool isOuter = (i % 2 == 0 && steer > 0) || (i % 2 == 1 && steer < 0);
            double loadFactor = (isOuter ? 1.28 : 0.78) * (isRear ? 1.12 : 0.96);
            double heatRate = loadLat * 3.2 * loadFactor + slips[i] * 9.5 + Speed / 85.0 * 1.4;
            double coolRate = (_tireTempsF[i] - 140.0) * (0.085 + Speed / 90.0 * 0.06);
            _tireTempsF[i] = Math.Clamp(_tireTempsF[i] + (heatRate - coolRate) * dt, 128.0, 248.0);
        }

        double cornerDriftRad = Math.Abs(loadLat) > 0.85
            ? Math.Sign(accelLat) * Math.Min(0.32, (Math.Abs(loadLat) - 0.85) * 0.24)
            : 0.0;
        double localVx = Speed * Math.Sin(cornerDriftRad);
        double localVz = Speed * Math.Cos(cornerDriftRad);

        double frontSlipAng = loadLat * 0.42 + (brake > 0.5 ? 0.22 : 0.0);
        double rearSlipAng = loadLat * 0.46 + (throttle > 0.7 && Math.Abs(steer) > 0.35 ? 0.48 : 0.0);
        bool onCurb = Math.Abs(steer) > 0.55 && Math.Sin(SimTime * 3.1) > 0.55;
        bool inPuddle = Math.Sin(SimTime * 0.65) > 0.92;
        double drivingLine = Math.Clamp(Math.Sin(SimTime * 0.9) * 0.45 + steer * 0.25, -1.0, 1.0);
        double aiBrakeDiff = brake > 0.05 ? Math.Clamp((brake - 0.55) * 1.1, -1.0, 1.0) : 0.0;

        double roadPitch = 0.075 * Math.Cos(_trackS / 110.0);
        double bodyPitch = roadPitch - pitchTransfer * 0.35;
        double bodyRoll = rollTransfer * 0.52;

        // Lateral racing line offset for rival car so the two tracks are visually distinct
        double posX = cur.X + Math.Cos(cur.Yaw) * _preset.LateralLineOffsetMeters;
        double posZ = cur.Z - Math.Sin(cur.Yaw) * _preset.LateralLineOffsetMeters;

        uint tsMs = unchecked((uint)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _startTimestampMs));

        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(4, 4), tsMs);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(8, 4), (float)maxRpm);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(12, 4), (float)idleRpm);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(16, 4), (float)Rpm);

        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(20, 4), (float)accelLat);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(24, 4), (float)(0.35 * Math.Sin(SimTime * 6.5)));
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(28, 4), (float)actualAccelLong);

        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(32, 4), (float)localVx);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(36, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(40, 4), (float)localVz);

        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(56, 4), (float)cur.Yaw);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(60, 4), (float)bodyPitch);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(64, 4), (float)bodyRoll);

        for (int i = 0; i < 4; i++)
        {
            bool isLeft = i % 2 == 0;
            bool isRear = i >= 2;
            int curbHit = onCurb && ((steer > 0 && !isLeft) || (steer < 0 && isLeft)) ? 1 : 0;
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(68 + i * 4, 4), (float)susp[i]);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(84 + i * 4, 4), (float)slips[i]);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(100 + i * 4, 4), (float)(Speed / 0.34));
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(116 + i * 4, 4), curbHit);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(132 + i * 4, 4), inPuddle ? 0.32f : 0f);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(148 + i * 4, 4), curbHit != 0 ? 0.65f : 0.04f);
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(164 + i * 4, 4), (float)(isRear ? rearSlipAng : frontSlipAng));
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(180 + i * 4, 4), (float)(slips[i] * 1.08));
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(196 + i * 4, 4), (float)(susp[i] * 0.14));
        }

        bool isFh6 = string.Equals(Profile, "fh6", StringComparison.OrdinalIgnoreCase);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(212, 4), _preset.CarOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(216, 4), isFh6 ? _preset.Fh6Class : _preset.Fh5Class);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(220, 4), isFh6 ? _preset.Fh6Pi : _preset.Fh5Pi);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(224, 4), _preset.Drivetrain);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(228, 4), _preset.Cylinders);

        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(232, 4), 34);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(236, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(240, 4), 0f);

        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(244, 4), (float)posX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(248, 4), (float)cur.Y);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(252, 4), (float)posZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(256, 4), (float)Speed);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(260, 4), (float)power);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(264, 4), (float)torque);

        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(268 + i * 4, 4), (float)_tireTempsF[i]);

        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(284, 4), (float)boostPsi);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(288, 4), (float)_fuel);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(292, 4), (float)Distance);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(296, 4), (float)BestLap);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(300, 4), (float)LastLap);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(304, 4), (float)LapTime);
        BinaryPrimitives.WriteSingleLittleEndian(buf.Slice(308, 4), (float)SimTime);

        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(312, 2), (ushort)Math.Min(ushort.MaxValue, LapNumber));
        buf[314] = _preset.RacePosition;
        buf[315] = (byte)Math.Clamp((int)Math.Round(throttle * 255.0), 0, 255);
        buf[316] = (byte)Math.Clamp((int)Math.Round(brake * 255.0), 0, 255);
        buf[317] = (byte)Math.Clamp((int)Math.Round(clutch * 255.0), 0, 255);
        buf[318] = (byte)Math.Clamp((int)Math.Round(handbrake * 255.0), 0, 255);
        buf[319] = (byte)Gear;
        buf[320] = unchecked((byte)(sbyte)Math.Clamp((int)Math.Round(steer * 127.0), -127, 127));
        buf[321] = unchecked((byte)(sbyte)Math.Clamp((int)Math.Round(drivingLine * 127.0), -127, 127));
        buf[322] = unchecked((byte)(sbyte)Math.Clamp((int)Math.Round(aiBrakeDiff * 127.0), -127, 127));
    }
}
