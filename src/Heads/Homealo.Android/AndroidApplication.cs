using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using ForzaTelemetry.Core;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.Networking;
using Homealo.UI;
using Homealo.Video;
using Homealo.Voice;

namespace Homealo.Android;

[Application]
public sealed class AndroidApplication(IntPtr javaReference, JniHandleOwnership transfer)
    : AvaloniaAndroidApplication<App>(javaReference, transfer)
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        string appData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal);
        SeedBuiltinAsset(appData, "cars.json");
        var paths = new AppPaths(explicitRoot: appData, explicitDataDir: appData);
        CrashLogger.Install(paths.DataDirectory);
        var settingsStore = new SettingsStore(paths.SettingsPath);
        var db = new HomealoDatabase(paths.DatabasePath);
        db.EnsureBaseSchema();
        var coordinator = new NetworkCoordinator(
            new SystemNetworkAdapterProvider(),
            RouteServiceFactory.CreateDefault(),
            new ManagedRouteStore(paths.ManagedRoutesPath));
        var carDb = new CarDatabase(paths.BuiltinCarsPath, paths.CustomCarsPath);
        var forzaEngine = new ForzaTelemetryEngine(new TelemetryServerOptions
        {
            UdpPorts = settingsStore.Current.Network.ForzaUdpPorts,
            TargetHz = settingsStore.Current.Forza.WsTargetHz,
            DemoHz = settingsStore.Current.Forza.DemoHz,
            InitialProfile = settingsStore.Current.Forza.GameProfile,
            AllowLanControl = settingsStore.Current.Forza.AllowLanControl,
            AppRoot = paths.AppRoot,
            RecordingsDir = paths.RecordingsDirectory,
            CarDb = carDb,
            DriverRegistry = new DriverRegistry(paths.DriversPath),
            Quiet = true
        });
        var forzaCoordinator = new ForzaTelemetryCoordinator(settingsStore, coordinator, forzaEngine);
        var clipboardService = new ClipboardService(new ClipboardRepository(db));
        var pttService = new NullGlobalPttService();
        var fgService = new AndroidVoiceForegroundController(this);
        var voiceService = new VoiceSessionService(settingsStore, coordinator, pttService: pttService, foregroundService: fgService);
        var mpvLauncher = new AndroidMpvLauncher(this);
        var videoService = new VideoLibraryService(
            paths,
            settingsStore,
            new VideoLibraryRepository(db),
            new ExternalMpvPlayerAdapter(mpvLauncher));
        var gameRegistry = new MiniGameRegistry();
        gameRegistry.Register(new XiangqiGameModule());
        var xiangqiSaves = new XiangqiSaveRepository(db);

        App.Services = new HomealoAppServices
        {
            Paths = paths,
            SettingsStore = settingsStore,
            Database = db,
            NetworkCoordinator = coordinator,
            HostController = new NullEmbeddedHostController(),
            CarDatabase = carDb,
            ForzaCoordinator = forzaCoordinator,
            HudController = new NullHudOverlayController(),
            ClipboardService = clipboardService,
            VoiceService = voiceService,
            VideoService = videoService,
            GameRegistry = gameRegistry,
            XiangqiSaves = xiangqiSaves,
            GlobalPttService = pttService,
            MpvLauncher = mpvLauncher
        };

        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }

    private void SeedBuiltinAsset(string targetDir, string assetName)
    {
        try
        {
            string targetPath = Path.Combine(targetDir, assetName);
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                return;

            using Stream? assetStream = Assets?.Open(assetName);
            if (assetStream is null)
                return;

            Directory.CreateDirectory(targetDir);
            using FileStream output = File.Create(targetPath);
            assetStream.CopyTo(output);
        }
        catch
        {
        }
    }
}
