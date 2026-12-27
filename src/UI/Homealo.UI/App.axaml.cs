using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using ForzaTelemetry.Core;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.Networking;
using Homealo.UI.ViewModels;
using Homealo.UI.Views;
using Homealo.Video;
using Homealo.Voice;

namespace Homealo.UI;

public partial class App : Application
{
    public static HomealoAppServices? Services { get; set; }
    public static Action<IClassicDesktopStyleApplicationLifetime, Window>? DesktopMainWindowAttached { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        HomealoAppServices services = Services ?? CreateFallbackServices();
        var shellVm = new MainShellViewModel(services);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var mainWindow = new MainWindow { DataContext = shellVm };
            WireTopLevelBridges(services, mainWindow);
            desktop.MainWindow = mainWindow;
            DesktopMainWindowAttached?.Invoke(desktop, mainWindow);
            desktop.ShutdownRequested += (_, _) =>
            {
                services.HudController.Hide();
                shellVm.Dispose();
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var view = new MainShellView { DataContext = shellVm };
            WireTopLevelBridges(services, view);
            singleView.MainView = view;
        }

        _ = shellVm.InitializeAsync();
        base.OnFrameworkInitializationCompleted();
    }

    private static void WireTopLevelBridges(HomealoAppServices services, Visual anchor)
    {
        services.CopyTextToClipboard = text =>
        {
            if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } cb)
                _ = cb.SetTextAsync(text);
        };

        services.ReadTextFromClipboardAsync = async () =>
        {
            if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } cb)
                return await cb.TryGetTextAsync();
            return null;
        };

        services.PickJsonFileAsync = async () =>
        {
            if (TopLevel.GetTopLevel(anchor)?.StorageProvider is not { } storage)
                return null;

            IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择要导入的 history.json 文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("JSON 文件") { Patterns = ["*.json"] }
                ]
            });

            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        };

        services.PickFolderAsync = async () =>
        {
            if (TopLevel.GetTopLevel(anchor)?.StorageProvider is not { } storage)
                return null;

            IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择本地视频片库目录",
                AllowMultiple = false
            });

            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        };

        services.SaveTextFileAsync = async (suggestedName, content) =>
        {
            if (TopLevel.GetTopLevel(anchor)?.StorageProvider is not { } storage)
                return null;

            IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出 MPV 播放列表 (.m3u8)",
                SuggestedFileName = suggestedName,
                DefaultExtension = "m3u8",
                FileTypeChoices =
                [
                    new FilePickerFileType("M3U8 播放列表") { Patterns = ["*.m3u8"] }
                ]
            });

            if (file is null)
                return null;

            await using Stream s = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(s, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            await writer.WriteAsync(content);
            return file.TryGetLocalPath() ?? file.Name;
        };
    }

    private static HomealoAppServices CreateFallbackServices()
    {
        var paths = new AppPaths();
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
        var voiceService = new VoiceSessionService(settingsStore, coordinator, pttService: pttService);
        var mpvLauncher = new DesktopMpvLauncher(() => settingsStore.Current.Video.MpvPath);
        var videoService = new VideoLibraryService(
            paths,
            settingsStore,
            new VideoLibraryRepository(db),
            new MpvIpcPlayerAdapter(mpvLauncher));
        var gameRegistry = new MiniGameRegistry();
        gameRegistry.Register(new XiangqiGameModule());
        var xiangqiSaves = new XiangqiSaveRepository(db);

        return new HomealoAppServices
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
    }
}
