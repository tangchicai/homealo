using Avalonia;
using Avalonia.Threading;
using ForzaTelemetry.Core;
using Homealo.Core;

namespace Homealo.Desktop.Hud;

/// <summary>
/// Desktop implementation of IHudOverlayController.
/// Manages the transparent always-on-top HudOverlayWindow, Win32 click-through toggling,
/// global hotkeys (Ctrl+Alt+L / Ctrl+Alt+H on Windows), and settings persistence.
/// </summary>
public sealed class DesktopHudOverlayController : IHudOverlayController, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly TelemetryAnalyticsStore _store;
    private readonly WindowsGlobalHotkeyService? _hotkeys;
    private HudOverlayWindow? _window;
    private bool _isVisible;
    private bool _isClickThroughLocked;
    private double _opacity;
    private HudLayoutMode _layoutMode;
    private bool _showMiniMap;
    private bool _disposed;

    public bool IsSupported => true;
    public bool SupportsClickThrough => OperatingSystem.IsWindows();
    public event Action<HudOverlayStatus>? StatusChanged;

    public DesktopHudOverlayController(SettingsStore settingsStore, TelemetryAnalyticsStore store)
    {
        _settingsStore = settingsStore;
        _store = store;

        ForzaSettings fs = settingsStore.Current.Forza;
        _isClickThroughLocked = fs.HudLockedByDefault;
        _opacity = Math.Clamp(fs.HudOpacity, 0.25, 1.0);
        _layoutMode = fs.HudLayoutMode;
        _showMiniMap = fs.HudShowTrackMiniMap;

        if (OperatingSystem.IsWindows())
        {
            _hotkeys = new WindowsGlobalHotkeyService();
            _hotkeys.ToggleLockPressed += () => Dispatcher.UIThread.Post(ToggleClickThroughLocked);
            _hotkeys.ToggleVisiblePressed += () => Dispatcher.UIThread.Post(ToggleVisible);
        }
    }

    public HudOverlayStatus GetStatus()
    {
        string hint = OperatingSystem.IsWindows()
            ? (_hotkeys?.StatusHint ?? "Windows 透明穿透 HUD 就绪")
            : "Linux 透明置顶 HUD（鼠标穿透取决于窗口合成器）";

        return new HudOverlayStatus(
            IsSupported: true,
            SupportsClickThrough: SupportsClickThrough,
            IsVisible: _isVisible,
            IsClickThroughLocked: _isClickThroughLocked,
            Opacity: _opacity,
            LayoutMode: _layoutMode,
            ShowTrackMiniMap: _showMiniMap,
            HotkeyHint: hint);
    }

    public void Show()
    {
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            EnsureWindowCreated();
            if (_window is null) return;

            ApplyWindowGeometryFromSettings(_window);
            _window.ApplySettings(_isClickThroughLocked, _opacity, _layoutMode, _showMiniMap);
            _window.Show();
            _isVisible = true;
            RaiseStatusChanged();
        });
    }

    public void Hide()
    {
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            if (_window is not null)
            {
                SaveWindowGeometry(_window.Position, _window.Width, _window.Height);
                _window.Hide();
            }
            _isVisible = false;
            RaiseStatusChanged();
        });
    }

    public void ToggleVisible()
    {
        if (_isVisible) Hide();
        else Show();
    }

    public void SetClickThroughLocked(bool locked)
    {
        if (_disposed) return;
        _isClickThroughLocked = locked;
        _settingsStore.Current.Forza.HudLockedByDefault = locked;
        _settingsStore.Save(_settingsStore.Current);

        RunOnUiThread(() =>
        {
            if (_window is not null)
            {
                if (locked)
                    SaveWindowGeometry(_window.Position, _window.Width, _window.Height);
                _window.ApplySettings(_isClickThroughLocked, _opacity, _layoutMode, _showMiniMap);
            }
            RaiseStatusChanged();
        });
    }

    public void ToggleClickThroughLocked() => SetClickThroughLocked(!_isClickThroughLocked);

    public void SetOpacity(double opacity)
    {
        _opacity = Math.Clamp(opacity, 0.25, 1.0);
        _settingsStore.Current.Forza.HudOpacity = _opacity;
        _settingsStore.Save(_settingsStore.Current);

        RunOnUiThread(() =>
        {
            _window?.ApplySettings(_isClickThroughLocked, _opacity, _layoutMode, _showMiniMap);
            RaiseStatusChanged();
        });
    }

    public void SetLayoutMode(HudLayoutMode mode)
    {
        _layoutMode = mode;
        _settingsStore.Current.Forza.HudLayoutMode = mode;
        _settingsStore.Save(_settingsStore.Current);

        RunOnUiThread(() =>
        {
            if (_window is not null)
            {
                if (mode == HudLayoutMode.Compact && _window.Height > 140)
                    _window.Height = 112;
                else if (mode != HudLayoutMode.Compact && _window.Height < 160)
                    _window.Height = 210;
                _window.ApplySettings(_isClickThroughLocked, _opacity, _layoutMode, _showMiniMap);
            }
            RaiseStatusChanged();
        });
    }

    public void SetShowTrackMiniMap(bool show)
    {
        _showMiniMap = show;
        _settingsStore.Current.Forza.HudShowTrackMiniMap = show;
        _settingsStore.Save(_settingsStore.Current);

        RunOnUiThread(() =>
        {
            _window?.ApplySettings(_isClickThroughLocked, _opacity, _layoutMode, _showMiniMap);
            RaiseStatusChanged();
        });
    }

    public void ResetPosition()
    {
        ForzaSettings fs = _settingsStore.Current.Forza;
        fs.HudX = 48;
        fs.HudY = 48;
        fs.HudWidth = _layoutMode == HudLayoutMode.Compact ? 540 : 580;
        fs.HudHeight = _layoutMode == HudLayoutMode.Compact ? 112 : 210;
        _settingsStore.Save(_settingsStore.Current);

        RunOnUiThread(() =>
        {
            if (_window is not null)
                ApplyWindowGeometryFromSettings(_window);
        });
    }

    private void EnsureWindowCreated()
    {
        if (_window is not null) return;
        var win = new HudOverlayWindow();
        win.BindStore(_store);
        win.LockRequested += () => SetClickThroughLocked(true);
        win.HideRequested += Hide;
        win.GeometryCommitted += SaveWindowGeometry;
        win.Closing += (_, e) =>
        {
            if (!_disposed)
            {
                e.Cancel = true;
                Hide();
            }
        };
        _window = win;
    }

    private void ApplyWindowGeometryFromSettings(HudOverlayWindow win)
    {
        ForzaSettings fs = _settingsStore.Current.Forza;
        win.Width = Math.Clamp(fs.HudWidth, 320, 1400);
        win.Height = Math.Clamp(fs.HudHeight, 92, 680);
        win.Position = new PixelPoint(Math.Clamp(fs.HudX, -3840, 7680), Math.Clamp(fs.HudY, -2160, 4320));
    }

    private void SaveWindowGeometry(PixelPoint pos, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 200 || height < 80)
            return;
        ForzaSettings fs = _settingsStore.Current.Forza;
        fs.HudX = pos.X;
        fs.HudY = pos.Y;
        fs.HudWidth = (int)Math.Round(width);
        fs.HudHeight = (int)Math.Round(height);
        _settingsStore.Save(_settingsStore.Current);
    }

    private void RaiseStatusChanged() => StatusChanged?.Invoke(GetStatus());

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (OperatingSystem.IsWindows())
            _hotkeys?.Dispose();

        HudOverlayWindow? win = _window;
        _window = null;
        if (win is not null)
        {
            RunOnUiThread(() =>
            {
                try { win.Close(); } catch { }
            });
        }
    }
}
