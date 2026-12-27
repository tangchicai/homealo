using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Homealo.Games.Xiangqi;
using SkiaSharp;

namespace Homealo.UI.Controls.Games;

public sealed record XiangqiBoardRenderSnapshot(
    sbyte[] Board,
    XiangqiMode Mode,
    bool Flipped,
    int SelectedSquare,
    int[] LegalTargets,
    int LastMoveFrom,
    int LastMoveTo,
    int HintFrom,
    int HintTo,
    int CheckGeneralSquare,
    int SelfExposedGeneralSquare);

/// <summary>
/// Event-driven Skia Xiangqi board control (0% idle CPU, thread-safe immutable snapshots,
/// traditional wood/ivory/onyx aesthetics, hidden blind discs with corner slot badges,
/// check/self-expose rings, golden AI candidate arrow, and flip-board click mapping).
/// </summary>
public sealed class XiangqiBoardSkiaView : Control, IDisposable
{
    public static readonly StyledProperty<XiangqiBoardRenderSnapshot?> SnapshotProperty =
        AvaloniaProperty.Register<XiangqiBoardSkiaView, XiangqiBoardRenderSnapshot?>(nameof(Snapshot));

    public static readonly StyledProperty<ICommand?> SquareClickCommandProperty =
        AvaloniaProperty.Register<XiangqiBoardSkiaView, ICommand?>(nameof(SquareClickCommand));

    public XiangqiBoardRenderSnapshot? Snapshot
    {
        get => GetValue(SnapshotProperty);
        set => SetValue(SnapshotProperty, value);
    }

    public ICommand? SquareClickCommand
    {
        get => GetValue(SquareClickCommandProperty);
        set => SetValue(SquareClickCommandProperty, value);
    }

    private static readonly SKTypeface CjkSerifTypeface = ResolveCjkTypeface(preferSerif: true);
    private static readonly SKTypeface CjkUiTypeface = ResolveCjkTypeface(preferSerif: false);

    private static readonly (int R, int C)[] StarMarks =
    [
        (2, 1), (2, 7),
        (3, 0), (3, 2), (3, 4), (3, 6), (3, 8),
        (6, 0), (6, 2), (6, 4), (6, 6), (6, 8),
        (7, 1), (7, 7)
    ];

    private readonly Lock _renderLock = new();
    private readonly SKPaint _fill = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _stroke = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
    private readonly SKPaint _textPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private bool _disposed;

    static XiangqiBoardSkiaView()
    {
        SnapshotProperty.Changed.AddClassHandler<XiangqiBoardSkiaView>(static (v, _) => v.InvalidateVisual());
    }

    public XiangqiBoardSkiaView()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    private static SKTypeface ResolveCjkTypeface(bool preferSerif)
    {
        SKFontStyle style = new(SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        string[] families = preferSerif
            ? ["KaiTi", "STKaiti", "FangSong", "SimSun", "Noto Serif CJK SC", "Microsoft YaHei", "Noto Sans CJK SC"]
            : ["Microsoft YaHei", "Microsoft YaHei UI", "PingFang SC", "Noto Sans CJK SC", "WenQuanYi Micro Hei"];

        foreach (string name in families)
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(name, style);
            if (tf is not null && tf.ContainsGlyph('帅'))
                return tf;
            tf?.Dispose();
        }

        return SKFontManager.Default.MatchCharacter('帅') ?? SKTypeface.Default;
    }

    private readonly record struct BoardLayout(float OriginX, float OriginY, float BoardW, float BoardH, float Scale)
    {
        public (float X, float Y) SquareCenter(int sq, bool flipped)
        {
            int r = sq / 9;
            int c = sq - r * 9;
            int vr = flipped ? 9 - r : r;
            int vc = flipped ? 8 - c : c;
            return (OriginX + (60f + vc * 100f) * Scale, OriginY + (60f + vr * 100f) * Scale);
        }
    }

    private static BoardLayout ComputeLayout(float width, float height)
    {
        // Virtual board coordinate space is 920 x 1020 (matching reference SVG aspect ratio)
        float scale = Math.Min(width / 920f, height / 1020f);
        float bw = 920f * scale;
        float bh = 1020f * scale;
        float ox = (width - bw) * 0.5f;
        float oy = (height - bh) * 0.5f;
        return new BoardLayout(ox, oy, bw, bh, scale);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        XiangqiBoardRenderSnapshot? snap = Snapshot;
        if (snap is null || Bounds.Width <= 10 || Bounds.Height <= 10)
            return;

        Point pt = e.GetPosition(this);
        BoardLayout layout = ComputeLayout((float)Bounds.Width, (float)Bounds.Height);
        float vx = ((float)pt.X - layout.OriginX) / layout.Scale;
        float vy = ((float)pt.Y - layout.OriginY) / layout.Scale;

        int vc = (int)Math.Round((vx - 60f) / 100f);
        int vr = (int)Math.Round((vy - 60f) / 100f);
        if (vc is < 0 or > 8 || vr is < 0 or > 9)
            return;
        if (Math.Abs(vx - (60f + vc * 100f)) > 49f || Math.Abs(vy - (60f + vr * 100f)) > 49f)
            return;

        int r = snap.Flipped ? 9 - vr : vr;
        int c = snap.Flipped ? 8 - vc : vc;
        int sq = r * 9 + c;

        if (SquareClickCommand?.CanExecute(sq) == true)
        {
            SquareClickCommand.Execute(sq);
            e.Handled = true;
        }
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 4 || bounds.Height <= 4)
            return;

        XiangqiBoardRenderSnapshot? snap = Snapshot;
        context.Custom(new BoardDrawOp(this, bounds, snap));
    }

    internal void RenderOnRenderThread(SKCanvas canvas, SKRect bounds, XiangqiBoardRenderSnapshot? snap)
    {
        lock (_renderLock)
        {
            if (_disposed) return;

            canvas.Save();
            try
            {
                canvas.ClipRect(bounds);
                RenderBoardCore(canvas, bounds, snap);
            }
            finally
            {
                canvas.Restore();
            }
        }
    }

    private void RenderBoardCore(SKCanvas canvas, SKRect bounds, XiangqiBoardRenderSnapshot? snap)
    {
        BoardLayout layout = ComputeLayout(bounds.Width, bounds.Height);
        if (layout.Scale <= 0.05f) return;

        float s = layout.Scale;
        SKRect outer = new(layout.OriginX, layout.OriginY, layout.OriginX + layout.BoardW, layout.OriginY + layout.BoardH);

        // 1. Walnut frame + warm wood gradient board surface
        using (SKShader wood = SKShader.CreateLinearGradient(
            new SKPoint(outer.Left, outer.Top),
            new SKPoint(outer.Right, outer.Bottom),
            [new SKColor(0xE8, 0xC6, 0x8E), new SKColor(0xD8, 0xAE, 0x70), new SKColor(0xC6, 0x97, 0x58)],
            [0f, 0.55f, 1f],
            SKShaderTileMode.Clamp))
        {
            _fill.Shader = wood;
            canvas.DrawRoundRect(outer, 14f * s, 14f * s, _fill);
            _fill.Shader = null;
        }

        _stroke.Color = new SKColor(0x4A, 0x2C, 0x16);
        _stroke.StrokeWidth = Math.Max(2f, 8f * s);
        canvas.DrawRoundRect(new SKRect(outer.Left + 3f * s, outer.Top + 3f * s, outer.Right - 3f * s, outer.Bottom - 3f * s), 12f * s, 12f * s, _stroke);

        bool flipped = snap?.Flipped ?? false;

        // FullBlind zone control shading
        if (snap?.Mode == XiangqiMode.FullBlind)
        {
            SKRect topHalf = new(layout.OriginX + 54f * s, layout.OriginY + 54f * s, layout.OriginX + 866f * s, layout.OriginY + 470f * s);
            SKRect botHalf = new(layout.OriginX + 54f * s, layout.OriginY + 550f * s, layout.OriginX + 866f * s, layout.OriginY + 966f * s);
            _fill.Color = flipped ? new SKColor(0xB9, 0x1C, 0x1C, 0x16) : new SKColor(0x0F, 0x17, 0x2A, 0x16);
            canvas.DrawRect(topHalf, _fill);
            _fill.Color = flipped ? new SKColor(0x0F, 0x17, 0x2A, 0x16) : new SKColor(0xB9, 0x1C, 0x1C, 0x16);
            canvas.DrawRect(botHalf, _fill);
        }

        // 2. Grid lines, river, palace diagonals, star crosshairs
        _stroke.Color = new SKColor(0x5D, 0x3D, 0x20, 0xD8);
        _stroke.StrokeWidth = Math.Max(1.5f, 4.2f * s);
        canvas.DrawRect(new SKRect(layout.OriginX + 53f * s, layout.OriginY + 53f * s, layout.OriginX + 867f * s, layout.OriginY + 967f * s), _stroke);

        _stroke.StrokeWidth = Math.Max(1f, 2.2f * s);
        for (int r = 0; r < 10; r++)
        {
            float y = layout.OriginY + (60f + r * 100f) * s;
            canvas.DrawLine(layout.OriginX + 60f * s, y, layout.OriginX + 860f * s, y, _stroke);
        }
        for (int c = 0; c < 9; c++)
        {
            float x = layout.OriginX + (60f + c * 100f) * s;
            if (c is 0 or 8)
            {
                canvas.DrawLine(x, layout.OriginY + 60f * s, x, layout.OriginY + 960f * s, _stroke);
            }
            else
            {
                canvas.DrawLine(x, layout.OriginY + 60f * s, x, layout.OriginY + 460f * s, _stroke);
                canvas.DrawLine(x, layout.OriginY + 560f * s, x, layout.OriginY + 960f * s, _stroke);
            }
        }

        // Palaces
        canvas.DrawLine(layout.OriginX + 360f * s, layout.OriginY + 60f * s, layout.OriginX + 560f * s, layout.OriginY + 260f * s, _stroke);
        canvas.DrawLine(layout.OriginX + 560f * s, layout.OriginY + 60f * s, layout.OriginX + 360f * s, layout.OriginY + 260f * s, _stroke);
        canvas.DrawLine(layout.OriginX + 360f * s, layout.OriginY + 760f * s, layout.OriginX + 560f * s, layout.OriginY + 960f * s, _stroke);
        canvas.DrawLine(layout.OriginX + 560f * s, layout.OriginY + 760f * s, layout.OriginX + 360f * s, layout.OriginY + 960f * s, _stroke);

        // Star crosshairs
        _stroke.Color = new SKColor(0x5D, 0x3D, 0x20, 0xB0);
        foreach ((int sr, int sc) in StarMarks)
        {
            float mx = layout.OriginX + (60f + sc * 100f) * s;
            float my = layout.OriginY + (60f + sr * 100f) * s;
            foreach (int dx in new[] { -1, 1 })
            {
                if ((sc == 0 && dx < 0) || (sc == 8 && dx > 0)) continue;
                foreach (int dy in new[] { -1, 1 })
                {
                    float x0 = mx + dx * 9f * s;
                    float y0 = my + dy * 9f * s;
                    canvas.DrawLine(x0, y0, x0, my + dy * 23f * s, _stroke);
                    canvas.DrawLine(x0, y0, mx + dx * 23f * s, y0, _stroke);
                }
            }
        }

        // River calligraphy & coordinates
        using (var riverFont = new SKFont(CjkSerifTypeface, 44f * s))
        {
            _textPaint.Color = new SKColor(0x5A, 0x38, 0x1B, 0xBF);
            DrawCenteredText(canvas, "楚 河", layout.OriginX + 270f * s, layout.OriginY + 510f * s, riverFont, _textPaint);
            DrawCenteredText(canvas, "汉 界", layout.OriginX + 650f * s, layout.OriginY + 510f * s, riverFont, _textPaint);
        }

        using (var coordFont = new SKFont(CjkUiTypeface, 20f * s))
        {
            _textPaint.Color = new SKColor(0x4E, 0x32, 0x18, 0xAA);
            for (int fc = 0; fc < 9; fc++)
            {
                string lbl = (flipped ? XiangqiConst.FileLetters[8 - fc] : XiangqiConst.FileLetters[fc]).ToString();
                DrawCenteredText(canvas, lbl, layout.OriginX + (60f + fc * 100f) * s, layout.OriginY + 995f * s, coordFont, _textPaint);
            }
            for (int fr = 0; fr < 10; fr++)
            {
                string lbl = (flipped ? fr : 9 - fr).ToString(CultureInfo.InvariantCulture);
                DrawCenteredText(canvas, lbl, layout.OriginX + 26f * s, layout.OriginY + (60f + fr * 100f) * s, coordFont, _textPaint);
            }
        }

        if (snap is null || snap.Board.Length != 90)
            return;

        // 3. Last move & selected square highlights
        if (snap.LastMoveFrom is >= 0 and < 90)
            DrawSquareHighlight(canvas, layout, snap.LastMoveFrom, flipped, new SKColor(0x0E, 0xA5, 0xE9, 0x38), new SKColor(0x02, 0x84, 0xC7, 0xC0));
        if (snap.LastMoveTo is >= 0 and < 90)
            DrawSquareHighlight(canvas, layout, snap.LastMoveTo, flipped, new SKColor(0x0E, 0xA5, 0xE9, 0x52), new SKColor(0x02, 0x84, 0xC7, 0xE8));

        if (snap.SelectedSquare is >= 0 and < 90)
            DrawSquareHighlight(canvas, layout, snap.SelectedSquare, flipped, new SKColor(0xFA, 0xCC, 0x15, 0x45), new SKColor(0xEA, 0xB3, 0x08, 0xF0));

        // 4. Pieces
        using var pieceFont = new SKFont(CjkSerifTypeface, 42f * s);
        using var badgeFont = new SKFont(CjkUiTypeface, 17f * s);

        for (int sq = 0; sq < 90; sq++)
        {
            sbyte pc = snap.Board[sq];
            if (pc == 0) continue;

            (float cx, float cy) = layout.SquareCenter(sq, flipped);
            bool isSelected = sq == snap.SelectedSquare;
            DrawPiece(canvas, cx, cy, s, sq, pc, isSelected, pieceFont, badgeFont);
        }

        // 5. Legal move targets (dots on empty squares, target rings on capturable squares)
        foreach (int targetSq in snap.LegalTargets)
        {
            if (targetSq is < 0 or >= 90) continue;
            (float tx, float ty) = layout.SquareCenter(targetSq, flipped);
            if (snap.Board[targetSq] == 0)
            {
                _fill.Color = new SKColor(0x16, 0xA3, 0x4A, 0xD8);
                canvas.DrawCircle(tx, ty, 13f * s, _fill);
                _stroke.Color = new SKColor(0xF0, 0xFD, 0xF4, 0xE0);
                _stroke.StrokeWidth = Math.Max(1.2f, 2.4f * s);
                canvas.DrawCircle(tx, ty, 13f * s, _stroke);
            }
            else
            {
                _stroke.Color = new SKColor(0xEF, 0x44, 0x44, 0xEC);
                _stroke.StrokeWidth = Math.Max(2f, 5f * s);
                canvas.DrawCircle(tx, ty, 45f * s, _stroke);
            }
        }

        // 6. Check & Self-Exposed General warning rings
        if (snap.CheckGeneralSquare is >= 0 and < 90)
        {
            (float gx, float gy) = layout.SquareCenter(snap.CheckGeneralSquare, flipped);
            _stroke.Color = new SKColor(0xDC, 0x26, 0x26, 0xFA);
            _stroke.StrokeWidth = Math.Max(2.5f, 6f * s);
            canvas.DrawCircle(gx, gy, 47f * s, _stroke);
        }

        if (snap.SelfExposedGeneralSquare is >= 0 and < 90)
        {
            (float gx, float gy) = layout.SquareCenter(snap.SelfExposedGeneralSquare, flipped);
            _stroke.Color = new SKColor(0xF5, 0x9E, 0x0B, 0xFA);
            _stroke.StrokeWidth = Math.Max(2.5f, 6f * s);
            canvas.DrawCircle(gx, gy, 49f * s, _stroke);
        }

        // 7. Golden AI Candidate Move Arrow
        if (snap.HintFrom is >= 0 and < 90 && snap.HintTo is >= 0 and < 90)
            DrawHintArrow(canvas, layout, snap.HintFrom, snap.HintTo, flipped);
    }

    private void DrawSquareHighlight(SKCanvas canvas, BoardLayout layout, int sq, bool flipped, SKColor fillColor, SKColor borderColor)
    {
        (float cx, float cy) = layout.SquareCenter(sq, flipped);
        float half = 45f * layout.Scale;
        SKRect rect = new(cx - half, cy - half, cx + half, cy + half);
        _fill.Color = fillColor;
        canvas.DrawRoundRect(rect, 11f * layout.Scale, 11f * layout.Scale, _fill);
        _stroke.Color = borderColor;
        _stroke.StrokeWidth = Math.Max(1.5f, 3.2f * layout.Scale);
        canvas.DrawRoundRect(rect, 11f * layout.Scale, 11f * layout.Scale, _stroke);
    }

    private void DrawPiece(
        SKCanvas canvas,
        float cx,
        float cy,
        float s,
        int sq,
        sbyte pc,
        bool isSelected,
        SKFont pieceFont,
        SKFont badgeFont)
    {
        int side = pc > 0 ? XiangqiConst.Red : XiangqiConst.Black;
        int mag = Math.Abs(pc);
        bool hidden = mag < 10;
        float radius = (isSelected ? 43.5f : 41f) * s;

        // Drop shadow
        _fill.Color = new SKColor(0x00, 0x00, 0x00, isSelected ? (byte)0x66 : (byte)0x48);
        canvas.DrawCircle(cx + 2.5f * s, cy + (isSelected ? 6f : 3.5f) * s, radius, _fill);

        if (hidden)
        {
            // Dark lacquered hidden disc
            SKColor baseCol = side == XiangqiConst.Red ? new SKColor(0x5C, 0x24, 0x1E) : new SKColor(0x1E, 0x29, 0x3B);
            SKColor rimCol = side == XiangqiConst.Red ? new SKColor(0xE0, 0x8E, 0x6D) : new SKColor(0x94, 0xA3, 0xB8);

            _fill.Color = baseCol;
            canvas.DrawCircle(cx, cy, radius, _fill);

            _stroke.Color = new SKColor(0xD8, 0xB2, 0x73, 0xD0);
            _stroke.StrokeWidth = Math.Max(1.5f, 2.8f * s);
            canvas.DrawCircle(cx, cy, radius - 1.5f * s, _stroke);

            _stroke.Color = rimCol.WithAlpha(0xA0);
            _stroke.StrokeWidth = Math.Max(1f, 1.8f * s);
            canvas.DrawCircle(cx, cy, radius - 7.5f * s, _stroke);

            // Subtle crest "?"
            _textPaint.Color = new SKColor(0xE7, 0xCE, 0xA1, 0xB8);
            DrawCenteredText(canvas, "暗", cx, cy, pieceFont, _textPaint);

            // Corner slot badge showing movement rule of starting slot
            string slotLabel = XiangqiRules.PieceName(XiangqiRules.SlotType[sq], side);
            float bx = cx + 26f * s;
            float by = cy - 26f * s;
            float br = 14.5f * s;
            _fill.Color = side == XiangqiConst.Red ? new SKColor(0xB9, 0x1C, 0x1C) : new SKColor(0x0F, 0x17, 0x2A);
            canvas.DrawCircle(bx, by, br, _fill);
            _stroke.Color = new SKColor(0xF8, 0xFA, 0xFC, 0xD8);
            _stroke.StrokeWidth = Math.Max(1f, 1.5f * s);
            canvas.DrawCircle(bx, by, br, _stroke);
            _textPaint.Color = SKColors.White;
            DrawCenteredText(canvas, slotLabel, bx, by, badgeFont, _textPaint);
            return;
        }

        // Revealed traditional ivory / parchment disc
        int type = mag - 10;
        _fill.Color = side == XiangqiConst.Red ? new SKColor(0xFF, 0xF7, 0xE6) : new SKColor(0xF3, 0xF0, 0xE8);
        canvas.DrawCircle(cx, cy, radius, _fill);

        SKColor inkColor = side == XiangqiConst.Red ? new SKColor(0xB9, 0x1C, 0x1C) : new SKColor(0x11, 0x18, 0x27);
        _stroke.Color = new SKColor(0x78, 0x4D, 0x28, 0xB0);
        _stroke.StrokeWidth = Math.Max(1.5f, 2.5f * s);
        canvas.DrawCircle(cx, cy, radius - 1f * s, _stroke);

        _stroke.Color = inkColor.WithAlpha(0xCC);
        _stroke.StrokeWidth = Math.Max(1.2f, 2.2f * s);
        canvas.DrawCircle(cx, cy, radius - 6.5f * s, _stroke);

        _textPaint.Color = inkColor;
        DrawCenteredText(canvas, XiangqiRules.PieceName(type, side), cx, cy, pieceFont, _textPaint);
    }

    private void DrawHintArrow(SKCanvas canvas, BoardLayout layout, int fromSq, int toSq, bool flipped)
    {
        (float ax, float ay) = layout.SquareCenter(fromSq, flipped);
        (float bx, float by) = layout.SquareCenter(toSq, flipped);
        float dx = bx - ax;
        float dy = by - ay;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1f) return;

        float ux = dx / len;
        float uy = dy / len;
        float s = layout.Scale;

        float sx = ax + ux * 22f * s;
        float sy = ay + uy * 22f * s;
        float ex = bx - ux * 20f * s;
        float ey = by - uy * 20f * s;

        _stroke.Color = new SKColor(0xFB, 0xBF, 0x24, 0xE8);
        _stroke.StrokeWidth = Math.Max(3f, 9f * s);
        canvas.DrawLine(sx, sy, ex, ey, _stroke);

        float headBaseX = bx - ux * 38f * s;
        float headBaseY = by - uy * 38f * s;
        using var path = new SKPath();
        path.MoveTo(bx - ux * 6f * s, by - uy * 6f * s);
        path.LineTo(headBaseX - uy * 15f * s, headBaseY + ux * 15f * s);
        path.LineTo(headBaseX + uy * 15f * s, headBaseY - ux * 15f * s);
        path.Close();

        _fill.Color = new SKColor(0xFB, 0xBF, 0x24, 0xF5);
        canvas.DrawPath(path, _fill);

        _stroke.Color = new SKColor(0xFA, 0xCC, 0x15, 0xDC);
        _stroke.StrokeWidth = Math.Max(2f, 4f * s);
        canvas.DrawCircle(bx, by, 46f * s, _stroke);
    }

    private static void DrawCenteredText(SKCanvas canvas, string text, float cx, float cy, SKFont font, SKPaint paint)
    {
        SKFontMetrics metrics = font.Metrics;
        float baselineY = cy - (metrics.Ascent + metrics.Descent) * 0.5f;
        canvas.DrawText(text, cx, baselineY, SKTextAlign.Center, font, paint);
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;
            _fill.Dispose();
            _stroke.Dispose();
            _textPaint.Dispose();
        }
    }

    private sealed class BoardDrawOp(XiangqiBoardSkiaView owner, Rect bounds, XiangqiBoardRenderSnapshot? snap) : ICustomDrawOperation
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
            owner.RenderOnRenderThread(lease.SkCanvas, new SKRect(0f, 0f, (float)Bounds.Width, (float)Bounds.Height), snap);
        }
    }
}
