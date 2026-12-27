using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace Homealo.UI.Controls.Games;

/// <summary>
/// Event-driven Skia Red win-rate sparkline (0% idle CPU; shared by live AI Assist &amp; Full-Game Review).
/// </summary>
public sealed class WinRateSparkSkiaView : Control, IDisposable
{
    public static readonly StyledProperty<double[]?> PointsProperty =
        AvaloniaProperty.Register<WinRateSparkSkiaView, double[]?>(nameof(Points));

    public double[]? Points
    {
        get => GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    private readonly Lock _renderLock = new();
    private readonly SKPaint _fill = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _stroke = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
    private readonly SKPath _linePath = new();
    private readonly SKPath _areaPath = new();
    private bool _disposed;

    static WinRateSparkSkiaView()
    {
        PointsProperty.Changed.AddClassHandler<WinRateSparkSkiaView>(static (v, _) => v.InvalidateVisual());
    }

    public WinRateSparkSkiaView() => ClipToBounds = true;

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        double[]? pts = Points;
        context.Custom(new SparkDrawOp(this, bounds, pts));
    }

    internal void RenderOnRenderThread(SKCanvas canvas, SKRect bounds, double[]? points)
    {
        lock (_renderLock)
        {
            if (_disposed) return;

            float w = bounds.Width;
            float h = bounds.Height;
            _fill.Color = new SKColor(0x09, 0x0F, 0x1D);
            canvas.DrawRoundRect(bounds, 8f, 8f, _fill);

            float padX = 8f;
            float padY = 10f;
            float midY = h * 0.5f;

            using var dash = SKPathEffect.CreateDash([4f, 4f], 0f);
            _stroke.PathEffect = dash;
            _stroke.Color = new SKColor(0xD8, 0xB2, 0x73, 0x55);
            _stroke.StrokeWidth = 1f;
            canvas.DrawLine(padX, midY, w - padX, midY, _stroke);
            _stroke.PathEffect = null;

            if (points is null || points.Length < 2)
                return;

            _linePath.Rewind();
            _areaPath.Rewind();

            float innerW = Math.Max(1f, w - padX * 2f);
            float innerH = Math.Max(1f, h - padY * 2f);
            int n = points.Length - 1;
            float lastX = padX;
            float lastY = midY;

            for (int i = 0; i <= n; i++)
            {
                float x = padX + innerW * i / n;
                double clamped = Math.Clamp(points[i], 0.02, 0.98);
                float y = padY + (float)(1.0 - clamped) * innerH;
                if (i == 0)
                {
                    _linePath.MoveTo(x, y);
                    _areaPath.MoveTo(x, y);
                }
                else
                {
                    _linePath.LineTo(x, y);
                    _areaPath.LineTo(x, y);
                }
                lastX = x;
                lastY = y;
            }

            _areaPath.LineTo(lastX, h - padY);
            _areaPath.LineTo(padX, h - padY);
            _areaPath.Close();

            _fill.Color = new SKColor(0xE4, 0x80, 0x63, 0x38);
            canvas.DrawPath(_areaPath, _fill);

            _stroke.Color = new SKColor(0xF5, 0x9E, 0x0B, 0xE8);
            _stroke.StrokeWidth = 2f;
            canvas.DrawPath(_linePath, _stroke);

            _fill.Color = new SKColor(0xFE, 0xF3, 0xC7);
            canvas.DrawCircle(lastX, lastY, 3.5f, _fill);
        }
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _fill.Dispose();
            _stroke.Dispose();
            _linePath.Dispose();
            _areaPath.Dispose();
        }
    }

    private sealed class SparkDrawOp(WinRateSparkSkiaView owner, Rect bounds, double[]? points) : ICustomDrawOperation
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
            owner.RenderOnRenderThread(lease.SkCanvas, new SKRect(0f, 0f, (float)Bounds.Width, (float)Bounds.Height), points);
        }
    }
}
