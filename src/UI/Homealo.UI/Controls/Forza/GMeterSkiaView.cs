using System.Globalization;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// High-refresh-rate G-Force radar with glowing trail, Lat/Long/Peak G readouts,
/// plus Timing &amp; Performance cells (Current Lap, Best Lap, 0-100/0-60 Timer, Top Speed).
/// </summary>
public sealed class GMeterSkiaView : SkiaTelemetryControlBase
{
    private readonly GForceSample[] _trailBuf = new GForceSample[TelemetryAnalyticsStore.MaxGTrailPoints];
    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;

    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontVal;
    private readonly SKFont _fontReadout;

    public GMeterSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 11.5f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiBold, 9.5f));
        _fontVal = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 15f));
        _fontReadout = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 14f));
    }

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 80 || h < 120) return;

        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        TelemetryPayloadDto? t = snap.Payload;
        bool imp = snap.UseImperial;

        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(bounds, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 12f, 12f, _stroke);

        float pad = 12f;

        // Header
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "G-FORCE", pad, pad + 12f, SKTextAlign.Left, _fontTitle, _text);
        _text.Color = ForzaPalette.Lime;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"PEAK {snap.PeakG:F2} G"), w - pad, pad + 12f, SKTextAlign.Right, _fontTiny, _text);

        // Layout: G-radar takes top ~56%, Timing Grid takes bottom ~44%
        float timingH = Math.Clamp(h * 0.36f, 108f, 146f);
        float readoutH = 26f;
        float radarTop = pad + 20f;
        float radarBottom = Math.Max(radarTop + 60f, h - pad - timingH - readoutH - 12f);

        float cx = w * 0.5f;
        float cy = (radarTop + radarBottom) * 0.5f;
        float radius = Math.Max(26f, Math.Min(w - pad * 2f, radarBottom - radarTop) * 0.46f);
        const float maxG = 2.0f;

        // Concentric rings
        _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x18);
        _stroke.StrokeWidth = 1f;
        for (int i = 1; i <= 4; i++)
            canvas.DrawCircle(cx, cy, radius * i * 0.25f, _stroke);

        // Crosshairs
        canvas.DrawLine(cx - radius, cy, cx + radius, cy, _stroke);
        canvas.DrawLine(cx, cy - radius, cx, cy + radius, _stroke);

        // Axis labels
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "BRK", cx, cy - radius + 11f, SKTextAlign.Center, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "ACC", cx, cy + radius - 3f, SKTextAlign.Center, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "1G", cx + radius * 0.5f - 2f, cy - 4f, SKTextAlign.Right, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "2G", cx + radius - 2f, cy - 4f, SKTextAlign.Right, _fontTiny, _text);

        // Trail
        int trailCount = store?.CopySingleGTrail(_trailBuf) ?? 0;
        for (int i = 0; i < trailCount; i++)
        {
            GForceSample pt = _trailBuf[i];
            float frac = (float)(i + 1) / trailCount;
            float px = cx + Math.Clamp(pt.Lateral / maxG, -1.06f, 1.06f) * radius;
            float py = cy + Math.Clamp(pt.Longitudinal / maxG, -1.06f, 1.06f) * radius;
            _fill.Color = ForzaPalette.Lime.WithAlpha((byte)(frac * 125));
            canvas.DrawCircle(px, py, 2f + frac * 2.4f, _fill);
        }

        // Current vector & orb
        float curLat = (float)(t?.G.Lat ?? 0.0);
        float curLong = (float)(t?.G.Long ?? 0.0);
        float bx = cx + Math.Clamp(curLat / maxG, -1.04f, 1.04f) * radius;
        float by = cy + Math.Clamp(curLong / maxG, -1.04f, 1.04f) * radius;

        _stroke.Color = ForzaPalette.Lime.WithAlpha(0x88);
        _stroke.StrokeWidth = 1.8f;
        canvas.DrawLine(cx, cy, bx, by, _stroke);

        _fill.Color = ForzaPalette.Lime.WithAlpha(0x40);
        canvas.DrawCircle(bx, by, 10f, _fill);
        _fill.Color = ForzaPalette.Lime;
        canvas.DrawCircle(bx, by, 5.2f, _fill);

        // Lat / Long chips
        float readoutY = radarBottom + 4f;
        float halfChipW = (w - pad * 2f - 6f) * 0.5f;
        DrawMiniChip(canvas, new SKRect(pad, readoutY, pad + halfChipW, readoutY + readoutH), "LAT", string.Create(CultureInfo.InvariantCulture, $"{curLat:F2} G"), ForzaPalette.Cyan);
        DrawMiniChip(canvas, new SKRect(pad + halfChipW + 6f, readoutY, w - pad, readoutY + readoutH), "LONG", string.Create(CultureInfo.InvariantCulture, $"{curLong:F2} G"), ForzaPalette.Lime);

        // Timing & Performance 2x2 grid
        float gridTop = readoutY + readoutH + 8f;
        float gridBottom = h - pad;
        float cellW = (w - pad * 2f - 6f) * 0.5f;
        float cellH = (gridBottom - gridTop - 6f) * 0.5f;
        if (cellH < 30f) return;

        string curLapStr = ForzaPalette.FormatLapTime(t?.CurrentLap ?? 0);
        string bestLapStr = ForzaPalette.FormatLapTime(t?.BestLap ?? 0);
        string accelStr = snap.AccelPhase switch
        {
            AccelTimerPhase.Ready => "READY",
            AccelTimerPhase.Running => "RUN...",
            AccelTimerPhase.Done when snap.AccelResultSec is { } s => string.Create(CultureInfo.InvariantCulture, $"{s:F2}s"),
            _ => snap.AccelResultSec is { } prev ? string.Create(CultureInfo.InvariantCulture, $"{prev:F2}s") : "--.--s"
        };
        double topDisp = imp ? snap.TopSpeedKph * 0.621371 : snap.TopSpeedKph;
        string topStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(topDisp):0} {(imp ? "mph" : "km/h")}");

        DrawPerfCell(canvas, new SKRect(pad, gridTop, pad + cellW, gridTop + cellH), "CURRENT LAP", curLapStr, ForzaPalette.TextPrimary);
        DrawPerfCell(canvas, new SKRect(pad + cellW + 6f, gridTop, w - pad, gridTop + cellH), "BEST LAP", bestLapStr, ForzaPalette.Lime);
        DrawPerfCell(canvas, new SKRect(pad, gridTop + cellH + 6f, pad + cellW, gridBottom), imp ? "0-60 MPH" : "0-100 KM/H", accelStr, ForzaPalette.Cyan);
        DrawPerfCell(canvas, new SKRect(pad + cellW + 6f, gridTop + cellH + 6f, w - pad, gridBottom), "TOP SPEED", topStr, ForzaPalette.TextPrimary);
    }

    private void DrawMiniChip(SKCanvas canvas, SKRect rect, string key, string val, SKColor valColor)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rect, 6f, 6f, _fill);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, key, rect.Left + 8f, rect.MidY + 3.5f, SKTextAlign.Left, _fontTiny, _text);

        _text.Color = valColor;
        ForzaPalette.DrawText(canvas, val, rect.Right - 8f, rect.MidY + 4.5f, SKTextAlign.Right, _fontReadout, _text);
    }

    private void DrawPerfCell(SKCanvas canvas, SKRect rect, string label, string value, SKColor valColor)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rect, 8f, 8f, _fill);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, label, rect.Left + 8f, rect.Top + 14f, SKTextAlign.Left, _fontTiny, _text);

        _text.Color = valColor;
        ForzaPalette.DrawText(canvas, value, rect.Left + 8f, rect.Bottom - 9f, SKTextAlign.Left, _fontVal, _text);
    }
}
