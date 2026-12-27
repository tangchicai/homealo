using System.Text.Json.Serialization;

namespace Homealo.Networking;

[JsonConverter(typeof(JsonStringEnumConverter<RoutePurpose>))]
public enum RoutePurpose
{
    WgUnderlayEndpoint,
    WgOverlaySubnet
}

[JsonConverter(typeof(JsonStringEnumConverter<RouteDiagnosisStatus>))]
public enum RouteDiagnosisStatus
{
    Healthy,
    HijackedByProxyTun,
    WrongInterface,
    Unreachable,
    Unknown
}

public sealed record DesiredRouteEntry(
    string DestinationIp,
    int PrefixLength,
    string NextHop,
    int InterfaceIndex,
    string InterfaceName,
    uint Metric,
    RoutePurpose Purpose,
    string Label)
{
    public string DestinationCidr => $"{DestinationIp}/{PrefixLength}";
}

public sealed record ManagedRouteRecord(
    string DestinationIp,
    int PrefixLength,
    string NextHop,
    int InterfaceIndex,
    string InterfaceName,
    uint Metric,
    RoutePurpose Purpose,
    string Label,
    DateTimeOffset AppliedAtUtc);

public sealed class ManagedRouteState
{
    public List<ManagedRouteRecord> Routes { get; set; } = [];
}

public sealed record RouteDiagnosisResult(
    string TargetLabel,
    string TargetIp,
    RoutePurpose Purpose,
    NetworkAdapterKind ExpectedKind,
    int ActualInterfaceIndex,
    string ActualInterfaceName,
    NetworkAdapterKind ActualKind,
    string ActualNextHop,
    RouteDiagnosisStatus Status,
    string Detail);

public sealed record RouteBypassPlan(
    IReadOnlyList<DesiredRouteEntry> DesiredRoutes,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> SingBoxExcludeAddresses,
    string SingBoxConfigSnippet);

public sealed record RouteApplyResult(
    bool Success,
    bool RequiresElevation,
    int AppliedCount,
    int RemovedCount,
    IReadOnlyList<string> Messages);

public sealed class RouteOperationFilePayload
{
    public string Action { get; set; } = "apply"; // "apply" | "cleanup"
    public string ManagedRoutesPath { get; set; } = string.Empty;
    public List<DesiredRouteEntry> Routes { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ManagedRouteState))]
[JsonSerializable(typeof(ManagedRouteRecord))]
[JsonSerializable(typeof(DesiredRouteEntry))]
[JsonSerializable(typeof(RouteOperationFilePayload))]
[JsonSerializable(typeof(List<string>))]
public sealed partial class NetworkingJsonContext : JsonSerializerContext;
