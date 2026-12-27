using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.VisualTree;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

internal static class ForzaPalette
{
    public static readonly SKColor BgCard = new(0x0F, 0x17, 0x2A, 0xFF);
    public static readonly SKColor BgSubCard = new(0x0B, 0x11, 0x20, 0xFF);
    public static readonly SKColor BgTrack = new(0x1E, 0x29, 0x3B, 0xFF);
    public static readonly SKColor BorderSubtle = new(0x1E, 0x29, 0x3B, 0xFF);
    public static readonly SKColor BorderBright = new(0x33, 0x41, 0x55, 0xFF);

    public static readonly SKColor TextPrimary = new(0xF8, 0xFA, 0xFC, 0xFF);
    public static readonly SKColor TextSecondary = new(0xCB, 0xD5, 0xE1, 0xFF);
    public static readonly SKColor TextMuted = new(0x94, 0xA3, 0xB8, 0xFF);

    public static readonly SKColor Lime = new(0xC8, 0xFF, 0x2E, 0xFF);
    public static readonly SKColor Cyan = new(0x38, 0xBD, 0xF8, 0xFF);
    public static readonly SKColor Green = new(0x22, 0xC5, 0x5E, 0xFF);
    public static readonly SKColor Amber = new(0xF5, 0x9E, 0x0B, 0xFF);
    public static readonly SKColor Red = new(0xFF, 0x4D, 0x5A, 0xFF);
    public static readonly SKColor Purple = new(0xA8, 0x55, 0xF7, 0xFF);
    public static readonly SKColor Blue = new(0x3B, 0x82, 0xF6, 0xFF);

    public static readonly SKTypeface UiBold = ResolveTypeface(SKFontStyleWeight.Bold);
    public static readonly SKTypeface UiSemiBold = ResolveTypeface(SKFontStyleWeight.SemiBold);
    public static readonly SKTypeface UiRegular = ResolveTypeface(SKFontStyleWeight.Normal);
    public static readonly SKTypeface MonoBold = ResolveMonoTypeface(SKFontStyleWeight.Bold);
    public static readonly SKTypeface MonoRegular = ResolveMonoTypeface(SKFontStyleWeight.Normal);
    public static readonly SKTypeface CjkBold = ResolveCjkTypeface(SKFontStyleWeight.Bold);
    public static readonly SKTypeface CjkRegular = ResolveCjkTypeface(SKFontStyleWeight.Normal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(bool Bold, int SizeTenths), SKFont> CjkFontCache = new();

    private static SKTypeface ResolveCjkTypeface(SKFontStyleWeight weight)
    {
        SKFontStyle style = new(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        string[] candidates = OperatingSystem.IsWindows()
            ? ["Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Noto Sans CJK SC"]
            : ["Noto Sans CJK SC", "Noto Sans SC", "Droid Sans Fallback", "PingFang SC", "WenQuanYi Micro Hei"];
        foreach (string family in candidates)
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(family, style);
            if (tf is not null && tf.ContainsGlyph('中'))
                return tf;
            tf?.Dispose();
        }
        return SKFontManager.Default.MatchCharacter('中') ?? SKTypeface.Default;
    }

    private static SKTypeface ResolveTypeface(SKFontStyleWeight weight)
    {
        SKFontStyle style = new(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        string[] candidates = OperatingSystem.IsWindows()
            ? ["Segoe UI", "Microsoft YaHei UI", "Inter"]
            : ["Inter", "Noto Sans CJK SC", "DejaVu Sans"];
        foreach (string family in candidates)
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(family, style);
            if (tf is not null) return tf;
        }
        return SKTypeface.Default;
    }

    private static SKTypeface ResolveMonoTypeface(SKFontStyleWeight weight)
    {
        SKFontStyle style = new(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        string[] candidates = OperatingSystem.IsWindows()
            ? ["Cascadia Mono", "Consolas", "Segoe UI"]
            : ["JetBrains Mono", "DejaVu Sans Mono", "Monospace"];
        foreach (string family in candidates)
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(family, style);
            if (tf is not null) return tf;
        }
        return SKTypeface.Default;
    }

    public static SKColor SpeedToColor(float speedKph)
    {
        float t = Math.Clamp(speedKph / 280f, 0f, 1f);
        if (t < 0.33f) return Cyan;
        if (t < 0.66f) return new SKColor(0x1B, 0xE4, 0x7A);
        if (t < 0.85f) return Lime;
        return Red;
    }

    public static SKColor TireTempColor(double tempC)
    {
        if (tempC <= 1.0) return new SKColor(0x33, 0x41, 0x55);
        if (tempC < 58.0) return new SKColor(0x38, 0xBD, 0xF8);
        if (tempC < 96.0) return new SKColor(0x22, 0xC5, 0x5E);
        if (tempC < 114.0) return new SKColor(0xF5, 0x9E, 0x0B);
        return Red;
    }

    public static SKColor CarClassColor(string? carClass) => carClass switch
    {
        "D" => new SKColor(0x38, 0xBD, 0xF8),
        "C" => new SKColor(0xFACC15),
        "B" => new SKColor(0xFB, 0x92, 0x3C),
        "A" => new SKColor(0xEF, 0x44, 0x44),
        "S1" => new SKColor(0xA8, 0x55, 0xF7),
        "S2" => new SKColor(0x25, 0x63, 0xEB),
        "R" => new SKColor(0xEC, 0x48, 0x99),
        "X" => new SKColor(0x16, 0xA3, 0x4A),
        _ => new SKColor(0x47, 0x55, 0x69)
    };

    public static string FormatLapTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0)
            return "--:--.---";
        int mins = (int)(seconds / 60.0);
        int secs = (int)(seconds % 60.0);
        int ms = (int)((seconds - Math.Floor(seconds)) * 1000.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mins}:{secs:00}.{ms:000}");
    }

    public static void DrawText(SKCanvas canvas, string text, float x, float y, SKTextAlign align, SKFont font, SKPaint paint)
    {
        if (string.IsNullOrEmpty(text))
            return;

        SKFont effectiveFont = SelectFontForText(font, text);
        canvas.DrawText(text, x, y, align, effectiveFont, paint);
    }

    private static SKFont SelectFontForText(SKFont font, string text)
    {
        if (!ContainsNonAscii(text))
            return font;

        if (font.Typeface is { } tf && tf.ContainsGlyph('中'))
            return font;

        bool bold = (font.Typeface?.FontWeight ?? 400) >= 600;
        int sizeTenths = Math.Max(10, (int)MathF.Round(font.Size * 10f));
        return CjkFontCache.GetOrAdd((bold, sizeTenths), static key =>
            new SKFont(key.Bold ? CjkBold : CjkRegular, key.SizeTenths / 10f));
    }

    private static bool ContainsNonAscii(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7F)
                return true;
        }
        return false;
    }

    public static void DrawBadge(
        SKCanvas canvas,
        SKRect rect,
        float radius,
        SKColor fill,
        SKColor stroke,
        string text,
        SKColor textColor,
        SKFont font,
        SKPaint fillPaint,
        SKPaint strokePaint,
        SKPaint textPaint)
    {
        fillPaint.Color = fill;
        canvas.DrawRoundRect(rect, radius, radius, fillPaint);

        if (stroke.Alpha > 0)
        {
            strokePaint.Color = stroke;
            strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(rect, radius, radius, strokePaint);
        }

        textPaint.Color = textColor;
        SKFontMetrics fm = font.Metrics;
        float baseline = rect.MidY - (fm.Ascent + fm.Descent) * 0.5f;
        DrawText(canvas, text, rect.MidX, baseline, SKTextAlign.Center, font, textPaint);
    }
}

/// <summary>
/// Adaptive-VSync Skia custom control base.
/// Driven directly by Avalonia TopLevel.RequestAnimationFrame (zero 60Hz cap: scales naturally to 60/120/144/165/240/360Hz displays).
/// Invalidates only when telemetry generation advances or visual state changes.
/// </summary>
public abstract class SkiaTelemetryControlBase : Control, IDisposable
{
    private readonly Lock _renderLock = new();
    private readonly List<IDisposable> _disposables = [];
    private readonly List<Visual> _trackedAncestors = [];
    private readonly Action<TimeSpan> _onAnimationFrame;
    private volatile TelemetryAnalyticsStore? _storeSnapshot;
    private bool _disposed;

    protected T TrackDisposable<T>(T item) where T : IDisposable
    {
        _disposables.Add(item);
        return item;
    }

    public void Dispose()
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            UnsubscribeVisibilityWatchers();

        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _frameLoopActive = false;
            _frameRequested = false;
            _topLevel = null;
            foreach (IDisposable d in _disposables)
                d.Dispose();
            _disposables.Clear();
        }
        GC.SuppressFinalize(this);
    }

    public static readonly StyledProperty<TelemetryAnalyticsStore?> StoreProperty =
        AvaloniaProperty.Register<SkiaTelemetryControlBase, TelemetryAnalyticsStore?>(nameof(Store));

    public TelemetryAnalyticsStore? Store
    {
        get => GetValue(StoreProperty);
        set => SetValue(StoreProperty, value);
    }

    private TopLevel? _topLevel;
    private Window? _trackedWindow;
    private bool _frameLoopActive;
    private bool _frameRequested;
    private long _lastRenderedGeneration = -1;
    private bool _dirty = true;
    private long _lastHeartbeatTs;

    // Measured display VSync cadence & active redraw FPS
    private long _vsyncWindowStartTs;
    private int _vsyncFrameCount;
    private double _measuredVsyncFps;
    private int _activeDrawCount;
    private double _measuredRenderFps;

    public double MeasuredVsyncFps => Volatile.Read(ref _measuredVsyncFps);
    public double MeasuredRenderFps => Volatile.Read(ref _measuredRenderFps);
    internal bool IsFrameLoopActiveForTest => _frameLoopActive;

    public event Action<double, double>? RenderMetricsUpdated;

    static SkiaTelemetryControlBase()
    {
        StoreProperty.Changed.AddClassHandler<SkiaTelemetryControlBase>(static (ctrl, e) =>
        {
            ctrl._storeSnapshot = e.NewValue as TelemetryAnalyticsStore;
            ctrl.MarkDirty();
        });
    }

    protected SkiaTelemetryControlBase()
    {
        ClipToBounds = true;
        _onAnimationFrame = OnAnimationFrame;
    }

    public void MarkDirty()
    {
        _dirty = true;
        if (IsEffectivelyVisible)
            InvalidateVisual();
    }

    protected virtual bool NeedsPeriodicRedraw => false;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _dirty = true;
        _lastRenderedGeneration = -1;
        SubscribeVisibilityWatchers();
        UpdateAnimationLoopState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnsubscribeVisibilityWatchers();
        _frameLoopActive = false;
        _frameRequested = false;
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == IsVisibleProperty)
        {
            _dirty = true;
            UpdateAnimationLoopState();
        }
    }

    private void SubscribeVisibilityWatchers()
    {
        UnsubscribeVisibilityWatchers();

        Visual? current = this.GetVisualParent();
        while (current is not null)
        {
            current.PropertyChanged += OnAncestorPropertyChanged;
            _trackedAncestors.Add(current);
            current = current.GetVisualParent();
        }

        if (_topLevel is Window window)
        {
            _trackedWindow = window;
            window.PropertyChanged += OnWindowPropertyChanged;
        }
    }

    private void UnsubscribeVisibilityWatchers()
    {
        foreach (Visual ancestor in _trackedAncestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _trackedAncestors.Clear();

        if (_trackedWindow is not null)
        {
            _trackedWindow.PropertyChanged -= OnWindowPropertyChanged;
            _trackedWindow = null;
        }
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
            UpdateAnimationLoopState();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
            UpdateAnimationLoopState();
    }

    private bool ShouldRunAnimationLoop() =>
        !_disposed
        && _topLevel is not null
        && IsEffectivelyVisible
        && (_trackedWindow is null || _trackedWindow.WindowState != WindowState.Minimized);

    private void UpdateAnimationLoopState()
    {
        if (ShouldRunAnimationLoop())
        {
            if (!_frameLoopActive)
            {
                _dirty = true;
                _vsyncWindowStartTs = Stopwatch.GetTimestamp();
                _vsyncFrameCount = 0;
                _activeDrawCount = 0;
                StartVSyncLoop();
            }
        }
        else
        {
            _frameLoopActive = false;
        }
    }

    private void StartVSyncLoop()
    {
        if (_frameLoopActive || _topLevel is null)
            return;
        _frameLoopActive = true;
        if (!_frameRequested)
        {
            _frameRequested = true;
            _topLevel.RequestAnimationFrame(_onAnimationFrame);
        }
    }

    private void OnAnimationFrame(TimeSpan compositorTime)
    {
        _frameRequested = false;
        if (!_frameLoopActive || !ShouldRunAnimationLoop())
        {
            _frameLoopActive = false;
            return;
        }

        long nowTs = Stopwatch.GetTimestamp();
        _vsyncFrameCount++;

        bool shouldDraw = false;
        if (Bounds.Width > 1 && Bounds.Height > 1)
        {
            long gen = Store?.Generation ?? 0;
            if (_dirty || gen != _lastRenderedGeneration)
            {
                _dirty = false;
                _lastRenderedGeneration = gen;
                shouldDraw = true;
            }
            else if (NeedsPeriodicRedraw && (nowTs - _lastHeartbeatTs) >= Stopwatch.Frequency / 4)
            {
                _lastHeartbeatTs = nowTs;
                shouldDraw = true;
            }
        }

        if (shouldDraw)
        {
            _activeDrawCount++;
            InvalidateVisual();
        }

        double elapsedSec = (double)(nowTs - _vsyncWindowStartTs) / Stopwatch.Frequency;
        if (elapsedSec >= 0.5)
        {
            double vsync = _vsyncFrameCount / elapsedSec;
            double draw = _activeDrawCount / elapsedSec;
            Volatile.Write(ref _measuredVsyncFps, vsync);
            Volatile.Write(ref _measuredRenderFps, draw);
            _vsyncWindowStartTs = nowTs;
            _vsyncFrameCount = 0;
            _activeDrawCount = 0;
            RenderMetricsUpdated?.Invoke(vsync, draw);
        }

        if (_frameLoopActive && _topLevel is not null && !_frameRequested)
        {
            _frameRequested = true;
            _topLevel.RequestAnimationFrame(_onAnimationFrame);
        }
    }

    public sealed override void Render(DrawingContext context)
    {
        Rect bounds = new(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 1 || bounds.Height <= 1)
            return;

        TelemetryAnalyticsStore? store = Store;
        _storeSnapshot = store;
        context.Custom(new TelemetryDrawOperation(this, bounds, store));
    }

    internal void RenderToCanvasForTest(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store) =>
        RenderOnRenderThread(canvas, bounds, store);

    internal void RenderOnRenderThread(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        lock (_renderLock)
        {
            if (_disposed)
                return;

            canvas.Save();
            try
            {
                canvas.ClipRect(bounds);
                RenderSkia(canvas, bounds, store);
            }
            finally
            {
                canvas.Restore();
            }
        }
    }

    protected abstract void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store);

    private sealed class TelemetryDrawOperation(SkiaTelemetryControlBase owner, Rect bounds, TelemetryAnalyticsStore? store) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature skiaFeature)
                return;

            using ISkiaSharpApiLease lease = skiaFeature.Lease();
            SKRect rect = new(0f, 0f, (float)Bounds.Width, (float)Bounds.Height);
            owner.RenderOnRenderThread(lease.SkCanvas, rect, store ?? owner._storeSnapshot);
        }
    }
}
