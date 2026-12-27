using System.Text.Json.Serialization;

namespace ForzaTelemetry.Core;

public sealed record CarInfoDto(int Ordinal, string Name, bool IsCustom);

public sealed record CarDbStatsDto(int BuiltinCount, int CustomCount, int TotalCount);

public sealed record CarStatsResponseDto(int BuiltinCount, int CustomCount, int TotalCount, Dictionary<string, string> Custom);

public sealed record CarLookupResponseDto(int Ordinal, CarInfoDto? Info);

public sealed record CarMutationResponseDto(bool Ok, CarInfoDto? Info, CarDbStatsDto Stats);

public sealed record CarUpdatedEventDto(int Ordinal, CarInfoDto? Info, CarDbStatsDto Stats);

public sealed record CaptureStatusDto(bool Active, string? FileName, long PacketCount, long BytesWritten, long DurationMs);

public sealed record CaptureStatusResponseDto(bool Ok, CaptureStatusDto Capture);

#pragma warning disable CA1720 // Wire protocol JSON field name must remain "long" for FH6 compatibility
public sealed record GForceDto(double Lat, double Long, double Vert);
#pragma warning restore CA1720

public sealed record DrivingDto(double Drift, double Balance, double Line, double AiBrake, bool AbsLock, bool WheelSpin);

public sealed record AttitudeDto(double Pitch, double Roll, bool Airborne);

public sealed record SurfaceDto(int[] Rumble, double[] Puddle, bool OnRumble, double MaxPuddle, double[] RumbleIntensity);

public sealed record TiresDto(
    double[] TempC,
    double[] TempF,
    double[] Slip,
    double[] SlipRatio,
    double[] SlipAngle,
    double[] WheelSpeed,
    double[] Susp,
    double[]? Wear);

public sealed record PositionDto(double X, double Y, double Z, double Yaw);

public sealed record SmashDto(double VelDiff, double Mass);

public sealed class TelemetryPayloadDto
{
    public string DriverId { get; set; } = "127.0.0.1";
    public string DriverName { get; set; } = "127.0.0.1";

    public bool IsRaceOn { get; init; }
    public bool IsDemo { get; init; }
    public string GameProfile { get; init; } = "auto";
    public string Game { get; init; } = "";
    public string Format { get; init; } = "";
    public int Hz { get; init; }
    public uint TimeStampMS { get; init; }

    public int Rpm { get; init; }
    public int MaxRpm { get; init; }
    public int IdleRpm { get; init; }

    public double Speed { get; init; }
    public double SpeedMps { get; init; }
    public double SpeedMph { get; init; }

    public int Power { get; init; }
    public double PowerKw { get; init; }
    public int PowerHp { get; init; }
    public int Torque { get; init; }
    public double Boost { get; init; }
    public double BoostBar { get; init; }
    public double Fuel { get; init; }

    public double DistanceTraveled { get; init; }
    public double BestLap { get; init; }
    public double LastLap { get; init; }
    public double CurrentLap { get; init; }
    public double CurrentRaceTime { get; init; }
    public int LapNumber { get; init; }
    public int RacePosition { get; init; }

    public double Throttle { get; init; }
    public double Brake { get; init; }
    public double Clutch { get; init; }
    public double Handbrake { get; init; }

    public string Gear { get; init; } = "N";
    public int GearRaw { get; init; }
    public double Steer { get; init; }

    public GForceDto G { get; init; } = new(0, 0, 0);
    public DrivingDto Driving { get; init; } = new(0, 0, 0, 0, false, false);
    public AttitudeDto Attitude { get; init; } = new(0, 0, false);
    public SurfaceDto Surface { get; init; } = new([0, 0, 0, 0], [0, 0, 0, 0], false, 0, [0, 0, 0, 0]);
    public int? TrackOrdinal { get; init; }
    public TiresDto Tires { get; init; } = new([0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], null);
    public PositionDto Pos { get; init; } = new(0, 0, 0, 0);

    public uint CarGroup { get; init; }
    public SmashDto Smash { get; init; } = new(0, 0);

    public int CarOrdinal { get; init; }
    public string? CarName { get; set; }
    public bool CarNameCustom { get; set; }
    public string CarClass { get; init; } = "-";
    public int CarClassRaw { get; init; }
    public int CarPerformanceIndex { get; init; }
    public string Drivetrain { get; init; } = "-";
    public int NumOfCylinders { get; init; }
}

public sealed record DriverSummaryDto(
    string Id,
    string Name,
    bool HasCustomName,
    bool IsDemo,
    bool Online,
    bool IsRaceOn,
    string? Game,
    string? Format,
    int CarOrdinal,
    string? CarName,
    string CarClass,
    int CarPerformanceIndex,
    double Speed,
    double SpeedMph,
    string Gear,
    int LapNumber,
    double BestLap,
    double TopSpeed,
    int Hz,
    long LastSeenAgoMs);

public sealed record DriversListEventDto(
    List<DriverSummaryDto> Drivers,
    string? PrimaryDriverId,
    Dictionary<string, string> Aliases);

public sealed record ServerInfoDto(
    int UdpPort,
    int[] UdpPorts,
    int WebPort,
    int TargetHz,
    int UdpHz,
    bool UdpActive,
    int? LastUdpPort,
    string? LastFormat,
    string? LastDetectedGame,
    string GameProfile,
    string[] AvailableProfiles,
    bool DemoActive,
    bool DemoDual,
    bool LanControl,
    CaptureStatusDto Capture,
    CarDbStatsDto CarDb,
    string[] LanUrls,
    int DriverCount,
    int OnlineDriverCount,
    string? PrimaryDriverId);

public sealed record ApiStatusDto(
    int UdpPort,
    int[] UdpPorts,
    int WebPort,
    int TargetHz,
    int UdpHz,
    bool UdpActive,
    int? LastUdpPort,
    string? LastFormat,
    string? LastDetectedGame,
    string GameProfile,
    string[] AvailableProfiles,
    bool DemoActive,
    bool DemoDual,
    bool LanControl,
    CaptureStatusDto Capture,
    CarDbStatsDto CarDb,
    string[] LanUrls,
    int DriverCount,
    int OnlineDriverCount,
    string? PrimaryDriverId,
    int Clients,
    long UdpPacketsTotal,
    string? LastSource);

public sealed record ErrorResponseDto(bool Ok, string Error);

public sealed record ControlDeniedDto(string Action, string Message);

public sealed record DemoRequestDto(bool? Enabled, bool? Dual);

public sealed record DemoResponseDto(bool DemoActive, bool DemoDual);

public sealed record ProfileRequestDto(string? Profile);

public sealed record ProfileResponseDto(string GameProfile);

public sealed record WsHzRequestDto(int TargetHz);

public sealed record WsHzResponseDto(int TargetHz);

public sealed record CaptureStartRequestDto(string? Name);

public sealed record CarCustomRequestDto(int Ordinal, string? Name);

public sealed record DriverAliasRequestDto(string? Id, string? Name);

public sealed record DriverAliasResponseDto(bool Ok, string Id, string Name, bool HasCustomName, Dictionary<string, string> Aliases);

public sealed record DriversApiResponseDto(bool Ok, List<DriverSummaryDto> Drivers, string? PrimaryDriverId, Dictionary<string, string> Aliases);

public sealed record CaptureInspectSummaryDto(
    string? File,
    int Version,
    string? RecordedAt,
    int PacketCount,
    long DurationMs,
    double AvgHz,
    int[] Ports,
    int[] PacketSizes,
    string[] Formats,
    string[] DetectedGames,
    int[] CarOrdinals,
    double SampledRaceOnRatio,
    bool Truncated);

public sealed record WsOutboundMessage<T>(string Type, T Data);

public sealed class WsInboundMessage
{
    public string? Type { get; set; }
    public string[]? Drivers { get; set; }
    public bool? Enabled { get; set; }
    public bool? Dual { get; set; }
    public string? Profile { get; set; }
    public int? TargetHz { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(CarInfoDto))]
[JsonSerializable(typeof(CarDbStatsDto))]
[JsonSerializable(typeof(CarStatsResponseDto))]
[JsonSerializable(typeof(CarLookupResponseDto))]
[JsonSerializable(typeof(CarMutationResponseDto))]
[JsonSerializable(typeof(CarUpdatedEventDto))]
[JsonSerializable(typeof(CaptureStatusDto))]
[JsonSerializable(typeof(CaptureStatusResponseDto))]
[JsonSerializable(typeof(TelemetryPayloadDto))]
[JsonSerializable(typeof(DriverSummaryDto))]
[JsonSerializable(typeof(DriversListEventDto))]
[JsonSerializable(typeof(ServerInfoDto))]
[JsonSerializable(typeof(ApiStatusDto))]
[JsonSerializable(typeof(ErrorResponseDto))]
[JsonSerializable(typeof(ControlDeniedDto))]
[JsonSerializable(typeof(DemoRequestDto))]
[JsonSerializable(typeof(DemoResponseDto))]
[JsonSerializable(typeof(ProfileRequestDto))]
[JsonSerializable(typeof(ProfileResponseDto))]
[JsonSerializable(typeof(WsHzRequestDto))]
[JsonSerializable(typeof(WsHzResponseDto))]
[JsonSerializable(typeof(CaptureStartRequestDto))]
[JsonSerializable(typeof(CarCustomRequestDto))]
[JsonSerializable(typeof(DriverAliasRequestDto))]
[JsonSerializable(typeof(DriverAliasResponseDto))]
[JsonSerializable(typeof(DriversApiResponseDto))]
[JsonSerializable(typeof(CaptureInspectSummaryDto))]
[JsonSerializable(typeof(WsInboundMessage))]
[JsonSerializable(typeof(WsOutboundMessage<ServerInfoDto>))]
[JsonSerializable(typeof(WsOutboundMessage<TelemetryPayloadDto>))]
[JsonSerializable(typeof(WsOutboundMessage<DriversListEventDto>))]
[JsonSerializable(typeof(WsOutboundMessage<CarUpdatedEventDto>))]
[JsonSerializable(typeof(WsOutboundMessage<ControlDeniedDto>))]
[JsonSerializable(typeof(WsOutboundMessage<CaptureStatusDto>))]
public sealed partial class TelemetryJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(CaptureInspectSummaryDto))]
public sealed partial class TelemetryPrettyJsonContext : JsonSerializerContext;
