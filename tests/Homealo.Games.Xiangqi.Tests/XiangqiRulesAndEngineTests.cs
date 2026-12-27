using Homealo.Core;
using Homealo.Games.Xiangqi;
using Microsoft.Data.Sqlite;

namespace Homealo.Games.Xiangqi.Tests;

public sealed class XiangqiRulesAndEngineTests
{
    [Test]
    public async Task NormalOpeningHas44LegalMovesAndStandardChineseNotation()
    {
        XiangqiSnapshot game = XiangqiRules.CreateNewGame(XiangqiMode.Normal, new Random(42));
        List<int> legal = XiangqiRules.GetLegalMoves(game.Board, XiangqiConst.Red, XiangqiMode.Normal);

        // Standard Chinese Chess initial position has exactly 44 legal moves for Red
        await Assert.That(legal.Count).IsEqualTo(44);

        // Red right cannon (row 7, col 7 -> sq 70) to center file (row 7, col 4 -> sq 67): 炮二平五
        int cannonMove = XiangqiRules.EncodeMove(7 * 9 + 7, 7 * 9 + 4);
        await Assert.That(legal).Contains(cannonMove);
        await Assert.That(XiangqiRules.ToChineseMove(game.Board, cannonMove)).IsEqualTo("炮二平五");

        // Red right horse (row 9, col 7 -> sq 88) to (row 7, col 6 -> sq 69): 马二进三
        int horseMove = XiangqiRules.EncodeMove(9 * 9 + 7, 7 * 9 + 6);
        await Assert.That(legal).Contains(horseMove);
        await Assert.That(XiangqiRules.ToChineseMove(game.Board, horseMove)).IsEqualTo("马二进三");
    }

    [Test]
    public async Task BlindModesUnlockAdvisorAndElephantAndNeverLeakTruthInLegalMoves()
    {
        XiangqiSnapshot semi1 = XiangqiRules.CreateNewGame(XiangqiMode.SemiBlind, new Random(1));
        XiangqiSnapshot semi2 = XiangqiRules.CreateNewGame(XiangqiMode.SemiBlind, new Random(999));

        // Different secret Truth shuffles MUST produce the exact same legal move set (zero leakage!)
        List<int> legal1 = XiangqiRules.GetLegalMoves(semi1.Board, XiangqiConst.Red, XiangqiMode.SemiBlind);
        List<int> legal2 = XiangqiRules.GetLegalMoves(semi2.Board, XiangqiConst.Red, XiangqiMode.SemiBlind);
        await Assert.That(legal1).IsEquivalentTo(legal2);

        // In SemiBlind/FullBlind, an Advisor may leave the palace and an Elephant may cross the river
        sbyte[] custom = new sbyte[90];
        custom[0 * 9 + 3] = -11; // Black King (offset from col 4 so no flying general)
        custom[9 * 9 + 4] = +11; // Red King
        custom[7 * 9 + 3] = +12; // Revealed Red Advisor at top-left palace corner
        custom[5 * 9 + 2] = +13; // Revealed Red Elephant on river bank

        List<int> normalMoves = XiangqiRules.GetLegalMoves(custom, XiangqiConst.Red, XiangqiMode.Normal);
        List<int> semiMoves = XiangqiRules.GetLegalMoves(custom, XiangqiConst.Red, XiangqiMode.SemiBlind);

        int leavePalace = XiangqiRules.EncodeMove(7 * 9 + 3, 6 * 9 + 2);
        int crossRiver = XiangqiRules.EncodeMove(5 * 9 + 2, 3 * 9 + 4);
        await Assert.That(normalMoves).DoesNotContain(leavePalace);
        await Assert.That(semiMoves).Contains(leavePalace);
        await Assert.That(normalMoves).DoesNotContain(crossRiver);
        await Assert.That(semiMoves).Contains(crossRiver);
    }

    [Test]
    public async Task FullBlindFlipToEnemyConvertsControlAndTriggersSelfExposedKingAlert()
    {
        // Construct an exact FullBlind board:
        // Black King at (0, 3) so no flying general on col 4
        // Red King at (9, 4)
        // Red-controlled hidden Pawn at (6, 4) (valid Red pawn slot) whose secret Truth is a BLACK Rook (-5)!
        // Moving it forward to (5, 4) flips it into a Black Rook (-15) on col 4 directly attacking Red King at (9, 4)!
        var snap = new XiangqiSnapshot
        {
            Mode = XiangqiMode.FullBlind,
            SideToMove = XiangqiConst.Red
        };
        snap.SeenRed[XiangqiConst.King] = 1;
        snap.SeenBlack[XiangqiConst.King] = 1;

        int fromSq = 6 * 9 + 4; // row 6, col 4 (initial Red Pawn slot)
        int toSq = 5 * 9 + 4;   // row 5, col 4
        snap.Board[0 * 9 + 3] = -11;
        snap.Board[9 * 9 + 4] = +11;
        snap.Board[fromSq] = +XiangqiConst.Pawn; // Hidden Red-zone piece (abs < 10)
        snap.Truth[fromSq] = -XiangqiConst.Rook; // Secret truth: Black Rook!

        int move = XiangqiRules.EncodeMove(fromSq, toSq);
        List<int> legal = XiangqiRules.GetLegalMoves(snap.Board, XiangqiConst.Red, XiangqiMode.FullBlind);
        await Assert.That(legal).Contains(move);

        XiangqiSnapshot after = XiangqiRules.ApplyMoveToNewSnapshot(snap, move);

        // Piece flipped into revealed Black Rook (-15) and control converted!
        await Assert.That(after.Board[toSq]).IsEqualTo((sbyte)-15);
        await Assert.That(after.LastMove).IsNotNull();
        await Assert.That(after.LastMove!.WasHidden).IsTrue();
        await Assert.That(after.LastMove.Converted).IsTrue();
        await Assert.That(after.LastMove.RevealedSide).IsEqualTo(XiangqiConst.Black);
        await Assert.That(after.LastMove.RevealedType).IsEqualTo(XiangqiConst.Rook);
        await Assert.That(after.SeenBlack[XiangqiConst.Rook]).IsEqualTo(1);
        // Self-exposed alarm triggers because Red's own king is now attacked by the newly revealed Black Rook!
        await Assert.That(after.SelfExposed).IsTrue();
    }

    [Test]
    public async Task UndoMoveFaithfullyRestoresCapturedHiddenPieceTruth()
    {
        sbyte[] board = new sbyte[90];
        sbyte[] truth = new sbyte[90];

        int fromSq = 6 * 9 + 0; // Red Pawn slot
        int toSq = 3 * 9 + 0;   // Black Pawn slot
        board[9 * 9 + 4] = +11;
        board[0 * 9 + 4] = -11;
        board[fromSq] = +15;           // Revealed Red Rook
        board[toSq] = -XiangqiConst.Pawn; // Hidden Black piece
        truth[toSq] = -XiangqiConst.Rook; // Secretly a Black Rook!

        int captureMove = XiangqiRules.EncodeMove(fromSq, toSq);
        MoveUndo undo = XiangqiRules.DoMove(board, truth, captureMove);

        await Assert.That(board[toSq]).IsEqualTo((sbyte)+15);
        await Assert.That(truth[toSq]).IsEqualTo((sbyte)0);

        XiangqiRules.UndoMove(board, truth, in undo);

        await Assert.That(board[fromSq]).IsEqualTo((sbyte)+15);
        await Assert.That(board[toSq]).IsEqualTo((sbyte)-XiangqiConst.Pawn);
        await Assert.That(truth[toSq]).IsEqualTo((sbyte)-XiangqiConst.Rook);
    }

    [Test]
    public async Task ParallelPimcEngineFindsWinningMoveGeneratesSpoilerSafePvAndGradesBlunders()
    {
        // 1. Normal mode: Red Rook can immediately capture an undefended Black Rook (or deliver checkmate)
        var tactical = new XiangqiSnapshot
        {
            Mode = XiangqiMode.Normal,
            SideToMove = XiangqiConst.Red
        };
        tactical.Board[0 * 9 + 4] = -11; // Black King
        tactical.Board[9 * 9 + 4] = +11; // Red King (blocked by pawn so no flying general)
        tactical.Board[5 * 9 + 4] = +17; // Red Pawn blocking center file
        tactical.Board[2 * 9 + 0] = +15; // Red Rook
        tactical.Board[2 * 9 + 7] = -15; // Undefended Black Rook

        int winRook = XiangqiRules.EncodeMove(2 * 9 + 0, 2 * 9 + 7);
        XiangqiThinkResult normalRes = await XiangqiEngine.ThinkAsync(
            tactical,
            new XiangqiThinkOptions(Level: 4, TimeMs: 300, WithPv: true, Seed: 123));

        await Assert.That(normalRes.BestMove).IsEqualTo(winRook);
        await Assert.That(normalRes.RedWinRate).IsGreaterThan(0.8);
        await Assert.That(normalRes.PrincipalVariation.Count).IsGreaterThanOrEqualTo(1);

        // Grade best move vs blunder move (moving Rook away without capturing)
        MoveDescription bestDesc = XiangqiRules.DescribeMove(tactical.Board, winRook);
        var bestRec = new MoveRecord(2 * 9 + 0, 2 * 9 + 7, XiangqiConst.Red, false, 0, 0, XiangqiConst.Red, false, -1, false, 0, 5, bestDesc.PieceName, bestDesc.ChineseNotation, bestDesc.CoordNotation, "车");
        MoveGradeResult goodGrade = XiangqiEngine.GradeMove(tactical, 1, bestRec, level: 4);
        await Assert.That(goodGrade.Grade).IsEqualTo(XiangqiMoveGrade.Good);

        int blunderMove = XiangqiRules.EncodeMove(2 * 9 + 0, 3 * 9 + 0);
        MoveDescription blunderDesc = XiangqiRules.DescribeMove(tactical.Board, blunderMove);
        var blunderRec = new MoveRecord(2 * 9 + 0, 3 * 9 + 0, XiangqiConst.Red, false, 0, 0, XiangqiConst.Red, false, 0, false, 0, 0, blunderDesc.PieceName, blunderDesc.ChineseNotation, blunderDesc.CoordNotation, string.Empty);
        MoveGradeResult badGrade = XiangqiEngine.GradeMove(tactical, 1, blunderRec, level: 4);
        await Assert.That(badGrade.Grade).IsEqualTo(XiangqiMoveGrade.Blunder);

        // 2. FullBlind parallel PIMC: multiple worlds complete and PV never leaks secret Truth
        XiangqiSnapshot fullGame = XiangqiRules.CreateNewGame(XiangqiMode.FullBlind, new Random(77));
        XiangqiThinkResult pimcRes = await XiangqiEngine.ThinkAsync(
            fullGame,
            new XiangqiThinkOptions(Level: 4, Samples: 6, TimeMs: 400, WithPv: true, PvPlies: 4, Seed: 77));

        await Assert.That(pimcRes.NoMoves).IsFalse();
        await Assert.That(pimcRes.SamplesCompleted).IsGreaterThanOrEqualTo(4);
        await Assert.That(pimcRes.PrincipalVariation.Count).IsGreaterThanOrEqualTo(2);
        // Every opening move in FullBlind is a hidden piece -> PV step 0 label must start with "暗" (never revealing secret truth!)
        await Assert.That(pimcRes.PrincipalVariation[0].Label).StartsWith("暗");
    }

    [Test]
    public async Task SqliteSaveRepositoryPersistsAndRestoresFullGameHistoryAcrossModes()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-xq-save-").FullName;
        try
        {
            var db = new HomealoDatabase(Path.Combine(tmpDir, "homealo.db"));
            db.EnsureBaseSchema();
            var repo = new XiangqiSaveRepository(db);

            XiangqiSnapshot s0 = XiangqiRules.CreateNewGame(XiangqiMode.FullBlind, new Random(55));
            List<int> legal = XiangqiRules.GetLegalMoves(s0.Board, XiangqiConst.Red, XiangqiMode.FullBlind);
            XiangqiSnapshot s1 = XiangqiRules.ApplyMoveToNewSnapshot(s0, legal[0], [s0]);

            var payload = new XiangqiSavePayload
            {
                Mode = XiangqiMode.FullBlind,
                HumanSide = XiangqiConst.Red,
                AiLevel = 7,
                WinRateHistory = [0.5, 0.54],
                History = [s0, s1]
            };

            XiangqiSaveSummary summary = repo.SaveGame(payload, "测试全随机对局");
            await Assert.That(summary.MoveCount).IsEqualTo(1);
            await Assert.That(summary.Mode).IsEqualTo(XiangqiMode.FullBlind);

            List<XiangqiSaveSummary> list = repo.ListSaves();
            await Assert.That(list.Count).IsEqualTo(1);
            await Assert.That(list[0].Title).IsEqualTo("测试全随机对局");

            XiangqiSavePayload? loaded = repo.LoadSave(summary.Id);
            await Assert.That(loaded).IsNotNull();
            await Assert.That(loaded!.History.Count).IsEqualTo(2);
            await Assert.That(loaded.History[1].Board).IsEquivalentTo(s1.Board);
            await Assert.That(loaded.History[1].Truth).IsEquivalentTo(s1.Truth);

            await Assert.That(repo.DeleteSave(summary.Id)).IsTrue();
            await Assert.That(repo.ListSaves().Count).IsEqualTo(0);

            db.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
