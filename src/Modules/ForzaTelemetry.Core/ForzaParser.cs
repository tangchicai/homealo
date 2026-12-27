using System.Buffers.Binary;
using System.Globalization;

namespace ForzaTelemetry.Core;

public readonly record struct PacketFormatMeta(string Format, int DashOffset, bool HasHorizonHeader, bool HasFm23Extra);

public sealed class ParsedTelemetry
{
    public string Format { get; init; } = ForzaParser.FormatSled;
    public string DetectedGame { get; set; } = ForzaParser.FormatSled;
    public int PacketLength { get; init; }

    public bool IsRaceOn { get; init; }
    public uint TimeStampMs { get; init; }

    public double EngineMaxRpm { get; init; }
    public double EngineIdleRpm { get; init; }
    public double CurrentEngineRpm { get; init; }

    public double AccelerationX { get; init; }
    public double AccelerationY { get; init; }
    public double AccelerationZ { get; init; }
    public double GForceLat { get; init; }
    public double GForceVert { get; init; }
    public double GForceLong { get; init; }

    public double VelocityX { get; init; }
    public double VelocityY { get; init; }
    public double VelocityZ { get; init; }

    public double AngularVelocityX { get; init; }
    public double AngularVelocityY { get; init; }
    public double AngularVelocityZ { get; init; }

    public double Yaw { get; init; }
    public double Pitch { get; init; }
    public double Roll { get; init; }

    public double NormalizedSuspensionTravelFrontLeft { get; init; }
    public double NormalizedSuspensionTravelFrontRight { get; init; }
    public double NormalizedSuspensionTravelRearLeft { get; init; }
    public double NormalizedSuspensionTravelRearRight { get; init; }

    public double TireSlipRatioFrontLeft { get; init; }
    public double TireSlipRatioFrontRight { get; init; }
    public double TireSlipRatioRearLeft { get; init; }
    public double TireSlipRatioRearRight { get; init; }

    public double WheelRotationSpeedFrontLeft { get; init; }
    public double WheelRotationSpeedFrontRight { get; init; }
    public double WheelRotationSpeedRearLeft { get; init; }
    public double WheelRotationSpeedRearRight { get; init; }

    public int WheelOnRumbleStripFrontLeft { get; init; }
    public int WheelOnRumbleStripFrontRight { get; init; }
    public int WheelOnRumbleStripRearLeft { get; init; }
    public int WheelOnRumbleStripRearRight { get; init; }

    public double WheelInPuddleDepthFrontLeft { get; init; }
    public double WheelInPuddleDepthFrontRight { get; init; }
    public double WheelInPuddleDepthRearLeft { get; init; }
    public double WheelInPuddleDepthRearRight { get; init; }

    public double SurfaceRumbleFrontLeft { get; init; }
    public double SurfaceRumbleFrontRight { get; init; }
    public double SurfaceRumbleRearLeft { get; init; }
    public double SurfaceRumbleRearRight { get; init; }

    public double TireSlipAngleFrontLeft { get; init; }
    public double TireSlipAngleFrontRight { get; init; }
    public double TireSlipAngleRearLeft { get; init; }
    public double TireSlipAngleRearRight { get; init; }

    public double TireCombinedSlipFrontLeft { get; init; }
    public double TireCombinedSlipFrontRight { get; init; }
    public double TireCombinedSlipRearLeft { get; init; }
    public double TireCombinedSlipRearRight { get; init; }

    public double SuspensionTravelMetersFrontLeft { get; init; }
    public double SuspensionTravelMetersFrontRight { get; init; }
    public double SuspensionTravelMetersRearLeft { get; init; }
    public double SuspensionTravelMetersRearRight { get; init; }

    public int Ordinal { get; init; }
    public int CarClass { get; init; }
    public string CarClassText { get; set; } = "-";
    public int CarPerformanceIndex { get; init; }
    public int DrivetrainType { get; init; }
    public int NumOfCylinders { get; init; }

    // Horizon 12-byte extension block (@232..243, officially specified in FH6)
    public uint CarGroup { get; set; }
    public double SmashableVelDiff { get; set; }
    public double SmashableMass { get; set; }

    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public double PositionZ { get; set; }

    public double Speed { get; set; }
    public double SpeedKph { get; set; }
    public double SpeedMph { get; set; }
    public double Power { get; set; }
    public double PowerKw { get; set; }
    public double PowerHp { get; set; }
    public double Torque { get; set; }

    public double TireTempFrontLeft { get; set; }
    public double TireTempFrontRight { get; set; }
    public double TireTempRearLeft { get; set; }
    public double TireTempRearRight { get; set; }

    public double TireTempCFrontLeft { get; set; }
    public double TireTempCFrontRight { get; set; }
    public double TireTempCRearLeft { get; set; }
    public double TireTempCRearRight { get; set; }

    public double Boost { get; set; }
    public double BoostBar { get; set; }
    public double Fuel { get; set; }
    public double DistanceTraveled { get; set; }
    public double BestLap { get; set; }
    public double LastLap { get; set; }
    public double CurrentLap { get; set; }
    public double CurrentRaceTime { get; set; }

    public int LapNumber { get; set; }
    public int RacePosition { get; set; }
    public byte ThrottleRaw { get; set; }
    public byte BrakeRaw { get; set; }
    public byte ClutchRaw { get; set; }
    public byte HandbrakeRaw { get; set; }
    public byte GearRaw { get; set; } = 11;
    public sbyte SteerRaw { get; set; }
    public sbyte NormalizedDrivingLineRaw { get; set; }
    public sbyte NormalizedAIBrakeDifferenceRaw { get; set; }

    public double Throttle { get; set; }
    public double Brake { get; set; }
    public double Clutch { get; set; }
    public double Handbrake { get; set; }
    public int Gear { get; set; }
    public string GearText { get; set; } = "N";
    public double Steer { get; set; }
    public double NormalizedDrivingLine { get; set; }
    public double NormalizedAIBrakeDifference { get; set; }

    // FM2023 extra fields (null for other games)
    public double? TireWearFrontLeft { get; set; }
    public double? TireWearFrontRight { get; set; }
    public double? TireWearRearLeft { get; set; }
    public double? TireWearRearRight { get; set; }
    public int? TrackOrdinal { get; set; }

    // Derived dynamics & attitude
    public double PitchDeg { get; set; }
    public double RollDeg { get; set; }
    public double YawDeg { get; set; }
    public double DriftAngleDeg { get; set; }
    public double HandlingBalance { get; set; }
    public bool AbsLock { get; set; }
    public bool WheelSpin { get; set; }
    public bool IsAirborne { get; set; }
    public bool OnRumbleStrip { get; set; }
    public double MaxPuddleDepth { get; set; }
    public double MaxSurfaceRumble { get; set; }
}

public static class ForzaParser
{
    public const double Gravity = 9.80665;
    public const double RadToDeg = 180.0 / Math.PI;

    public const string FormatSled = "SLED";
    public const string FormatFm7 = "FM7";
    public const string FormatFh = "FH4/FH5/FH6";
    public const string FormatFm23 = "FM23";

    public static readonly string[] GameProfiles = ["auto", "fh6", "fh5", "fh4", "fm"];

    public static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;

    public static string NormalizeGameProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
            return "auto";

        return profile.Trim().ToLowerInvariant() switch
        {
            "fh6" => "fh6",
            "fh5" => "fh5",
            "fh4" => "fh4",
            "fm" => "fm",
            _ => "auto"
        };
    }

    public static double SafeFloat(ReadOnlySpan<byte> buffer, int offset)
    {
        float v = BinaryPrimitives.ReadSingleLittleEndian(buffer.Slice(offset, 4));
        return float.IsFinite(v) ? v : 0.0;
    }

    public static double FToC(double f)
    {
        if (!double.IsFinite(f) || f == 0.0)
            return 0.0;

        return (f - 32.0) * (5.0 / 9.0);
    }

    public static double PsiToBar(double psi) => psi * 0.0689475729;

    public static PacketFormatMeta? DetectPacketFormat(int length) => length switch
    {
        >= 331 => new PacketFormatMeta(FormatFm23, 232, false, true),
        >= 323 => new PacketFormatMeta(FormatFh, 244, true, false),
        >= 311 => new PacketFormatMeta(FormatFm7, 232, false, false),
        >= 232 => new PacketFormatMeta(FormatSled, -1, false, false),
        _ => null
    };

    public static string InferHorizonGame(ParsedTelemetry p, string? gameProfile = "auto", bool stickyFh6 = false)
    {
        string profile = NormalizeGameProfile(gameProfile);
        if (profile is "fh6") return "FH6";
        if (profile is "fh5") return "FH5";
        if (profile is "fh4") return "FH4";
        if (profile is "fm") return p.Format == FormatFm23 ? "FM23" : "FM7";

        if (p.Format == FormatFm23) return "FM23";
        if (p.Format == FormatFm7) return "FM7";
        if (p.Format == FormatSled) return "SLED";

        int pi = p.CarPerformanceIndex;
        int cls = p.CarClass;

        bool isFh6Signal =
            cls == 7 ||
            (cls == 6 && pi > 0 && pi < 999) ||
            (cls == 5 && pi > 0 && pi <= 900) ||
            (cls == 4 && pi > 0 && pi <= 800) ||
            (p.SmashableMass > 0 && p.SmashableMass < 1e6) ||
            (p.SmashableVelDiff > 0 && p.SmashableVelDiff < 500);

        return isFh6Signal || stickyFh6 ? "FH6" : "FH5/FH6";
    }

    public static ParsedTelemetry Parse(ReadOnlySpan<byte> buffer, string? gameProfile = "auto", bool stickyFh6 = false)
    {
        if (DetectPacketFormat(buffer.Length) is not { } meta)
            throw new ArgumentOutOfRangeException(nameof(buffer), $"Invalid packet length: {buffer.Length} (expected >= 232)");

        string normalizedProfile = NormalizeGameProfile(gameProfile);

        bool isRaceOn = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(0, 4)) == 1;
        uint timeStampMs = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4, 4));

        double engineMaxRpm = SafeFloat(buffer, 8);
        double engineIdleRpm = SafeFloat(buffer, 12);
        double currentEngineRpm = SafeFloat(buffer, 16);

        double accX = SafeFloat(buffer, 20);
        double accY = SafeFloat(buffer, 24);
        double accZ = SafeFloat(buffer, 28);

        double velX = SafeFloat(buffer, 32);
        double velY = SafeFloat(buffer, 36);
        double velZ = SafeFloat(buffer, 40);

        double angVelX = SafeFloat(buffer, 44);
        double angVelY = SafeFloat(buffer, 48);
        double angVelZ = SafeFloat(buffer, 52);

        double yaw = SafeFloat(buffer, 56);
        double pitch = SafeFloat(buffer, 60);
        double roll = SafeFloat(buffer, 64);

        double suspFl = SafeFloat(buffer, 68);
        double suspFr = SafeFloat(buffer, 72);
        double suspRl = SafeFloat(buffer, 76);
        double suspRr = SafeFloat(buffer, 80);

        double slipRatioFl = SafeFloat(buffer, 84);
        double slipRatioFr = SafeFloat(buffer, 88);
        double slipRatioRl = SafeFloat(buffer, 92);
        double slipRatioRr = SafeFloat(buffer, 96);

        double wheelSpeedFl = SafeFloat(buffer, 100);
        double wheelSpeedFr = SafeFloat(buffer, 104);
        double wheelSpeedRl = SafeFloat(buffer, 108);
        double wheelSpeedRr = SafeFloat(buffer, 112);

        int rumbleFl = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(116, 4));
        int rumbleFr = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(120, 4));
        int rumbleRl = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(124, 4));
        int rumbleRr = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(128, 4));

        double puddleFl = SafeFloat(buffer, 132);
        double puddleFr = SafeFloat(buffer, 136);
        double puddleRl = SafeFloat(buffer, 140);
        double puddleRr = SafeFloat(buffer, 144);

        double surfaceRumbleFl = SafeFloat(buffer, 148);
        double surfaceRumbleFr = SafeFloat(buffer, 152);
        double surfaceRumbleRl = SafeFloat(buffer, 156);
        double surfaceRumbleRr = SafeFloat(buffer, 160);

        double slipAngleFl = SafeFloat(buffer, 164);
        double slipAngleFr = SafeFloat(buffer, 168);
        double slipAngleRl = SafeFloat(buffer, 172);
        double slipAngleRr = SafeFloat(buffer, 176);

        double combinedSlipFl = SafeFloat(buffer, 180);
        double combinedSlipFr = SafeFloat(buffer, 184);
        double combinedSlipRl = SafeFloat(buffer, 188);
        double combinedSlipRr = SafeFloat(buffer, 192);

        double suspMetersFl = SafeFloat(buffer, 196);
        double suspMetersFr = SafeFloat(buffer, 200);
        double suspMetersRl = SafeFloat(buffer, 204);
        double suspMetersRr = SafeFloat(buffer, 208);

        int ordinal = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(212, 4));
        int carClass = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(216, 4));
        int carPi = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(220, 4));
        int drivetrain = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(224, 4));
        int numCylinders = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(228, 4));

        var p = new ParsedTelemetry
        {
            Format = meta.Format,
            DetectedGame = meta.Format,
            PacketLength = buffer.Length,

            IsRaceOn = isRaceOn,
            TimeStampMs = timeStampMs,

            EngineMaxRpm = engineMaxRpm,
            EngineIdleRpm = engineIdleRpm,
            CurrentEngineRpm = currentEngineRpm,

            AccelerationX = accX,
            AccelerationY = accY,
            AccelerationZ = accZ,
            GForceLat = accX / Gravity,
            GForceVert = accY / Gravity,
            GForceLong = accZ / Gravity,

            VelocityX = velX,
            VelocityY = velY,
            VelocityZ = velZ,

            AngularVelocityX = angVelX,
            AngularVelocityY = angVelY,
            AngularVelocityZ = angVelZ,

            Yaw = yaw,
            Pitch = pitch,
            Roll = roll,

            NormalizedSuspensionTravelFrontLeft = suspFl,
            NormalizedSuspensionTravelFrontRight = suspFr,
            NormalizedSuspensionTravelRearLeft = suspRl,
            NormalizedSuspensionTravelRearRight = suspRr,

            TireSlipRatioFrontLeft = slipRatioFl,
            TireSlipRatioFrontRight = slipRatioFr,
            TireSlipRatioRearLeft = slipRatioRl,
            TireSlipRatioRearRight = slipRatioRr,

            WheelRotationSpeedFrontLeft = wheelSpeedFl,
            WheelRotationSpeedFrontRight = wheelSpeedFr,
            WheelRotationSpeedRearLeft = wheelSpeedRl,
            WheelRotationSpeedRearRight = wheelSpeedRr,

            WheelOnRumbleStripFrontLeft = rumbleFl,
            WheelOnRumbleStripFrontRight = rumbleFr,
            WheelOnRumbleStripRearLeft = rumbleRl,
            WheelOnRumbleStripRearRight = rumbleRr,

            WheelInPuddleDepthFrontLeft = puddleFl,
            WheelInPuddleDepthFrontRight = puddleFr,
            WheelInPuddleDepthRearLeft = puddleRl,
            WheelInPuddleDepthRearRight = puddleRr,

            SurfaceRumbleFrontLeft = surfaceRumbleFl,
            SurfaceRumbleFrontRight = surfaceRumbleFr,
            SurfaceRumbleRearLeft = surfaceRumbleRl,
            SurfaceRumbleRearRight = surfaceRumbleRr,

            TireSlipAngleFrontLeft = slipAngleFl,
            TireSlipAngleFrontRight = slipAngleFr,
            TireSlipAngleRearLeft = slipAngleRl,
            TireSlipAngleRearRight = slipAngleRr,

            TireCombinedSlipFrontLeft = combinedSlipFl,
            TireCombinedSlipFrontRight = combinedSlipFr,
            TireCombinedSlipRearLeft = combinedSlipRl,
            TireCombinedSlipRearRight = combinedSlipRr,

            SuspensionTravelMetersFrontLeft = suspMetersFl,
            SuspensionTravelMetersFrontRight = suspMetersFr,
            SuspensionTravelMetersRearLeft = suspMetersRl,
            SuspensionTravelMetersRearRight = suspMetersRr,

            Ordinal = ordinal,
            CarClass = carClass,
            CarPerformanceIndex = carPi,
            DrivetrainType = drivetrain,
            NumOfCylinders = numCylinders,

            Speed = Math.Sqrt(velX * velX + velY * velY + velZ * velZ)
        };

        if (meta.HasHorizonHeader)
        {
            p.CarGroup = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(232, 4));
            p.SmashableVelDiff = SafeFloat(buffer, 236);
            p.SmashableMass = SafeFloat(buffer, 240);
        }

        if (meta.DashOffset >= 0)
        {
            int d = meta.DashOffset;
            p.PositionX = SafeFloat(buffer, d);
            p.PositionY = SafeFloat(buffer, d + 4);
            p.PositionZ = SafeFloat(buffer, d + 8);

            p.Speed = Math.Max(0.0, SafeFloat(buffer, d + 12));
            p.Power = SafeFloat(buffer, d + 16);
            p.Torque = SafeFloat(buffer, d + 20);

            p.TireTempFrontLeft = SafeFloat(buffer, d + 24);
            p.TireTempFrontRight = SafeFloat(buffer, d + 28);
            p.TireTempRearLeft = SafeFloat(buffer, d + 32);
            p.TireTempRearRight = SafeFloat(buffer, d + 36);

            p.TireTempCFrontLeft = FToC(p.TireTempFrontLeft);
            p.TireTempCFrontRight = FToC(p.TireTempFrontRight);
            p.TireTempCRearLeft = FToC(p.TireTempRearLeft);
            p.TireTempCRearRight = FToC(p.TireTempRearRight);

            p.Boost = SafeFloat(buffer, d + 40);
            p.BoostBar = PsiToBar(p.Boost);
            p.Fuel = Clamp(SafeFloat(buffer, d + 44), 0.0, 1.0);
            p.DistanceTraveled = SafeFloat(buffer, d + 48);
            p.BestLap = SafeFloat(buffer, d + 52);
            p.LastLap = SafeFloat(buffer, d + 56);
            p.CurrentLap = SafeFloat(buffer, d + 60);
            p.CurrentRaceTime = SafeFloat(buffer, d + 64);

            p.LapNumber = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(d + 68, 2));
            p.RacePosition = buffer[d + 70];
            p.ThrottleRaw = buffer[d + 71];
            p.BrakeRaw = buffer[d + 72];
            p.ClutchRaw = buffer[d + 73];
            p.HandbrakeRaw = buffer[d + 74];
            p.GearRaw = buffer[d + 75];
            p.SteerRaw = unchecked((sbyte)buffer[d + 76]);
            p.NormalizedDrivingLineRaw = unchecked((sbyte)buffer[d + 77]);
            p.NormalizedAIBrakeDifferenceRaw = unchecked((sbyte)buffer[d + 78]);
        }

        if (meta.HasFm23Extra)
        {
            p.TireWearFrontLeft = Clamp(SafeFloat(buffer, 311), 0.0, 1.0);
            p.TireWearFrontRight = Clamp(SafeFloat(buffer, 315), 0.0, 1.0);
            p.TireWearRearLeft = Clamp(SafeFloat(buffer, 319), 0.0, 1.0);
            p.TireWearRearRight = Clamp(SafeFloat(buffer, 323), 0.0, 1.0);
            p.TrackOrdinal = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(327, 4));
        }

        p.DetectedGame = InferHorizonGame(p, normalizedProfile, stickyFh6);
        p.CarClassText = CarClassToText(p.CarClass, p.DetectedGame == "FH6" ? "fh6" : normalizedProfile, p.CarPerformanceIndex);

        p.SpeedKph = p.Speed * 3.6;
        p.SpeedMph = p.Speed * 2.23693629;
        p.PowerKw = p.Power / 1000.0;
        p.PowerHp = p.Power / 745.699872;

        p.Throttle = p.ThrottleRaw / 255.0;
        p.Brake = p.BrakeRaw / 255.0;
        p.Clutch = p.ClutchRaw / 255.0;
        p.Handbrake = p.HandbrakeRaw / 255.0;

        p.Gear = p.GearRaw;
        p.GearText = GearToText(p.GearRaw, p.IsRaceOn);
        p.Steer = Clamp(p.SteerRaw / 127.0, -1.0, 1.0);
        p.NormalizedDrivingLine = Clamp(p.NormalizedDrivingLineRaw / 127.0, -1.0, 1.0);
        p.NormalizedAIBrakeDifference = Clamp(p.NormalizedAIBrakeDifferenceRaw / 127.0, -1.0, 1.0);

        p.PitchDeg = p.Pitch * RadToDeg;
        p.RollDeg = p.Roll * RadToDeg;
        p.YawDeg = p.Yaw * RadToDeg;

        p.DriftAngleDeg = p.IsRaceOn && p.Speed > 3.0 && p.VelocityZ > 1.0
            ? Clamp(Math.Atan2(p.VelocityX, p.VelocityZ) * RadToDeg, -90.0, 90.0)
            : 0.0;

        double frontSlipAngle = (Math.Abs(p.TireSlipAngleFrontLeft) + Math.Abs(p.TireSlipAngleFrontRight)) * 0.5;
        double rearSlipAngle = (Math.Abs(p.TireSlipAngleRearLeft) + Math.Abs(p.TireSlipAngleRearRight)) * 0.5;
        p.HandlingBalance = p.IsRaceOn && p.Speed > 5.0 && (frontSlipAngle > 0.08 || rearSlipAngle > 0.08)
            ? Clamp((rearSlipAngle - frontSlipAngle) * 1.25, -1.0, 1.0)
            : 0.0;

        double maxFrontSlipRatio = Math.Max(Math.Abs(p.TireSlipRatioFrontLeft), Math.Abs(p.TireSlipRatioFrontRight));
        double maxRearSlipRatio = Math.Max(Math.Abs(p.TireSlipRatioRearLeft), Math.Abs(p.TireSlipRatioRearRight));
        p.AbsLock = p.IsRaceOn && p.Brake > 0.15 && maxFrontSlipRatio > 1.0;
        p.WheelSpin = p.IsRaceOn && p.Throttle > 0.2 && Math.Max(maxFrontSlipRatio, maxRearSlipRatio) > 1.05;

        double maxSusp = Math.Max(
            Math.Max(p.NormalizedSuspensionTravelFrontLeft, p.NormalizedSuspensionTravelFrontRight),
            Math.Max(p.NormalizedSuspensionTravelRearLeft, p.NormalizedSuspensionTravelRearRight));
        p.IsAirborne = p.IsRaceOn && p.Speed > 5.0 && maxSusp < 0.03;

        p.OnRumbleStrip =
            p.WheelOnRumbleStripFrontLeft != 0 ||
            p.WheelOnRumbleStripFrontRight != 0 ||
            p.WheelOnRumbleStripRearLeft != 0 ||
            p.WheelOnRumbleStripRearRight != 0;

        p.MaxPuddleDepth = Math.Max(
            Math.Max(p.WheelInPuddleDepthFrontLeft, p.WheelInPuddleDepthFrontRight),
            Math.Max(p.WheelInPuddleDepthRearLeft, p.WheelInPuddleDepthRearRight));

        p.MaxSurfaceRumble = Math.Max(
            Math.Max(p.SurfaceRumbleFrontLeft, p.SurfaceRumbleFrontRight),
            Math.Max(p.SurfaceRumbleRearLeft, p.SurfaceRumbleRearRight));

        return p;
    }

    public static string GearToText(int gearRaw, bool isRaceOn = true)
    {
        if (!isRaceOn) return "N";
        if (gearRaw == 0) return "R";
        if (gearRaw == 11) return "N";
        return gearRaw is > 0 and <= 10 ? gearRaw.ToString(CultureInfo.InvariantCulture) : "-";
    }

    public static string CarClassToText(int value, string? gameProfile = "auto", int pi = 0)
    {
        string profile = NormalizeGameProfile(gameProfile);
        return value switch
        {
            0 => "D",
            1 => "C",
            2 => "B",
            3 => "A",
            4 => "S1",
            5 => "S2",
            6 => profile switch
            {
                "fh6" => "R",
                "fh5" or "fh4" => "X",
                _ => pi is > 0 and < 999 ? "R" : "X"
            },
            7 => "X",
            _ => "-"
        };
    }

    public static string DrivetrainToText(int value) => value switch
    {
        0 => "FWD",
        1 => "RWD",
        2 => "AWD",
        _ => "-"
    };
}
