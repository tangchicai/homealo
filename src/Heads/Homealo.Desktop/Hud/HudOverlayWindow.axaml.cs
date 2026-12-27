using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using ForzaTelemetry.Core;
using Homealo.Core;

namespace Homealo.Desktop.Hud;

public partial class HudOverlayWindow : Window
{
    private bool _clickThroughLocked = true;

    public event Action? LockRequested;
    public event Action? HideRequested;
    public event Action<PixelPoint, double, double>? GeometryCommitted;

    public HudOverlayWindow()
    {
        InitializeComponent();

        EditChromeBar.PointerPressed += OnDragHandlePressed;
        ResizeGrip.PointerPressed += OnResizeGripPressed;
        BtnLockNow.Click += (_, _) => LockRequested?.Invoke();
        BtnHideHud.Click += (_, _) => HideRequested?.Invoke();
        PositionChanged += (_, _) =>
        {
            if (!_clickThroughLocked)
                GeometryCommitted?.Invoke(Position, Width, Height);
        };
    }

    public void BindStore(TelemetryAnalyticsStore store)
    {
        HudCanvas.Store = store;
    }

    public void ApplySettings(bool clickThroughLocked, double opacity, HudLayoutMode mode, bool showMiniMap)
    {
        _clickThroughLocked = clickThroughLocked;
        HudCanvas.SurfaceOpacity = opacity;
        HudCanvas.LayoutMode = mode;
        HudCanvas.ShowTrackMiniMap = showMiniMap;
        HudCanvas.IsEditMode = !clickThroughLocked;

        EditChromeBar.IsVisible = !clickThroughLocked;
        ResizeGrip.IsVisible = !clickThroughLocked;
        CanResize = !clickThroughLocked;

        ApplyNativeClickThroughStyle();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ApplyNativeClickThroughStyle();
    }

    private void ApplyNativeClickThroughStyle()
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != 0)
            WindowsHudInterop.ApplyClickThroughStyle(hwnd, _clickThroughLocked);
    }

    private void OnDragHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_clickThroughLocked) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
            GeometryCommitted?.Invoke(Position, Width, Height);
        }
    }

    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_clickThroughLocked) return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(WindowEdge.SouthEast, e);
            GeometryCommitted?.Invoke(Position, Width, Height);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_clickThroughLocked && (change.Property == WidthProperty || change.Property == HeightProperty))
            GeometryCommitted?.Invoke(Position, Width, Height);
    }
}
