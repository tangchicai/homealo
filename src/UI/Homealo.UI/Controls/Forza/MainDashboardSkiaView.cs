using System.Globalization;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Full native motorsport center instrument cluster rendered via adaptive-VSync SkiaSharp:
/// 24-LED shift bar, Hero Speedometer, glowing Gear Ring, 4-Wheel Thermal/Susp/Slip/Wear diagram,
/// live Drift/Balance/Attitude/Surface dynamics strip, Boost/Power/Torque/Fuel tiles, and Steering + 4 Pedals.
/// </summary>
public sealed class MainDashboardSkiaView : SkiaTelemetryControlBase
{
    private const int LedCount = 24;

    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;

    private readonly SKFont _fontLabel;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontStat;
    private readonly SKFont _fontSpeed;
    private readonly SKFont _fontGear;
    private readonly SKFont _fontRpm;
    private readonly SKFont _fontTireTemp;

    public MainDashboardSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });

        _fontLabel = TrackDisposable(new SKFont(ForzaPalette.UiSemiBold, 11f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiBold, 9.5f));
        _fontStat = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 20f));
        _fontSpeed = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 68f));
        _fontGear = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 54f));
        _fontRpm = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 22f));
        _fontTireTemp = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 13.5f));
    }

    protected override bool NeedsPeriodicRedraw => true;

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 120 || h < 120) return;

        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        TelemetryPayloadDto? t = snap.Payload;
        bool imp = snap.UseImperial;

        // Card background
        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(bounds, 12f, 12f, _fill);

        double rpm = t?.Rpm ?? 0;
        double maxRpm = t?.MaxRpm > 0 ? t.MaxRpm : 9000.0;
        double rpmFrac = Math.Clamp(rpm / maxRpm, 0.0, 1.05);
        bool isRedline = (t?.IsRaceOn ?? false) && rpmFrac >= 0.92;

        // Shift redline edge glow
        _stroke.Color = isRedline ? ForzaPalette.Red : ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = isRedline ? 2.4f : 1f;
        canvas.DrawRoundRect(new SKRect(1f, 1f, w - 1f, h - 1f), 12f, 12f, _stroke);

        float pad = 14f;
        float y = pad;

        // 1. RPM LED BAR SECTION
        float rpmSectionH = Math.Clamp(h * 0.17f, 64f, 88f);
        DrawRpmSection(canvas, new SKRect(pad, y, w - pad, y + rpmSectionH), rpm, maxRpm, rpmFrac, isRedline);
        y += rpmSectionH + 10f;

        // 2. BOTTOM RESERVED HEIGHTS (Steering + Pedals + SubTiles + Dynamics Strip)
        float pedalH = Math.Clamp(h * 0.145f, 52f, 70f);
        float steerH = 26f;
        float subTilesH = Math.Clamp(h * 0.125f, 46f, 62f);
        float dynStripH = 34f;
        float bottomTotal = pedalH + steerH + subTilesH + dynStripH + 28f;

        float heroH = Math.Max(110f, h - pad - y - bottomTotal);
        DrawHeroCluster(canvas, new SKRect(pad, y, w - pad, y + heroH), t, snap, imp, isRedline);
        y += heroH + 8f;

        // 3. LIVE DYNAMICS STRIP
        DrawDynamicsStrip(canvas, new SKRect(pad, y, w - pad, y + dynStripH), t, snap);
        y += dynStripH + 8f;

        // 4. 4 STAT TILES (BOOST / POWER / TORQUE / LAST LAP or FUEL)
        DrawStatTiles(canvas, new SKRect(pad, y, w - pad, y + subTilesH), t, imp);
        y += subTilesH + 8f;

        // 5. STEERING BAR
        DrawSteeringBar(canvas, new SKRect(pad, y, w - pad, y + steerH), t?.Steer ?? 0.0);
        y += steerH + 8f;

        // 6. 4 PEDAL BARS (THROTTLE / BRAKE / CLUTCH / HANDBRAKE)
        float remH = Math.Max(42f, h - pad - y);
        DrawPedalsRow(canvas, new SKRect(pad, y, w - pad, y + remH), t);
    }

    private void DrawRpmSection(SKCanvas canvas, SKRect area, double rpm, double maxRpm, double rpmFrac, bool isRedline)
    {
        float sideW = Math.Min(112f, area.Width * 0.18f);

        // Left RPM value
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "ENGINE RPM", area.Left, area.Top + 12f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = isRedline ? ForzaPalette.Red : ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, ((int)Math.Round(rpm)).ToString(CultureInfo.InvariantCulture), area.Left, area.Top + 38f, SKTextAlign.Left, _fontRpm, _text);

        // Right Redline value
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "REDLINE", area.Right, area.Top + 12f, SKTextAlign.Right, _fontTiny, _text);
        _text.Color = ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, ((int)Math.Round(maxRpm)).ToString(CultureInfo.InvariantCulture), area.Right, area.Top + 38f, SKTextAlign.Right, _fontRpm, _text);

        // Center 24 LEDs + fine bar
        float ledLeft = area.Left + sideW + 8f;
        float ledRight = area.Right - sideW - 8f;
        float ledW = Math.Max(40f, ledRight - ledLeft);
        float gap = 3.5f;
        float cellW = (ledW - gap * (LedCount - 1)) / LedCount;
        float ledTop = area.Top + 4f;
        float ledH = Math.Max(14f, area.Height * 0.38f);

        int litCount = (int)Math.Round(Math.Clamp(rpmFrac, 0.0, 1.0) * LedCount);
        for (int i = 0; i < LedCount; i++)
        {
            float lx = ledLeft + i * (cellW + gap);
            SKRect ledRect = new(lx, ledTop, lx + cellW, ledTop + ledH);
            bool lit = i < litCount;

            if (!lit)
            {
                _fill.Color = ForzaPalette.BgTrack;
            }
            else if (i < 10)
            {
                _fill.Color = ForzaPalette.Cyan;
            }
            else if (i < 16)
            {
                _fill.Color = ForzaPalette.Green;
            }
            else if (i < 20)
            {
                _fill.Color = ForzaPalette.Amber;
            }
            else
            {
                _fill.Color = ForzaPalette.Red;
            }

            canvas.DrawRoundRect(ledRect, 3f, 3f, _fill);
        }

        // Fine RPM track
        float trackY = ledTop + ledH + 6f;
        float trackH = 7f;
        SKRect trackRect = new(ledLeft, trackY, ledRight, trackY + trackH);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(trackRect, 3.5f, 3.5f, _fill);

        float fillW = (float)(ledW * Math.Clamp(rpmFrac, 0.0, 1.0));
        if (fillW > 1f)
        {
            _fill.Color = isRedline ? ForzaPalette.Red : rpmFrac > 0.78 ? ForzaPalette.Amber : ForzaPalette.Lime;
            canvas.DrawRoundRect(new SKRect(ledLeft, trackY, ledLeft + fillW, trackY + trackH), 3.5f, 3.5f, _fill);
        }

        // Scale ticks
        float tickY = trackY + trackH + 12f;
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "0", ledLeft, tickY, SKTextAlign.Left, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, ((int)Math.Round(maxRpm * 0.5)).ToString(CultureInfo.InvariantCulture), (ledLeft + ledRight) * 0.5f, tickY, SKTextAlign.Center, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, ((int)Math.Round(maxRpm)).ToString(CultureInfo.InvariantCulture), ledRight, tickY, SKTextAlign.Right, _fontTiny, _text);
    }

    private void DrawHeroCluster(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, SingleDriverSnapshot snap, bool imp, bool isRedline)
    {
        float colW = area.Width / 3f;

        // Column 1: Speedometer
        SKRect speedCol = new(area.Left, area.Top, area.Left + colW, area.Bottom);
        double dispSpeed = t is null ? 0.0 : (imp ? t.SpeedMph : t.Speed);
        float speedFontSize = Math.Clamp(Math.Min(speedCol.Width * 0.42f, speedCol.Height * 0.58f), 34f, 76f);
        _fontSpeed.Size = speedFontSize;

        _text.Color = ForzaPalette.TextPrimary;
        string speedStr = ((int)Math.Round(dispSpeed)).ToString(CultureInfo.InvariantCulture);
        ForzaPalette.DrawText(canvas, speedStr, speedCol.MidX, speedCol.MidY + speedFontSize * 0.25f, SKTextAlign.Center, _fontSpeed, _text);

        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, imp ? "MPH" : "KM/H", speedCol.MidX, speedCol.MidY + speedFontSize * 0.25f + 22f, SKTextAlign.Center, _fontLabel, _text);

        if (snap.ImpactActive && !string.IsNullOrEmpty(snap.ImpactText))
        {
            SKRect impRect = new(speedCol.MidX - 66f, speedCol.Top + 4f, speedCol.MidX + 66f, speedCol.Top + 24f);
            ForzaPalette.DrawBadge(canvas, impRect, 6f, new SKColor(0x99, 0x1B, 0x1B), ForzaPalette.Red, snap.ImpactText, ForzaPalette.TextPrimary, _fontTiny, _fill, _stroke, _text);
        }

        // Column 2: Gear Ring
        SKRect gearCol = new(area.Left + colW, area.Top, area.Left + colW * 2f, area.Bottom);
        float ringR = Math.Clamp(Math.Min(gearCol.Width, gearCol.Height) * 0.37f, 36f, 62f);
        float gcx = gearCol.MidX;
        float gcy = gearCol.MidY - 6f;

        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawCircle(gcx, gcy, ringR, _fill);

        _stroke.Color = isRedline ? ForzaPalette.Red : (t?.IsRaceOn ?? false) ? ForzaPalette.Lime : ForzaPalette.BorderBright;
        _stroke.StrokeWidth = isRedline ? 4.5f : 3.2f;
        canvas.DrawCircle(gcx, gcy, ringR, _stroke);

        _fontGear.Size = ringR * 1.05f;
        _text.Color = isRedline ? ForzaPalette.Red : ForzaPalette.TextPrimary;
        string gearTxt = t?.Gear ?? "N";
        SKFontMetrics gfm = _fontGear.Metrics;
        float gearBaseline = gcy - (gfm.Ascent + gfm.Descent) * 0.5f;
        ForzaPalette.DrawText(canvas, gearTxt, gcx, gearBaseline, SKTextAlign.Center, _fontGear, _text);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "GEAR", gcx, gcy + ringR + 15f, SKTextAlign.Center, _fontTiny, _text);

        // Column 3: 4-Wheel Thermal / Susp / Slip / Wear Chassis Monitor
        SKRect chassisCol = new(area.Left + colW * 2f + 4f, area.Top, area.Right, area.Bottom);
        DrawChassisDiagram(canvas, chassisCol, t, imp);
    }

    private void DrawChassisDiagram(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, bool imp)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(area, 10f, 10f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(area, 10f, 10f, _stroke);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "TIRES & SUSP", area.Left + 10f, area.Top + 15f, SKTextAlign.Left, _fontTiny, _text);
        ForzaPalette.DrawText(canvas, imp ? "°F" : "°C", area.Right - 10f, area.Top + 15f, SKTextAlign.Right, _fontTiny, _text);

        SKRect inner = new(area.Left + 10f, area.Top + 22f, area.Right - 10f, area.Bottom - 8f);
        if (inner.Width < 70 || inner.Height < 60) return;

        float cx = inner.MidX;
        float topY = inner.Top + inner.Height * 0.25f;
        float botY = inner.Top + inner.Height * 0.75f;

        // Chassis skeleton (axles + spine)
        _stroke.Color = ForzaPalette.BorderBright;
        _stroke.StrokeWidth = 2.5f;
        canvas.DrawLine(cx, topY, cx, botY, _stroke);
        canvas.DrawLine(cx - inner.Width * 0.24f, topY, cx + inner.Width * 0.24f, topY, _stroke);
        canvas.DrawLine(cx - inner.Width * 0.24f, botY, cx + inner.Width * 0.24f, botY, _stroke);

        double[] tempC = t?.Tires.TempC is { Length: >= 4 } tc ? tc : [0, 0, 0, 0];
        double[] tempF = t?.Tires.TempF is { Length: >= 4 } tf ? tf : [0, 0, 0, 0];
        double[] susp = t?.Tires.Susp is { Length: >= 4 } sp ? sp : [0, 0, 0, 0];
        double[] slip = t?.Tires.Slip is { Length: >= 4 } sl ? sl : [0, 0, 0, 0];
        double[]? wear = t?.Tires.Wear is { Length: >= 4 } wr ? wr : null;
        int[] rumble = t?.Surface.Rumble is { Length: >= 4 } rb ? rb : [0, 0, 0, 0];

        float tireW = Math.Clamp(inner.Width * 0.27f, 34f, 56f);
        float tireH = Math.Clamp(inner.Height * 0.42f, 32f, 52f);
        float suspW = 6f;

        ReadOnlySpan<string> labels = ["FL", "FR", "RL", "RR"];
        for (int i = 0; i < 4; i++)
        {
            bool isLeft = i % 2 == 0;
            bool isFront = i < 2;
            float wy = isFront ? topY : botY;
            float tireX = isLeft ? inner.Left + suspW + 4f : inner.Right - suspW - 4f - tireW;
            SKRect tireRect = new(tireX, wy - tireH * 0.5f, tireX + tireW, wy + tireH * 0.5f);

            SKColor tempCol = ForzaPalette.TireTempColor(tempC[i]);
            bool highSlip = slip[i] > 1.0;
            bool onCurb = rumble[i] != 0;

            _fill.Color = tempCol.WithAlpha(0x36);
            canvas.DrawRoundRect(tireRect, 6f, 6f, _fill);

            _stroke.Color = highSlip ? ForzaPalette.Red : onCurb ? ForzaPalette.Amber : tempCol;
            _stroke.StrokeWidth = highSlip || onCurb ? 2.2f : 1.4f;
            canvas.DrawRoundRect(tireRect, 6f, 6f, _stroke);

            _text.Color = ForzaPalette.TextMuted;
            ForzaPalette.DrawText(canvas, labels[i], tireRect.MidX, tireRect.Top + 12f, SKTextAlign.Center, _fontTiny, _text);

            double dispTemp = imp ? tempF[i] : tempC[i];
            string tempStr = dispTemp > 1.0 ? $"{Math.Round(dispTemp):0}°" : "--";
            _text.Color = ForzaPalette.TextPrimary;
            ForzaPalette.DrawText(canvas, tempStr, tireRect.MidX, tireRect.Bottom - (wear is not null ? 9f : 6f), SKTextAlign.Center, _fontTireTemp, _text);

            // Optional FM23 tire wear bar at bottom of tire block
            if (wear is not null)
            {
                float remain = (float)Math.Clamp(1.0 - wear[i], 0.0, 1.0);
                SKRect wearBg = new(tireRect.Left + 4f, tireRect.Bottom - 5f, tireRect.Right - 4f, tireRect.Bottom - 2f);
                _fill.Color = ForzaPalette.BgTrack;
                canvas.DrawRect(wearBg, _fill);
                _fill.Color = remain < 0.25f ? ForzaPalette.Red : remain < 0.55f ? ForzaPalette.Amber : ForzaPalette.Green;
                canvas.DrawRect(new SKRect(wearBg.Left, wearBg.Top, wearBg.Left + wearBg.Width * remain, wearBg.Bottom), _fill);
            }

            // Vertical suspension travel bar
            float sx = isLeft ? inner.Left : inner.Right - suspW;
            SKRect suspBg = new(sx, tireRect.Top, sx + suspW, tireRect.Bottom);
            _fill.Color = ForzaPalette.BgTrack;
            canvas.DrawRoundRect(suspBg, 3f, 3f, _fill);

            float suspFrac = (float)Math.Clamp(susp[i], 0.0, 1.0);
            float fillH = suspBg.Height * suspFrac;
            if (fillH > 0.5f)
            {
                _fill.Color = suspFrac > 0.88f ? ForzaPalette.Red : ForzaPalette.Cyan;
                canvas.DrawRoundRect(new SKRect(suspBg.Left, suspBg.Bottom - fillH, suspBg.Right, suspBg.Bottom), 3f, 3f, _fill);
            }
        }
    }

    private void DrawDynamicsStrip(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, SingleDriverSnapshot snap)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(area, 8f, 8f, _fill);

        float x = area.Left + 10f;
        float midY = area.MidY + 4f;

        // Drift
        double drift = t?.Driving.Drift ?? 0.0;
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "DRIFT", x, midY, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = Math.Abs(drift) > 12.0 ? ForzaPalette.Amber : ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"{drift:F1}°"), x + 38f, midY, SKTextAlign.Left, _fontLabel, _text);

        // Balance bar
        double bal = Math.Clamp(t?.Driving.Balance ?? 0.0, -1.0, 1.0);
        string balTag = bal < -0.18 ? "UNDERSTEER" : bal > 0.18 ? "OVERSTEER" : "NEUTRAL";
        float bx = area.Left + area.Width * 0.23f;
        _text.Color = bal < -0.18 ? ForzaPalette.Cyan : bal > 0.18 ? ForzaPalette.Amber : ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, balTag, bx, area.Top + 12f, SKTextAlign.Left, _fontTiny, _text);

        float barW = Math.Clamp(area.Width * 0.18f, 60f, 130f);
        SKRect barRect = new(bx, area.Top + 18f, bx + barW, area.Top + 26f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(barRect, 3f, 3f, _fill);
        float centerX = barRect.MidX;
        if (bal < 0)
        {
            float w = (float)(barW * 0.5 * Math.Abs(bal));
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(centerX - w, barRect.Top, centerX, barRect.Bottom), 3f, 3f, _fill);
        }
        else if (bal > 0)
        {
            float w = (float)(barW * 0.5 * bal);
            _fill.Color = ForzaPalette.Amber;
            canvas.DrawRoundRect(new SKRect(centerX, barRect.Top, centerX + w, barRect.Bottom), 3f, 3f, _fill);
        }

        // Attitude
        float ax = area.Left + area.Width * 0.48f;
        double pitch = t?.Attitude.Pitch ?? 0.0;
        double roll = t?.Attitude.Roll ?? 0.0;
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"P {pitch:F0}° · R {roll:F0}°"), ax, midY, SKTextAlign.Left, _fontLabel, _text);

        // Flags (AIR / CURB / WET / ABS / SPIN)
        bool air = t?.Attitude.Airborne ?? false;
        bool curb = t?.Surface.OnRumble ?? false;
        bool wet = (t?.Surface.MaxPuddle ?? 0) > 0.05;
        bool abs = t?.Driving.AbsLock ?? false;
        bool spin = t?.Driving.WheelSpin ?? false;

        float right = area.Right - 8f;
        DrawFlagPill(canvas, ref right, area.MidY, "SPIN", spin, ForzaPalette.Amber);
        DrawFlagPill(canvas, ref right, area.MidY, "ABS", abs, ForzaPalette.Red);
        DrawFlagPill(canvas, ref right, area.MidY, "WET", wet, ForzaPalette.Cyan);
        DrawFlagPill(canvas, ref right, area.MidY, "CURB", curb, ForzaPalette.Amber);
        DrawFlagPill(canvas, ref right, area.MidY, air ? $"AIR {snap.AirCurrentSec:F1}s" : "AIR", air, ForzaPalette.Cyan);
    }

    private void DrawFlagPill(SKCanvas canvas, ref float rightX, float midY, string text, bool active, SKColor activeColor)
    {
        float pillW = text.Length > 4 ? 54f : 40f;
        SKRect rect = new(rightX - pillW, midY - 10f, rightX, midY + 10f);
        ForzaPalette.DrawBadge(
            canvas, rect, 5f,
            active ? activeColor.WithAlpha(0x38) : ForzaPalette.BgTrack,
            active ? activeColor : SKColors.Transparent,
            text,
            active ? ForzaPalette.TextPrimary : ForzaPalette.TextMuted.WithAlpha(0x80),
            _fontTiny, _fill, _stroke, _text);
        rightX -= pillW + 5f;
    }

    private void DrawStatTiles(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t, bool imp)
    {
        float gap = 8f;
        float tileW = (area.Width - gap * 3f) / 4f;

        string boostVal = t is null ? "0.00" : string.Create(CultureInfo.InvariantCulture, $"{(imp ? t.Boost : t.BoostBar):F2}");
        string powerVal = t is null ? "0" : (imp ? t.PowerHp.ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{t.PowerKw:F0}"));
        string torqueVal = t is null ? "0" : t.Torque.ToString(CultureInfo.InvariantCulture);
        string lastLapVal = ForzaPalette.FormatLapTime(t?.LastLap ?? 0);

        DrawStatTile(canvas, new SKRect(area.Left, area.Top, area.Left + tileW, area.Bottom), imp ? "BOOST PSI" : "BOOST BAR", boostVal, ForzaPalette.Cyan);
        DrawStatTile(canvas, new SKRect(area.Left + (tileW + gap), area.Top, area.Left + tileW * 2 + gap, area.Bottom), imp ? "POWER HP" : "POWER KW", powerVal, ForzaPalette.Lime);
        DrawStatTile(canvas, new SKRect(area.Left + (tileW + gap) * 2, area.Top, area.Left + tileW * 3 + gap * 2, area.Bottom), "TORQUE NM", torqueVal, ForzaPalette.TextPrimary);
        DrawStatTile(canvas, new SKRect(area.Left + (tileW + gap) * 3, area.Top, area.Right, area.Bottom), "LAST LAP", lastLapVal, ForzaPalette.TextSecondary);
    }

    private void DrawStatTile(SKCanvas canvas, SKRect rect, string label, string value, SKColor valueColor)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rect, 8f, 8f, _fill);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, label, rect.Left + 10f, rect.Top + 15f, SKTextAlign.Left, _fontTiny, _text);

        _fontStat.Size = Math.Clamp(rect.Height * 0.38f, 14f, 20f);
        _text.Color = valueColor;
        ForzaPalette.DrawText(canvas, value, rect.Left + 10f, rect.Bottom - 9f, SKTextAlign.Left, _fontStat, _text);
    }

    private void DrawSteeringBar(SKCanvas canvas, SKRect area, double steer)
    {
        double clamped = Math.Clamp(steer, -1.0, 1.0);
        int pct = (int)Math.Round(clamped * 100.0);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, "STEER", area.Left, area.MidY + 4f, SKTextAlign.Left, _fontTiny, _text);

        float barLeft = area.Left + 46f;
        float barRight = area.Right - 48f;
        SKRect track = new(barLeft, area.MidY - 5f, barRight, area.MidY + 5f);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(track, 5f, 5f, _fill);

        float midX = track.MidX;
        float halfW = track.Width * 0.5f;
        if (clamped < -0.01)
        {
            float fillW = (float)(halfW * Math.Abs(clamped));
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(midX - fillW, track.Top, midX, track.Bottom), 5f, 5f, _fill);
        }
        else if (clamped > 0.01)
        {
            float fillW = (float)(halfW * clamped);
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(midX, track.Top, midX + fillW, track.Bottom), 5f, 5f, _fill);
        }

        _stroke.Color = ForzaPalette.TextPrimary.WithAlpha(0x80);
        _stroke.StrokeWidth = 1.5f;
        canvas.DrawLine(midX, track.Top - 2f, midX, track.Bottom + 2f, _stroke);

        _text.Color = ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, pct > 0 ? $"R {pct}%" : pct < 0 ? $"L {-pct}%" : "0%", area.Right, area.MidY + 4f, SKTextAlign.Right, _fontTiny, _text);
    }

    private void DrawPedalsRow(SKCanvas canvas, SKRect area, TelemetryPayloadDto? t)
    {
        float gap = 8f;
        float cardW = (area.Width - gap * 3f) / 4f;

        DrawPedalCard(canvas, new SKRect(area.Left, area.Top, area.Left + cardW, area.Bottom), "THROTTLE", t?.Throttle ?? 0.0, ForzaPalette.Green);
        DrawPedalCard(canvas, new SKRect(area.Left + (cardW + gap), area.Top, area.Left + cardW * 2 + gap, area.Bottom), "BRAKE", t?.Brake ?? 0.0, ForzaPalette.Red);
        DrawPedalCard(canvas, new SKRect(area.Left + (cardW + gap) * 2, area.Top, area.Left + cardW * 3 + gap * 2, area.Bottom), "CLUTCH", t?.Clutch ?? 0.0, ForzaPalette.Amber);
        DrawPedalCard(canvas, new SKRect(area.Left + (cardW + gap) * 3, area.Top, area.Right, area.Bottom), "HANDBRAKE", t?.Handbrake ?? 0.0, ForzaPalette.Purple);
    }

    private void DrawPedalCard(SKCanvas canvas, SKRect rect, string label, double value, SKColor color)
    {
        double clamped = Math.Clamp(value, 0.0, 1.0);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rect, 8f, 8f, _fill);

        _stroke.Color = clamped > 0.05 ? color.WithAlpha(0x88) : ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(rect, 8f, 8f, _stroke);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, label, rect.Left + 8f, rect.Top + 15f, SKTextAlign.Left, _fontTiny, _text);

        _text.Color = clamped > 0.05 ? color : ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, $"{(int)Math.Round(clamped * 100)}%", rect.Right - 8f, rect.Top + 15f, SKTextAlign.Right, _fontTiny, _text);

        SKRect bar = new(rect.Left + 8f, rect.Bottom - 16f, rect.Right - 8f, rect.Bottom - 6f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(bar, 4f, 4f, _fill);

        float fw = (float)(bar.Width * clamped);
        if (fw > 1f)
        {
            _fill.Color = color;
            canvas.DrawRoundRect(new SKRect(bar.Left, bar.Top, bar.Left + fw, bar.Bottom), 4f, 4f, _fill);
        }
    }
}
