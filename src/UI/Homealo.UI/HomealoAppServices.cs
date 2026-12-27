using ForzaTelemetry.Core;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.Networking;
using Homealo.Video;
using Homealo.Voice;

namespace Homealo.UI;

public sealed class HomealoAppServices
{
    public required AppPaths Paths { get; init; }
    public required SettingsStore SettingsStore { get; init; }
    public required HomealoDatabase Database { get; init; }
    public required NetworkCoordinator NetworkCoordinator { get; init; }
    public required IEmbeddedHostController HostController { get; init; }
    public required CarDatabase CarDatabase { get; init; }
    public required ForzaTelemetryCoordinator ForzaCoordinator { get; init; }
    public required IHudOverlayController HudController { get; init; }
    public required ClipboardService ClipboardService { get; init; }
    public required VoiceSessionService VoiceService { get; init; }
    public required VideoLibraryService VideoService { get; init; }
    public required MiniGameRegistry GameRegistry { get; init; }
    public required XiangqiSaveRepository XiangqiSaves { get; init; }
    public required IGlobalPttService GlobalPttService { get; init; }
    public required IMpvLauncher MpvLauncher { get; init; }

    public Action<string>? CopyTextToClipboard { get; set; }
    public Func<Task<string?>>? ReadTextFromClipboardAsync { get; set; }
    public Func<Task<string?>>? PickJsonFileAsync { get; set; }
    public Func<Task<string?>>? PickFolderAsync { get; set; }
    public Func<string, string, Task<string?>>? SaveTextFileAsync { get; set; }
}
