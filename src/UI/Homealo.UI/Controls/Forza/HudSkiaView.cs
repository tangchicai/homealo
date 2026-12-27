using System.Globalization;
using Avalonia;
using ForzaTelemetry.Core;
using Homealo.Core;
using SkiaSharp;

namespace Homealo.UI.Controls.Forza;

/// <summary>
/// Transparent always-on-top Skia HUD renderer supporting Compact, Standard, and Dual PK layouts.
/// Runs on adaptive display VSync (zero 60Hz cap) directly from the unthrottled TelemetryAnalyticsStore.
/// </summary>
public sealed class HudSkiaView : SkiaTelemetryControlBase
{
    public static readonly StyledProperty<HudLayoutMode> LayoutModeProperty =
        AvaloniaProperty.Register<HudSkiaView, HudLayoutMode>(nameof(LayoutMode), defaultValue: HudLayoutMode.Standard);

    public static readonly StyledProperty<double> SurfaceOpacityProperty =
        AvaloniaProperty.Register<HudSkiaView, double>(nameof(SurfaceOpacity), defaultValue: 0.86);

    public static readonly StyledProperty<bool> ShowTrackMiniMapProperty =
        AvaloniaProperty.Register<HudSkiaView, bool>(nameof(ShowTrackMiniMap), defaultValue: true);

    public static readonly StyledProperty<bool> IsEditModeProperty =
        AvaloniaProperty.Register<HudSkiaView, bool>(nameof(IsEditMode), defaultValue: false);

    public HudLayoutMode LayoutMode
    {
        get => GetValue(LayoutModeProperty);
        set => SetValue(LayoutModeProperty, value);
    }

    public double SurfaceOpacity
    {
        get => GetValue(SurfaceOpacityProperty);
        set => SetValue(SurfaceOpacityProperty, value);
    }

    public bool ShowTrackMiniMap
    {
        get => GetValue(ShowTrackMiniMapProperty);
        set => SetValue(ShowTrackMiniMapProperty, value);
    }

    public bool IsEditMode
    {
        get => GetValue(IsEditModeProperty);
        set => SetValue(IsEditModeProperty, value);
    }

    private volatile int _layoutMode = (int)HudLayoutMode.Standard;
    private double _surfaceOpacity = 0.86;
    private volatile bool _showTrackMiniMap = true;
    private volatile bool _isEditMode;

    static HudSkiaView()
    {
        LayoutModeProperty.Changed.AddClassHandler<HudSkiaView>(static (c, e) =>
        {
            c._layoutMode = (int)e.GetNewValue<HudLayoutMode>();
            c.MarkDirty();
        });
        SurfaceOpacityProperty.Changed.AddClassHandler<HudSkiaView>(static (c, e) =>
        {
            Volatile.Write(ref c._surfaceOpacity, e.GetNewValue<double>());
            c.MarkDirty();
        });
        ShowTrackMiniMapProperty.Changed.AddClassHandler<HudSkiaView>(static (c, e) =>
        {
            c._showTrackMiniMap = e.GetNewValue<bool>();
            c.MarkDirty();
        });
        IsEditModeProperty.Changed.AddClassHandler<HudSkiaView>(static (c, e) =>
        {
            c._isEditMode = e.GetNewValue<bool>();
            c.MarkDirty();
        });
    }

    private readonly TrackSample[] _bufA = new TrackSample[TelemetryAnalyticsStore.MaxTrackPoints];
    private readonly TrackSample[] _bufB = new TrackSample[TelemetryAnalyticsStore.MaxTrackPoints];
    private readonly GForceSample[] _gBuf = new GForceSample[TelemetryAnalyticsStore.MaxGTrailPoints];

    private readonly SKPaint _fill;
    private readonly SKPaint _stroke;
    private readonly SKPaint _text;
    private readonly SKPath _path;

    private readonly SKFont _fontSpeed;
    private readonly SKFont _fontGear;
    private readonly SKFont _fontTitle;
    private readonly SKFont _fontTiny;
    private readonly SKFont _fontNum;

    public HudSkiaView()
    {
        _fill = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _stroke = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round });
        _text = TrackDisposable(new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill });
        _path = TrackDisposable(new SKPath());
        _fontSpeed = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 48f));
        _fontGear = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 34f));
        _fontTitle = TrackDisposable(new SKFont(ForzaPalette.UiBold, 11.5f));
        _fontTiny = TrackDisposable(new SKFont(ForzaPalette.UiBold, 9.5f));
        _fontNum = TrackDisposable(new SKFont(ForzaPalette.MonoBold, 13.5f));
    }

    protected override bool NeedsPeriodicRedraw => true;

    protected override void RenderSkia(SKCanvas canvas, SKRect bounds, TelemetryAnalyticsStore? store)
    {
        float w = bounds.Width;
        float h = bounds.Height;
        if (w < 120 || h < 60) return;

        double surfaceOpacity = Volatile.Read(ref _surfaceOpacity);
        HudLayoutMode layoutMode = (HudLayoutMode)_layoutMode;
        bool isEditMode = _isEditMode;

        byte bgAlpha = (byte)Math.Clamp((int)Math.Round(Math.Clamp(surfaceOpacity, 0.18, 1.0) * 230.0), 40, 235);
        SKRect card = new(2f, 2f, w - 2f, h - 2f);

        _fill.Color = new SKColor(0x07, 0x0C, 0x16, bgAlpha);
        canvas.DrawRoundRect(card, 12f, 12f, _fill);

        switch (layoutMode)
        {
            case HudLayoutMode.Compact:
                RenderCompactHud(canvas, card, store, bgAlpha);
                break;
            case HudLayoutMode.DualPk:
                RenderDualPkHud(canvas, card, store, bgAlpha);
                break;
            default:
                RenderStandardHud(canvas, card, store, bgAlpha);
                break;
        }

        // Border (highlighted cyan when unlocked for layout drag/resize)
        _stroke.Color = isEditMode ? ForzaPalette.Cyan : new SKColor(0x38, 0xBD, 0xF8, 0x55);
        _stroke.StrokeWidth = isEditMode ? 2f : 1.1f;
        canvas.DrawRoundRect(card, 12f, 12f, _stroke);
    }

    private void RenderCompactHud(SKCanvas canvas, SKRect card, TelemetryAnalyticsStore? store, byte bgAlpha)
    {
        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        TelemetryPayloadDto? t = snap.Payload;
        bool imp = snap.UseImperial;

        float pad = 10f;
        double rpm = t?.Rpm ?? 0;
        double maxRpm = t?.MaxRpm > 0 ? t.MaxRpm : 9000.0;
        double rpmFrac = Math.Clamp(rpm / maxRpm, 0.0, 1.0);
        bool redline = (t?.IsRaceOn ?? false) && rpmFrac >= 0.92;

        // Top 20 LED shift strip
        const int leds = 20;
        float ledGap = 3f;
        float ledW = (card.Width - pad * 2f - ledGap * (leds - 1)) / leds;
        float ledH = 9f;
        int lit = (int)Math.Round(rpmFrac * leds);
        for (int i = 0; i < leds; i++)
        {
            float lx = card.Left + pad + i * (ledW + ledGap);
            _fill.Color = i >= lit
                ? new SKColor(0x1E, 0x29, 0x3B, bgAlpha)
                : i < 8 ? ForzaPalette.Cyan : i < 13 ? ForzaPalette.Green : i < 17 ? ForzaPalette.Amber : ForzaPalette.Red;
            canvas.DrawRoundRect(new SKRect(lx, card.Top + pad, lx + ledW, card.Top + pad + ledH), 2.5f, 2.5f, _fill);
        }

        float bodyTop = card.Top + pad + ledH + 8f;
        float bodyBottom = card.Bottom - pad;
        float bodyH = Math.Max(36f, bodyBottom - bodyTop);
        float x = card.Left + pad;

        // Gear Circle
        float gearR = Math.Clamp(bodyH * 0.44f, 18f, 34f);
        float gcx = x + gearR + 2f;
        float gcy = (bodyTop + bodyBottom) * 0.5f;
        _fill.Color = new SKColor(0x0B, 0x11, 0x20, bgAlpha);
        canvas.DrawCircle(gcx, gcy, gearR, _fill);
        _stroke.Color = redline ? ForzaPalette.Red : ForzaPalette.Lime;
        _stroke.StrokeWidth = 2.6f;
        canvas.DrawCircle(gcx, gcy, gearR, _stroke);

        _fontGear.Size = gearR * 1.08f;
        _text.Color = redline ? ForzaPalette.Red : ForzaPalette.TextPrimary;
        SKFontMetrics gfm = _fontGear.Metrics;
        ForzaPalette.DrawText(canvas, t?.Gear ?? "N", gcx, gcy - (gfm.Ascent + gfm.Descent) * 0.5f, SKTextAlign.Center, _fontGear, _text);

        // Speed + RPM numeric
        float speedX = gcx + gearR + 14f;
        double dispSpeed = t is null ? 0.0 : (imp ? t.SpeedMph : t.Speed);
        _fontSpeed.Size = Math.Clamp(bodyH * 0.65f, 26f, 48f);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, ((int)Math.Round(dispSpeed)).ToString(CultureInfo.InvariantCulture), speedX, gcy + _fontSpeed.Size * 0.25f, SKTextAlign.Left, _fontSpeed, _text);

        float spdTextW = Math.Max(82f, _fontSpeed.MeasureText("399") + 8f);
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, imp ? "MPH" : "KM/H", speedX + spdTextW, gcy - 4f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, $"{(int)Math.Round(rpm)} RPM", speedX + spdTextW, gcy + 13f, SKTextAlign.Left, _fontTiny, _text);

        // Vertical Pedal bars (THR / BRK / CLU)
        float pedX = speedX + spdTextW + 66f;
        if (pedX + 44f < card.Right - pad)
        {
            DrawVerticalBar(canvas, new SKRect(pedX, bodyTop + 2f, pedX + 10f, bodyBottom - 2f), t?.Throttle ?? 0, ForzaPalette.Green, bgAlpha);
            DrawVerticalBar(canvas, new SKRect(pedX + 14f, bodyTop + 2f, pedX + 24f, bodyBottom - 2f), t?.Brake ?? 0, ForzaPalette.Red, bgAlpha);
            DrawVerticalBar(canvas, new SKRect(pedX + 28f, bodyTop + 2f, pedX + 38f, bodyBottom - 2f), t?.Clutch ?? 0, ForzaPalette.Amber, bgAlpha);
        }

        // Right-aligned 4 tire mini blocks + flags
        float rightAreaLeft = pedX + 50f;
        if (card.Right - pad - rightAreaLeft >= 72f)
        {
            double[] tc = t?.Tires.TempC is { Length: >= 4 } arr ? arr : [0, 0, 0, 0];
            float tw = 24f;
            float th = Math.Min(20f, (bodyH - 6f) * 0.5f);
            float tx = card.Right - pad - tw * 2f - 4f;
            for (int i = 0; i < 4; i++)
            {
                float rx = tx + (i % 2) * (tw + 4f);
                float ry = bodyTop + (i >= 2 ? th + 4f : 0f);
                SKColor c = ForzaPalette.TireTempColor(tc[i]);
                _fill.Color = c.WithAlpha(0x66);
                canvas.DrawRoundRect(new SKRect(rx, ry, rx + tw, ry + th), 4f, 4f, _fill);
                _stroke.Color = c;
                _stroke.StrokeWidth = 1f;
                canvas.DrawRoundRect(new SKRect(rx, ry, rx + tw, ry + th), 4f, 4f, _stroke);
            }
        }
    }

    private void RenderStandardHud(SKCanvas canvas, SKRect card, TelemetryAnalyticsStore? store, byte bgAlpha)
    {
        SingleDriverSnapshot snap = store?.GetSingleSnapshot() ?? default;
        TelemetryPayloadDto? t = snap.Payload;
        bool imp = snap.UseImperial;

        float pad = 12f;
        double rpm = t?.Rpm ?? 0;
        double maxRpm = t?.MaxRpm > 0 ? t.MaxRpm : 9000.0;
        double rpmFrac = Math.Clamp(rpm / maxRpm, 0.0, 1.0);
        bool redline = (t?.IsRaceOn ?? false) && rpmFrac >= 0.92;

        // Header line: Car + Hz + FPS
        string carName = t?.CarName ?? (t?.CarOrdinal > 0 ? $"Forza #{t.CarOrdinal}" : "Homealo Forza HUD");
        _text.Color = ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, carName, card.Left + pad, card.Top + 18f, SKTextAlign.Left, _fontTitle, _text);

        int inHz = (int)Math.Round(snap.MeasuredInputHz > 0.5 ? snap.MeasuredInputHz : (t?.Hz ?? 0));
        string rateStr = string.Create(CultureInfo.InvariantCulture, $"{(t?.Game ?? "IDLE")} · {inHz}Hz · {Math.Round(MeasuredVsyncFps):0}fps");
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, rateStr, card.Right - pad, card.Top + 18f, SKTextAlign.Right, _fontTiny, _text);

        // RPM 24-LED bar
        const int leds = 24;
        float ledTop = card.Top + 24f;
        float ledGap = 2.5f;
        float ledW = (card.Width - pad * 2f - ledGap * (leds - 1)) / leds;
        float ledH = 11f;
        int lit = (int)Math.Round(rpmFrac * leds);
        for (int i = 0; i < leds; i++)
        {
            float lx = card.Left + pad + i * (ledW + ledGap);
            _fill.Color = i >= lit
                ? new SKColor(0x1E, 0x29, 0x3B, bgAlpha)
                : i < 10 ? ForzaPalette.Cyan : i < 16 ? ForzaPalette.Green : i < 20 ? ForzaPalette.Amber : ForzaPalette.Red;
            canvas.DrawRoundRect(new SKRect(lx, ledTop, lx + ledW, ledTop + ledH), 2.5f, 2.5f, _fill);
        }

        float bodyTop = ledTop + ledH + 10f;
        float bodyBottom = card.Bottom - pad - 20f;
        float bodyH = Math.Max(60f, bodyBottom - bodyTop);
        bool drawMap = _showTrackMiniMap && card.Width >= 420f;
        float mapW = drawMap ? Math.Clamp(card.Width * 0.24f, 96f, 150f) : 0f;
        float mainRight = card.Right - pad - (drawMap ? mapW + 10f : 0f);
        float mainW = Math.Max(140f, mainRight - (card.Left + pad));

        // Left: Gear + Speed
        float gR = Math.Clamp(bodyH * 0.36f, 22f, 38f);
        float gcx = card.Left + pad + gR + 4f;
        float gcy = bodyTop + bodyH * 0.48f;
        _fill.Color = new SKColor(0x0B, 0x11, 0x20, bgAlpha);
        canvas.DrawCircle(gcx, gcy, gR, _fill);
        _stroke.Color = redline ? ForzaPalette.Red : ForzaPalette.Lime;
        _stroke.StrokeWidth = 3f;
        canvas.DrawCircle(gcx, gcy, gR, _stroke);

        _fontGear.Size = gR * 1.05f;
        _text.Color = redline ? ForzaPalette.Red : ForzaPalette.TextPrimary;
        SKFontMetrics fm = _fontGear.Metrics;
        ForzaPalette.DrawText(canvas, t?.Gear ?? "N", gcx, gcy - (fm.Ascent + fm.Descent) * 0.5f, SKTextAlign.Center, _fontGear, _text);

        float spdLeft = gcx + gR + 14f;
        double dispSpeed = t is null ? 0.0 : (imp ? t.SpeedMph : t.Speed);
        _fontSpeed.Size = Math.Clamp(bodyH * 0.54f, 32f, 52f);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, ((int)Math.Round(dispSpeed)).ToString(CultureInfo.InvariantCulture), spdLeft, gcy + _fontSpeed.Size * 0.22f, SKTextAlign.Left, _fontSpeed, _text);
        _text.Color = ForzaPalette.Cyan;
        ForzaPalette.DrawText(canvas, imp ? "MPH" : "KM/H", spdLeft + 2f, gcy + _fontSpeed.Size * 0.22f + 16f, SKTextAlign.Left, _fontTiny, _text);
        _text.Color = ForzaPalette.TextMuted;
        ForzaPalette.DrawText(canvas, $"{(int)Math.Round(rpm)} / {(int)Math.Round(maxRpm)}", spdLeft + 46f, gcy + _fontSpeed.Size * 0.22f + 16f, SKTextAlign.Left, _fontTiny, _text);

        // Center-Right: Pedals + Mini G-Force + 4 Tires
        float midX = card.Left + pad + mainW * 0.56f;
        if (mainRight - midX >= 110f)
        {
            // Vertical pedals
            DrawVerticalBar(canvas, new SKRect(midX, bodyTop + 4f, midX + 10f, bodyBottom - 4f), t?.Throttle ?? 0, ForzaPalette.Green, bgAlpha);
            DrawVerticalBar(canvas, new SKRect(midX + 14f, bodyTop + 4f, midX + 24f, bodyBottom - 4f), t?.Brake ?? 0, ForzaPalette.Red, bgAlpha);
            DrawVerticalBar(canvas, new SKRect(midX + 28f, bodyTop + 4f, midX + 38f, bodyBottom - 4f), t?.Handbrake ?? 0, ForzaPalette.Purple, bgAlpha);

            // Mini G-meter
            float gRad = Math.Min(34f, bodyH * 0.42f);
            float gmx = midX + 52f + gRad;
            float gmy = (bodyTop + bodyBottom) * 0.5f;
            if (gmx + gRad <= mainRight - 4f)
            {
                _stroke.Color = new SKColor(0xFF, 0xFF, 0xFF, 0x26);
                _stroke.StrokeWidth = 1f;
                canvas.DrawCircle(gmx, gmy, gRad, _stroke);
                canvas.DrawCircle(gmx, gmy, gRad * 0.5f, _stroke);
                canvas.DrawLine(gmx - gRad, gmy, gmx + gRad, gmy, _stroke);
                canvas.DrawLine(gmx, gmy - gRad, gmx, gmy + gRad, _stroke);

                int gc = store?.CopySingleGTrail(_gBuf) ?? 0;
                for (int i = 0; i < gc; i++)
                {
                    float px = gmx + Math.Clamp(_gBuf[i].Lateral / 2f, -1f, 1f) * gRad;
                    float py = gmy + Math.Clamp(_gBuf[i].Longitudinal / 2f, -1f, 1f) * gRad;
                    _fill.Color = ForzaPalette.Lime.WithAlpha((byte)(40 + 80 * i / Math.Max(1, gc)));
                    canvas.DrawCircle(px, py, 2f, _fill);
                }

                float bx = gmx + Math.Clamp((float)(t?.G.Lat ?? 0) / 2f, -1f, 1f) * gRad;
                float by = gmy + Math.Clamp((float)(t?.G.Long ?? 0) / 2f, -1f, 1f) * gRad;
                _fill.Color = ForzaPalette.Lime;
                canvas.DrawCircle(bx, by, 4f, _fill);
            }
        }

        // Optional Track Mini-Map on right
        if (drawMap)
        {
            SKRect mapRect = new(mainRight + 10f, bodyTop, card.Right - pad, bodyBottom);
            _fill.Color = new SKColor(0x0B, 0x11, 0x20, bgAlpha);
            canvas.DrawRoundRect(mapRect, 8f, 8f, _fill);
            DrawSingleMiniTrack(canvas, mapRect, store);
        }

        // Bottom strip: Steer + Lap + Fuel + Drift + 4 Tire Temps
        float botY = card.Bottom - pad - 4f;
        double[] tc = t?.Tires.TempC is { Length: >= 4 } tcArr ? tcArr : [0, 0, 0, 0];
        double[] tf = t?.Tires.TempF is { Length: >= 4 } tfArr ? tfArr : [0, 0, 0, 0];
        double[] dispT = imp ? tf : tc;
        string bottomLine = string.Create(CultureInfo.InvariantCulture,
            $"LAP {(t?.LapNumber ?? 0) + 1} · {ForzaPalette.FormatLapTime(t?.CurrentLap ?? 0)}   |   FUEL {t?.Fuel ?? 0:F0}%   |   DRIFT {t?.Driving.Drift ?? 0:F1}°   |   TIRES {Math.Round(dispT[0]):0}/{Math.Round(dispT[1]):0}/{Math.Round(dispT[2]):0}/{Math.Round(dispT[3]):0}°");
        _text.Color = ForzaPalette.TextSecondary;
        ForzaPalette.DrawText(canvas, bottomLine, card.Left + pad, botY, SKTextAlign.Left, _fontTiny, _text);
    }

    private void RenderDualPkHud(SKCanvas canvas, SKRect card, TelemetryAnalyticsStore? store, byte bgAlpha)
    {
        DualPkSnapshot pk = store?.GetDualPkSnapshot() ?? default;
        bool imp = pk.UseImperial;
        string unit = imp ? "mph" : "km/h";

        float pad = 10f;
        float delta = (float)pk.SpeedDeltaDisp;
        string deltaStr = MathF.Abs(delta) < 0.5f
            ? $"PK 0.0 {unit}"
            : string.Create(CultureInfo.InvariantCulture, $"{(delta > 0 ? "A +" : "B +")}{MathF.Abs(delta):F1} {unit}");
        string distStr = pk.CarSpacingMeters is { } d
            ? (d >= 1000 ? string.Create(CultureInfo.InvariantCulture, $"间距 {d / 1000:F2}km") : string.Create(CultureInfo.InvariantCulture, $"间距 {Math.Round(d):0}m"))
            : "间距 --";

        // Top PK bar
        _text.Color = delta > 0.5f ? ForzaPalette.Red : delta < -0.5f ? ForzaPalette.Cyan : ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, $"{deltaStr}  ·  {distStr}", card.MidX, card.Top + 19f, SKTextAlign.Center, _fontTitle, _text);

        float bodyTop = card.Top + 28f;
        float bodyBottom = card.Bottom - pad;
        bool drawMap = _showTrackMiniMap && card.Width >= 420f;
        float mapW = drawMap ? Math.Clamp(card.Width * 0.28f, 110f, 168f) : 0f;
        float sideW = (card.Width - pad * 2f - (drawMap ? mapW + 16f : 10f)) * 0.5f;

        DrawCompactPkSide(canvas, new SKRect(card.Left + pad, bodyTop, card.Left + pad + sideW, bodyBottom), "A", pk.DriverAId, pk.PayloadA, ForzaPalette.Red, imp, bgAlpha);

        if (drawMap)
        {
            SKRect mapRect = new(card.Left + pad + sideW + 8f, bodyTop, card.Left + pad + sideW + 8f + mapW, bodyBottom);
            _fill.Color = new SKColor(0x0B, 0x11, 0x20, bgAlpha);
            canvas.DrawRoundRect(mapRect, 8f, 8f, _fill);
            DrawDualMiniTrack(canvas, mapRect, store);
            DrawCompactPkSide(canvas, new SKRect(mapRect.Right + 8f, bodyTop, card.Right - pad, bodyBottom), "B", pk.DriverBId, pk.PayloadB, ForzaPalette.Cyan, imp, bgAlpha);
        }
        else
        {
            DrawCompactPkSide(canvas, new SKRect(card.Left + pad + sideW + 10f, bodyTop, card.Right - pad, bodyBottom), "B", pk.DriverBId, pk.PayloadB, ForzaPalette.Cyan, imp, bgAlpha);
        }
    }

    private void DrawCompactPkSide(SKCanvas canvas, SKRect rect, string tag, string? driverId, TelemetryPayloadDto? t, SKColor accent, bool imp, byte bgAlpha)
    {
        _fill.Color = new SKColor(0x0F, 0x17, 0x2A, bgAlpha);
        canvas.DrawRoundRect(rect, 8f, 8f, _fill);
        _stroke.Color = accent.WithAlpha(0x88);
        _stroke.StrokeWidth = 1.2f;
        canvas.DrawRoundRect(rect, 8f, 8f, _stroke);

        string name = t?.DriverName ?? driverId ?? $"车手 {tag}";
        _text.Color = accent;
        ForzaPalette.DrawText(canvas, $"{tag} · {name}", rect.Left + 8f, rect.Top + 15f, SKTextAlign.Left, _fontTiny, _text);

        double spd = t is null ? 0 : (imp ? t.SpeedMph : t.Speed);
        _fontSpeed.Size = Math.Clamp(rect.Height * 0.34f, 22f, 38f);
        _text.Color = ForzaPalette.TextPrimary;
        ForzaPalette.DrawText(canvas, $"{Math.Round(spd):0}", rect.Left + 10f, rect.MidY + _fontSpeed.Size * 0.25f, SKTextAlign.Left, _fontSpeed, _text);

        _fontGear.Size = 24f;
        _text.Color = accent;
        ForzaPalette.DrawText(canvas, t?.Gear ?? "N", rect.Right - 14f, rect.MidY + 8f, SKTextAlign.Right, _fontGear, _text);

        // RPM bar at bottom
        double rpmFrac = t?.MaxRpm > 0 ? Math.Clamp((double)t.Rpm / t.MaxRpm, 0.0, 1.0) : 0.0;
        SKRect rpmBar = new(rect.Left + 8f, rect.Bottom - 16f, rect.Right - 8f, rect.Bottom - 8f);
        _fill.Color = ForzaPalette.BgTrack;
        canvas.DrawRoundRect(rpmBar, 4f, 4f, _fill);
        if (rpmFrac > 0.01)
        {
            _fill.Color = rpmFrac >= 0.92 ? ForzaPalette.Red : accent;
            canvas.DrawRoundRect(new SKRect(rpmBar.Left, rpmBar.Top, rpmBar.Left + (float)(rpmBar.Width * rpmFrac), rpmBar.Bottom), 4f, 4f, _fill);
        }
    }

    private void DrawSingleMiniTrack(SKCanvas canvas, SKRect plot, TelemetryAnalyticsStore? store)
    {
        TrackBounds tb = TrackBounds.Empty;
        PositionDto? pos = null;
        int count = store is not null ? store.CopySingleTrack(_bufA, out tb, out pos) : 0;
        if (count < 2 || !tb.Valid) return;

        float pad = 10f;
        float scale = MathF.Min((plot.Width - pad * 2f) / MathF.Max(40f, tb.MaxX - tb.MinX), (plot.Height - pad * 2f) / MathF.Max(40f, tb.MaxZ - tb.MinZ));
        float midX = (tb.MinX + tb.MaxX) * 0.5f;
        float midZ = (tb.MinZ + tb.MaxZ) * 0.5f;

        float ToX(float x) => plot.MidX + (x - midX) * scale;
        float ToY(float z) => plot.MidY - (z - midZ) * scale;

        int stride = Math.Max(1, count / 300);
        _path.Rewind();
        _path.MoveTo(ToX(_bufA[0].X), ToY(_bufA[0].Z));
        for (int i = stride; i < count; i += stride)
            _path.LineTo(ToX(_bufA[i].X), ToY(_bufA[i].Z));
        _path.LineTo(ToX(_bufA[count - 1].X), ToY(_bufA[count - 1].Z));

        _stroke.Color = ForzaPalette.Cyan.WithAlpha(0xCC);
        _stroke.StrokeWidth = 2f;
        canvas.DrawPath(_path, _stroke);

        if (pos is not null)
        {
            _fill.Color = ForzaPalette.Lime;
            canvas.DrawCircle(ToX((float)pos.X), ToY((float)pos.Z), 4f, _fill);
        }
    }

    private void DrawDualMiniTrack(SKCanvas canvas, SKRect plot, TelemetryAnalyticsStore? store)
    {
        int countA = 0, countB = 0;
        TrackBounds tb = TrackBounds.Empty;
        PositionDto? posA = null, posB = null;
        store?.CopyDualTracks(_bufA, _bufB, out countA, out countB, out tb, out posA, out posB, out _, out _);
        if (!tb.Valid || (countA < 2 && countB < 2)) return;

        float pad = 10f;
        float scale = MathF.Min((plot.Width - pad * 2f) / MathF.Max(40f, tb.MaxX - tb.MinX), (plot.Height - pad * 2f) / MathF.Max(40f, tb.MaxZ - tb.MinZ));
        float midX = (tb.MinX + tb.MaxX) * 0.5f;
        float midZ = (tb.MinZ + tb.MaxZ) * 0.5f;

        float ToX(float x) => plot.MidX + (x - midX) * scale;
        float ToY(float z) => plot.MidY - (z - midZ) * scale;

        DrawSimpleTrail(canvas, _bufB.AsSpan(0, countB), ToX, ToY, ForzaPalette.Cyan);
        DrawSimpleTrail(canvas, _bufA.AsSpan(0, countA), ToX, ToY, ForzaPalette.Red);

        if (posB is not null) { _fill.Color = ForzaPalette.Cyan; canvas.DrawCircle(ToX((float)posB.X), ToY((float)posB.Z), 4f, _fill); }
        if (posA is not null) { _fill.Color = ForzaPalette.Red; canvas.DrawCircle(ToX((float)posA.X), ToY((float)posA.Z), 4f, _fill); }
    }

    private void DrawSimpleTrail(SKCanvas canvas, ReadOnlySpan<TrackSample> pts, Func<float, float> toX, Func<float, float> toY, SKColor color)
    {
        if (pts.Length < 2) return;
        int stride = Math.Max(1, pts.Length / 260);
        _path.Rewind();
        _path.MoveTo(toX(pts[0].X), toY(pts[0].Z));
        for (int i = stride; i < pts.Length; i += stride)
            _path.LineTo(toX(pts[i].X), toY(pts[i].Z));
        _path.LineTo(toX(pts[^1].X), toY(pts[^1].Z));
        _stroke.Color = color.WithAlpha(0xCC);
        _stroke.StrokeWidth = 2f;
        canvas.DrawPath(_path, _stroke);
    }

    private void DrawVerticalBar(SKCanvas canvas, SKRect rect, double value, SKColor color, byte bgAlpha)
    {
        _fill.Color = new SKColor(0x1E, 0x29, 0x3B, bgAlpha);
        canvas.DrawRoundRect(rect, 3f, 3f, _fill);
        float fh = (float)(rect.Height * Math.Clamp(value, 0.0, 1.0));
        if (fh > 1f)
        {
            _fill.Color = color;
            canvas.DrawRoundRect(new SKRect(rect.Left, rect.Bottom - fh, rect.Right, rect.Bottom), 3f, 3f, _fill);
        }
    }
}
