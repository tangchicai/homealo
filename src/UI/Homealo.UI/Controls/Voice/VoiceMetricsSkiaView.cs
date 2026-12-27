using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.VisualTree;
using Homealo.UI.Controls.Forza;
using Homealo.Voice;
using SkiaSharp;

namespace Homealo.UI.Controls.Voice;

/// <summary>
/// Skia real-time voice audio &amp; network quality visualizer:
/// - Top live microphone dBFS bar with VAD threshold marker &amp; TX indicator
/// - Rolling 30s RTT (ms) + 2s Packet Loss (%) + Jitter waveform chart
/// </summary>
public sealed class VoiceMetricsSkiaView : Control, IDisposable
{
    public static readonly StyledProperty<VoiceSessionService?> VoiceServiceProperty =
        AvaloniaProperty.Register<VoiceMetricsSkiaView, VoiceSessionService?>(nameof(VoiceService));

    public static readonly StyledProperty<double> VadThresholdDbProperty =
        AvaloniaProperty.Register<VoiceMetricsSkiaView, double>(nameof(VadThresholdDb), defaultValue: -42.0);

    public VoiceSessionService? VoiceService
    {
        get => GetValue(VoiceServiceProperty);
        set => SetValue(VoiceServiceProperty, value);
    }

    public double VadThresholdDb
    {
        get => GetValue(VadThresholdDbProperty);
        set => SetValue(VadThresholdDbProperty, value);
    }

    private readonly Lock _renderLock = new();
    private readonly VoiceMetricsPoint[] _historyBuf = new VoiceMetricsPoint[60];
    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;
    private readonly SKPath _rttPath;
    private readonly SKPath _lossPath;
    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;

    private readonly List<Visual> _trackedAncestors = [];
    private readonly Action<TimeSpan> _onVSyncFrame;
    private volatile VoiceSessionService? _voiceServiceSnapshot;
    private double _vadThresholdDbSnapshot = -42.0;
    private TopLevel? _topLevel;
    private Window? _trackedWindow;
    private bool _loopActive;
    private bool _frameRequested;
    private long _lastGen = -1;
    private bool _dirty = true;
    private bool _disposed;

    static VoiceMetricsSkiaView()
    {
        VoiceServiceProperty.Changed.AddClassHandler<VoiceMetricsSkiaView>(static (v, e) =>
        {
            v._voiceServiceSnapshot = e.NewValue as VoiceSessionService;
            v._dirty = true;
        });
        VadThresholdDbProperty.Changed.AddClassHandler<VoiceMetricsSkiaView>(static (v, e) =>
        {
            Volatile.Write(ref v._vadThresholdDbSnapshot, e.GetNewValue<double>());
            v._dirty = true;
        });
    }

    public VoiceMetricsSkiaView()
    {
        ClipToBounds = true;
        _onVSyncFrame = OnVSyncFrame;
        _fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        _text = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _rttPath = new SKPath();
        _lossPath = new SKPath();
        _fontTitle = new SKFont(ForzaPalette.UiBold, 11.5f);
        _fontTiny = new SKFont(ForzaPalette.MonoBold, 9.5f);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _lastGen = -1;
        _dirty = true;
        SubscribeVisibilityWatchers();
        UpdateLoopState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnsubscribeVisibilityWatchers();
        _loopActive = false;
        _frameRequested = false;
        _topLevel = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty
            || change.Property == IsVisibleProperty
            || change.Property == VadThresholdDbProperty
            || change.Property == VoiceServiceProperty)
        {
            _dirty = true;
            UpdateLoopState();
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
            UpdateLoopState();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty)
            UpdateLoopState();
    }

    private bool ShouldRunLoop() =>
        !_disposed
        && _topLevel is not null
        && IsEffectivelyVisible
        && (_trackedWindow is null || _trackedWindow.WindowState != WindowState.Minimized);

    private void UpdateLoopState()
    {
        if (ShouldRunLoop())
        {
            if (!_loopActive)
            {
                _dirty = true;
                _loopActive = true;
                if (!_frameRequested && _topLevel is not null)
                {
                    _frameRequested = true;
                    _topLevel.RequestAnimationFrame(_onVSyncFrame);
                }
            }
        }
        else
        {
            _loopActive = false;
        }
    }

    private void OnVSyncFrame(TimeSpan _)
    {
        _frameRequested = false;
        if (!_loopActive || !ShouldRunLoop())
        {
            _loopActive = false;
            return;
        }

        if (Bounds.Width > 1 && Bounds.Height > 1)
        {
            long gen = VoiceService?.MetricsGeneration ?? 0;
            if (_dirty || gen != _lastGen || (VoiceService?.IsJoined ?? false))
            {
                _dirty = false;
                _lastGen = gen;
                InvalidateVisual();
            }
        }

        if (_loopActive && _topLevel is not null && !_frameRequested)
        {
            _frameRequested = true;
            _topLevel.RequestAnimationFrame(_onVSyncFrame);
        }
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 1 || bounds.Height <= 1) return;

        VoiceSessionService? service = VoiceService;
        double vadThresholdDb = VadThresholdDb;
        _voiceServiceSnapshot = service;
        Volatile.Write(ref _vadThresholdDbSnapshot, vadThresholdDb);
        context.Custom(new VoiceMetricsDrawOp(this, bounds, service, vadThresholdDb));
    }

    internal void RenderSkia(SKCanvas canvas, SKRect bounds) =>
        RenderOnRenderThread(canvas, bounds, _voiceServiceSnapshot, Volatile.Read(ref _vadThresholdDbSnapshot));

    internal void RenderOnRenderThread(SKCanvas canvas, SKRect bounds, VoiceSessionService? service, double vadThresholdDb)
    {
        lock (_renderLock)
        {
            if (_disposed)
                return;

            canvas.Save();
            try
            {
                canvas.ClipRect(bounds);
                RenderSkiaCore(canvas, bounds, service, vadThresholdDb);
            }
            finally
            {
                canvas.Restore();
            }
        }
    }

    private void RenderSkiaCore(SKCanvas canvas, SKRect bounds, VoiceSessionService? service, double vadThresholdDb)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 120 || h < 90) return;

        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(bounds, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 12f, 12f, _stroke);

        VoiceSessionSnapshot? snap = service?.GetSnapshot();
        int count = service?.CopyMetricsHistory(_historyBuf) ?? 0;

        float pad = 12f;

        // 1. Live Microphone Level & VAD Threshold Bar
        double micDb = snap?.MicLevelDb ?? -90.0;
        bool isTx = snap?.IsTransmitting ?? false;
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "MIC LEVEL & NETWORK QUALITY (RTT / 2s LOSS / JITTER)", pad, pad + 11f, SKTextAlign.Left, _fontTitle, _text);

        string statRight = snap is not null
            ? string.Create(CultureInfo.InvariantCulture, $"RTT {snap.AvgRttMs:F1}ms · 抖动 {snap.AvgJitterMs:F1}ms · 2s丢包 {snap.AvgLossPercent2s:F1}%")
            : "等待加入房间";
        _text.Color = (snap?.AvgLossPercent2s ?? 0) > 5.0 ? ForzaPalette.Red : ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, statRight, w - pad, pad + 11f, SKTextAlign.Right, _fontTiny, _text);

        SKRect micTrack = new(pad, pad + 19f, w - pad - 56f, pad + 31f);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(micTrack, 5f, 5f, _fill);

        float normLevel = (float)Math.Clamp((micDb + 65.0) / 65.0, 0.0, 1.0);
        float levelW = micTrack.Width * normLevel;
        if (levelW > 1f)
        {
            _fill.Color = isTx ? ForzaPalette.Green : ForzaPalette.Cyan.WithAlpha(0xAA);
            canvas.DrawRoundRect(new SKRect(micTrack.Left, micTrack.Top, micTrack.Left + levelW, micTrack.Bottom), 5f, 5f, _fill);
        }

        // VAD threshold marker
        float vadNorm = (float)Math.Clamp((vadThresholdDb + 65.0) / 65.0, 0.0, 1.0);
        float vadX = micTrack.Left + micTrack.Width * vadNorm;
        _stroke.Color = ForzaPalette.Amber;
        _stroke.StrokeWidth = 2f;
        canvas.DrawLine(vadX, micTrack.Top - 2f, vadX, micTrack.Bottom + 2f, _stroke);

        _text.Color = isTx ? ForzaPalette.Lime : ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, isTx ? "TX ON" : $"{micDb:F0}dB", w - pad, pad + 29f, SKTextAlign.Right, _fontTiny, _text);

        // 2. Rolling RTT (Cyan) & 2s Loss % (Red) Plot
        SKRect plot = new(pad + 30f, pad + 42f, w - pad - 30f, h - pad - 14f);
        if (plot.Height < 28f || plot.Width < 40f) return;

        _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x10);
        _stroke.StrokeWidth = 1f;
        for (int i = 0; i <= 3; i++)
        {
            float gy = plot.Top + plot.Height * i / 3f;
            canvas.DrawLine(plot.Left, gy, plot.Right, gy, _stroke);
        }

        double maxRtt = 50.0;
        for (int i = 0; i < count; i++)
        {
            if (_historyBuf[i].RttMs > maxRtt)
                maxRtt = _historyBuf[i].RttMs;
        }
        double rttCeiling = Math.Ceiling(maxRtt / 25.0) * 25.0;

        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, $"{rttCeiling:0}ms", plot.Left - 4f, plot.Top + 4f, SKTextAlign.Right, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "0", plot.Left - 4f, plot.Bottom + 3f, SKTextAlign.Right, _fontTiny, _text);

        _text.Color = ForzaPalette.Red;
        ForzaPalette.DrawText(canvas, "20%", plot.Right + 4f, plot.Top + 4f, SKTextAlign.Left, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "0%", plot.Right + 4f, plot.Bottom + 3f, SKTextAlign.Left, _fontTiny, _text);

        if (count >= 2)
        {
            _rttPath.Rewind();
            _lossPath.Rewind();
            for (int i = 0; i < count; i++)
            {
                float x = plot.Left + plot.Width * i / (count - 1);
                float yr = plot.Bottom - (float)Math.Clamp(_historyBuf[i].RttMs / rttCeiling, 0.0, 1.0) * plot.Height;
                float yl = plot.Bottom - (float)Math.Clamp(_historyBuf[i].LossPercent2s / 20.0, 0.0, 1.0) * plot.Height;

                if (i == 0)
                {
                    _rttPath.MoveTo(x, yr);
                    _lossPath.MoveTo(x, yl);
                }
                else
                {
                    _rttPath.LineTo(x, yr);
                    _lossPath.LineTo(x, yl);
                }
            }

            _stroke.Color = ForzaPalette.Red.WithAlpha(0xD8);
            _stroke.StrokeWidth = 1.8f;
            canvas.DrawPath(_lossPath, _stroke);

            _stroke.Color = ForzaPalette.Cyan;
            _stroke.StrokeWidth = 2.0f;
            canvas.DrawPath(_rttPath, _stroke);
        }

        // Legend bottom
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, "— RTT (ms)", plot.Left, h - 4f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = ForzaPalette.Red;
        ForzaPalette.DrawText(canvas, "— 2s 丢包率 (%)", plot.Left + 88f, h - 4f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = ForzaPalette.Amber;
        ForzaPalette.DrawText(canvas, "| VAD 阈值线", plot.Right, h - 4f, SKTextAlign.Right, _fontTiny, _text);
    }

    public void Dispose()
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            UnsubscribeVisibilityWatchers();

        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _loopActive = false;
            _frameRequested = false;
            _topLevel = null;
            _fill.Dispose();
            _stroke.Dispose();
            _text.Dispose();
            _rttPath.Dispose();
            _lossPath.Dispose();
            _fontTitle.Dispose();
            _fontTiny.Dispose();
        }
    }

    private sealed class VoiceMetricsDrawOp(VoiceMetricsSkiaView owner, Rect bounds, VoiceSessionService? service, double vadThresholdDb) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature skia)
                return;
            using ISkiaSharpApiLease lease = skia.Lease();
            SKRect rect = new(0f, 0f, (float)Bounds.Width, (float)Bounds.Height);
            owner.RenderOnRenderThread(lease.SkCanvas, rect, service ?? owner._voiceServiceSnapshot, vadThresholdDb);
        }
    }
}
