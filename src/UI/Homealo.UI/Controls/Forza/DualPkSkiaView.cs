using System.Globalization;
using ForzaTelemetry.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Dual-Car Head-to-Head PK Stage rendered via adaptive-VSync Skia:
/// - Top Δ Speed tug-of-war banner &amp; Euclidean car-to-car track spacing
/// - Left Car A (Red) &amp; Right Car B (Blue) full live cards (Class/PI, Speed, Gear, RPM, Pedals, G, Power/Torque, Lap, Top Speed, 4-Tires)
/// - Center H2H tug-of-war bars (Speed / Power / Total G)
/// </summary>
public sealed class DualPkSkiaView : SkiaTelemetryControlBase
{
    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;

    private readonly SKFont _fontTitle;
    private readonly SKFont _fontSub;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontDelta;
    private readonly SKFont _fontSpeed;
    private readonly SKFont _fontGear;
    private readonly SKFont _fontNum;

    public DualPkSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 14f));
        _fontSub = TrackDisposable(new SKFont(ForzaPalette.UiSemiBold, 11f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiBold, 9.5f));
        _fontDelta = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 22f));
        _fontSpeed = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 54f));
        _fontGear = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 36f));
        _fontNum = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 14.5f));
    }

    protected override bool NeedsPeriodicRedraw => true;

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 260 || h < 200) return;

        DualPkSnapshot pk = store?.GetDualPkSnapshot() ?? default;
        bool imp = pk.UseImperial;
        string unit = imp ? "mph" : "km/h";

        float pad = 4f;
        float bannerH = 74f;
        SKRect bannerRect = new(pad, pad, w - pad, pad + bannerH);
        DrawPkBanner(canvas, bannerRect, pk, unit);

        float cardsTop = bannerRect.Bottom + 10f;
        float h2hH = 78f;
        float cardsBottom = Math.Max(cardsTop + 140f, h - pad - h2hH - 10f);
        float halfGap = 10f;
        float sideW = (w - pad * 2f - halfGap) * 0.5f;

        DrawSideCard(canvas, new SKRect(pad, cardsTop, pad + sideW, cardsBottom), "A", pk.DriverAId, pk.PayloadA, pk.TopSpeedAKph, pk.MeasuredHzA, ForzaPalette.Red, imp);
        DrawSideCard(canvas, new SKRect(pad + sideW + halfGap, cardsTop, w - pad, cardsBottom), "B", pk.DriverBId, pk.PayloadB, pk.TopSpeedBKph, pk.MeasuredHzB, ForzaPalette.Cyan, imp);

        SKRect h2hRect = new(pad, cardsBottom + 10f, w - pad, h - pad);
        if (h2hRect.Height >= 46f)
            DrawH2hTugPanel(canvas, h2hRect, pk, imp);
    }

    private void DrawPkBanner(SKCanvas canvas, SKRect area, DualPkSnapshot pk, string unit)
    {
        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(area, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(area, 12f, 12f, _stroke);

        string nameA = pk.PayloadA?.DriverName ?? pk.DriverAId ?? "车手 A";
        string carA = pk.PayloadA?.CarName ?? (pk.PayloadA?.CarOrdinal > 0 ? $"Car #{pk.PayloadA.CarOrdinal}" : "等待数据");
        string nameB = pk.PayloadB?.DriverName ?? pk.DriverBId ?? "车手 B";
        string carB = pk.PayloadB?.CarName ?? (pk.PayloadB?.CarOrdinal > 0 ? $"Car #{pk.PayloadB.CarOrdinal}" : "等待数据");

        // Left A header
        _fill.Color = ForzaPalette.Red;
        canvas.DrawRoundRect(new SKRect(area.Left + 12f, area.Top + 14f, area.Left + 17f, area.Bottom - 14f), 2.5f, 2.5f, _fill);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, $"A · {nameA}", area.Left + 26f, area.Top + 31f, SKTextAlign.Left, _fontTitle, _text);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, carA, area.Left + 26f, area.Top + 50f, SKTextAlign.Left, _fontSub, _text);

        // Right B header
        _fill.Color = ForzaPalette.Cyan;
        canvas.DrawRoundRect(new SKRect(area.Right - 17f, area.Top + 14f, area.Right - 12f, area.Bottom - 14f), 2.5f, 2.5f, _fill);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, $"{nameB} · B", area.Right - 26f, area.Top + 31f, SKTextAlign.Right, _fontTitle, _text);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, carB, area.Right - 26f, area.Top + 50f, SKTextAlign.Right, _fontSub, _text);

        // Center Δ Speed + Spacing + Tug bar
        double delta = pk.SpeedDeltaDisp;
        double absDelta = Math.Abs(delta);
        string deltaText = absDelta < 0.5
            ? $"0.0 {unit}"
            : string.Create(CultureInfo.InvariantCulture, $"{(delta > 0 ? "A +" : "B +")}{absDelta:F1} {unit}");
        _text.Color = delta > 0.5 ? ForzaPalette.Red : delta < -0.5 ? ForzaPalette.Cyan : ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, deltaText, area.MidX, area.Top + 29f, SKTextAlign.Center, _fontDelta, _text);

        string distText = pk.CarSpacingMeters is { } d
            ? (d >= 1000.0
                ? string.Create(CultureInfo.InvariantCulture, $"间距 {d / 1000.0:F2} km")
                : string.Create(CultureInfo.InvariantCulture, $"间距 {Math.Round(d):0} m"))
            : "间距 --";
        _text.Color = ForzaPalette.Lime;
        ForzaPalette.DrawText(canvas, distText, area.MidX, area.Top + 47f, SKTextAlign.Center, _fontSub, _text);

        float tugW = Math.Clamp(area.Width * 0.30f, 120f, 280f);
        SKRect tug = new(area.MidX - tugW * 0.5f, area.Bottom - 15f, area.MidX + tugW * 0.5f, area.Bottom - 8f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(tug, 3.5f, 3.5f, _fill);

        float frac = (float)Math.Clamp(absDelta / 120.0, 0.0, 1.0);
        if (delta > 0.5)
        {
            float fw = tug.Width * 0.5f * frac;
            _fill.Color = ForzaPalette.Red;
            canvas.DrawRoundRect(new SKRect(tug.MidX - fw, tug.Top, tug.MidX, tug.Bottom), 3.5f, 3.5f, _fill);
        }
        else if (delta < -0.5)
        {
            float fw = tug.Width * 0.5f * frac;
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(tug.MidX, tug.Top, tug.MidX + fw, tug.Bottom), 3.5f, 3.5f, _fill);
        }

        _stroke.Color = SKColors.White.WithAlpha(0x88);
        _stroke.StrokeWidth = 1.4f;
        canvas.DrawLine(tug.MidX, tug.Top - 2f, tug.MidX, tug.Bottom + 2f, _stroke);
    }

    private void DrawSideCard(
        SKCanvas canvas,
        SKRect area,
        string tag,
        string? driverId,
        TelemetryPayloadDto? t,
        double topSpeedKph,
        double measuredHz,
        SKColor accent,
        bool imp)
    {
        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(area, 12f, 12f, _fill);

        double rpm = t?.Rpm ?? 0;
        double maxRpm = t?.MaxRpm > 0 ? t.MaxRpm : 9000.0;
        double rpmFrac = Math.Clamp(rpm / maxRpm, 0.0, 1.0);
        bool isRedline = (t?.IsRaceOn ?? false) && rpmFrac >= 0.92;

        _stroke.Color = isRedline ? ForzaPalette.Red : accent.WithAlpha(0x70);
        _stroke.StrokeWidth = isRedline ? 2.2f : 1.2f;
        canvas.DrawRoundRect(new SKRect(area.Left + 0.5f, area.Top + 0.5f, area.Right - 0.5f, area.Bottom - 0.5f), 12f, 12f, _stroke);

        float pad = 12f;
        float y = area.Top + pad;

        // Top row: Class/PI badge + Driver/Car + Hz badge
        string cls = t?.CarClass is { Length: > 0 } c && c != "-" ? c : "--";
        string pi = t?.CarPerformanceIndex > 0 ? t.CarPerformanceIndex.ToString(CultureInfo.InvariantCulture) : "---";
        SKRect piRect = new(area.Left + pad, y, area.Left + pad + 58f, y + 26f);
        ForzaPalette.DrawBadge(canvas, piRect, 6f, ForzaPalette.CarClassColor(cls), SKColors.Transparent, $"{cls} {pi}", SKColors.White, _fontTiny, _fill, _stroke, _text);

        string label = t?.DriverName ?? driverId ?? $"车手 {tag}";
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, label, piRect.Right + 10f, y + 12f, SKTextAlign.Left, _fontSub, _text);

        string carTitle = t?.CarName ?? (t?.CarOrdinal > 0 ? $"Car #{t.CarOrdinal}" : "Awaiting UDP...");
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, carTitle, piRect.Right + 10f, y + 25f, SKTextAlign.Left, _fontTiny, _text);

        string liveBadge = t is null ? "OFFLINE" : (t.IsRaceOn ? $"{Math.Max(t.Hz, (int)Math.Round(measuredHz))}Hz" : "PAUSED");
        SKRect statusRect = new(area.Right - pad - 54f, y + 3f, area.Right - pad, y + 23f);
        ForzaPalette.DrawBadge(canvas, statusRect, 5f,
            t?.IsRaceOn == true ? accent.WithAlpha(0x30) : ForzaPalette.BgTrack,
            t?.IsRaceOn == true ? accent : SKColors.Transparent,
            liveBadge, ForzaPalette.TextPrimary, _fontTiny, _fill, _stroke, _text);

        y += 34f;

        // RPM bar
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, string.Create(CultureInfo.InvariantCulture, $"RPM {(int)Math.Round(rpm)} / {(int)Math.Round(maxRpm)}"), area.Left + pad, y + 9f, SKTextAlign.Left, _fontTiny, _text);
        SKRect rpmBar = new(area.Left + pad, y + 14f, area.Right - pad, y + 24f);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rpmBar, 5f, 5f, _fill);
        float rpmFillW = (float)(rpmBar.Width * rpmFrac);
        if (rpmFillW > 1f)
        {
            _fill.Color = isRedline ? ForzaPalette.Red : accent;
            canvas.DrawRoundRect(new SKRect(rpmBar.Left, rpmBar.Top, rpmBar.Left + rpmFillW, rpmBar.Bottom), 5f, 5f, _fill);
        }
        y += 32f;

        // Speed + Gear Ring + Pedals row
        float midH = Math.Clamp(area.Height * 0.34f, 68f, 108f);
        SKRect midRect = new(area.Left + pad, y, area.Right - pad, y + midH);
        float thirdW = midRect.Width / 3f;

        // Speed
        double dispSpeed = t is null ? 0.0 : (imp ? t.SpeedMph : t.Speed);
        _fontSpeed.Size = Math.Clamp(midH * 0.56f, 30f, 54f);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, ((int)Math.Round(dispSpeed)).ToString(CultureInfo.InvariantCulture), midRect.Left + thirdW * 0.5f, midRect.MidY + _fontSpeed.Size * 0.22f, SKTextAlign.Center, _fontSpeed, _text);
        _text.Color = accent;
        ForzaPalette.DrawText(canvas, imp ? "MPH" : "KM/H", midRect.Left + thirdW * 0.5f, midRect.Bottom - 4f, SKTextAlign.Center, _fontTiny, _text);

        // Gear ring
        float ringR = Math.Clamp(midH * 0.38f, 24f, 40f);
        float gcx = midRect.Left + thirdW * 1.5f;
        float gcy = midRect.MidY;
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawCircle(gcx, gcy, ringR, _fill);
        _stroke.Color = isRedline ? ForzaPalette.Red : accent;
        _stroke.StrokeWidth = 3f;
        canvas.DrawCircle(gcx, gcy, ringR, _stroke);

        _fontGear.Size = ringR * 1.05f;
        _text.Color = isRedline ? ForzaPalette.Red : ForzaPalette.TextPrimary;
        SKFontMetrics fm = _fontGear.Metrics;
        ForzaPalette.DrawText(canvas, t?.Gear ?? "N", gcx, gcy - (fm.Ascent + fm.Descent) * 0.5f, SKTextAlign.Center, _fontGear, _text);

        // Pedals stack (THR / BRK / HBK)
        SKRect pedArea = new(midRect.Left + thirdW * 2f + 6f, midRect.Top + 4f, midRect.Right, midRect.Bottom - 4f);
        float pRowH = (pedArea.Height - 10f) / 3f;
        DrawCompactPedal(canvas, new SKRect(pedArea.Left, pedArea.Top, pedArea.Right, pedArea.Top + pRowH), "THR", t?.Throttle ?? 0, ForzaPalette.Green);
        DrawCompactPedal(canvas, new SKRect(pedArea.Left, pedArea.Top + pRowH + 5f, pedArea.Right, pedArea.Top + pRowH * 2 + 5f), "BRK", t?.Brake ?? 0, ForzaPalette.Red);
        DrawCompactPedal(canvas, new SKRect(pedArea.Left, pedArea.Top + (pRowH + 5f) * 2, pedArea.Right, pedArea.Bottom), "HBK", t?.Handbrake ?? 0, ForzaPalette.Purple);

        y = midRect.Bottom + 8f;

        // Stats 2x2 + 4 Tire thermal chips
        float tiresH = 34f;
        float statsH = Math.Max(40f, area.Bottom - pad - y - tiresH - 8f);
        float statW = (area.Width - pad * 2f - 6f) * 0.5f;
        float statRowH = (statsH - 6f) * 0.5f;

        string gStr = string.Create(CultureInfo.InvariantCulture, $"L {t?.G.Lat ?? 0:F2} / G {t?.G.Long ?? 0:F2}");
        string pwrStr = imp
            ? string.Create(CultureInfo.InvariantCulture, $"{t?.PowerHp ?? 0} HP · {t?.Torque ?? 0} Nm")
            : string.Create(CultureInfo.InvariantCulture, $"{t?.PowerKw ?? 0:F0} kW · {t?.Torque ?? 0} Nm");
        string lapStr = $"L{(t?.LapNumber ?? 0) + 1} · {ForzaPalette.FormatLapTime(t?.BestLap > 0 ? t.BestLap : t?.CurrentLap ?? 0)}";
        double topDisp = imp ? topSpeedKph * 0.621371 : topSpeedKph;
        string topStr = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(topDisp):0} {(imp ? "mph" : "km/h")}");

        DrawSmallStat(canvas, new SKRect(area.Left + pad, y, area.Left + pad + statW, y + statRowH), "G-FORCE", gStr);
        DrawSmallStat(canvas, new SKRect(area.Left + pad + statW + 6f, y, area.Right - pad, y + statRowH), "POWER / TORQUE", pwrStr);
        DrawSmallStat(canvas, new SKRect(area.Left + pad, y + statRowH + 6f, area.Left + pad + statW, y + statsH), "LAP / BEST", lapStr);
        DrawSmallStat(canvas, new SKRect(area.Left + pad + statW + 6f, y + statRowH + 6f, area.Right - pad, y + statsH), "TOP SPEED", topStr);

        // 4 Tire chips
        float tireY = area.Bottom - pad - tiresH;
        float tGap = 6f;
        float tw = (area.Width - pad * 2f - tGap * 3f) / 4f;
        double[] tc = t?.Tires.TempC is { Length: >= 4 } cArr ? cArr : [0, 0, 0, 0];
        double[] tf = t?.Tires.TempF is { Length: >= 4 } fArr ? fArr : [0, 0, 0, 0];
        ReadOnlySpan<string> tireLabels = ["FL", "FR", "RL", "RR"];

        for (int i = 0; i < 4; i++)
        {
            SKRect tr = new(area.Left + pad + i * (tw + tGap), tireY, area.Left + pad + i * (tw + tGap) + tw, tireY + tiresH);
            SKColor col = ForzaPalette.TireTempColor(tc[i]);
            double val = imp ? tf[i] : tc[i];
            string txt = val > 1.0 ? $"{tireLabels[i]} {Math.Round(val):0}°" : $"{tireLabels[i]} --";
            ForzaPalette.DrawBadge(canvas, tr, 6f, col.WithAlpha(0x34), col, txt, ForzaPalette.TextPrimary, _fontTiny, _fill, _stroke, _text);
        }
    }

    private void DrawCompactPedal(SKCanvas canvas, SKRect rect, string label, double val, SKColor color)
    {
        double clamped = Math.Clamp(val, 0.0, 1.0);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, label, rect.Left, rect.MidY + 3.5f, SKTextAlign.Left, _fontTiny, _text);

        SKRect track = new(rect.Left + 28f, rect.MidY - 4f, rect.Right - 28f, rect.MidY + 4f);
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(track, 3.5f, 3.5f, _fill);

        float fw = (float)(track.Width * clamped);
        if (fw > 1f)
        {
            _fill.Color = color;
            canvas.DrawRoundRect(new SKRect(track.Left, track.Top, track.Left + fw, track.Bottom), 3.5f, 3.5f, _fill);
        }

        _text.Color = ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, $"{(int)Math.Round(clamped * 100)}%", rect.Right, rect.MidY + 3.5f, SKTextAlign.Right, _fontTiny, _text);
    }

    private void DrawSmallStat(SKCanvas canvas, SKRect rect, string label, string val)
    {
        _fill.Color = ForzaPalette.BgSubCard;
        canvas.DrawRoundRect(rect, 7f, 7f, _fill);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, label, rect.Left + 8f, rect.Top + 12f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, val, rect.Left + 8f, rect.Bottom - 6f, SKTextAlign.Left, _fontNum, _text);
    }

    private void DrawH2hTugPanel(SKCanvas canvas, SKRect area, DualPkSnapshot pk, bool imp)
    {
        _fill.Color = ForzaPalette.BgCard;
        canvas.DrawRoundRect(area, 12f, 12f, _fill);
        _stroke.Color = ForzaPalette.BorderSubtle;
        _stroke.StrokeWidth = 1f;
        canvas.DrawRoundRect(area, 12f, 12f, _stroke);

        double spdA = pk.PayloadA is null ? 0 : (imp ? pk.PayloadA.SpeedMph : pk.PayloadA.Speed);
        double spdB = pk.PayloadB is null ? 0 : (imp ? pk.PayloadB.SpeedMph : pk.PayloadB.Speed);
        double pwrA = pk.PayloadA is null ? 0 : Math.Max(0, imp ? pk.PayloadA.PowerHp : pk.PayloadA.PowerKw);
        double pwrB = pk.PayloadB is null ? 0 : Math.Max(0, imp ? pk.PayloadB.PowerHp : pk.PayloadB.PowerKw);
        double gA = pk.PayloadA is null ? 0 : double.Hypot(pk.PayloadA.G.Lat, pk.PayloadA.G.Long);
        double gB = pk.PayloadB is null ? 0 : double.Hypot(pk.PayloadB.G.Lat, pk.PayloadB.G.Long);

        float pad = 12f;
        float rowH = (area.Height - pad * 2f - 8f) / 3f;
        DrawTugRow(canvas, new SKRect(area.Left + pad, area.Top + pad, area.Right - pad, area.Top + pad + rowH),
            imp ? "SPEED (MPH)" : "SPEED (KM/H)", $"{Math.Round(spdA):0}", $"{Math.Round(spdB):0}", spdA, spdB, Math.Max(100, Math.Max(spdA, spdB)));
        DrawTugRow(canvas, new SKRect(area.Left + pad, area.Top + pad + rowH + 4f, area.Right - pad, area.Top + pad + rowH * 2 + 4f),
            imp ? "POWER (HP)" : "POWER (KW)", $"{Math.Round(pwrA):0}", $"{Math.Round(pwrB):0}", pwrA, pwrB, Math.Max(100, Math.Max(pwrA, pwrB)));
        DrawTugRow(canvas, new SKRect(area.Left + pad, area.Top + pad + (rowH + 4f) * 2, area.Right - pad, area.Bottom - pad),
            "TOTAL G", string.Create(CultureInfo.InvariantCulture, $"{gA:F2}G"), string.Create(CultureInfo.InvariantCulture, $"{gB:F2}G"), gA, gB, Math.Max(2.0, Math.Max(gA, gB)));
    }

    private void DrawTugRow(SKCanvas canvas, SKRect rect, string title, string valA, string valB, double a, double b, double scaleMax)
    {
        float valW = 54f;
        float centerLabelW = 92f;
        float halfBarW = Math.Max(20f, (rect.Width - valW * 2f - centerLabelW - 24f) * 0.5f);

        _text.Color = ForzaPalette.Red;
        ForzaPalette.DrawText(canvas, valA, rect.Left, rect.MidY + 4f, SKTextAlign.Left, _fontNum, _text);

        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, valB, rect.Right, rect.MidY + 4f, SKTextAlign.Right, _fontNum, _text);

        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, title, rect.MidX, rect.MidY + 3.5f, SKTextAlign.Center, _fontTiny, _text);

        // Left bar (grows right-to-left from center label toward A)
        SKRect barA = new(rect.Left + valW + 6f, rect.MidY - 4f, rect.Left + valW + 6f + halfBarW, rect.MidY + 4f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(barA, 4f, 4f, _fill);
        float fa = (float)(barA.Width * Math.Clamp(a / scaleMax, 0.0, 1.0));
        if (fa > 1f)
        {
            _fill.Color = ForzaPalette.Red;
            canvas.DrawRoundRect(new SKRect(barA.Right - fa, barA.Top, barA.Right, barA.Bottom), 4f, 4f, _fill);
        }

        // Right bar (grows left-to-right from center label toward B)
        SKRect barB = new(rect.Right - valW - 6f - halfBarW, rect.MidY - 4f, rect.Right - valW - 6f, rect.MidY + 4f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(barB, 4f, 4f, _fill);
        float fb = (float)(barB.Width * Math.Clamp(b / scaleMax, 0.0, 1.0));
        if (fb > 1f)
        {
            _fill.Color = ForzaPalette.Cyan;
            canvas.DrawRoundRect(new SKRect(barB.Left, barB.Top, barB.Left + fb, barB.Bottom), 4f, 4f, _fill);
        }
    }
}
