using System.Text.Json.Serialization;

namespace Homealo.Games.Xiangqi;

[JsonConverter(typeof(JsonStringEnumConverter<XiangqiMode>))]
public enum XiangqiMode
{
    Normal,
    SemiBlind,
    FullBlind
}

[JsonConverter(typeof(JsonStringEnumConverter<XiangqiMoveGrade>))]
public enum XiangqiMoveGrade
{
    Good,
    Ok,
    Inaccuracy,
    Blunder
}

[JsonConverter(typeof(JsonStringEnumConverter<XiangqiSeatRole>))]
public enum XiangqiSeatRole
{
    Spectator,
    Red,
    Black
}

public static class XiangqiConst
{
    public const int Red = 1;
    public const int Black = -1;

    public const int Empty = 0;
    public const int King = 1;     // 帅 / 将
    public const int Advisor = 2;  // 仕 / 士
    public const int Elephant = 3; // 相 / 象
    public const int Horse = 4;    // 马
    public const int Rook = 5;     // 车
    public const int Cannon = 6;   // 炮
    public const int Pawn = 7;     // 兵 / 卒

    public const int MateScore = 99_999;

    public static readonly int[] InitialCounts = [0, 1, 2, 2, 2, 2, 2, 5];
    public static readonly int[] PieceValues = [0, 10_000, 185, 195, 430, 920, 465, 120];
    public static readonly string[] RedNames = ["", "帅", "仕", "相", "马", "车", "炮", "兵"];
    public static readonly string[] BlackNames = ["", "将", "士", "象", "马", "车", "炮", "卒"];
    public static readonly string[] RedFileLabels = ["九", "八", "七", "六", "五", "四", "三", "二", "一"];
    public static readonly string[] BlackFileLabels = ["1", "2", "3", "4", "5", "6", "7", "8", "9"];
    public static readonly string[] RedStepLabels = ["", "一", "二", "三", "四", "五", "六", "七", "八", "九"];
    public const string FileLetters = "abcdefghi";
}

public sealed record XiangqiTier(int Level, string Name, int Depth, int TimeMs, int Samples, int Jitter);

public readonly record struct MoveUndo(
    int From,
    int To,
    sbyte Piece,
    sbyte Captured,
    bool WasHidden,
    sbyte TruthFrom,
    sbyte CapturedTruth,
    int ControlSide,
    int TrueSide,
    int TrueType,
    bool Converted);

public sealed record MoveDescription(
    int From,
    int To,
    int Side,
    bool IsHidden,
    string PieceName,
    string ChineseNotation,
    string CoordNotation,
    bool HasCapture,
    int CapturedSide,
    bool CapturedHidden,
    string CapturedName);

public sealed record MoveRecord(
    int From,
    int To,
    int Side,
    bool WasHidden,
    int SlotType,
    int RevealedType,
    int RevealedSide,
    bool Converted,
    int CapturedSide,
    bool CapturedHidden,
    int CapturedSlot,
    int CapturedType,
    string PieceName,
    string ChineseNotation,
    string CoordNotation,
    string CapturedName);

public sealed record PostMoveStatus(
    bool IsOver,
    int Winner,
    string Reason,
    bool InCheck,
    bool SelfExposed);

public sealed record UnknownPieceCount(int PieceType, int Count);

/// <summary>
/// Full authoritative game snapshot (contains Truth; used locally for single-player &amp; strictly server-side in online Host).
/// </summary>
public sealed class XiangqiSnapshot
{
    public XiangqiMode Mode { get; set; } = XiangqiMode.SemiBlind;
    public sbyte[] Board { get; set; } = new sbyte[90];
    public sbyte[] Truth { get; set; } = new sbyte[90];
    public int[] SeenRed { get; set; } = new int[8];
    public int[] SeenBlack { get; set; } = new int[8];
    public int SideToMove { get; set; } = XiangqiConst.Red;
    public MoveRecord? LastMove { get; set; }
    public bool IsOver { get; set; }
    public int Winner { get; set; }
    public string Reason { get; set; } = string.Empty;
    public bool InCheck { get; set; }
    public bool SelfExposed { get; set; }
    public int NoProgressPlies { get; set; }

    public XiangqiSnapshot Clone() => new()
    {
        Mode = Mode,
        Board = [.. Board],
        Truth = [.. Truth],
        SeenRed = [.. SeenRed],
        SeenBlack = [.. SeenBlack],
        SideToMove = SideToMove,
        LastMove = LastMove,
        IsOver = IsOver,
        Winner = Winner,
        Reason = Reason,
        InCheck = InCheck,
        SelfExposed = SelfExposed,
        NoProgressPlies = NoProgressPlies
    };
}

public sealed record XiangqiThinkOptions(
    int Level = 5,
    int? MaxDepth = null,
    int? TimeMs = null,
    int? Samples = null,
    int? Jitter = null,
    bool WithPv = false,
    int PvPlies = 5,
    bool AllCandidates = false,
    int? Seed = null);

public sealed record CandidateMove(int Move, double Score, double WinRate);

public sealed record PvStep(
    int Side,
    int From,
    int To,
    string Label,
    string Coord,
    string CaptureLabel,
    bool IsCheck);

public sealed record XiangqiThinkResult(
    int BestMove,
    double Score,
    double RedWinRate,
    List<CandidateMove> Candidates,
    List<PvStep> PrincipalVariation,
    double AverageDepth,
    long Nodes,
    long ElapsedMs,
    int SamplesCompleted,
    int Level,
    bool NoMoves = false);

public sealed record MoveGradeResult(
    int PlyIndex,
    int Side,
    MoveRecord Move,
    double Delta,
    XiangqiMoveGrade Grade,
    double BestScore,
    double ChosenScore,
    double RedWinRate,
    int BestMove,
    string BestMoveLabel);

public sealed record GameAnalysisSummary(
    int TotalPlies,
    int AccuracyPercent,
    int GoodCount,
    int OkCount,
    int InaccuracyCount,
    int BlunderCount,
    List<double> RedWinRateCurve,
    List<MoveGradeResult> Plies);

// SQLite Save models
public sealed class XiangqiSavePayload
{
    public int Version { get; set; } = 2;
    public XiangqiMode Mode { get; set; } = XiangqiMode.SemiBlind;
    public int HumanSide { get; set; } = XiangqiConst.Red;
    public int AiLevel { get; set; } = 5;
    public List<double> WinRateHistory { get; set; } = [];
    public List<XiangqiSnapshot> History { get; set; } = [];
}

public sealed record XiangqiSaveSummary(
    string Id,
    string Title,
    XiangqiMode Mode,
    int AiLevel,
    int MoveCount,
    bool IsOver,
    int Winner,
    string Reason,
    DateTimeOffset SavedAtUtc);

// Authoritative Online Anti-Cheat DTOs (CRITICAL: NEVER includes Truth[90]!)
public sealed record XiangqiPublicStateDto(
    string RoomId,
    XiangqiMode Mode,
    sbyte[] Board,
    int[] SeenRed,
    int[] SeenBlack,
    int SideToMove,
    MoveRecord? LastMove,
    List<MoveRecord> MoveHistory,
    bool IsOver,
    int Winner,
    string Reason,
    bool InCheck,
    bool SelfExposed,
    string? RedPlayer,
    string? BlackPlayer,
    int SpectatorCount,
    int PendingUndoFromSide,
    XiangqiSeatRole YourRole,
    string? YourToken,
    string? Notice);

public sealed record XiangqiOnlineErrorDto(string Message);

public sealed class XiangqiOnlineInboundMessage
{
    public string Type { get; set; } = string.Empty;
    public int From { get; set; }
    public int To { get; set; }
    public bool Accept { get; set; }
    public XiangqiMode? Mode { get; set; }
    public string? DesiredRole { get; set; }
}

public sealed record XiangqiWsEnvelope<T>(string Type, T Data);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(MoveRecord))]
[JsonSerializable(typeof(List<MoveRecord>))]
[JsonSerializable(typeof(XiangqiSnapshot))]
[JsonSerializable(typeof(List<XiangqiSnapshot>))]
[JsonSerializable(typeof(XiangqiSavePayload))]
[JsonSerializable(typeof(XiangqiSaveSummary))]
[JsonSerializable(typeof(List<XiangqiSaveSummary>))]
[JsonSerializable(typeof(XiangqiPublicStateDto))]
[JsonSerializable(typeof(XiangqiOnlineErrorDto))]
[JsonSerializable(typeof(XiangqiOnlineInboundMessage))]
[JsonSerializable(typeof(XiangqiWsEnvelope<XiangqiPublicStateDto>))]
[JsonSerializable(typeof(XiangqiWsEnvelope<XiangqiOnlineErrorDto>))]
public sealed partial class XiangqiJsonContext : JsonSerializerContext;
