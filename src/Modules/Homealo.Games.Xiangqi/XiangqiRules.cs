using System.Globalization;
using System.Text;

namespace Homealo.Games.Xiangqi;

/// <summary>
/// Faithful, allocation-conscious C# port of the 3-mode Xiangqi rules engine:
/// - Normal (standard Chinese Chess)
/// - SemiBlind (per-side 15-piece shuffled blind pieces; unrestricted Advisor/Elephant; unrevealed captures)
/// - FullBlind (all 30 non-general pieces globally shuffled; zone control; flip-to-enemy conversion &amp; self-exposed king alert)
/// </summary>
public static class XiangqiRules
{
    public static readonly sbyte[] SlotType = new sbyte[90];
    public static readonly sbyte[] SlotSide = new sbyte[90];

    private static readonly (int Dr, int Dc)[] Orth = [(-1, 0), (1, 0), (0, -1), (0, 1)];
    private static readonly (int Dr, int Dc)[] Diag = [(-1, -1), (-1, 1), (1, -1), (1, 1)];
    private static readonly (int Dr, int Dc)[] Knight =
    [
        (-2, -1), (-2, 1), (-1, -2), (-1, 2),
        (1, -2), (1, 2), (2, -1), (2, 1)
    ];

    public static readonly XiangqiTier[] Tiers =
    [
        new(0,  "",     1, 100,  1,  0),
        new(1,  "初学", 1, 110,  1,  340),
        new(2,  "入门", 2, 170,  2,  190),
        new(3,  "业余", 2, 250,  3,  90),
        new(4,  "进阶", 3, 370,  4,  42),
        new(5,  "好手", 3, 520,  5,  16),
        new(6,  "强手", 4, 720,  6,  0),
        new(7,  "高手", 4, 980,  8,  0),
        new(8,  "大师", 5, 1300, 10, 0),
        new(9,  "特级", 6, 1750, 12, 0),
        new(10, "巅峰", 7, 2350, 16, 0),
        new(11, "宗师", 8, 3000, 20, 0)
    ];

    static XiangqiRules()
    {
        sbyte[] back =
        [
            XiangqiConst.Rook, XiangqiConst.Horse, XiangqiConst.Elephant, XiangqiConst.Advisor,
            XiangqiConst.King,
            XiangqiConst.Advisor, XiangqiConst.Elephant, XiangqiConst.Horse, XiangqiConst.Rook
        ];

        for (int c = 0; c < 9; c++)
        {
            SlotType[c] = back[c];
            SlotSide[c] = XiangqiConst.Black;
            SlotType[81 + c] = back[c];
            SlotSide[81 + c] = XiangqiConst.Red;
        }

        foreach (int cc in new[] { 1, 7 })
        {
            SlotType[18 + cc] = XiangqiConst.Cannon;
            SlotSide[18 + cc] = XiangqiConst.Black;
            SlotType[63 + cc] = XiangqiConst.Cannon;
            SlotSide[63 + cc] = XiangqiConst.Red;
        }

        foreach (int cc in new[] { 0, 2, 4, 6, 8 })
        {
            SlotType[27 + cc] = XiangqiConst.Pawn;
            SlotSide[27 + cc] = XiangqiConst.Black;
            SlotType[54 + cc] = XiangqiConst.Pawn;
            SlotSide[54 + cc] = XiangqiConst.Red;
        }
    }

    public static XiangqiTier GetTier(int level) => Tiers[Math.Clamp(level, 1, 11)];
    public static int GetAssistLevel(int opponentLevel) => Math.Clamp(opponentLevel + 1, 2, 11);

    public static int EncodeMove(int from, int to) => (from << 7) | (to & 127);
    public static int MoveFrom(int move) => move >> 7;
    public static int MoveTo(int move) => move & 127;

    public static int SideOf(sbyte pc) => pc > 0 ? XiangqiConst.Red : XiangqiConst.Black;
    public static bool IsHidden(sbyte pc) => pc != 0 && Math.Abs(pc) < 10;

    public static string PieceName(int pieceType, int side) =>
        pieceType is >= 1 and <= 7
            ? (side == XiangqiConst.Red ? XiangqiConst.RedNames[pieceType] : XiangqiConst.BlackNames[pieceType])
            : string.Empty;

    public static bool InPalace(int side, int r, int c)
    {
        if (c < 3 || c > 5) return false;
        return side == XiangqiConst.Red ? (r is >= 7 and <= 9) : (r is >= 0 and <= 2);
    }

    public static bool InOwnHalf(int side, int r) =>
        side == XiangqiConst.Red ? r >= 5 : r <= 4;

    public static string CoordName(int sq) =>
        $"{XiangqiConst.FileLetters[sq % 9]}{9 - (sq / 9)}";

    public static int EffectiveType(ReadOnlySpan<sbyte> board, int sq)
    {
        sbyte pc = board[sq];
        int mag = pc < 0 ? -pc : pc;
        return mag >= 10 ? mag - 10 : SlotType[sq];
    }

    public static (int[] Red, int[] Black) MakeInitialSeen(XiangqiMode mode)
    {
        int[] red = new int[8];
        int[] black = new int[8];
        if (mode == XiangqiMode.Normal)
        {
            for (int t = 1; t <= 7; t++)
            {
                red[t] = XiangqiConst.InitialCounts[t];
                black[t] = XiangqiConst.InitialCounts[t];
            }
        }
        else
        {
            red[XiangqiConst.King] = 1;
            black[XiangqiConst.King] = 1;
        }
        return (red, black);
    }

    public static void Shuffle<T>(Span<T> span, Random rng)
    {
        for (int i = span.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (span[i], span[j]) = (span[j], span[i]);
        }
    }

    public static XiangqiSnapshot CreateNewGame(XiangqiMode mode, Random? rng = null)
    {
        rng ??= Random.Shared;
        sbyte[] b = new sbyte[90];
        sbyte[] t = new sbyte[90];

        if (mode == XiangqiMode.Normal)
        {
            for (int s = 0; s < 90; s++)
            {
                if (SlotType[s] == 0) continue;
                b[s] = (sbyte)(SlotSide[s] * (10 + SlotType[s]));
            }
        }
        else if (mode == XiangqiMode.SemiBlind)
        {
            for (int s = 0; s < 90; s++)
            {
                if (SlotType[s] == 0) continue;
                sbyte sd = SlotSide[s];
                b[s] = (sbyte)(sd * (SlotType[s] == XiangqiConst.King ? 11 : SlotType[s]));
            }

            Span<sbyte> pool = stackalloc sbyte[15];
            Span<int> slots = stackalloc int[15];
            foreach (int side in new[] { XiangqiConst.Red, XiangqiConst.Black })
            {
                int slotIdx = 0;
                for (int i = 0; i < 90; i++)
                {
                    if (SlotType[i] != 0 && SlotType[i] != XiangqiConst.King && SlotSide[i] == side)
                        slots[slotIdx++] = i;
                }

                FillSidePool(pool, side);
                Shuffle(pool, rng);
                for (int k = 0; k < 15; k++)
                    t[slots[k]] = pool[k];
            }
        }
        else
        {
            // FullBlind: generals revealed; all 30 non-general pieces globally shuffled into 30 slots.
            Span<int> allSlots = stackalloc int[30];
            int slotCount = 0;
            for (int s = 0; s < 90; s++)
            {
                if (SlotType[s] == 0) continue;
                sbyte zone = SlotSide[s];
                if (SlotType[s] == XiangqiConst.King)
                {
                    b[s] = (sbyte)(zone * 11);
                }
                else
                {
                    b[s] = (sbyte)(zone * SlotType[s]);
                    allSlots[slotCount++] = s;
                }
            }

            Span<sbyte> allPool = stackalloc sbyte[30];
            FillSidePool(allPool.Slice(0, 15), XiangqiConst.Red);
            FillSidePool(allPool.Slice(15, 15), XiangqiConst.Black);
            Shuffle(allPool, rng);

            for (int m = 0; m < 30; m++)
                t[allSlots[m]] = allPool[m];
        }

        (int[] seenRed, int[] seenBlack) = MakeInitialSeen(mode);
        return new XiangqiSnapshot
        {
            Mode = mode,
            Board = b,
            Truth = t,
            SeenRed = seenRed,
            SeenBlack = seenBlack,
            SideToMove = XiangqiConst.Red
        };
    }

    private static void FillSidePool(Span<sbyte> dst, int side)
    {
        ReadOnlySpan<sbyte> types =
        [
            XiangqiConst.Rook, XiangqiConst.Rook,
            XiangqiConst.Horse, XiangqiConst.Horse,
            XiangqiConst.Cannon, XiangqiConst.Cannon,
            XiangqiConst.Advisor, XiangqiConst.Advisor,
            XiangqiConst.Elephant, XiangqiConst.Elephant,
            XiangqiConst.Pawn, XiangqiConst.Pawn, XiangqiConst.Pawn, XiangqiConst.Pawn, XiangqiConst.Pawn
        ];
        for (int i = 0; i < 15; i++)
            dst[i] = (sbyte)(side * types[i]);
    }

    /// <summary>
    /// Generates pseudo-legal moves into a caller-supplied Span (zero heap allocations).
    /// </summary>
    public static int GeneratePseudoLegalMoves(ReadOnlySpan<sbyte> board, int side, XiangqiMode mode, Span<int> output)
    {
        int count = 0;
        bool restrictedAE = mode == XiangqiMode.Normal;

        for (int s = 0; s < 90; s++)
        {
            sbyte pc = board[s];
            if (pc == 0 || (pc > 0 ? 1 : -1) != side)
                continue;

            int mag = pc > 0 ? pc : -pc;
            int typ = mag >= 10 ? mag - 10 : SlotType[s];
            int r = s / 9;
            int c = s - r * 9;
            int moveBase = s << 7;

            switch (typ)
            {
                case XiangqiConst.Rook:
                    for (int d = 0; d < 4; d++)
                    {
                        (int dr, int dc) = Orth[d];
                        int nr = r + dr;
                        int nc = c + dc;
                        while (nr is >= 0 and < 10 && nc is >= 0 and < 9)
                        {
                            int idx = nr * 9 + nc;
                            sbyte q = board[idx];
                            if (q == 0)
                            {
                                output[count++] = moveBase | idx;
                            }
                            else
                            {
                                if ((q > 0 ? 1 : -1) != side)
                                    output[count++] = moveBase | idx;
                                break;
                            }
                            nr += dr;
                            nc += dc;
                        }
                    }
                    break;

                case XiangqiConst.Cannon:
                    for (int d = 0; d < 4; d++)
                    {
                        (int dr, int dc) = Orth[d];
                        int nr = r + dr;
                        int nc = c + dc;
                        bool screen = false;
                        while (nr is >= 0 and < 10 && nc is >= 0 and < 9)
                        {
                            int idx = nr * 9 + nc;
                            sbyte q = board[idx];
                            if (!screen)
                            {
                                if (q == 0) output[count++] = moveBase | idx;
                                else screen = true;
                            }
                            else if (q != 0)
                            {
                                if ((q > 0 ? 1 : -1) != side)
                                    output[count++] = moveBase | idx;
                                break;
                            }
                            nr += dr;
                            nc += dc;
                        }
                    }
                    break;

                case XiangqiConst.Horse:
                    for (int d = 0; d < 8; d++)
                    {
                        (int dr, int dc) = Knight[d];
                        int nr = r + dr;
                        int nc = c + dc;
                        if (nr is < 0 or > 9 || nc is < 0 or > 8)
                            continue;
                        int lr = dr is 2 or -2 ? r + (dr >> 1) : r;
                        int lc = dr is 2 or -2 ? c : c + (dc >> 1);
                        if (board[lr * 9 + lc] != 0)
                            continue;
                        sbyte q = board[nr * 9 + nc];
                        if (q == 0 || (q > 0 ? 1 : -1) != side)
                            output[count++] = moveBase | (nr * 9 + nc);
                    }
                    break;

                case XiangqiConst.Elephant:
                    for (int d = 0; d < 4; d++)
                    {
                        (int dr, int dc) = Diag[d];
                        int nr = r + dr * 2;
                        int nc = c + dc * 2;
                        if (nr is < 0 or > 9 || nc is < 0 or > 8)
                            continue;
                        if (restrictedAE && !InOwnHalf(side, nr))
                            continue;
                        if (board[(r + dr) * 9 + (c + dc)] != 0)
                            continue;
                        sbyte q = board[nr * 9 + nc];
                        if (q == 0 || (q > 0 ? 1 : -1) != side)
                            output[count++] = moveBase | (nr * 9 + nc);
                    }
                    break;

                case XiangqiConst.Advisor:
                    for (int d = 0; d < 4; d++)
                    {
                        (int dr, int dc) = Diag[d];
                        int nr = r + dr;
                        int nc = c + dc;
                        if (nr is < 0 or > 9 || nc is < 0 or > 8)
                            continue;
                        if (restrictedAE && !InPalace(side, nr, nc))
                            continue;
                        sbyte q = board[nr * 9 + nc];
                        if (q == 0 || (q > 0 ? 1 : -1) != side)
                            output[count++] = moveBase | (nr * 9 + nc);
                    }
                    break;

                case XiangqiConst.King:
                    for (int d = 0; d < 4; d++)
                    {
                        (int dr, int dc) = Orth[d];
                        int nr = r + dr;
                        int nc = c + dc;
                        if (!InPalace(side, nr, nc))
                            continue;
                        sbyte q = board[nr * 9 + nc];
                        if (q == 0 || (q > 0 ? 1 : -1) != side)
                            output[count++] = moveBase | (nr * 9 + nc);
                    }
                    // Flying general
                    int f = side == XiangqiConst.Red ? -1 : 1;
                    for (int nr = r + f; nr is >= 0 and < 10; nr += f)
                    {
                        sbyte q = board[nr * 9 + c];
                        if (q != 0)
                        {
                            if (q == -side * 11)
                                output[count++] = moveBase | (nr * 9 + c);
                            break;
                        }
                    }
                    break;

                case XiangqiConst.Pawn:
                    int fwd = side == XiangqiConst.Red ? -1 : 1;
                    int pnr = r + fwd;
                    if (pnr is >= 0 and < 10)
                    {
                        sbyte q = board[pnr * 9 + c];
                        if (q == 0 || (q > 0 ? 1 : -1) != side)
                            output[count++] = moveBase | (pnr * 9 + c);
                    }
                    if (side == XiangqiConst.Red ? r <= 4 : r >= 5)
                    {
                        if (c > 0)
                        {
                            sbyte q = board[r * 9 + c - 1];
                            if (q == 0 || (q > 0 ? 1 : -1) != side)
                                output[count++] = moveBase | (r * 9 + c - 1);
                        }
                        if (c < 8)
                        {
                            sbyte q = board[r * 9 + c + 1];
                            if (q == 0 || (q > 0 ? 1 : -1) != side)
                                output[count++] = moveBase | (r * 9 + c + 1);
                        }
                    }
                    break;
            }
        }

        return count;
    }

    public static int FindGeneral(ReadOnlySpan<sbyte> board, int side)
    {
        sbyte target = (sbyte)(side * 11);
        for (int s = 0; s < 90; s++)
        {
            if (board[s] == target)
                return s;
        }
        return -1;
    }

    public static bool IsAttacked(ReadOnlySpan<sbyte> board, int sq, int bySide, XiangqiMode mode)
    {
        int r = sq / 9;
        int c = sq - r * 9;
        bool restrictedAE = mode == XiangqiMode.Normal;

        // Orthogonal rays (Rook, King/Flying General, Pawn, Cannon)
        for (int d = 0; d < 4; d++)
        {
            (int dr, int dc) = Orth[d];
            int nr = r + dr;
            int nc = c + dc;
            int first = -1;
            int second = -1;

            while (nr is >= 0 and < 10 && nc is >= 0 and < 9)
            {
                int idx = nr * 9 + nc;
                if (board[idx] != 0)
                {
                    if (first < 0) first = idx;
                    else { second = idx; break; }
                }
                nr += dr;
                nc += dc;
            }

            if (first >= 0)
            {
                sbyte q = board[first];
                if ((q > 0 ? 1 : -1) == bySide)
                {
                    int et = EffectiveType(board, first);
                    int fr = first / 9;
                    int fc = first - fr * 9;
                    int dist = Math.Abs(fr - r) + Math.Abs(fc - c);
                    if (et == XiangqiConst.Rook) return true;
                    if (et == XiangqiConst.King && (dist == 1 || dc == 0)) return true;
                    if (et == XiangqiConst.Pawn && dist == 1)
                    {
                        if (dc == 0)
                        {
                            if (fr + (bySide == XiangqiConst.Red ? -1 : 1) == r) return true;
                        }
                        else if (dr == 0 && (bySide == XiangqiConst.Red ? fr <= 4 : fr >= 5))
                        {
                            return true;
                        }
                    }
                }
            }

            if (second >= 0)
            {
                sbyte q = board[second];
                if ((q > 0 ? 1 : -1) == bySide && EffectiveType(board, second) == XiangqiConst.Cannon)
                    return true;
            }
        }

        // Knight attacks
        for (int d = 0; d < 8; d++)
        {
            (int dr, int dc) = Knight[d];
            int hr = r + dr;
            int hc = c + dc;
            if (hr is < 0 or > 9 || hc is < 0 or > 8) continue;
            int idx = hr * 9 + hc;
            sbyte q = board[idx];
            if (q == 0 || (q > 0 ? 1 : -1) != bySide || EffectiveType(board, idx) != XiangqiConst.Horse)
                continue;
            int lr = dr is 2 or -2 ? hr - (dr >> 1) : hr;
            int lc = dr is 2 or -2 ? hc : hc - (dc >> 1);
            if (board[lr * 9 + lc] == 0) return true;
        }

        // Advisor attacks
        for (int d = 0; d < 4; d++)
        {
            (int dr, int dc) = Diag[d];
            int nr = r + dr;
            int nc = c + dc;
            if (nr is < 0 or > 9 || nc is < 0 or > 8) continue;
            int idx = nr * 9 + nc;
            sbyte q = board[idx];
            if (q != 0 && (q > 0 ? 1 : -1) == bySide && EffectiveType(board, idx) == XiangqiConst.Advisor)
            {
                if (!restrictedAE || InPalace(bySide, r, c)) return true;
            }
        }

        // Elephant attacks
        for (int d = 0; d < 4; d++)
        {
            (int dr, int dc) = Diag[d];
            int nr = r + dr * 2;
            int nc = c + dc * 2;
            if (nr is < 0 or > 9 || nc is < 0 or > 8) continue;
            if (board[(r + dr) * 9 + (c + dc)] != 0) continue;
            int idx = nr * 9 + nc;
            sbyte q = board[idx];
            if (q != 0 && (q > 0 ? 1 : -1) == bySide && EffectiveType(board, idx) == XiangqiConst.Elephant)
            {
                if (!restrictedAE || InOwnHalf(bySide, r)) return true;
            }
        }

        return false;
    }

    public static bool IsInCheck(ReadOnlySpan<sbyte> board, int side, XiangqiMode mode)
    {
        int g = FindGeneral(board, side);
        return g >= 0 && IsAttacked(board, g, -side, mode);
    }

    /// <summary>
    /// Applies a move in-place on board/truth, preserving CapturedTruth for lossless UndoMove.
    /// </summary>
    public static MoveUndo DoMove(Span<sbyte> board, Span<sbyte> truth, int move)
    {
        int from = move >> 7;
        int to = move & 127;
        sbyte pc = board[from];
        sbyte cap = board[to];
        int mag = pc > 0 ? pc : -pc;
        int ctrl = pc > 0 ? 1 : -1;
        bool hidden = mag < 10;
        sbyte tr = hidden ? truth[from] : (sbyte)0;
        sbyte capTr = cap != 0 ? truth[to] : (sbyte)0;
        int trueSide = ctrl;
        int trueType = mag >= 10 ? mag - 10 : SlotType[from];
        sbyte newPc = pc;

        if (hidden)
        {
            if (tr != 0)
            {
                trueSide = tr > 0 ? 1 : -1;
                trueType = tr > 0 ? tr : -tr;
                newPc = (sbyte)(trueSide * (10 + trueType));
            }
            else
            {
                newPc = (sbyte)(ctrl * (10 + SlotType[from]));
            }
            truth[from] = 0;
        }

        board[to] = newPc;
        board[from] = 0;
        truth[to] = 0;

        return new MoveUndo(from, to, pc, cap, hidden, tr, capTr, ctrl, trueSide, trueType, hidden && trueSide != ctrl);
    }

    public static void UndoMove(Span<sbyte> board, Span<sbyte> truth, in MoveUndo undo)
    {
        board[undo.From] = undo.Piece;
        board[undo.To] = undo.Captured;
        if (undo.WasHidden) truth[undo.From] = undo.TruthFrom;
        if (undo.Captured != 0) truth[undo.To] = undo.CapturedTruth;
    }

    /// <summary>
    /// Strictly non-leaking legal move generator: validates legality using only public board information
    /// (never inspects hidden Truth, so blind rules cannot be deduced from legal move lists).
    /// </summary>
    public static List<int> GetLegalMoves(ReadOnlySpan<sbyte> board, int side, XiangqiMode mode)
    {
        Span<sbyte> scratch = stackalloc sbyte[90];
        board.CopyTo(scratch);

        Span<int> pseudo = stackalloc int[128];
        int pseudoCount = GeneratePseudoLegalMoves(scratch, side, mode, pseudo);
        var legal = new List<int>(pseudoCount);

        for (int i = 0; i < pseudoCount; i++)
        {
            int m = pseudo[i];
            int from = m >> 7;
            int to = m & 127;
            sbyte pc = scratch[from];
            sbyte cap = scratch[to];

            if (cap == -side * 11)
            {
                legal.Add(m);
                continue;
            }

            int mag = pc > 0 ? pc : -pc;
            scratch[to] = mag < 10 ? (sbyte)(side * (10 + SlotType[from])) : pc;
            scratch[from] = 0;

            int g = FindGeneral(scratch, side);
            bool ok = g >= 0 && !IsAttacked(scratch, g, -side, mode);

            scratch[from] = pc;
            scratch[to] = cap;

            if (ok)
                legal.Add(m);
        }

        return legal;
    }

    public static XiangqiSnapshot ApplyMoveToNewSnapshot(
        XiangqiSnapshot prev,
        int move,
        IReadOnlyList<XiangqiSnapshot>? priorHistory = null)
    {
        XiangqiSnapshot next = prev.Clone();
        int from = move >> 7;
        int to = move & 127;
        sbyte cap = next.Board[to];
        bool capHidden = cap != 0 && Math.Abs(cap) < 10;
        int slotT = SlotType[from];
        int capSlot = cap != 0 ? SlotType[to] : 0;
        int capSide = cap != 0 ? SideOf(cap) : 0;
        int capType = cap != 0 ? (capHidden ? capSlot : Math.Abs(cap) - 10) : 0;

        MoveDescription desc = DescribeMove(prev.Board, move);
        MoveUndo undo = DoMove(next.Board, next.Truth, move);

        if (undo.WasHidden)
        {
            if (undo.TrueSide == XiangqiConst.Red)
                next.SeenRed[undo.TrueType]++;
            else
                next.SeenBlack[undo.TrueType]++;
        }

        next.SideToMove = -prev.SideToMove;
        PostMoveStatus st = EvaluatePostMoveStatus(next.Board, next.SideToMove, next.Mode);
        bool over = st.IsOver;
        int winner = st.Winner;
        string reason = st.Reason;

        int noProgress = (capSide != 0 || undo.WasHidden) ? 0 : prev.NoProgressPlies + 1;
        if (!over && noProgress >= 120)
        {
            over = true;
            winner = 0;
            reason = prev.Mode == XiangqiMode.Normal ? "60 回合无吃子" : "60 回合无吃子无翻子";
        }

        if (!over && priorHistory is not null)
        {
            string key = PositionKey(next.Board, next.SideToMove, next.Mode);
            int repCount = 1;
            for (int i = 0; i < priorHistory.Count; i++)
            {
                if (PositionKey(priorHistory[i].Board, priorHistory[i].SideToMove, priorHistory[i].Mode) == key)
                    repCount++;
            }
            if (repCount >= 3)
            {
                over = true;
                winner = 0;
                reason = "三次重复局面";
            }
        }

        next.LastMove = new MoveRecord(
            From: from,
            To: to,
            Side: prev.SideToMove,
            WasHidden: undo.WasHidden,
            SlotType: slotT,
            RevealedType: undo.WasHidden ? undo.TrueType : 0,
            RevealedSide: undo.WasHidden ? undo.TrueSide : prev.SideToMove,
            Converted: undo.Converted,
            CapturedSide: capSide,
            CapturedHidden: capHidden,
            CapturedSlot: capSlot,
            CapturedType: capType,
            PieceName: desc.PieceName,
            ChineseNotation: desc.ChineseNotation,
            CoordNotation: desc.CoordNotation,
            CapturedName: desc.CapturedName);

        next.IsOver = over;
        next.Winner = winner;
        next.Reason = reason;
        next.InCheck = st.InCheck;
        next.SelfExposed = st.SelfExposed;
        next.NoProgressPlies = noProgress;
        return next;
    }

    public static PostMoveStatus EvaluatePostMoveStatus(ReadOnlySpan<sbyte> board, int sideToMove, XiangqiMode mode)
    {
        int g = FindGeneral(board, sideToMove);
        if (g < 0) return new PostMoveStatus(true, -sideToMove, "将帅被擒", false, false);

        int gPrev = FindGeneral(board, -sideToMove);
        if (gPrev < 0) return new PostMoveStatus(true, sideToMove, "将帅被擒", false, false);

        bool chk = IsAttacked(board, g, -sideToMove, mode);
        // FullBlind: previous player flipped an enemy piece that now threatens their own general!
        bool selfExposed = mode == XiangqiMode.FullBlind && IsAttacked(board, gPrev, sideToMove, mode);

        List<int> moves = GetLegalMoves(board, sideToMove, mode);
        if (moves.Count == 0)
            return new PostMoveStatus(true, -sideToMove, chk ? "绝杀" : "困毙", chk, selfExposed);

        return new PostMoveStatus(false, 0, string.Empty, chk, selfExposed);
    }

    public static string PositionKey(ReadOnlySpan<sbyte> board, int side, XiangqiMode mode)
    {
        var sb = new StringBuilder(220);
        sb.Append((int)mode).Append('|').Append(side).Append('|');
        for (int i = 0; i < 90; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(board[i]);
        }
        return sb.ToString();
    }

    public static string ToChineseMove(ReadOnlySpan<sbyte> board, int move)
    {
        int from = move >> 7;
        int to = move & 127;
        sbyte pc = board[from];
        if (pc == 0)
            return $"{CoordName(from)}→{CoordName(to)}";

        int side = SideOf(pc);
        int mag = Math.Abs(pc);
        if (mag < 10)
            return $"暗{PieceName(SlotType[from], side)} {CoordName(from)}→{CoordName(to)}";

        int typ = mag - 10;
        int fr = from / 9;
        int fc = from % 9;
        int tr = to / 9;
        int tc = to % 9;
        string name = PieceName(typ, side);
        string[] cols = side == XiangqiConst.Red ? XiangqiConst.RedFileLabels : XiangqiConst.BlackFileLabels;

        var sameCol = new List<int>(4);
        for (int rr = 0; rr < 10; rr++)
        {
            if (board[rr * 9 + fc] == pc)
                sameCol.Add(rr);
        }

        string prefix;
        if (sameCol.Count == 2 && typ is not (XiangqiConst.King or XiangqiConst.Advisor or XiangqiConst.Elephant))
        {
            int other = sameCol[0] == fr ? sameCol[1] : sameCol[0];
            bool isFront = side == XiangqiConst.Red ? fr < other : fr > other;
            prefix = (isFront ? "前" : "后") + name;
        }
        else if (sameCol.Count > 2 && typ == XiangqiConst.Pawn)
        {
            sameCol.Sort((a, c) => side == XiangqiConst.Red ? a.CompareTo(c) : c.CompareTo(a));
            prefix = (sameCol.IndexOf(fr) + 1).ToString(CultureInfo.InvariantCulture) + name;
        }
        else
        {
            prefix = name + cols[fc];
        }

        string action;
        string target;
        if (fr == tr)
        {
            action = "平";
            target = cols[tc];
        }
        else
        {
            bool forward = side == XiangqiConst.Red ? tr < fr : tr > fr;
            action = forward ? "进" : "退";
            if (typ is XiangqiConst.Horse or XiangqiConst.Advisor or XiangqiConst.Elephant)
            {
                target = cols[tc];
            }
            else
            {
                int diff = Math.Abs(tr - fr);
                target = side == XiangqiConst.Red
                    ? XiangqiConst.RedStepLabels[Math.Clamp(diff, 1, 9)]
                    : diff.ToString(CultureInfo.InvariantCulture);
            }
        }

        return prefix + action + target;
    }

    public static MoveDescription DescribeMove(ReadOnlySpan<sbyte> board, int move)
    {
        int from = move >> 7;
        int to = move & 127;
        sbyte pc = board[from];
        sbyte cap = board[to];
        int side = SideOf(pc);
        int mag = Math.Abs(pc);
        bool hidden = mag < 10;
        int type = hidden ? SlotType[from] : mag - 10;

        string pieceName = (hidden ? "暗" : string.Empty) + PieceName(type, side);
        string cn = ToChineseMove(board, move);
        string coord = $"{CoordName(from)}→{CoordName(to)}";

        if (cap == 0)
            return new MoveDescription(from, to, side, hidden, pieceName, cn, coord, false, 0, false, string.Empty);

        int cs = SideOf(cap);
        int cm = Math.Abs(cap);
        bool ch = cm < 10;
        int ct = ch ? SlotType[to] : cm - 10;
        string capName = (ch ? "暗" : string.Empty) + PieceName(ct, cs);
        return new MoveDescription(from, to, side, hidden, pieceName, cn, coord, true, cs, ch, capName);
    }

    public static List<UnknownPieceCount> GetUnknownPool(ReadOnlySpan<int> seenRed, ReadOnlySpan<int> seenBlack, int side)
    {
        ReadOnlySpan<int> seen = side == XiangqiConst.Red ? seenRed : seenBlack;
        var list = new List<UnknownPieceCount>(6);
        for (int ty = 2; ty <= 7; ty++)
        {
            int remaining = XiangqiConst.InitialCounts[ty] - seen[ty];
            if (remaining > 0)
                list.Add(new UnknownPieceCount(ty, remaining));
        }
        return list;
    }

    public static (int Hidden, int Revealed, int Total) CountPieces(ReadOnlySpan<sbyte> board, int side)
    {
        int hidden = 0;
        int revealed = 0;
        for (int s = 0; s < 90; s++)
        {
            sbyte pc = board[s];
            if (pc != 0 && SideOf(pc) == side)
            {
                if (Math.Abs(pc) < 10) hidden++;
                else revealed++;
            }
        }
        return (hidden, revealed, hidden + revealed);
    }
}
