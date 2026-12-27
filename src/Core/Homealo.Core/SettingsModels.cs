using System.Text.Json.Serialization;

namespace Homealo.Core;

[JsonConverter(typeof(JsonStringEnumConverter<NetworkRoutePreference>))]
public enum NetworkRoutePreference
{
    PreferWireGuard,
    PreferLan,
    StrictBoundAdapters
}

public sealed class WgPeerConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;

    /// <summary>Friend's WireGuard overlay tunnel IP (e.g. 10.240.0.3).</summary>
    public string WgTunnelIp { get; set; } = string.Empty;

    /// <summary>Friend's WireGuard outer underlay endpoint IP or DDNS hostname (without port).</summary>
    public string WgEndpointHost { get; set; } = string.Empty;

    public int WgEndpointPort { get; set; } = 51820;

    /// <summary>When true, inject a /32 route via the physical NIC gateway so WG packets bypass sing-box TUN.</summary>
    public bool BypassSingBox { get; set; } = true;

    public bool Enabled { get; set; } = true;
}

public sealed class NetworkSettings
{
    public int HostPort { get; set; } = 7080;
    public int VoiceUdpPort { get; set; } = 7081;
    public int[] ForzaUdpPorts { get; set; } = [5555, 5300];
    public string RemoteHostUrl { get; set; } = string.Empty;

    public List<string> WireGuardCidrs { get; set; } = ["10.240.0.0/16"];
    public List<string> ProxyTunCidrs { get; set; } = ["172.19.0.0/30", "172.18.0.0/30", "198.18.0.0/15"];
    public List<string> DirectDnsServers { get; set; } = ["223.5.5.5", "119.29.29.29"];

    /// <summary>Selected local IPv4 addresses for Host/UDP binding. Empty means auto-select WG + Physical LAN + Loopback (excluding ProxyTun).</summary>
    public List<string> SelectedBindIps { get; set; } = [];

    /// <summary>Manual adapter role override map: AdapterId (or Name) -> Role name (ProxyTun/WireGuardTun/PhysicalLan/VirtualBridge).</summary>
    public Dictionary<string, string> AdapterRoleOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? PreferredPhysicalAdapterId { get; set; }
    public string? PreferredWireGuardAdapterId { get; set; }

    public NetworkRoutePreference RoutePreference { get; set; } = NetworkRoutePreference.PreferWireGuard;
    public bool InjectOverlayWgSubnetRoutes { get; set; } = true;
    public bool CleanupRoutesOnExit { get; set; }
    public List<WgPeerConfig> WgPeers { get; set; } = [];
}

public sealed class VideoSettings
{
    public string MpvPath { get; set; } = string.Empty;
    public List<string> LocalLibraryDirectories { get; set; } = [];
    public string IisVideoRootUrl { get; set; } = string.Empty;

    /// <summary>User-controlled toggle for offline ffmpeg thumbnail frame extraction (zero internet requests).</summary>
    public bool EnableFfmpegThumbnailExtraction { get; set; }
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>Preferred source mode: "local", "remote", or "iis".</summary>
    public string SourceMode { get; set; } = "local";
    public bool JellyfinAggregatedView { get; set; } = true;
    public bool FilterJunkDirectories { get; set; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter<HudLayoutMode>))]
public enum HudLayoutMode
{
    Standard,
    Compact,
    DualPk
}

public sealed class ForzaSettings
{
    public string GameProfile { get; set; } = "auto";

    /// <summary>
    /// WebSocket broadcast rate limit in Hz. 0 = Unlimited (pass-through at game UDP rate); 10..240 = capped max Hz.
    /// Native in-process Skia consumption is always unthrottled and follows game UDP rate + display VSync.
    /// </summary>
    public int WsTargetHz { get; set; }

    /// <summary>Built-in simulator packet rate in Hz (10..240, default 120).</summary>
    public int DemoHz { get; set; } = 120;

    public bool AllowLanControl { get; set; }
    public bool UseRemoteHost { get; set; }
    public string RemoteForzaUrl { get; set; } = string.Empty;
    public bool UseImperialUnits { get; set; }

    // Transparent HUD overlay preferences
    public double HudOpacity { get; set; } = 0.88;
    public HudLayoutMode HudLayoutMode { get; set; } = HudLayoutMode.Standard;
    public bool HudLockedByDefault { get; set; } = true;
    public bool HudShowTrackMiniMap { get; set; } = true;
    public int HudX { get; set; } = 48;
    public int HudY { get; set; } = 48;
    public int HudWidth { get; set; } = 560;
    public int HudHeight { get; set; } = 210;
}

public sealed class VoiceSettings
{
    public string RoomName { get; set; } = "homealo-room";
    public string DisplayName { get; set; } = Environment.MachineName;

    /// <summary>Optional room pre-shared key for ChaCha20Poly1305 UDP encryption on physical LAN. Empty = plaintext (WireGuard provides transport encryption).</summary>
    public string RoomPsk { get; set; } = string.Empty;

    public bool UsePushToTalk { get; set; }
    public string PttKeyCode { get; set; } = "VcRightControl";
    public double VadThresholdDb { get; set; } = -42.0;
    public int VadHangoverMs { get; set; } = 250;

    public bool EnableAec { get; set; } = true;
    public bool EnableNs { get; set; } = true;
    public bool EnableAgc { get; set; } = true;
    public bool EnablePostAecDenoiser { get; set; }
    public int NsLevel { get; set; } = 2;
    public int BitrateKbps { get; set; } = 128;
    public double MasterOutputVolume { get; set; } = 1.0;

    public string SelectedCaptureDeviceName { get; set; } = string.Empty;
    public string SelectedPlaybackDeviceName { get; set; } = string.Empty;
    public bool MinimizeToTrayOnClose { get; set; }
    public Dictionary<string, double> PeerVolumes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class HomealoSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public bool AutoStartEmbeddedHost { get; set; }
    public NetworkSettings Network { get; set; } = new();
    public VideoSettings Video { get; set; } = new();
    public ForzaSettings Forza { get; set; } = new();
    public VoiceSettings Voice { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HomealoSettings))]
[JsonSerializable(typeof(NetworkSettings))]
[JsonSerializable(typeof(WgPeerConfig))]
[JsonSerializable(typeof(VideoSettings))]
[JsonSerializable(typeof(ForzaSettings))]
[JsonSerializable(typeof(VoiceSettings))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, double>))]
public sealed partial class HomealoCoreJsonContext : JsonSerializerContext;
