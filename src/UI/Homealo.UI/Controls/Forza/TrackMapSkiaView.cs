using System.Globalization;
using Avalonia;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Adaptive-VSync Skia Track Trajectory Map supporting:
/// - Single-car mode: speed-colored polyline + directional car heading chevron + live coordinates
/// - Dual-car PK mode: unified coordinate system overlaying Red Car A &amp; Blue Car B trails + heading chevrons + legend
/// </summary>
public sealed class TrackMapSkiaView : SkiaTelemetryControlBase
{
    public static readonly StyledProperty<bool> IsDualPkModeProperty =
        AvaloniaProperty.Register<TrackMapSkiaView, bool>(nameof(IsDualPkMode));

    public static readonly StyledProperty<bool> ShowCardChromeProperty =
        AvaloniaProperty.Register<TrackMapSkiaView, bool>(nameof(ShowCardChrome), defaultValue: true);

    public bool IsDualPkMode
    {
        get => GetValue(IsDualPkModeProperty);
        set => SetValue(IsDualPkModeProperty, value);
    }

    public bool ShowCardChrome
    {
        get => GetValue(ShowCardChromeProperty);
        set => SetValue(ShowCardChromeProperty, value);
    }

    private volatile bool _isDualPkMode;
    private volatile bool _showCardChrome = true;

    static TrackMapSkiaView()
    {
        IsDualPkModeProperty.Changed.AddClassHandler<TrackMapSkiaView>(static (c, e) =>
        {
            c._isDualPkMode = e.GetNewValue<bool>();
            c.MarkDirty();
        });
        ShowCardChromeProperty.Changed.AddClassHandler<TrackMapSkiaView>(static (c, e) =>
        {
            c._showCardChrome = e.GetNewValue<bool>();
            c.MarkDirty();
        });
    }

    private readonly TrackSample[] _bufA = new TrackSample[TelemetryAnalyticsStore.MaxTrackPoints];
    private readonly TrackSample[] _bufB = new TrackSample[TelemetryAnalyticsStore.MaxTrackPoints];

    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;
    private readonly SKPath _path;

    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontMarker;

    public TrackMapSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _path = TrackDisposable(new SKPath());
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 11.5f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiSemiBold, 10f));
        _fontMarker = TrackDisposable(new SKFont(ForzaPalette.UiBold, 10.5f));
    }

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 60 || h < 60) return;

        bool showChrome = _showCardChrome;
        if (showChrome)
        {
            _fill.Color = ForzaPalette.BgCard;
            canvas.DrawRoundRect(bounds, 12f, 12f, _fill);
            _stroke.Color = ForzaPalette.BorderSubtle;
            _stroke.StrokeWidth = 1f;
            canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 12f, 12f, _stroke);
        }

        float headerH = showChrome ? 26f : 0f;
        SKRect plot = new(6f, headerH + 4f, w - 6f, h - 6f);

        // Tactical grid
        _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x0B);
        _stroke.StrokeWidth = 1f;
        const float step = 28f;
        for (float gx = plot.Left + step; gx < plot.Right; gx += step)
            canvas.DrawLine(gx, plot.Top, gx, plot.Bottom, _stroke);
        for (float gy = plot.Top + step; gy < plot.Bottom; gy += step)
            canvas.DrawLine(plot.Left, gy, plot.Right, gy, _stroke);

        if (_isDualPkMode)
            RenderDualMap(canvas, bounds, plot, store, showChrome);
        else
            RenderSingleMap(canvas, bounds, plot, store, showChrome);
    }

    private void RenderSingleMap(SKCanvas canvas, SKRect bounds, SKRect plot, TelemetryAnalyticsStore? store, bool showChrome)
    {
        TrackBounds tb = TrackBounds.Empty;
        PositionDto? latestPos = null;
        int count = store is not null ? store.CopySingleTrack(_bufA, out tb, out latestPos) : 0;

        if (showChrome)
        {
            _text.Color = ForzaPalette.TextPrimary;
            ForzaPalette.DrawText(canvas, "TRACK TRAJECTORY", 12f, 18f, SKTextAlign.Left, _fontTitle, _text);

            string coordText = latestPos is not null
                ? string.Create(CultureInfo.InvariantCulture, $"X {latestPos.X:F0} · Z {latestPos.Z:F0} · ALT {latestPos.Y:F0}m")
                : "等待赛道坐标...";
            _text.Color = ForzaPalette.TextMuted;
            ForzaPalette.DrawText(canvas, coordText, bounds.Right - 12f, 18f, SKTextAlign.Right, _fontTiny, _text);
        }

        if (count < 2 || !tb.Valid)
        {
            _text.Color = ForzaPalette.TextMuted;
            ForzaPalette.DrawText(canvas, "等待 Forza 遥测坐标（或点击模拟跑圈）", plot.MidX, plot.MidY + 4f, SKTextAlign.Center, _fontTiny, _text);
            return;
        }

        float pad = 18f;
        float spanX = MathF.Max(40f, tb.MaxX - tb.MinX);
        float spanZ = MathF.Max(40f, tb.MaxZ - tb.MinZ);
        float scale = MathF.Min((plot.Width - pad * 2f) / spanX, (plot.Height - pad * 2f) / spanZ);
        float midX = (tb.MinX + tb.MaxX) * 0.5f;
        float midZ = (tb.MinZ + tb.MaxZ) * 0.5f;
        float cx = plot.MidX;
        float cy = plot.MidY;

        float ToX(float x) => cx + (x - midX) * scale;
        float ToY(float z) => cy - (z - midZ) * scale;

        int stride = Math.Max(1, count / 900);
        _stroke.StrokeWidth = 2.6f;

        for (int i = stride; i < count; i += stride)
        {
            TrackSample a = _bufA[i - stride];
            TrackSample c = _bufA[i];
            _stroke.Color = ForzaPalette.SpeedToColor(c.SpeedKph);
            canvas.DrawLine(ToX(a.X), ToY(a.Z), ToX(c.X), ToY(c.Z), _stroke);
        }

        if (latestPos is not null && (latestPos.X != 0 || latestPos.Z != 0))
            DrawCarChevron(canvas, ToX((float)latestPos.X), ToY((float)latestPos.Z), (float)latestPos.Yaw, ForzaPalette.Lime, null);
    }

    private void RenderDualMap(SKCanvas canvas, SKRect bounds, SKRect plot, TelemetryAnalyticsStore? store, bool showChrome)
    {
        int countA = 0, countB = 0;
        TrackBounds tb = TrackBounds.Empty;
        PositionDto? posA = null, posB = null;
        string labelA = "A", labelB = "B";

        store?.CopyDualTracks(_bufA, _bufB, out countA, out countB, out tb, out posA, out posB, out labelA, out labelB);

        if (showChrome)
        {
            _text.Color = ForzaPalette.TextPrimary;
            ForzaPalette.DrawText(canvas, "DUAL TRACK OVERLAY (统一坐标系)", 12f, 18f, SKTextAlign.Left, _fontTitle, _text);

            // Legend right
            float rx = bounds.Right - 12f;
            _text.Color = ForzaPalette.Cyan;
            string legB = $"● B {labelB}";
            ForzaPalette.DrawText(canvas, legB, rx, 18f, SKTextAlign.Right, _fontTiny, _text);

            float legBW = _fontTiny.MeasureText(legB) + 14f;
            _text.Color = ForzaPalette.Red;
            ForzaPalette.DrawText(canvas, $"● A {labelA}", rx - legBW, 18f, SKTextAlign.Right, _fontTiny, _text);
        }

        bool hasPosA = posA is not null && (posA.X != 0 || posA.Z != 0);
        bool hasPosB = posB is not null && (posB.X != 0 || posB.Z != 0);
        if ((countA < 2 && countB < 2 && !hasPosA && !hasPosB) || !tb.Valid)
        {
            _text.Color = ForzaPalette.TextMuted;
            ForzaPalette.DrawText(canvas, "等待双车轨迹（点击「双车模拟 PK」即可立即体验）", plot.MidX, plot.MidY + 4f, SKTextAlign.Center, _fontTiny, _text);
            return;
        }

        float pad = 22f;
        float spanX = MathF.Max(40f, tb.MaxX - tb.MinX);
        float spanZ = MathF.Max(40f, tb.MaxZ - tb.MinZ);
        float scale = MathF.Min((plot.Width - pad * 2f) / spanX, (plot.Height - pad * 2f) / spanZ);
        float midX = (tb.MinX + tb.MaxX) * 0.5f;
        float midZ = (tb.MinZ + tb.MaxZ) * 0.5f;
        float cx = plot.MidX;
        float cy = plot.MidY;

        float ToX(float x) => cx + (x - midX) * scale;
        float ToY(float z) => cy - (z - midZ) * scale;

        // Draw Car B (Blue) trail first, then Car A (Red) trail on top
        DrawSolidTrail(canvas, _bufB.AsSpan(0, countB), ToX, ToY, ForzaPalette.Cyan.WithAlpha(0xCC));
        DrawSolidTrail(canvas, _bufA.AsSpan(0, countA), ToX, ToY, ForzaPalette.Red.WithAlpha(0xE0));

        // Optional dotted connector between cars showing relative spacing
        if (hasPosA && hasPosB)
        {
            float ax = ToX((float)posA!.X);
            float ay = ToY((float)posA.Z);
            float bx = ToX((float)posB!.X);
            float by = ToY((float)posB.Z);
            _stroke.Color = new SKColor(0xF8, 0xFA, 0xFC, 0x45);
            _stroke.StrokeWidth = 1.2f;
            canvas.DrawLine(ax, ay, bx, by, _stroke);
        }

        if (hasPosB)
            DrawCarChevron(canvas, ToX((float)posB!.X), ToY((float)posB.Z), (float)posB.Yaw, ForzaPalette.Cyan, "B");
        if (hasPosA)
            DrawCarChevron(canvas, ToX((float)posA!.X), ToY((float)posA.Z), (float)posA.Yaw, ForzaPalette.Red, "A");
    }

    private void DrawSolidTrail(SKCanvas canvas, ReadOnlySpan<TrackSample> pts, Func<float, float> toX, Func<float, float> toY, SKColor color)
    {
        if (pts.Length < 2) return;
        int stride = Math.Max(1, pts.Length / 750);
        _path.Rewind();
        _path.MoveTo(toX(pts[0].X), toY(pts[0].Z));
        for (int i = stride; i < pts.Length; i += stride)
            _path.LineTo(toX(pts[i].X), toY(pts[i].Z));
        TrackSample tail = pts[^1];
        _path.LineTo(toX(tail.X), toY(tail.Z));

        _stroke.Color = color;
        _stroke.StrokeWidth = 2.6f;
        canvas.DrawPath(_path, _stroke);
    }

    private void DrawCarChevron(SKCanvas canvas, float px, float py, float yawRad, SKColor color, string? tag)
    {
        // Outer glow halo
        _fill.Color = color.WithAlpha(0x3D);
        canvas.DrawCircle(px, py, 12f, _fill);

        canvas.Save();
        canvas.Translate(px, py);
        canvas.RotateRadians(yawRad);

        _path.Rewind();
        _path.MoveTo(0f, -8.5f);
        _path.LineTo(6f, 6.5f);
        _path.LineTo(0f, 3.2f);
        _path.LineTo(-6f, 6.5f);
        _path.Close();

        _fill.Color = color;
        canvas.DrawPath(_path, _fill);

        _stroke.Color = SKColors.White;
        _stroke.StrokeWidth = 1.3f;
        canvas.DrawPath(_path, _stroke);
        canvas.Restore();

        if (!string.IsNullOrEmpty(tag))
        {
            _text.Color = SKColors.White;
            ForzaPalette.DrawText(canvas, tag, px + 10f, py - 6f, SKTextAlign.Left, _fontMarker, _text);
        }
    }
}
