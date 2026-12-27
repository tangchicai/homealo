using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Homealo.Core;
using Homealo.Voice;
using SkiaSharp;

namespace Homealo.Desktop.Tray;

/// <summary>
/// Desktop System Tray controller allowing background voice persistence when closing/minimizing the main window,
/// plus quick actions for Mic Mute, Transparent HUD toggle, Show Window, and Clean Exit.
/// </summary>
public sealed class DesktopTrayController : IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly VoiceSessionService _voiceService;
    private readonly IHudOverlayController _hudController;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _muteItem;
    private Window? _mainWindow;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private bool _allowClose;
    private bool _disposed;

    public DesktopTrayController(
        SettingsStore settingsStore,
        VoiceSessionService voiceService,
        IHudOverlayController hudController)
    {
        _settingsStore = settingsStore;
        _voiceService = voiceService;
        _hudController = hudController;
    }

    public void Attach(IClassicDesktopStyleApplicationLifetime desktop, Window mainWindow)
    {
        _desktop = desktop;
        _mainWindow = mainWindow;

        mainWindow.Closing += OnMainWindowClosing;

        var showItem = new NativeMenuItem("显示 Homealo 主窗口");
        showItem.Click += (_, _) => ShowMainWindow();

        _muteItem = new NativeMenuItem("切换麦克风静音");
        _muteItem.Click += (_, _) =>
        {
            VoiceSessionSnapshot snap = _voiceService.GetSnapshot();
            _voiceService.SetMicMuted(!snap.IsMicMuted);
        };

        var hudItem = new NativeMenuItem("显示 / 隐藏透明 HUD");
        hudItem.Click += (_, _) => _hudController.ToggleVisible();

        var exitItem = new NativeMenuItem("退出 Homealo");
        exitItem.Click += (_, _) => RequestCleanExit();

        var menu = new NativeMenu();
        menu.Items.Add(showItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(_muteItem);
        menu.Items.Add(hudItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            ToolTipText = "Homealo · 内网语音与遥测中心",
            Icon = CreateBadgeWindowIcon(),
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => ShowMainWindow();

        if (Application.Current is { } app)
        {
            var icons = TrayIcon.GetIcons(app) ?? [];
            icons.Add(_trayIcon);
            TrayIcon.SetIcons(app, icons);
        }
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || _disposed)
            return;

        if (_settingsStore.Current.Voice.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            _mainWindow?.Hide();
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void RequestCleanExit()
    {
        _allowClose = true;
        _hudController.Hide();
        _desktop?.Shutdown();
    }

    private static WindowIcon CreateBadgeWindowIcon()
    {
        using var surface = SKSurface.Create(new SKImageInfo(32, 32, SKColorType.Rgba8888, SKAlphaType.Premul));
        SKCanvas c = surface.Canvas;
        c.Clear(SKColors.Transparent);

        using var bgPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0x0E, 0xA5, 0xE9) };
        c.DrawRoundRect(new SKRect(1, 1, 31, 31), 7f, 7f, bgPaint);

        using var textPaint = new SKPaint { IsAntialias = true, Color = new SKColor(0x08, 0x2F, 0x49) };
        using var font = new SKFont(SKTypeface.Default, 21f) { Embolden = true };
        c.DrawText("H", 16f, 23.5f, SKTextAlign.Center, font, textPaint);

        using SKImage img = surface.Snapshot();
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(data.ToArray());
        return new WindowIcon(ms);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mainWindow is not null)
            _mainWindow.Closing -= OnMainWindowClosing;
        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }
}
