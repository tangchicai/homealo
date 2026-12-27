using Avalonia;
using ForzaTelemetry.Core;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Desktop.Hud;
using Homealo.Desktop.Tray;
using Homealo.Desktop.Voice;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.Host.Core;
using Homealo.Networking;
using Homealo.UI;
using Homealo.Video;
using Homealo.Voice;

namespace Homealo.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // On-demand elevated route helper mode (invoked via UAC runas so the main GUI stays non-elevated)
        if (args.Length >= 2 && string.Equals(args[0], "--route-op", StringComparison.OrdinalIgnoreCase))
        {
            if (OperatingSystem.IsWindows())
                return WindowsRouteService.ExecuteRouteOpPayloadAsync(args[1]).GetAwaiter().GetResult();
            return 1;
        }

        var paths = new AppPaths();
        CrashLogger.Install(paths.DataDirectory);
        var settingsStore = new SettingsStore(paths.SettingsPath);
        var db = new HomealoDatabase(paths.DatabasePath);
        db.EnsureBaseSchema();

        var coordinator = new NetworkCoordinator(
            new SystemNetworkAdapterProvider(),
            RouteServiceFactory.CreateDefault(),
            new ManagedRouteStore(paths.ManagedRoutesPath));

        var carDb = new CarDatabase(paths.BuiltinCarsPath, paths.CustomCarsPath);
        var driverRegistry = new DriverRegistry(paths.DriversPath);
        var forzaEngine = new ForzaTelemetryEngine(new TelemetryServerOptions
        {
            WebPort = settingsStore.Current.Network.HostPort,
            UdpPorts = settingsStore.Current.Network.ForzaUdpPorts,
            TargetHz = settingsStore.Current.Forza.WsTargetHz,
            DemoHz = settingsStore.Current.Forza.DemoHz,
            InitialProfile = settingsStore.Current.Forza.GameProfile,
            AllowLanControl = settingsStore.Current.Forza.AllowLanControl,
            AppRoot = paths.AppRoot,
            RecordingsDir = paths.RecordingsDirectory,
            CarDb = carDb,
            DriverRegistry = driverRegistry,
            Quiet = true
        });
        var forzaCoordinator = new ForzaTelemetryCoordinator(settingsStore, coordinator, forzaEngine);
        var hudController = new DesktopHudOverlayController(settingsStore, forzaCoordinator.Store);

        var pttService = new DesktopGlobalPttService(settingsStore.Current.Voice.PttKeyCode);
        var voiceService = new VoiceSessionService(settingsStore, coordinator, pttService: pttService);
        var trayController = new DesktopTrayController(settingsStore, voiceService, hudController);

        var clipboardService = new ClipboardService(new ClipboardRepository(db));
        var mpvLauncher = new DesktopMpvLauncher(() => settingsStore.Current.Video.MpvPath);
        var videoService = new VideoLibraryService(
            paths,
            settingsStore,
            new VideoLibraryRepository(db),
            new MpvIpcPlayerAdapter(mpvLauncher));
        var gameRegistry = new MiniGameRegistry();
        gameRegistry.Register(new XiangqiGameModule());
        var xiangqiSaves = new XiangqiSaveRepository(db);
        var hostServer = new HomealoHostServer(
            paths,
            settingsStore,
            coordinator,
            sharedForzaEngine: forzaEngine,
            sharedClipboardService: clipboardService,
            sharedVideoService: videoService);
        var hostController = new DesktopEmbeddedHostController(hostServer);

        App.Services = new HomealoAppServices
        {
            Paths = paths,
            SettingsStore = settingsStore,
            Database = db,
            NetworkCoordinator = coordinator,
            HostController = hostController,
            CarDatabase = carDb,
            ForzaCoordinator = forzaCoordinator,
            HudController = hudController,
            ClipboardService = clipboardService,
            VoiceService = voiceService,
            VideoService = videoService,
            GameRegistry = gameRegistry,
            XiangqiSaves = xiangqiSaves,
            GlobalPttService = pttService,
            MpvLauncher = mpvLauncher
        };
        App.DesktopMainWindowAttached = trayController.Attach;

        try
        {
            return BuildAvaloniaApp(args).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("Desktop.Main", ex);
            throw;
        }
        finally
        {
            trayController.Dispose();
            hudController.Dispose();
            pttService.Dispose();

            // Drain async disposables on the thread pool so they never capture a stopped AvaloniaSynchronizationContext.
            Task.Run(async () =>
            {
                if (settingsStore.Current.Network.CleanupRoutesOnExit && coordinator.RouteManager.CanModifyRoutesDirectly)
                {
                    try { await coordinator.CleanupBypassRoutesAsync(allowElevatedPrompt: false); }
                    catch { }
                }

                try { await voiceService.DisposeAsync(); } catch { }
                try { await hostController.DisposeAsync(); } catch { }
                try { await forzaCoordinator.DisposeAsync(); } catch { }
                try { await forzaEngine.DisposeAsync(); } catch { }
                try { await clipboardService.DisposeAsync(); } catch { }
                try { await videoService.DisposeAsync(); } catch { }
                coordinator.Dispose();
            }).Wait(TimeSpan.FromSeconds(5));
        }
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp([]);

    public static AppBuilder BuildAvaloniaApp(string[] args)
    {
        AppBuilder builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        if (OperatingSystem.IsWindows())
            builder = builder.With(WindowsGraphicsProbe.CreateWin32Options(args));

        return builder;
    }
}
