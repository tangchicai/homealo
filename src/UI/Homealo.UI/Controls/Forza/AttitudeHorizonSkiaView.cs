using System.Globalization;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Pro Telemetry Lab rendered via adaptive-VSync Skia:
/// Drift &amp; Handling Balance, Ideal Driving Line &amp; AI Brake Coach, and Pitch/Roll Artificial Horizon.
/// </summary>
public sealed class AttitudeHorizonSkiaView : SkiaTelemetryControlBase
{
    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;

    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontDrift;
    private readonly SKFont _fontStat;

    public AttitudeHorizonSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 11.5f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiBold, 9.5f));
        _fontDrift = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 26f));
        _fontStat = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 13f));
    }

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 100 || h < 160) return;

        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        TelemetryPayloadDto? t = snap.Payload;

        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(bounds, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f), 12f, 12f, _stroke);

        float pad = 12f;
        float y = pad;

        // 1. Drift & Handling Balance
        float driftH = 66f;
        DrawDriftBlock(canvas, new SKRect(pad, y, w - pad, y + driftH), t, snap);
        y += driftH + 8f;

        // 2. Driving Line & AI Brake Coach
        float coachH = 74f;
        DrawCoachBlock(canvas, new SKRect(pad, y, w - pad, y + coachH), t);
        y += coachH + 8f;

        // 3. Attitude Artificial Horizon (remaining height)
        SKRect horizonBlock = new(pad, y, w - pad, h - pad);
        if (horizonBlock.Height > 70f)
            DrawHorizonBlock(canvas, horizonBlock, t, snap);
    }

    private void DrawDriftBlock(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, SingleDriverSnapshot snap)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(area, 8f, 8f, _fill);

        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "DRIFT & HANDLING", area.Left + 10f, area.Top + 15f, SKTextAlign.Left, _fontTitle, _text);
        _text.Color = ForzaPalette.Amber;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"MAX {snap.PeakDriftDeg:F1}°"), area.Right - 10f, area.Top + 15f, SKTextAlign.Right, _fontTiny, _text);

        double drift = t?.Driving.Drift ?? 0.0;
        _text.Color = Math.Abs(drift) > 12.0 ? ForzaPalette.Amber : ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"{drift:F1}°"), area.Left + 10f, area.Bottom - 12f, SKTextAlign.Left, _fontDrift, _text);

        // Balance gauge
        float barLeft = area.Left + Math.Min(110f, area.Width * 0.36f);
        float barRight = area.Right - 10f;
        double bal = Math.Clamp(t?.Driving.Balance ?? 0.0, -1.0, 1.0);
        string stateTxt = bal < -0.18 ? "UNDERSTEER" : bal > 0.18 ? "OVERSTEER" : "NEUTRAL";

        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, "UNDER", barLeft, area.Top + 34f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = bal < -0.18 ? ForzaPalette.Cyan : bal > 0.18 ? ForzaPalette.Amber : ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, stateTxt, (barLeft + barRight) * 0.5f, area.Top + 34f, SKTextAlign.Center, _fontTiny, _text);
        _text.Color = ForzaPalette.Amber;
        ForzaPalette.DrawText(canvas, "OVER", barRight, area.Top + 34f, SKTextAlign.Right, _fontTiny, _text);

        SKRect track = new(barLeft, area.Top + 42f, barRight, area.Top + 52f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(track, 5f, 5f, _fill);

        float midX = track.MidX;
        if (bal < -0.01)
        {
            float fw = (float)(track.Width * 0.5 * Math.Abs(bal));
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(midX - fw, track.Top, midX, track.Bottom), 5f, 5f, _fill);
        }
        else if (bal > 0.01)
        {
            float fw = (float)(track.Width * 0.5 * bal);
            _fill.Color = ForzaPalette.Amber;
            canvas.DrawRoundRect(new SKRect(midX, track.Top, midX + fw, track.Bottom), 5f, 5f, _fill);
        }

        _stroke.Color = SKColors.White.WithAlpha(0x70);
        _stroke.StrokeWidth = 1.4f;
        canvas.DrawLine(midX, track.Top - 2f, midX, track.Bottom + 2f, _stroke);
    }

    private void DrawCoachBlock(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(area, 8f, 8f, _fill);

        double line = Math.Clamp(t?.Driving.Line ?? 0.0, -1.0, 1.0);
        double aiBrake = Math.Clamp(t?.Driving.AiBrake ?? 0.0, -1.0, 1.0);

        string hint = Math.Abs(line) < 0.15 ? "IDEAL LINE" : line < 0 ? "MOVE RIGHT ->" : "<- MOVE LEFT";
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "DRIVING LINE & AI BRAKE", area.Left + 10f, area.Top + 15f, SKTextAlign.Left, _fontTitle, _text);
        _text.Color = Math.Abs(line) < 0.15 ? ForzaPalette.Lime : ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, hint, area.Right - 10f, area.Top + 15f, SKTextAlign.Right, _fontTiny, _text);

        // Driving line dot
        SKRect lineTrack = new(area.Left + 10f, area.Top + 26f, area.Right - 10f, area.Top + 34f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(lineTrack, 4f, 4f, _fill);
        _stroke.Color = SKColors.White.WithAlpha(0x60);
        _stroke.StrokeWidth = 1.2f;
        canvas.DrawLine(lineTrack.MidX, lineTrack.Top - 2f, lineTrack.MidX, lineTrack.Bottom + 2f, _stroke);

        float dotX = lineTrack.MidX + (float)(line * lineTrack.Width * 0.46);
        _fill.Color = Math.Abs(line) < 0.15 ? ForzaPalette.Lime : ForzaPalette.Cyan;
        canvas.DrawCircle(dotX, lineTrack.MidY, 5.5f, _fill);

        // AI brake delta bar
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "LIGHT", area.Left + 10f, area.Top + 50f, SKTextAlign.Left, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "AI BRAKE DELTA", area.MidX, area.Top + 50f, SKTextAlign.Center, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, "HARD", area.Right - 10f, area.Top + 50f, SKTextAlign.Right, _fontTiny, _text);

        SKRect brkTrack = new(area.Left + 10f, area.Top + 56f, area.Right - 10f, area.Top + 64f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(brkTrack, 4f, 4f, _fill);
        if (aiBrake < -0.02)
        {
            float fw = (float)(brkTrack.Width * 0.5 * Math.Abs(aiBrake));
            _fill.Color = ForzaPalette.Green;
            canvas.DrawRoundRect(new SKRect(brkTrack.MidX - fw, brkTrack.Top, brkTrack.MidX, brkTrack.Bottom), 4f, 4f, _fill);
        }
        else if (aiBrake > 0.02)
        {
            float fw = (float)(brkTrack.Width * 0.5 * aiBrake);
            _fill.Color = ForzaPalette.Red;
            canvas.DrawRoundRect(new SKRect(brkTrack.MidX, brkTrack.Top, brkTrack.MidX + fw, brkTrack.Bottom), 4f, 4f, _fill);
        }
        canvas.DrawLine(brkTrack.MidX, brkTrack.Top - 2f, brkTrack.MidX, brkTrack.Bottom + 2f, _stroke);
    }

    private void DrawHorizonBlock(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, SingleDriverSnapshot snap)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(area, 8f, 8f, _fill);

        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, "ATTITUDE HORIZON", area.Left + 10f, area.Top + 15f, SKTextAlign.Left, _fontTitle, _text);
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"BEST AIR {snap.AirBestSec:F2}s"), area.Right - 10f, area.Top + 15f, SKTextAlign.Right, _fontTiny, _text);

        float statsH = 26f;
        SKRect view = new(area.Left + 8f, area.Top + 22f, area.Right - 8f, area.Bottom - statsH - 8f);
        if (view.Height > 30f)
        {
            double pitchDeg = Math.Clamp(t?.Attitude.Pitch ?? 0.0, -45.0, 45.0);
            double rollRad = Math.Clamp(t?.Attitude.Roll ?? 0.0, -60.0, 60.0) * (Math.PI / 180.0);
            bool airborne = t?.Attitude.Airborne ?? false;

            float cx = view.MidX;
            float cy = view.MidY;
            float diag = float.Hypot(view.Width, view.Height);
            float pxPerDeg = (view.Height * 0.42f) / 25f;

            canvas.Save();
            canvas.ClipRoundRect(new SKRoundRect(view, 8f, 8f), SKClipOperation.Intersect, true);

            canvas.Save();
            canvas.Translate(cx, cy);
            canvas.RotateRadians((float)-rollRad);
            canvas.Translate(0f, (float)(pitchDeg * pxPerDeg));

            // Sky
            using (SKShader sky = SKShader.CreateLinearGradient(new SKPoint(0, -diag), new SKPoint(0, 0),
                [new SKColor(0x0A, 0x1E, 0x35), new SKColor(0x12, 0x31, 0x4F)], SKShaderTileMode.Clamp))
            {
                _fill.Shader = sky;
                canvas.DrawRect(-diag, -diag, diag * 2f, diag, _fill);
                _fill.Shader = null;
            }

            // Ground
            using (SKShader gnd = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, diag),
                [new SKColor(0x2A, 0x1D, 0x13), new SKColor(0x12, 0x0D, 0x0A)], SKShaderTileMode.Clamp))
            {
                _fill.Shader = gnd;
                canvas.DrawRect(-diag, 0, diag * 2f, diag, _fill);
                _fill.Shader = null;
            }

            // Horizon line
            _stroke.Color = airborne ? ForzaPalette.Cyan : ForzaPalette.Lime;
            _stroke.StrokeWidth = 2f;
            canvas.DrawLine(-diag, 0, diag, 0, _stroke);

            // Pitch ladder
            _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x58);
            _stroke.StrokeWidth = 1.2f;
            _text.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x8C);
            foreach (int deg in new[] { -20, -10, 10, 20 })
            {
                float ly = -deg * pxPerDeg;
                float halfW = Math.Abs(deg) == 10 ? 20f : 32f;
                canvas.DrawLine(-halfW, ly, halfW, ly, _stroke);
                ForzaPalette.DrawText(canvas, deg > 0 ? $"+{deg}°" : $"{deg}°", halfW + 4f, ly + 3.5f, SKTextAlign.Left, _fontTiny, _text);
            }
            canvas.Restore();

            // Fixed aircraft reticle
            _stroke.Color = SKColors.White;
            _stroke.StrokeWidth = 2.2f;
            canvas.DrawLine(cx - 26f, cy, cx - 9f, cy, _stroke);
            canvas.DrawLine(cx - 9f, cy, cx - 5f, cy + 5f, _stroke);
            canvas.DrawLine(cx + 26f, cy, cx + 9f, cy, _stroke);
            canvas.DrawLine(cx + 9f, cy, cx + 5f, cy + 5f, _stroke);

            _fill.Color = ForzaPalette.Lime;
            canvas.DrawCircle(cx, cy, 2.5f, _fill);

            if (airborne)
            {
                _text.Color = ForzaPalette.Cyan;
                ForzaPalette.DrawText(canvas, "AIRBORNE", cx, view.Top + 16f, SKTextAlign.Center, _fontTitle, _text);
            }

            canvas.Restore();
        }

        // Bottom 4 pills: PITCH / ROLL / AIR / WET
        float pillY = area.Bottom - statsH - 4f;
        float gap = 5f;
        float pw = (area.Width - 16f - gap * 3f) / 4f;
        double pitch = t?.Attitude.Pitch ?? 0.0;
        double roll = t?.Attitude.Roll ?? 0.0;
        int wetPct = (int)Math.Round(Math.Clamp((t?.Surface.MaxPuddle ?? 0.0) * 100.0, 0.0, 100.0));

        DrawStatPill(canvas, new SKRect(area.Left + 8f, pillY, area.Left + 8f + pw, pillY + statsH), "PITCH", $"{pitch:F1}°", ForzaPalette.TextPrimary);
        DrawStatPill(canvas, new SKRect(area.Left + 8f + (pw + gap), pillY, area.Left + 8f + pw * 2 + gap, pillY + statsH), "ROLL", $"{roll:F1}°", ForzaPalette.TextPrimary);
        DrawStatPill(canvas, new SKRect(area.Left + 8f + (pw + gap) * 2, pillY, area.Left + 8f + pw * 3 + gap * 2, pillY + statsH), "AIR", $"{snap.AirCurrentSec:F2}s", ForzaPalette.Cyan);
        DrawStatPill(canvas, new SKRect(area.Left + 8f + (pw + gap) * 3, pillY, area.Right - 8f, pillY + statsH), "WET", $"{wetPct}%", ForzaPalette.Blue);
    }

    private void DrawStatPill(SKCanvas canvas, SKRect rect, string key, string val, SKColor col)
    {
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(rect, 5f, 5f, _fill);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, key, rect.Left + 6f, rect.MidY + 3.5f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = col;
        ForzaPalette.DrawText(canvas, val, rect.Right - 6f, rect.MidY + 4f, SKTextAlign.Right, _fontStat, _text);
    }
}
