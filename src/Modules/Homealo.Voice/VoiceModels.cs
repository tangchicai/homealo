using System.Text.Json.Serialization;

namespace Homealo.Voice;

public enum VoiceTransportPath
{
    Probing,
    DirectP2P,
    HostRelay
}

public sealed record VoiceRoomSummaryDto(string RoomId, int Users, int UdpRelayPort);

public sealed record VoiceRoomsResponseDto(List<VoiceRoomSummaryDto> Rooms, int UdpRelayPort);

public sealed record VoiceEndpointCandidateDto(string Ip, int Port, string AdapterKind);

public sealed record VoicePeerDto(
    uint PeerId,
    string Name,
    string ObservedIp,
    List<VoiceEndpointCandidateDto> UdpCandidates,
    bool IsMuted,
    bool IsSpeaking);

public sealed record VoiceWelcomeDto(
    uint SelfPeerId,
    string RoomId,
    string Name,
    int HostUdpRelayPort,
    string ObservedIp,
    List<VoicePeerDto> Peers);

public sealed record VoicePeersEventDto(
    string RoomId,
    List<VoicePeerDto> Peers);

public sealed record VoiceErrorDto(string Message);

public sealed class VoiceClientMessage
{
    public string? Type { get; set; }
    public List<VoiceEndpointCandidateDto>? UdpCandidates { get; set; }
    public bool? IsMuted { get; set; }
    public bool? IsSpeaking { get; set; }
}

public sealed record VoiceServerEnvelope<T>(string Type, T Data);

public readonly record struct VoiceMetricsPoint(
    long TimestampMs,
    double RttMs,
    double LossPercent2s,
    double JitterMs,
    float MicLevelRms);

public sealed record VoicePeerRuntimeSnapshot(
    uint PeerId,
    string Name,
    string ObservedIp,
    string? ActiveEndpoint,
    VoiceTransportPath TransportPath,
    double RttMs,
    double JitterMs,
    double LossPercent2s,
    int TargetJitterBufferMs,
    bool RemoteMuted,
    bool IsSpeaking,
    bool LocalMuted,
    double LocalVolume,
    float AudioLevelRms,
    string RouteStatusLabel,
    bool RouteHijackedByProxyTun,
    string RxCodecLabel = "",
    double RxBitrateKbps = 0);

public sealed record VoiceSessionSnapshot(
    bool IsConnected,
    bool IsConnecting,
    string RoomId,
    string DisplayName,
    uint SelfPeerId,
    int LocalUdpPort,
    int HostRelayUdpPort,
    bool IsEncryptedLan,
    bool IsMicMuted,
    bool IsDeafened,
    bool IsTransmitting,
    float MicLevelRms,
    double MicLevelDb,
    double AvgRttMs,
    double AvgJitterMs,
    double AvgLossPercent2s,
    string StatusText,
    List<VoicePeerRuntimeSnapshot> Peers,
    string AudioDeviceStatus = "",
    long TxAudioPackets = 0,
    long RxAudioPackets = 0,
    string TxCodecLabel = "",
    double TxBitrateKbps = 0,
    double TotalRxBitrateKbps = 0);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(VoiceRoomSummaryDto))]
[JsonSerializable(typeof(VoiceRoomsResponseDto))]
[JsonSerializable(typeof(VoiceEndpointCandidateDto))]
[JsonSerializable(typeof(VoicePeerDto))]
[JsonSerializable(typeof(VoiceWelcomeDto))]
[JsonSerializable(typeof(VoicePeersEventDto))]
[JsonSerializable(typeof(VoiceErrorDto))]
[JsonSerializable(typeof(VoiceClientMessage))]
[JsonSerializable(typeof(VoiceServerEnvelope<VoiceWelcomeDto>))]
[JsonSerializable(typeof(VoiceServerEnvelope<VoicePeersEventDto>))]
[JsonSerializable(typeof(VoiceServerEnvelope<VoiceErrorDto>))]
public sealed partial class VoiceJsonContext : JsonSerializerContext;
