using System.Diagnostics;

namespace Homealo.Games.Xiangqi;

/// <summary>
/// High-speed zero-allocation C# Xiangqi AI engine:
/// - 64-bit Zobrist hashing + local lock-free Transposition Table
/// - Negamax with PVS, LMR, Check Extension, Quiescence, MVV-LVA, Killer &amp; History heuristics
/// - Multi-core Parallel.For PIMC world sampling for SemiBlind &amp; FullBlind modes
/// - Spoiler-free PV generation and Move Grading / Full-Game Review
/// </summary>
public static class XiangqiEngine
{
    private const int TtBits = 16;
    private const int TtSize = 1 << TtBits;
    private const int TtMask = TtSize - 1;
    private const byte TtExact = 1;
    private const byte TtLower = 2;
    private const byte TtUpper = 3;

    // Red-perspective Piece-Square Tables (row 0 = Black back rank, row 9 = Red back rank)
    private static readonly int[] PstPawn =
    [
         9,  9,  9, 11, 13, 11,  9,  9,  9,
        19, 24, 34, 42, 44, 42, 34, 24, 19,
        19, 24, 32, 37, 37, 37, 32, 24, 19,
        19, 23, 27, 29, 30, 29, 27, 23, 19,
        14, 18, 20, 27, 29, 27, 20, 18, 14,
         7,  0, 13,  0, 16,  0, 13,  0,  7,
         7,  0,  7,  0, 15,  0,  7,  0,  7,
         0,  0,  0,  0,  0,  0,  0,  0,  0,
         0,  0,  0,  0,  0,  0,  0,  0,  0,
         0,  0,  0,  0,  0,  0,  0,  0,  0
    ];

    private static readonly int[] PstPawnBonus =
    [
        90, 95, 105, 115, 120, 115, 105, 95, 90,
        90, 100, 110, 125, 130, 125, 110, 100, 90,
        70, 82,  95, 110, 115, 110,  95, 82, 70,
        55, 65,  78,  90,  95,  90,  78, 65, 55,
        40, 48,  56,  65,  70,  65,  56, 48, 40,
         0,  0,   6,   0,  12,   0,   6,  0,  0,
         0,  0,   0,   0,   8,   0,   0,  0,  0,
         0,  0,   0,   0,   0,   0,   0,  0,  0,
         0,  0,   0,   0,   0,   0,   0,  0,  0,
         0,  0,   0,   0,   0,   0,   0,  0,  0
    ];

    private static readonly int[] PstRook =
    [
        14, 14, 12, 18, 16, 18, 12, 14, 14,
        16, 20, 18, 24, 26, 24, 18, 20, 16,
        12, 12, 12, 18, 18, 18, 12, 12, 12,
        12, 18, 16, 22, 22, 22, 16, 18, 12,
        12, 14, 12, 18, 18, 18, 12, 14, 12,
        12, 16, 14, 20, 20, 20, 14, 16, 12,
         6, 10,  8, 14, 14, 14,  8, 10,  6,
         4,  8,  6, 14, 12, 14,  6,  8,  4,
         8,  4,  8, 16,  8, 16,  8,  4,  8,
        -2, 10,  6, 14, 12, 14,  6, 10, -2
    ];

    private static readonly int[] PstHorse =
    [
         4,  8, 16, 12,  4, 12, 16,  8,  4,
         4, 10, 28, 16,  8, 16, 28, 10,  4,
        12, 14, 16, 20, 18, 20, 16, 14, 12,
         8, 24, 18, 24, 20, 24, 18, 24,  8,
         6, 16, 14, 18, 16, 18, 14, 16,  6,
         4, 12, 16, 14, 12, 14, 16, 12,  4,
         2,  6,  8,  6, 10,  6,  8,  6,  2,
         4,  2,  8,  8,  4,  8,  8,  2,  4,
         0,  2,  4,  4, -2,  4,  4,  2,  0,
         0, -4,  0,  0,  0,  0,  0, -4,  0
    ];

    private static readonly int[] PstCannon =
    [
         6,  4,  0, -10, -12, -10,  0,  4,  6,
         2,  2,  0,  -4, -14,  -4,  0,  2,  2,
         2,  2,  0, -10,  -8, -10,  0,  2,  2,
         0,  0, -2,   4,  10,   4, -2,  0,  0,
         0,  0,  0,   2,   8,   2,  0,  0,  0,
        -2,  0,  4,   2,   6,   2,  4,  0, -2,
         0,  0,  0,   2,   4,   2,  0,  0,  0,
         4,  0,  8,   6,  10,   6,  8,  0,  4,
         0,  2,  4,   6,   6,   6,  4,  2,  0,
         0,  0,  2,   6,   6,   6,  2,  0,  0
    ];

    // 64-bit Zobrist keys (piece code -17..+17 => offset +17 => 0..34)
    private static readonly ulong[] ZobristPiece = new ulong[35 * 90];
    private static readonly ulong ZobristSide;

    static XiangqiEngine()
    {
        ulong state = 0x123456789ABCDEF0UL;
        static ulong SplitMix64(ref ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            ulong z = x;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        for (int i = 0; i < ZobristPiece.Length; i++)
            ZobristPiece[i] = SplitMix64(ref state);
        ZobristSide = SplitMix64(ref state);
    }

    public static ulong ComputeZobristHash(ReadOnlySpan<sbyte> board, int side)
    {
        ulong h = 0;
        for (int s = 0; s < 90; s++)
        {
            sbyte pc = board[s];
            if (pc != 0)
                h ^= ZobristPiece[(pc + 17) * 90 + s];
        }
        if (side == XiangqiConst.Black)
            h ^= ZobristSide;
        return h;
    }

    public static double Sigmoid(double x) => 1.0 / (1.0 + Math.Exp(-x));

    public static string FormatAdvantageText(double redCp)
    {
        if (Math.Abs(redCp) > XiangqiConst.MateScore - 200)
            return redCp > 0 ? "红方绝杀" : "黑方绝杀";
        double pawns = redCp / 120.0;
        if (Math.Abs(pawns) < 0.35)
            return "均势";
        return $"{(pawns > 0 ? "红优 +" : "黑优 +")}{Math.Abs(pawns):F1} 兵";
    }

    /// <summary>
    /// Samples one plausible hidden-piece world consistent with public board &amp; revealed piece counts.
    /// </summary>
    public static (sbyte[] Board, sbyte[] Truth) BuildSampledWorld(
        ReadOnlySpan<sbyte> publicBoard,
        ReadOnlySpan<int> seenRed,
        ReadOnlySpan<int> seenBlack,
        XiangqiMode mode,
        Random rng)
    {
        sbyte[] b = publicBoard.ToArray();
        sbyte[] t = new sbyte[90];
        if (mode == XiangqiMode.Normal)
            return (b, t);

        if (mode == XiangqiMode.SemiBlind)
        {
            Span<sbyte> pool = stackalloc sbyte[15];
            Span<int> hiddenSquares = stackalloc int[15];

            foreach (int sd in new[] { XiangqiConst.Red, XiangqiConst.Black })
            {
                ReadOnlySpan<int> sc = sd == XiangqiConst.Red ? seenRed : seenBlack;
                int poolCount = 0;
                for (int ty = 2; ty <= 7; ty++)
                {
                    int n = Math.Max(0, XiangqiConst.InitialCounts[ty] - sc[ty]);
                    for (int i = 0; i < n && poolCount < 15; i++)
                        pool[poolCount++] = (sbyte)(sd * ty);
                }

                int hiddenCount = 0;
                for (int s = 0; s < 90; s++)
                {
                    sbyte pc = b[s];
                    if (pc != 0 && XiangqiRules.SideOf(pc) == sd && Math.Abs(pc) < 10 && hiddenCount < 15)
                        hiddenSquares[hiddenCount++] = s;
                }

                XiangqiRules.Shuffle(pool.Slice(0, poolCount), rng);
                for (int h = 0; h < hiddenCount; h++)
                    t[hiddenSquares[h]] = h < poolCount ? pool[h] : (sbyte)(sd * XiangqiRules.SlotType[hiddenSquares[h]]);
            }
        }
        else
        {
            // FullBlind: merge all unrevealed Red & Black pieces into one global pool
            Span<sbyte> pool = stackalloc sbyte[30];
            int poolCount = 0;
            for (int ty = 2; ty <= 7; ty++)
            {
                int nr = Math.Max(0, XiangqiConst.InitialCounts[ty] - seenRed[ty]);
                for (int i = 0; i < nr && poolCount < 30; i++) pool[poolCount++] = (sbyte)ty;
                int nb = Math.Max(0, XiangqiConst.InitialCounts[ty] - seenBlack[ty]);
                for (int j = 0; j < nb && poolCount < 30; j++) pool[poolCount++] = (sbyte)(-ty);
            }

            Span<int> hiddenSquares = stackalloc int[30];
            int hiddenCount = 0;
            for (int s = 0; s < 90; s++)
            {
                sbyte pc = b[s];
                if (pc != 0 && Math.Abs(pc) < 10 && hiddenCount < 30)
                    hiddenSquares[hiddenCount++] = s;
            }

            XiangqiRules.Shuffle(pool.Slice(0, poolCount), rng);
            for (int k = 0; k < hiddenCount; k++)
                t[hiddenSquares[k]] = k < poolCount ? pool[k] : (sbyte)(XiangqiRules.SideOf(b[hiddenSquares[k]]) * XiangqiRules.SlotType[hiddenSquares[k]]);
        }

        return (b, t);
    }

    public static int Evaluate(ReadOnlySpan<sbyte> board, ReadOnlySpan<sbyte> truth, XiangqiMode mode)
    {
        int sc = 0;
        int rRooks = 0, bRooks = 0, rCannons = 0, bCannons = 0, rHorses = 0, bHorses = 0;

        for (int s = 0; s < 90; s++)
        {
            sbyte pc = board[s];
            if (pc == 0) continue;

            int ctrl = pc > 0 ? 1 : -1;
            int mag = pc > 0 ? pc : -pc;
            int sd = ctrl;
            int typ;

            if (mag >= 10)
            {
                typ = mag - 10;
            }
            else
            {
                sbyte tr = truth[s];
                if (tr != 0)
                {
                    sd = tr > 0 ? 1 : -1;
                    typ = tr > 0 ? tr : -tr;
                }
                else
                {
                    typ = XiangqiRules.SlotType[s];
                }

                if (mode == XiangqiMode.FullBlind)
                {
                    int st = XiangqiRules.SlotType[s];
                    sc += ctrl * (st == XiangqiConst.Rook ? 34 : st == XiangqiConst.Cannon ? 26 : st == XiangqiConst.Horse ? 20 : 8);
                }
            }

            int pstIdx = sd == XiangqiConst.Red ? s : (89 - s);
            int v = XiangqiConst.PieceValues[typ];
            switch (typ)
            {
                case XiangqiConst.Pawn:
                    v += (PstPawn[pstIdx] * 4 / 5) + PstPawnBonus[pstIdx];
                    break;
                case XiangqiConst.Rook:
                    v += PstRook[pstIdx];
                    if (sd == XiangqiConst.Red) rRooks++; else bRooks++;
                    break;
                case XiangqiConst.Horse:
                    v += PstHorse[pstIdx];
                    if (sd == XiangqiConst.Red) rHorses++; else bHorses++;
                    break;
                case XiangqiConst.Cannon:
                    v += PstCannon[pstIdx];
                    if (sd == XiangqiConst.Red) rCannons++; else bCannons++;
                    break;
                case XiangqiConst.Advisor:
                case XiangqiConst.Elephant:
                    if (mode != XiangqiMode.Normal)
                    {
                        int r = s / 9;
                        v += 28 + (sd == XiangqiConst.Red ? (9 - r) : r) * 3;
                    }
                    else
                    {
                        int c = s % 9;
                        v += (4 - Math.Abs(c - 4)) * 3;
                    }
                    break;
                case XiangqiConst.King:
                    int kr = s / 9;
                    int kc = s - kr * 9;
                    if (kc == 4 && (kr == 0 || kr == 9)) v += 8;
                    break;
            }

            sc += sd * v;
        }

        if (rRooks >= 2) sc += 28;
        if (bRooks >= 2) sc -= 28;
        if (rRooks > 0 && rHorses > 0 && rCannons > 0) sc += 14;
        if (bRooks > 0 && bHorses > 0 && bCannons > 0) sc -= 14;
        return sc;
    }

    public static Task<XiangqiThinkResult> ThinkAsync(
        XiangqiSnapshot snapshot,
        XiangqiThinkOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Think(snapshot, options, cancellationToken), cancellationToken);

    /// <summary>
    /// Runs AI evaluation/search using 1 full-speed TT world for Normal mode or Parallel.For PIMC sampling
    /// across multiple CPU cores for SemiBlind / FullBlind modes.
    /// </summary>
    public static XiangqiThinkResult Think(
        XiangqiSnapshot snapshot,
        XiangqiThinkOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new XiangqiThinkOptions();
        XiangqiMode mode = snapshot.Mode;
        int side = snapshot.SideToMove;
        var sw = Stopwatch.StartNew();

        XiangqiTier tier = XiangqiRules.GetTier(options.Level);
        int maxDepth = options.MaxDepth ?? tier.Depth;
        int timeTotal = options.TimeMs ?? tier.TimeMs;
        int samples = mode == XiangqiMode.Normal ? 1 : (options.Samples ?? tier.Samples);
        int jitter = options.Jitter ?? tier.Jitter;

        int baseSeed = options.Seed ?? Random.Shared.Next();
        var masterRng = new Random(baseSeed);

        List<int> legal = XiangqiRules.GetLegalMoves(snapshot.Board, side, mode);
        if (legal.Count == 0)
        {
            return new XiangqiThinkResult(
                BestMove: -1,
                Score: -XiangqiConst.MateScore,
                RedWinRate: side == XiangqiConst.Red ? 0.0 : 1.0,
                Candidates: [],
                PrincipalVariation: [],
                AverageDepth: 0,
                Nodes: 0,
                ElapsedMs: sw.ElapsedMilliseconds,
                SamplesCompleted: 0,
                Level: tier.Level,
                NoMoves: true);
        }

        int[] sampleSeeds = new int[samples];
        for (int i = 0; i < samples; i++)
            sampleSeeds[i] = masterRng.Next();

        var worldResults = new RootSearchResult[samples];
        int perSampleBudget = samples == 1
            ? timeTotal
            : Math.Max(70, (int)Math.Ceiling(timeTotal * Math.Min(Environment.ProcessorCount, samples) / (double)samples));

        if (samples == 1)
        {
            (sbyte[] wb, sbyte[] wt) = BuildSampledWorld(snapshot.Board, snapshot.SeenRed, snapshot.SeenBlack, mode, new Random(sampleSeeds[0]));
            worldResults[0] = SearchRoot(wb, wt, side, mode, perSampleBudget, maxDepth, cancellationToken);
        }
        else
        {
            // Multi-core parallel PIMC world search (each world has isolated board/truth/search context)
            long globalDeadlineTicks = sw.ElapsedTicks + (long)(timeTotal * 1.35 * Stopwatch.Frequency / 1000.0);
            Parallel.For(0, samples, new ParallelOptions { CancellationToken = cancellationToken }, k =>
            {
                if (k > 0 && sw.ElapsedTicks > globalDeadlineTicks)
                    return;
                var localRng = new Random(sampleSeeds[k]);
                (sbyte[] wb, sbyte[] wt) = BuildSampledWorld(snapshot.Board, snapshot.SeenRed, snapshot.SeenBlack, mode, localRng);
                worldResults[k] = SearchRoot(wb, wt, side, mode, perSampleBudget, maxDepth, cancellationToken);
            });
        }

        var moveIndex = new Dictionary<int, int>(legal.Count);
        for (int i = 0; i < legal.Count; i++)
            moveIndex[legal[i]] = i;

        double[] sumScore = new double[legal.Count];
        double[] sumWr = new double[legal.Count];
        int done = 0;
        long totalNodes = 0;
        double depthSum = 0;
        int[] bestPvMoves = [];

        for (int k = 0; k < samples; k++)
        {
            RootSearchResult res = worldResults[k];
            if (res.MoveScores is null || res.MoveScores.Length == 0)
                continue;

            foreach ((int mv, int sc) in res.MoveScores)
            {
                if (moveIndex.TryGetValue(mv, out int idx))
                {
                    int clamped = mode == XiangqiMode.Normal ? sc : Math.Clamp(sc, -2400, 2400);
                    sumScore[idx] += clamped;
                    sumWr[idx] += Sigmoid(sc / 340.0);
                }
            }

            if (bestPvMoves.Length == 0 && res.PvMoves.Length > 0)
                bestPvMoves = res.PvMoves;

            totalNodes += res.Nodes;
            depthSum += res.Depth;
            done++;
        }

        var candidates = new List<CandidateMove>(legal.Count);
        for (int i = 0; i < legal.Count; i++)
        {
            double avg = done > 0 ? sumScore[i] / done : 0;
            double avgWr = done > 0 ? sumWr[i] / done : 0.5;
            if (jitter > 0)
                avg += (masterRng.NextDouble() * 2.0 - 1.0) * jitter;
            candidates.Add(new CandidateMove(legal[i], avg, avgWr));
        }

        if (mode == XiangqiMode.Normal)
        {
            candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        }
        else
        {
            candidates.Sort(static (a, b) =>
            {
                int wc = b.WinRate.CompareTo(a.WinRate);
                return wc != 0 ? wc : b.Score.CompareTo(a.Score);
            });
        }

        CandidateMove best = candidates[0];
        double probSide = mode == XiangqiMode.Normal ? Sigmoid(best.Score / 340.0) : best.WinRate;
        double redWr = side == XiangqiConst.Red ? probSide : 1.0 - probSide;

        List<PvStep> pv = options.WithPv
            ? BuildSpoilerSafePv(snapshot, best.Move, bestPvMoves, options.PvPlies, new Random(masterRng.Next()), cancellationToken)
            : [];

        return new XiangqiThinkResult(
            BestMove: best.Move,
            Score: best.Score,
            RedWinRate: redWr,
            Candidates: options.AllCandidates ? candidates : candidates.Take(5).ToList(),
            PrincipalVariation: pv,
            AverageDepth: done > 0 ? depthSum / done : 0,
            Nodes: totalNodes,
            ElapsedMs: sw.ElapsedMilliseconds,
            SamplesCompleted: done,
            Level: tier.Level);
    }

    public static MoveGradeResult GradeMove(
        XiangqiSnapshot beforeSnapshot,
        int plyIndex,
        MoveRecord moveRecord,
        int level = 6,
        CancellationToken cancellationToken = default)
    {
        XiangqiTier tier = XiangqiRules.GetTier(level);
        int move = XiangqiRules.EncodeMove(moveRecord.From, moveRecord.To);
        XiangqiMode mode = beforeSnapshot.Mode;

        XiangqiThinkResult r = Think(beforeSnapshot, new XiangqiThinkOptions(
            Level: tier.Level,
            TimeMs: mode == XiangqiMode.Normal ? Math.Min(420, tier.TimeMs) : Math.Min(520, tier.TimeMs),
            Samples: mode == XiangqiMode.Normal ? 1 : Math.Clamp(tier.Samples, 4, 8),
            MaxDepth: Math.Min(4, tier.Depth),
            Jitter: 0,
            AllCandidates: true), cancellationToken);

        if (r.Candidates.Count == 0)
            return new MoveGradeResult(plyIndex, beforeSnapshot.SideToMove, moveRecord, 0, XiangqiMoveGrade.Ok, 0, 0, 0.5, move, moveRecord.ChineseNotation);

        int bestMove = r.BestMove;
        double bestSc = r.Candidates[0].Score;
        double chosenSc = bestSc;
        double chosenWr = r.Candidates[0].WinRate;

        foreach (CandidateMove c in r.Candidates)
        {
            if (c.Move == move)
            {
                chosenSc = c.Score;
                chosenWr = c.WinRate;
                break;
            }
        }

        double delta = Math.Max(0, bestSc - chosenSc);
        XiangqiMoveGrade grade = delta <= 25 ? XiangqiMoveGrade.Good
            : delta <= 85 ? XiangqiMoveGrade.Ok
            : delta <= 200 ? XiangqiMoveGrade.Inaccuracy
            : XiangqiMoveGrade.Blunder;

        double probSide = mode == XiangqiMode.Normal ? Sigmoid(chosenSc / 340.0) : chosenWr;
        double redWr = beforeSnapshot.SideToMove == XiangqiConst.Red ? probSide : 1.0 - probSide;
        MoveDescription bestDesc = XiangqiRules.DescribeMove(beforeSnapshot.Board, bestMove);
        string bestLabel = mode == XiangqiMode.Normal ? bestDesc.ChineseNotation : $"{bestDesc.PieceName} {bestDesc.CoordNotation}";

        return new MoveGradeResult(plyIndex, beforeSnapshot.SideToMove, moveRecord, delta, grade, bestSc, chosenSc, redWr, bestMove, bestLabel);
    }

    public static async Task<GameAnalysisSummary> AnalyzeGameAsync(
        IReadOnlyList<XiangqiSnapshot> history,
        int level,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        int totalPlies = Math.Max(0, history.Count - 1);
        var plies = new List<MoveGradeResult>(totalPlies);
        var curve = new List<double>(totalPlies + 1) { 0.5 };
        int good = 0, ok = 0, inacc = 0, blunder = 0;

        for (int i = 1; i <= totalPlies; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            XiangqiSnapshot prev = history[i - 1];
            MoveRecord? mv = history[i].LastMove;
            if (mv is null) continue;

            MoveGradeResult graded = await Task.Run(() => GradeMove(prev, i, mv, level, cancellationToken), cancellationToken);
            plies.Add(graded);
            curve.Add(Math.Clamp(graded.RedWinRate, 0.02, 0.98));

            switch (graded.Grade)
            {
                case XiangqiMoveGrade.Good: good++; break;
                case XiangqiMoveGrade.Ok: ok++; break;
                case XiangqiMoveGrade.Inaccuracy: inacc++; break;
                case XiangqiMoveGrade.Blunder: blunder++; break;
            }
            progress?.Report((i, totalPlies));
        }

        int acc = totalPlies > 0 ? (int)Math.Round((good + ok) * 100.0 / totalPlies) : 100;
        return new GameAnalysisSummary(totalPlies, acc, good, ok, inacc, blunder, curve, plies);
    }

    private static List<PvStep> BuildSpoilerSafePv(
        XiangqiSnapshot snapshot,
        int bestMove,
        int[] normalPvMoves,
        int maxPlies,
        Random rng,
        CancellationToken ct)
    {
        var pv = new List<PvStep>(maxPlies);
        if (snapshot.Mode == XiangqiMode.Normal && normalPvMoves.Length > 0)
        {
            sbyte[] wb = [.. snapshot.Board];
            sbyte[] wt = new sbyte[90];
            int cs = snapshot.SideToMove;
            for (int p = 0; p < normalPvMoves.Length && p < maxPlies; p++)
            {
                int pm = normalPvMoves[p];
                int pf = pm >> 7;
                int pt = pm & 127;
                sbyte pcap = wb[pt];
                MoveDescription desc = XiangqiRules.DescribeMove(wb, pm);
                XiangqiRules.DoMove(wb, wt, pm);
                pv.Add(new PvStep(
                    Side: cs,
                    From: pf,
                    To: pt,
                    Label: desc.ChineseNotation,
                    Coord: desc.CoordNotation,
                    CaptureLabel: pcap != 0 ? XiangqiRules.PieceName(Math.Abs(pcap) - 10, XiangqiRules.SideOf(pcap)) : string.Empty,
                    IsCheck: XiangqiRules.IsInCheck(wb, -cs, snapshot.Mode)));
                cs = -cs;
                if (XiangqiRules.FindGeneral(wb, cs) < 0) break;
            }
            return pv;
        }

        // Blind modes: strictly mask hidden flip outcomes so PV never leaks secret truth!
        (sbyte[] bw, sbyte[] bt) = BuildSampledWorld(snapshot.Board, snapshot.SeenRed, snapshot.SeenBlack, snapshot.Mode, rng);
        Span<byte> pubState = stackalloc byte[90]; // 0 empty, 1 revealed, 2 hidden, 3 flipped-during-PV
        Span<byte> pubType = stackalloc byte[90];
        for (int sq = 0; sq < 90; sq++)
        {
            sbyte pc = snapshot.Board[sq];
            if (pc == 0) continue;
            if (Math.Abs(pc) >= 10)
            {
                pubState[sq] = 1;
                pubType[sq] = (byte)(Math.Abs(pc) - 10);
            }
            else
            {
                pubState[sq] = 2;
            }
        }

        int cs2 = snapshot.SideToMove;
        for (int p2 = 0; p2 < maxPlies && !ct.IsCancellationRequested; p2++)
        {
            int mm = p2 == 0 ? bestMove : SearchRoot(bw, bt, cs2, snapshot.Mode, 60, 2, ct).BestMove;
            if (mm < 0) break;

            int ff = mm >> 7;
            int tt = mm & 127;
            bool isH = pubState[ff] == 2;
            bool isPvRev = pubState[ff] == 3;
            string label = isH
                ? $"暗{XiangqiRules.PieceName(XiangqiRules.SlotType[ff], cs2)}"
                : isPvRev ? "已翻子" : XiangqiRules.PieceName(pubType[ff], cs2);

            string capLabel = string.Empty;
            if (bw[tt] != 0)
            {
                int capSide = XiangqiRules.SideOf(bw[tt]);
                if (pubState[tt] == 2) capLabel = $"暗{XiangqiRules.PieceName(XiangqiRules.SlotType[tt], capSide)}";
                else if (pubState[tt] == 3) capLabel = "已翻子";
                else if (pubType[tt] > 0) capLabel = XiangqiRules.PieceName(pubType[tt], capSide);
            }

            XiangqiRules.DoMove(bw, bt, mm);
            pubState[ff] = 0;
            pubType[ff] = 0;
            if (isH || isPvRev)
            {
                pubState[tt] = 3;
                pubType[tt] = 0;
            }
            else
            {
                pubState[tt] = 1;
                pubType[tt] = (byte)(Math.Abs(bw[tt]) - 10);
            }

            pv.Add(new PvStep(
                Side: cs2,
                From: ff,
                To: tt,
                Label: label,
                Coord: $"{XiangqiRules.CoordName(ff)}→{XiangqiRules.CoordName(tt)}",
                CaptureLabel: capLabel,
                IsCheck: XiangqiRules.IsInCheck(bw, -cs2, snapshot.Mode)));

            cs2 = -cs2;
            if (XiangqiRules.FindGeneral(bw, cs2) < 0) break;
        }

        return pv;
    }

    private struct TtEntry
    {
        public ulong Key;
        public int Score;
        public int Move;
        public sbyte Depth;
        public byte Flag;
    }

    private sealed class SearchContext
    {
        public const int PvMax = 24;

        public readonly XiangqiMode Mode;
        public readonly bool UseTt;
        public readonly long DeadlineTicks;
        public readonly CancellationToken CancellationToken;
        public readonly int QDepth;
        public readonly int MaxExtPly;
        public readonly TtEntry[]? Tt;
        public readonly int[] Killer0 = new int[64];
        public readonly int[] Killer1 = new int[64];
        public readonly int[] History = new int[128 * 90];
        public readonly int[,] PvTable = new int[PvMax, PvMax];
        public readonly int[] PvLen = new int[PvMax];
        public long Nodes;
        public bool Aborted;

        public SearchContext(XiangqiMode mode, bool useTt, int timeMs, int maxDepth, CancellationToken ct)
        {
            Mode = mode;
            UseTt = useTt;
            DeadlineTicks = Stopwatch.GetTimestamp() + (long)(timeMs * (double)Stopwatch.Frequency / 1000.0);
            CancellationToken = ct;
            QDepth = maxDepth >= 5 ? 4 : maxDepth >= 3 ? 3 : 2;
            MaxExtPly = maxDepth + 4;
            Tt = useTt ? new TtEntry[TtSize] : null;
            Array.Fill(Killer0, -1);
            Array.Fill(Killer1, -1);
        }

        public bool CheckAbort()
        {
            if (((++Nodes) & 511) == 0 && (CancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= DeadlineTicks))
                Aborted = true;
            return Aborted;
        }
    }

    private readonly record struct RootSearchResult(
        (int Move, int Score)[] MoveScores,
        int BestMove,
        int BestScore,
        int Depth,
        long Nodes,
        int[] PvMoves);

    private static RootSearchResult SearchRoot(
        sbyte[] b,
        sbyte[] t,
        int side,
        XiangqiMode mode,
        int timeMs,
        int maxDepth,
        CancellationToken ct)
    {
        bool useTt = mode == XiangqiMode.Normal;
        var ctx = new SearchContext(mode, useTt, timeMs, maxDepth, ct);
        List<int> moves = XiangqiRules.GetLegalMoves(b, side, mode);
        if (moves.Count == 0)
            return new RootSearchResult([], -1, -XiangqiConst.MateScore, 0, 0, []);

        moves.Sort((x, y) =>
        {
            int bx = b[x & 127] != 0 ? 100_000 + CaptureValue(b, x) : 0;
            int by = b[y & 127] != 0 ? 100_000 + CaptureValue(b, y) : 0;
            return by.CompareTo(bx);
        });

        ulong h0 = ComputeZobristHash(b, side);
        Dictionary<int, int>? prevScores = null;
        int bestDepth = 0;
        int[] bestPv = [];

        for (int d = 1; d <= maxDepth; d++)
        {
            if (d > 1 && prevScores is not null)
            {
                moves.Sort((x, y) =>
                {
                    int sx = prevScores.TryGetValue(x, out int vx) ? vx : -XiangqiConst.MateScore;
                    int sy = prevScores.TryGetValue(y, out int vy) ? vy : -XiangqiConst.MateScore;
                    return sy.CompareTo(sx);
                });
            }

            ctx.Aborted = false;
            var curScores = new Dictionary<int, int>(moves.Count);
            int bestSc = -XiangqiConst.MateScore;
            int bestM = -1;
            int[] iterPv = [];

            for (int i = 0; i < moves.Count; i++)
            {
                int m = moves[i];
                int from = m >> 7;
                int to = m & 127;
                sbyte oldFrom = b[from];
                sbyte oldTo = b[to];
                MoveUndo u = XiangqiRules.DoMove(b, t, m);

                int sc;
                ctx.PvLen[1] = 1;
                if (u.Captured == -side * 11)
                {
                    sc = XiangqiConst.MateScore - 1;
                }
                else
                {
                    ulong nh = h0 ^ ZobristPiece[(oldFrom + 17) * 90 + from] ^ ZobristPiece[(b[to] + 17) * 90 + to] ^ ZobristSide;
                    if (oldTo != 0) nh ^= ZobristPiece[(oldTo + 17) * 90 + to];
                    sc = -Negamax(b, t, -side, d - 1, -XiangqiConst.MateScore, XiangqiConst.MateScore, 1, nh, ctx);
                }

                XiangqiRules.UndoMove(b, t, in u);
                if (ctx.Aborted) break;

                curScores[m] = sc;
                if (sc > bestSc)
                {
                    bestSc = sc;
                    bestM = m;
                    int rlen = sc < XiangqiConst.MateScore - 1 ? Math.Min(ctx.PvLen[1], 6) : 1;
                    iterPv = new int[Math.Max(1, rlen)];
                    iterPv[0] = m;
                    for (int pi = 1; pi < iterPv.Length; pi++)
                        iterPv[pi] = ctx.PvTable[1, pi];
                }
            }

            if (ctx.Aborted || curScores.Count == 0)
                break;

            prevScores = curScores;
            bestDepth = d;
            if (iterPv.Length > 0) bestPv = iterPv;

            if (useTt && bestM >= 0)
                StoreTt(ctx.Tt!, h0, d, bestSc, TtExact, bestM, 0);

            if (bestSc >= XiangqiConst.MateScore - 50) break;
            if (Stopwatch.GetTimestamp() >= ctx.DeadlineTicks) break;
        }

        if (prevScores is null)
        {
            prevScores = new Dictionary<int, int>(moves.Count);
            foreach (int m in moves)
            {
                MoveUndo u = XiangqiRules.DoMove(b, t, m);
                prevScores[m] = u.Captured == -side * 11 ? XiangqiConst.MateScore - 1 : side * Evaluate(b, t, mode);
                XiangqiRules.UndoMove(b, t, in u);
            }
            bestDepth = 1;
        }

        var resultArr = new List<(int Move, int Score)>(prevScores.Count);
        int finalBestM = -1;
        int finalBestSc = -XiangqiConst.MateScore;
        foreach (int m in moves)
        {
            if (!prevScores.TryGetValue(m, out int sc)) continue;
            resultArr.Add((m, sc));
            if (sc > finalBestSc)
            {
                finalBestSc = sc;
                finalBestM = m;
            }
        }

        return new RootSearchResult([.. resultArr], finalBestM, finalBestSc, bestDepth, ctx.Nodes, bestPv);
    }

    private static int Negamax(
        Span<sbyte> b,
        Span<sbyte> t,
        int side,
        int depth,
        int alpha,
        int beta,
        int ply,
        ulong hash,
        SearchContext ctx)
    {
        if (ctx.CheckAbort()) return 0;
        if (ply < SearchContext.PvMax) ctx.PvLen[ply] = ply;

        int origAlpha = alpha;
        bool useTt = ctx.UseTt && ply > 0;
        int ttBest = -1;

        if (useTt)
        {
            ref readonly TtEntry entry = ref ctx.Tt![hash & TtMask];
            if (entry.Flag != 0 && entry.Key == hash)
            {
                ttBest = entry.Move;
                if (entry.Depth >= depth)
                {
                    int ts = ReadTtScore(entry.Score, ply);
                    if (entry.Flag == TtExact) return ts;
                    if (entry.Flag == TtLower && ts > alpha) alpha = ts;
                    else if (entry.Flag == TtUpper && ts < beta) beta = ts;
                    if (alpha >= beta) return ts;
                }
            }
        }

        bool inChk = XiangqiRules.IsInCheck(b, side, ctx.Mode);
        if (inChk && ply < ctx.MaxExtPly) depth++;
        if (depth <= 0)
            return Quiesce(b, t, side, alpha, beta, ply, ctx.QDepth, ctx);

        Span<int> pseudo = stackalloc int[128];
        int pseudoCount = XiangqiRules.GeneratePseudoLegalMoves(b, side, ctx.Mode, pseudo);
        Span<int> orderScores = stackalloc int[pseudoCount];

        int k0 = ply < 64 ? ctx.Killer0[ply] : -1;
        int k1 = ply < 64 ? ctx.Killer1[ply] : -1;
        for (int i = 0; i < pseudoCount; i++)
        {
            int m = pseudo[i];
            int to = m & 127;
            if (m == ttBest) orderScores[i] = 2_000_000;
            else if (b[to] != 0) orderScores[i] = 1_000_000 + CaptureValue(b, m);
            else if (m == k0) orderScores[i] = 900_000;
            else if (m == k1) orderScores[i] = 800_000;
            else orderScores[i] = m < ctx.History.Length ? ctx.History[m] : 0;
        }

        int best = -XiangqiConst.MateScore;
        int bestMove = -1;
        int legal = 0;

        for (int i = 0; i < pseudoCount; i++)
        {
            // Incremental selection sort picks highest-scored move first (fast on beta cutoffs!)
            int bestIdx = i;
            int topScore = orderScores[i];
            for (int j = i + 1; j < pseudoCount; j++)
            {
                if (orderScores[j] > topScore)
                {
                    topScore = orderScores[j];
                    bestIdx = j;
                }
            }
            if (bestIdx != i)
            {
                (pseudo[i], pseudo[bestIdx]) = (pseudo[bestIdx], pseudo[i]);
                (orderScores[i], orderScores[bestIdx]) = (orderScores[bestIdx], orderScores[i]);
            }

            int mm = pseudo[i];
            int from = mm >> 7;
            int to = mm & 127;
            sbyte oldFrom = b[from];
            sbyte oldTo = b[to];
            MoveUndo u = XiangqiRules.DoMove(b, t, mm);

            if (u.Captured == -side * 11)
            {
                XiangqiRules.UndoMove(b, t, in u);
                return XiangqiConst.MateScore - ply;
            }

            int g = XiangqiRules.FindGeneral(b, side);
            if (g < 0)
            {
                XiangqiRules.UndoMove(b, t, in u);
                continue;
            }

            if (u.Converted && ctx.Mode == XiangqiMode.FullBlind)
            {
                sbyte realNew = b[to];
                b[to] = (sbyte)(side * (10 + u.TrueType));
                bool illegalBeforeFlip = XiangqiRules.IsAttacked(b, g, -side, ctx.Mode);
                b[to] = realNew;
                if (illegalBeforeFlip)
                {
                    XiangqiRules.UndoMove(b, t, in u);
                    continue;
                }
            }
            else if (XiangqiRules.IsAttacked(b, g, -side, ctx.Mode))
            {
                XiangqiRules.UndoMove(b, t, in u);
                continue;
            }

            legal++;
            ulong nh = hash ^ ZobristPiece[(oldFrom + 17) * 90 + from] ^ ZobristPiece[(b[to] + 17) * 90 + to] ^ ZobristSide;
            if (oldTo != 0) nh ^= ZobristPiece[(oldTo + 17) * 90 + to];

            int sc;
            if (legal == 1)
            {
                sc = -Negamax(b, t, -side, depth - 1, -beta, -alpha, ply + 1, nh, ctx);
            }
            else
            {
                int reduce = (ctx.Mode == XiangqiMode.Normal && depth >= 3 && legal >= 6 && oldTo == 0 && !inChk) ? 1 : 0;
                sc = -Negamax(b, t, -side, depth - 1 - reduce, -alpha - 1, -alpha, ply + 1, nh, ctx);
                if (!ctx.Aborted && sc > alpha && (reduce > 0 || sc < beta))
                    sc = -Negamax(b, t, -side, depth - 1, -beta, -alpha, ply + 1, nh, ctx);
            }

            XiangqiRules.UndoMove(b, t, in u);
            if (ctx.Aborted) return 0;

            if (sc > best)
            {
                best = sc;
                bestMove = mm;
            }

            if (sc > alpha)
            {
                alpha = sc;
                if (ply + 1 < SearchContext.PvMax)
                {
                    ctx.PvTable[ply, ply] = mm;
                    int nl = Math.Min(ctx.PvLen[ply + 1], SearchContext.PvMax);
                    for (int pi = ply + 1; pi < nl; pi++)
                        ctx.PvTable[ply, pi] = ctx.PvTable[ply + 1, pi];
                    ctx.PvLen[ply] = nl;
                }

                if (alpha >= beta)
                {
                    if (u.Captured == 0 && ply < 64)
                    {
                        if (ctx.Killer0[ply] != mm)
                        {
                            ctx.Killer1[ply] = ctx.Killer0[ply];
                            ctx.Killer0[ply] = mm;
                        }
                        if (mm < ctx.History.Length)
                            ctx.History[mm] += depth * depth;
                    }
                    if (useTt) StoreTt(ctx.Tt!, hash, depth, beta, TtLower, mm, ply);
                    return beta;
                }
            }
        }

        if (legal == 0)
            return -XiangqiConst.MateScore + ply;

        if (useTt)
            StoreTt(ctx.Tt!, hash, depth, best, best <= origAlpha ? TtUpper : TtExact, bestMove, ply);

        return best;
    }

    private static int Quiesce(
        Span<sbyte> b,
        Span<sbyte> t,
        int side,
        int alpha,
        int beta,
        int ply,
        int qDepth,
        SearchContext ctx)
    {
        if (ctx.CheckAbort()) return alpha;

        int stand = side * Evaluate(b, t, ctx.Mode);
        if (stand >= beta) return beta;
        if (stand > alpha) alpha = stand;
        if (qDepth <= 0) return alpha;

        Span<int> pseudo = stackalloc int[128];
        int pseudoCount = XiangqiRules.GeneratePseudoLegalMoves(b, side, ctx.Mode, pseudo);
        Span<int> caps = stackalloc int[64];
        Span<int> capScores = stackalloc int[64];
        int capCount = 0;

        for (int i = 0; i < pseudoCount; i++)
        {
            int m = pseudo[i];
            int to = m & 127;
            if (b[to] == 0) continue;
            if (b[to] == -side * 11) return XiangqiConst.MateScore - ply;
            if (capCount < caps.Length)
            {
                caps[capCount] = m;
                capScores[capCount] = CaptureValue(b, m);
                capCount++;
            }
        }

        for (int i = 0; i < capCount; i++)
        {
            int bestIdx = i;
            int top = capScores[i];
            for (int j = i + 1; j < capCount; j++)
            {
                if (capScores[j] > top)
                {
                    top = capScores[j];
                    bestIdx = j;
                }
            }
            if (bestIdx != i)
            {
                (caps[i], caps[bestIdx]) = (caps[bestIdx], caps[i]);
                (capScores[i], capScores[bestIdx]) = (capScores[bestIdx], capScores[i]);
            }

            MoveUndo u = XiangqiRules.DoMove(b, t, caps[i]);
            if (u.Captured == -side * 11)
            {
                XiangqiRules.UndoMove(b, t, in u);
                return XiangqiConst.MateScore - ply;
            }

            if (!(u.WasHidden && ctx.Mode == XiangqiMode.FullBlind && u.Converted))
            {
                int g = XiangqiRules.FindGeneral(b, side);
                if (g < 0 || XiangqiRules.IsAttacked(b, g, -side, ctx.Mode))
                {
                    XiangqiRules.UndoMove(b, t, in u);
                    continue;
                }
            }

            int sc = -Quiesce(b, t, -side, -beta, -alpha, ply + 1, qDepth - 1, ctx);
            XiangqiRules.UndoMove(b, t, in u);
            if (ctx.Aborted) return alpha;
            if (sc >= beta) return beta;
            if (sc > alpha) alpha = sc;
        }

        return alpha;
    }

    private static int CaptureValue(ReadOnlySpan<sbyte> board, int move)
    {
        int from = move >> 7;
        int to = move & 127;
        int ct = XiangqiRules.EffectiveType(board, to);
        int at = XiangqiRules.EffectiveType(board, from);
        return XiangqiConst.PieceValues[ct] * 16 - XiangqiConst.PieceValues[at];
    }

    private static void StoreTt(TtEntry[] tt, ulong hash, int depth, int score, byte flag, int move, int ply)
    {
        ref TtEntry slot = ref tt[hash & TtMask];
        if (slot.Flag != 0 && slot.Key == hash && slot.Depth > depth)
            return;

        if (score > XiangqiConst.MateScore - 100) score += ply;
        else if (score < -XiangqiConst.MateScore + 100) score -= ply;

        slot = new TtEntry { Key = hash, Score = score, Move = move, Depth = (sbyte)depth, Flag = flag };
    }

    private static int ReadTtScore(int raw, int ply)
    {
        if (raw > XiangqiConst.MateScore - 100) return raw - ply;
        if (raw < -XiangqiConst.MateScore + 100) return raw + ply;
        return raw;
    }
}
