using System.Globalization;
using Avalonia;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Adaptive-VSync Skia scrolling Speed &amp; RPM waveform chart (1m / 5m / 10m window).
/// </summary>
public sealed class SpeedRpmChartSkiaView : SkiaTelemetryControlBase
{
    public static readonly StyledProperty<long> WindowMsProperty =
        AvaloniaProperty.Register<SpeedRpmChartSkiaView, long>(nameof(WindowMs), defaultValue: 60_000L);

    public long WindowMs
    {
        get => GetValue(WindowMsProperty);
        set => SetValue(WindowMsProperty, value);
    }

    private long _windowMs = 60_000L;

    static SpeedRpmChartSkiaView()
    {
        WindowMsProperty.Changed.AddClassHandler<SpeedRpmChartSkiaView>(static (c, e) =>
        {
            Volatile.Write(ref c._windowMs, e.GetNewValue<long>());
            c.MarkDirty();
        });
    }

    private readonly TraceSample[] _traceBuf = new TraceSample[TelemetryAnalyticsStore.MaxTracePoints];
    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;
    private readonly SKPath _rpmPath;
    private readonly SKPath _speedPath;
    private readonly SKPath _areaPath;

    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;

    public SpeedRpmChartSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _rpmPath = TrackDisposable(new SKPath());
        _speedPath = TrackDisposable(new SKPath());
        _areaPath = TrackDisposable(new SKPath());
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 11.5f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiSemiBold, 9.5f));
    }

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 80 || h < 80) return;

        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        bool imp = snap.UseImperial;
        float speedFactor = imp ? 0.621371f : 1f;
        string unit = imp ? "mph" : "km/h";

        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(bounds, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 12f, 12f, _stroke);

        long winMs = Math.Max(15_000L, Volatile.Read(ref _windowMs));
        int totalCount = store?.CopySingleTrace(_traceBuf) ?? 0;
        long nowMs = totalCount > 0
            ? Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _traceBuf[totalCount - 1].TimestampMs)
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long fromMs = nowMs - winMs;

        // Binary search start index
        int lo = 0;
        int hi = totalCount;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_traceBuf[mid].TimestampMs < fromMs) lo = mid + 1;
            else hi = mid;
        }
        int startIdx = lo;
        int count = totalCount - startIdx;

        float maxVal = 0f;
        for (int i = startIdx; i < totalCount; i++)
        {
            float s = _traceBuf[i].SpeedKph * speedFactor;
            if (s > maxVal) maxVal = s;
        }
        int peakInt = (int)MathF.Round(maxVal);
        float ceiling = maxVal < 60f ? 60f : MathF.Ceiling(maxVal / 40f) * 40f;

        // Header
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "SPEED & RPM TRACE", 12f, 18f, SKTextAlign.Left, _fontTitle, _text);

        int mins = (int)Math.Max(1, winMs / 60_000L);
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"{mins}m · PEAK {peakInt} {unit}"), w - 12f, 18f, SKTextAlign.Right, _fontTiny, _text);

        // Plot bounds
        float padL = 36f;
        float padR = 10f;
        float padT = 28f;
        float padB = 22f;
        float plotW = Math.Max(1f, w - padL - padR);
        float plotH = Math.Max(1f, h - padT - padB);

        // Grid + Y labels
        _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x10);
        _stroke.StrokeWidth = 1f;
        _text.Color = ForzaPalette.TextMuted;
        for (int i = 0; i <= 4; i++)
        {
            float gy = padT + (plotH * 0.25f) * i;
            canvas.DrawLine(padL, gy, w - padR, gy, _stroke);
            int yVal = (int)MathF.Round(ceiling - ceiling * 0.25f * i);
            ForzaPalette.DrawText(canvas, yVal.ToString(CultureInfo.InvariantCulture), padL - 6f, gy + 3.5f, SKTextAlign.Right, _fontTiny, _text);
        }
        for (int i = 0; i <= 5; i++)
        {
            float gx = padL + (plotW / 5f) * i;
            canvas.DrawLine(gx, padT, gx, padT + plotH, _stroke);
        }

        // Bottom axis labels
        ForzaPalette.DrawText(canvas, $"-{mins}m", padL, h - 6f, SKTextAlign.Left, _fontTiny, _text);
        double curSpeed = snap.Payload is null ? 0.0 : (imp ? snap.Payload.SpeedMph : snap.Payload.Speed);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"{Math.Round(curSpeed):0} {unit}"), padL + plotW * 0.5f, h - 6f, SKTextAlign.Center, _fontTiny, _text);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "NOW", w - padR, h - 6f, SKTextAlign.Right, _fontTiny, _text);

        if (count < 2)
            return;

        int maxPts = Math.Max(60, (int)plotW);
        int stride = Math.Max(1, count / maxPts);

        float XOf(long ts) => padL + (float)((double)(ts - fromMs) / winMs) * plotW;
        float YSpeed(float kph) => padT + (1f - Math.Clamp((kph * speedFactor) / ceiling, 0f, 1f)) * plotH;
        float YRpm(float norm) => padT + (1f - Math.Clamp(norm, 0f, 1f)) * plotH;

        _rpmPath.Rewind();
        _speedPath.Rewind();
        _areaPath.Rewind();

        float firstX = padL;
        float lastX = padL;
        float lastY = padT + plotH;

        for (int i = startIdx; i < totalCount; i += stride)
        {
            TraceSample pt = _traceBuf[i];
            float x = XOf(pt.TimestampMs);
            float ys = YSpeed(pt.SpeedKph);
            float yr = YRpm(pt.RpmNorm);

            if (i == startIdx)
            {
                firstX = x;
                _rpmPath.MoveTo(x, yr);
                _speedPath.MoveTo(x, ys);
                _areaPath.MoveTo(x, ys);
            }
            else
            {
                _rpmPath.LineTo(x, yr);
                _speedPath.LineTo(x, ys);
                _areaPath.LineTo(x, ys);
            }
            lastX = x;
            lastY = ys;
        }

        TraceSample tail = _traceBuf[totalCount - 1];
        lastX = XOf(tail.TimestampMs);
        lastY = YSpeed(tail.SpeedKph);
        _rpmPath.LineTo(lastX, YRpm(tail.RpmNorm));
        _speedPath.LineTo(lastX, lastY);
        _areaPath.LineTo(lastX, lastY);
        _areaPath.LineTo(lastX, padT + plotH);
        _areaPath.LineTo(firstX, padT + plotH);
        _areaPath.Close();

        // Area gradient fill under speed curve
        using (SKShader grad = SKShader.CreateLinearGradient(
            new SKPoint(0f, padT),
            new SKPoint(0f, padT + plotH),
            [ForzaPalette.Cyan.WithAlpha(0x46), ForzaPalette.Cyan.WithAlpha(0x03)],
            SKShaderTileMode.Clamp))
        {
            _fill.Shader = grad;
            canvas.DrawPath(_areaPath, _fill);
            _fill.Shader = null;
        }

        // RPM curve
        _stroke.Color = ForzaPalette.Lime.WithAlpha(0x60);
        _stroke.StrokeWidth = 1.35f;
        canvas.DrawPath(_rpmPath, _stroke);

        // Speed curve
        _stroke.Color = ForzaPalette.Cyan;
        _stroke.StrokeWidth = 2.1f;
        canvas.DrawPath(_speedPath, _stroke);

        // Tip dot
        _fill.Color = SKColors.White;
        canvas.DrawCircle(lastX, lastY, 3.2f, _fill);
    }
}
