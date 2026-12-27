using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Homealo.Core;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.UI.Controls.Games;

namespace Homealo.UI.ViewModels;

public sealed record GameModuleTileViewModel(MiniGameDescriptor Descriptor, bool IsSelected)
{
    public string Id => Descriptor.Id;
    public string Icon => Descriptor.Icon;
    public string Name => Descriptor.Name;
    public string Subtitle => Descriptor.Subtitle;
    public string BorderBrush => IsSelected ? "#0EA5E9" : "#1E293B";
    public string Background => IsSelected ? "#0C4A6E" : "#111827";
}

public sealed partial class XiangqiCandidateRowViewModel(
    int rank,
    int move,
    int from,
    int to,
    string label,
    string captureText,
    int winPercent,
    Action<int, int> onPreview,
    Action<int> onApply) : ObservableObject
{
    public int Rank { get; } = rank;
    public int Move { get; } = move;
    public int From { get; } = from;
    public int To { get; } = to;
    public string Label { get; } = label;
    public string CaptureText { get; } = captureText;
    public bool HasCapture => !string.IsNullOrWhiteSpace(CaptureText);
    public int WinPercent { get; } = winPercent;
    public string WinPercentText => $"{WinPercent}%";
    public string RowBorder => Rank == 1 ? "#D97706" : "#1E293B";

    [RelayCommand]
    private void Preview() => onPreview(From, To);

    [RelayCommand]
    private void Apply() => onApply(Move);
}

public sealed record XiangqiPvRowViewModel(
    string SideText,
    string SideBackground,
    string Label,
    string Coord,
    string CaptureText,
    bool IsCheck)
{
    public bool HasCapture => !string.IsNullOrWhiteSpace(CaptureText);
}

public sealed record XiangqiPoolChipViewModel(string Text, string Background, string Foreground);

public sealed partial class XiangqiMoveHistoryRowViewModel(
    int plyIndex,
    int side,
    string label,
    string captureText,
    string badgeText,
    string badgeBg,
    bool isCurrent,
    Action<int> onJump) : ObservableObject
{
    public int PlyIndex { get; } = plyIndex;
    public string SideText { get; } = side == XiangqiConst.Red ? "红" : "黑";
    public string SideBg { get; } = side == XiangqiConst.Red ? "#991B1B" : "#1E293B";
    public string Label { get; } = label;
    public string CaptureText { get; } = captureText;
    public bool HasCapture => !string.IsNullOrWhiteSpace(CaptureText);
    public string BadgeText { get; } = badgeText;
    public string BadgeBg { get; } = badgeBg;
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public string RowBg { get; } = isCurrent ? "#1E3A5F" : "#0B1224";

    [RelayCommand]
    private void Jump() => onJump(PlyIndex);
}

public sealed partial class XiangqiReviewPlyViewModel(
    MoveGradeResult result,
    XiangqiMode mode,
    Action<int> onJump) : ObservableObject
{
    public int PlyIndex => result.PlyIndex;
    public string SideText => result.Side == XiangqiConst.Red ? "红" : "黑";
    public string SideBg => result.Side == XiangqiConst.Red ? "#991B1B" : "#1E293B";
    public string MoveLabel => mode == XiangqiMode.Normal
        ? result.Move.ChineseNotation
        : $"{result.Move.PieceName} {result.Move.CoordNotation}";
    public string SuggestionText => result.Grade is XiangqiMoveGrade.Inaccuracy or XiangqiMoveGrade.Blunder
        ? $"建议：{result.BestMoveLabel}"
        : string.Empty;
    public bool HasSuggestion => !string.IsNullOrWhiteSpace(SuggestionText);
    public string DeltaText => result.Delta > 5 ? $"-{Math.Round(result.Delta):0}" : "0";

    public string GradeLabel => result.Grade switch
    {
        XiangqiMoveGrade.Good => "好棋",
        XiangqiMoveGrade.Ok => "稳健",
        XiangqiMoveGrade.Inaccuracy => "失误",
        _ => "漏着"
    };

    public string GradeBg => result.Grade switch
    {
        XiangqiMoveGrade.Good => "#15803D",
        XiangqiMoveGrade.Ok => "#0369A1",
        XiangqiMoveGrade.Inaccuracy => "#B45309",
        _ => "#B91C1C"
    };

    [RelayCommand]
    private void Jump() => onJump(PlyIndex);
}

public sealed partial class XiangqiSaveRowViewModel(
    XiangqiSaveSummary summary,
    Action<string, bool> onLoad,
    Action<string> onDelete) : ObservableObject
{
    public string Id => summary.Id;
    public string Title => summary.Title;
    public string MetaText { get; } = BuildMeta(summary);

    private static string BuildMeta(XiangqiSaveSummary s)
    {
        string ts = s.SavedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string status = s.IsOver
            ? $"{(s.Winner == XiangqiConst.Red ? "红胜" : s.Winner == XiangqiConst.Black ? "黑胜" : "和棋")}{(string.IsNullOrEmpty(s.Reason) ? "" : " · " + s.Reason)}"
            : "进行中";
        return $"{ts} · {s.MoveCount} 手 · {status}";
    }

    [RelayCommand]
    private void ContinueGame() => onLoad(Id, false);

    [RelayCommand]
    private void ReviewGame() => onLoad(Id, true);

    [RelayCommand]
    private void Delete() => onDelete(Id);
}

public sealed partial class GamesPageViewModel : ObservableObject, IDisposable
{
    private readonly HomealoAppServices _services;
    private readonly XiangqiSaveRepository _saves;
    private readonly XiangqiOnlineClient _onlineClient = new();

    private readonly List<XiangqiSnapshot> _history = [];
    private readonly List<double> _wrHistory = [];
    private XiangqiPublicStateDto? _onlineState;
    private List<int> _legalForSelected = [];

    private CancellationTokenSource? _aiCts;
    private CancellationTokenSource? _assistCts;
    private CancellationTokenSource? _analysisCts;

    private int _selectedSquare = -1;
    private int _hintFrom = -1;
    private int _hintTo = -1;
    private int? _reviewIndex;
    private bool _isPageActive;
    private bool _hasActivatedOnce;
    private bool _disposed;

    public static string[] ModeOptions { get; } = ["普通象棋", "半盲揭棋", "全随机盲棋"];
    public static string[] PlayKindOptions { get; } = ["单机人机 (并行 PIMC)", "WG 权威联机 (防作弊)"];
    public static string[] SideOptions { get; } = ["执红先手", "执黑后手"];
    public static string[] OnlineRoleOptions { get; } = ["自动选边", "执红", "执黑", "观战"];

    public ObservableCollection<GameModuleTileViewModel> RegisteredGames { get; } = [];
    public ObservableCollection<XiangqiCandidateRowViewModel> CandidateMoves { get; } = [];
    public ObservableCollection<XiangqiPvRowViewModel> PvSteps { get; } = [];
    public ObservableCollection<XiangqiPoolChipViewModel> RedPoolChips { get; } = [];
    public ObservableCollection<XiangqiPoolChipViewModel> BlackPoolChips { get; } = [];
    public ObservableCollection<XiangqiMoveHistoryRowViewModel> MoveHistoryRows { get; } = [];
    public ObservableCollection<XiangqiReviewPlyViewModel> ReviewPlyRows { get; } = [];
    public ObservableCollection<XiangqiSaveRowViewModel> SavedGames { get; } = [];

    // Board Skia snapshot
    [ObservableProperty] private XiangqiBoardRenderSnapshot? _boardSnapshot;

    // Mode & Play Kind
    [ObservableProperty] private string _selectedPlayKind = "单机人机 (并行 PIMC)";
    [ObservableProperty] private bool _isOnlineMode;
    [ObservableProperty] private bool _isSinglePlayerMode = true;
    [ObservableProperty] private string _selectedRuleMode = "半盲揭棋";
    [ObservableProperty] private string _selectedHumanSide = "执红先手";
    [ObservableProperty] private bool _isBoardFlipped;

    // AI Levels (Opponent 1..10, Assistant = Opponent + 1 -> 2..11)
    [ObservableProperty] private int _opponentAiLevel = 5;
    [ObservableProperty] private string _opponentLevelLabel = "Lv.5 好手";
    [ObservableProperty] private string _assistLevelLabel = "高一档辅助 Lv.6 强手";
    [ObservableProperty] private bool _autoAssistEnabled = true;

    // Status & player bars
    [ObservableProperty] private string _statusMessage = "弈界象棋就绪（点击己方棋子开始对弈）";
    [ObservableProperty] private string _turnBadgeText = "轮到你落子";
    [ObservableProperty] private string _turnBadgeBg = "#0369A1";
    [ObservableProperty] private bool _isAiThinking;
    [ObservableProperty] private bool _isAssistThinking;
    [ObservableProperty] private bool _hasSelfExposedAlert;
    [ObservableProperty] private string _selfExposedAlertText = string.Empty;

    [ObservableProperty] private string _topPlayerName = "黑方 · 电脑";
    [ObservableProperty] private string _topPlayerSub = "存子 16";
    [ObservableProperty] private string _topPlayerBadge = "Lv.5 好手";
    [ObservableProperty] private string _topAvatarText = "将";
    [ObservableProperty] private string _topAvatarBg = "#1E293B";

    [ObservableProperty] private string _bottomPlayerName = "红方 · 你";
    [ObservableProperty] private string _bottomPlayerSub = "存子 16";
    [ObservableProperty] private string _bottomPlayerBadge = "辅助 Lv.6 强手";
    [ObservableProperty] private string _bottomAvatarText = "帅";
    [ObservableProperty] private string _bottomAvatarBg = "#991B1B";

    // Right panel tabs (0=Assist, 1=History, 2=Review, 3=Saves)
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isAssistTabActive = true;
    [ObservableProperty] private bool _isHistoryTabActive;
    [ObservableProperty] private bool _isReviewTabActive;
    [ObservableProperty] private bool _isSavesTabActive;

    // AI Assist metrics
    [ObservableProperty] private string _redWinRateText = "50%";
    [ObservableProperty] private string _blackWinRateText = "50%";
    [ObservableProperty] private double _redWinRatePercent = 50.0;
    [ObservableProperty] private string _advantageTagText = "均势";
    [ObservableProperty] private string _assistDetailNote = "高一档辅助待命";
    [ObservableProperty] private string _poolSectionTitle = "未明子力池";
    [ObservableProperty] private string _poolSectionSub = "被吃暗子不亮明，仍计入池中";
    [ObservableProperty] private double[] _liveWinRatePoints = [0.5];

    // History review banner
    [ObservableProperty] private bool _isReviewingHistory;
    [ObservableProperty] private string _reviewBannerText = string.Empty;

    // Full-game analysis
    [ObservableProperty] private bool _isAnalyzingGame;
    [ObservableProperty] private string _analysisButtonText = "开始高一档复盘分析";
    [ObservableProperty] private string _analysisProgressText = string.Empty;
    [ObservableProperty] private bool _hasAnalysisSummary;
    [ObservableProperty] private string _analysisTotalText = "0";
    [ObservableProperty] private string _analysisAccuracyText = "—";
    [ObservableProperty] private string _analysisInaccText = "0";
    [ObservableProperty] private string _analysisBlunderText = "0";
    [ObservableProperty] private string _analysisBreakdownText = string.Empty;
    [ObservableProperty] private double[] _analysisWinRatePoints = [0.5];

    // Authoritative WG Online Multiplayer state
    [ObservableProperty] private string _onlineHostUrl = string.Empty;
    [ObservableProperty] private string _onlineRoomId = "homealo-chess";
    [ObservableProperty] private string _onlinePlayerName = string.Empty;
    [ObservableProperty] private string _selectedOnlineRole = "自动选边";
    [ObservableProperty] private bool _isOnlineConnected;
    [ObservableProperty] private string _onlineBadgeText = "未连接";
    [ObservableProperty] private string _onlineBadgeBg = "#1E293B";
    [ObservableProperty] private string _onlineSeatsSummary = "红方: 空位 · 黑方: 空位 · 观战: 0";
    [ObservableProperty] private string _onlineConnectButtonText = "连接房间";
    [ObservableProperty] private bool _hasIncomingUndoRequest;
    [ObservableProperty] private string _incomingUndoText = string.Empty;

    private XiangqiMode CurrentRuleMode => SelectedRuleMode switch
    {
        "普通象棋" => XiangqiMode.Normal,
        "全随机盲棋" => XiangqiMode.FullBlind,
        _ => XiangqiMode.SemiBlind
    };

    private int HumanSide => SelectedHumanSide == "执黑后手" ? XiangqiConst.Black : XiangqiConst.Red;

    public GamesPageViewModel(HomealoAppServices services)
    {
        _services = services;
        _saves = services.XiangqiSaves;

        foreach (MiniGameDescriptor desc in services.GameRegistry.ListDescriptors())
            RegisteredGames.Add(new GameModuleTileViewModel(desc, desc.Id == "xiangqi"));

        OnlinePlayerName = services.SettingsStore.Current.DeviceName;
        OnlineHostUrl = !string.IsNullOrWhiteSpace(services.SettingsStore.Current.Network.RemoteHostUrl)
            ? services.SettingsStore.Current.Network.RemoteHostUrl
            : ResolveDefaultHostUrl();

        _onlineClient.StateChanged += OnOnlineStateChanged;
        _onlineClient.PublicStateReceived += OnOnlinePublicStateReceived;
        _onlineClient.ErrorReceived += OnOnlineErrorReceived;
        _services.HostController.StatusChanged += OnHostStatusChanged;

        UpdateLevelLabels();
        RefreshSavedGames();
        StartNewSinglePlayerGame(runAutoAssist: false);
    }

    public void SetPageActive(bool active)
    {
        _isPageActive = active;
        if (active && !_hasActivatedOnce)
        {
            _hasActivatedOnce = true;
            if (IsSinglePlayerMode && AutoAssistEnabled && !CurrentSnapshot.IsOver && CurrentSnapshot.SideToMove == HumanSide)
                TriggerBackgroundAssist();
        }
    }

    partial void OnSelectedPlayKindChanged(string value)
    {
        IsOnlineMode = value == PlayKindOptions[1];
        IsSinglePlayerMode = !IsOnlineMode;
        CancelAllSinglePlayerTasks();
        ClearSelectionAndHint();

        if (IsOnlineMode)
        {
            if (string.IsNullOrWhiteSpace(OnlineHostUrl))
                OnlineHostUrl = ResolveDefaultHostUrl();
            StatusMessage = "已切至 WG 权威防作弊联机模式（暗子 truth 仅保存在 Host 内存，绝不下发客户端）。";
        }
        else
        {
            _ = _onlineClient.DisconnectAsync(clearToken: false);
            _onlineState = null;
            HasIncomingUndoRequest = false;
            StatusMessage = "已切回单机人机模式（C# 多核并行 PIMC 引擎 + 高一档 AI 辅助）。";
        }
        RefreshAllUi();
    }

    partial void OnSelectedRuleModeChanged(string value)
    {
        if (IsSinglePlayerMode)
        {
            StartNewSinglePlayerGame(runAutoAssist: _isPageActive);
        }
        else if (IsOnlineConnected && _onlineState is not null && _onlineState.YourRole != XiangqiSeatRole.Spectator)
        {
            _onlineClient.SendNewGame(CurrentRuleMode);
        }
    }

    partial void OnSelectedHumanSideChanged(string value)
    {
        if (!IsSinglePlayerMode) return;
        IsBoardFlipped = HumanSide == XiangqiConst.Black;
        StartNewSinglePlayerGame(runAutoAssist: _isPageActive);
    }

    partial void OnOpponentAiLevelChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 10);
        if (clamped != value)
        {
            OpponentAiLevel = clamped;
            return;
        }
        UpdateLevelLabels();
        RefreshAllUi();
        if (IsSinglePlayerMode && _isPageActive && AutoAssistEnabled && !CurrentSnapshot.IsOver && CurrentSnapshot.SideToMove == HumanSide)
            TriggerBackgroundAssist();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        IsAssistTabActive = value == 0;
        IsHistoryTabActive = value == 1;
        IsReviewTabActive = value == 2;
        IsSavesTabActive = value == 3;
    }

    private void UpdateLevelLabels()
    {
        XiangqiTier opp = XiangqiRules.GetTier(OpponentAiLevel);
        XiangqiTier assist = XiangqiRules.GetTier(XiangqiRules.GetAssistLevel(OpponentAiLevel));
        OpponentLevelLabel = $"Lv.{opp.Level} {opp.Name}";
        AssistLevelLabel = $"高一档辅助 Lv.{assist.Level} {assist.Name}";
    }

    private XiangqiSnapshot CurrentSnapshot => _history.Count > 0 ? _history[^1] : XiangqiRules.CreateNewGame(CurrentRuleMode);

    private XiangqiSnapshot DisplayedSnapshot
    {
        get
        {
            if (IsOnlineMode && _onlineState is not null)
            {
                return new XiangqiSnapshot
                {
                    Mode = _onlineState.Mode,
                    Board = _onlineState.Board,
                    SeenRed = _onlineState.SeenRed,
                    SeenBlack = _onlineState.SeenBlack,
                    SideToMove = _onlineState.SideToMove,
                    LastMove = _onlineState.LastMove,
                    IsOver = _onlineState.IsOver,
                    Winner = _onlineState.Winner,
                    Reason = _onlineState.Reason,
                    InCheck = _onlineState.InCheck,
                    SelfExposed = _onlineState.SelfExposed
                };
            }

            if (_reviewIndex is { } idx && idx >= 0 && idx < _history.Count)
                return _history[idx];

            return CurrentSnapshot;
        }
    }

    private void StartNewSinglePlayerGame(bool runAutoAssist)
    {
        CancelAllSinglePlayerTasks();
        _history.Clear();
        _wrHistory.Clear();
        _reviewIndex = null;
        HasAnalysisSummary = false;
        ReviewPlyRows.Clear();
        CandidateMoves.Clear();
        PvSteps.Clear();
        ClearSelectionAndHint();

        XiangqiSnapshot initial = XiangqiRules.CreateNewGame(CurrentRuleMode);
        _history.Add(initial);
        _wrHistory.Add(0.5);
        LiveWinRatePoints = [0.5];
        IsBoardFlipped = HumanSide == XiangqiConst.Black;

        StatusMessage = $"已开启新局：{SelectedRuleMode} · 对手 {OpponentLevelLabel} · {AssistLevelLabel}";
        RefreshAllUi();

        if (initial.SideToMove != HumanSide)
            TriggerOpponentAiMove();
        else if (runAutoAssist && AutoAssistEnabled)
            TriggerBackgroundAssist();
    }

    [RelayCommand]
    private void SelectTab(string tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out int idx))
            SelectedTabIndex = idx;
    }

    [RelayCommand]
    private void DecreaseLevel()
    {
        if (OpponentAiLevel > 1) OpponentAiLevel--;
    }

    [RelayCommand]
    private void IncreaseLevel()
    {
        if (OpponentAiLevel < 10) OpponentAiLevel++;
    }

    [RelayCommand]
    private void NewGame()
    {
        if (IsOnlineMode)
        {
            if (!IsOnlineConnected)
            {
                StatusMessage = "请先连接到 WG 联机房间。";
                return;
            }
            _onlineClient.SendNewGame(CurrentRuleMode);
            return;
        }

        StartNewSinglePlayerGame(runAutoAssist: true);
    }

    [RelayCommand]
    private void FlipBoard()
    {
        IsBoardFlipped = !IsBoardFlipped;
        RefreshAllUi();
    }

    [RelayCommand]
    private void UndoMove()
    {
        if (IsOnlineMode)
        {
            if (!IsOnlineConnected)
            {
                StatusMessage = "未连接联机房间。";
                return;
            }
            _onlineClient.SendUndoRequest();
            StatusMessage = "已向对方发送悔棋请求…";
            return;
        }

        if (IsAiThinking || IsAnalyzingGame || _history.Count <= 1)
            return;

        CancelAllSinglePlayerTasks();
        _reviewIndex = null;
        ClearSelectionAndHint();

        // Undo back to player's turn (typically 2 plies if AI already responded, or 1 ply)
        _history.RemoveAt(_history.Count - 1);
        if (_wrHistory.Count > 1) _wrHistory.RemoveAt(_wrHistory.Count - 1);
        if (_history.Count > 1 && CurrentSnapshot.SideToMove != HumanSide)
        {
            _history.RemoveAt(_history.Count - 1);
            if (_wrHistory.Count > 1) _wrHistory.RemoveAt(_wrHistory.Count - 1);
        }

        LiveWinRatePoints = [.. _wrHistory];
        HasAnalysisSummary = false;
        StatusMessage = "已悔棋回退（暗子真值已完整还原）。";
        RefreshAllUi();

        if (AutoAssistEnabled && !CurrentSnapshot.IsOver && CurrentSnapshot.SideToMove == HumanSide)
            TriggerBackgroundAssist();
    }

    [RelayCommand]
    private void RequestHint()
    {
        if (IsOnlineMode)
        {
            StatusMessage = "WG 双人联机公平对弈模式下禁用自动出招提示。";
            return;
        }
        if (IsAiThinking || CurrentSnapshot.IsOver || _reviewIndex is not null)
            return;

        SelectedTabIndex = 0;
        TriggerBackgroundAssist(forceShowBestArrow: true);
    }

    [RelayCommand]
    private void Resign()
    {
        if (IsOnlineMode)
        {
            if (IsOnlineConnected)
                _onlineClient.SendResign();
            return;
        }

        if (CurrentSnapshot.IsOver) return;
        CancelAllSinglePlayerTasks();
        XiangqiSnapshot resigned = CurrentSnapshot.Clone();
        resigned.IsOver = true;
        resigned.Winner = -HumanSide;
        resigned.Reason = $"{(HumanSide == XiangqiConst.Red ? "红方" : "黑方")}认输";
        _history[^1] = resigned;
        StatusMessage = $"已认输 · {(resigned.Winner == XiangqiConst.Red ? "红方" : "黑方")}获胜。";
        RefreshAllUi();
    }

    [RelayCommand]
    private void SaveCurrentGame()
    {
        if (IsOnlineMode)
        {
            StatusMessage = "联机盲棋模式禁止导出未翻暗子存档；单机模式可直接保存完整棋局至 SQLite。";
            return;
        }

        var payload = new XiangqiSavePayload
        {
            Mode = CurrentRuleMode,
            HumanSide = HumanSide,
            AiLevel = OpponentAiLevel,
            WinRateHistory = [.. _wrHistory],
            History = [.. _history]
        };

        XiangqiSaveSummary saved = _saves.SaveGame(payload);
        RefreshSavedGames();
        SelectedTabIndex = 3;
        StatusMessage = $"✅ 已保存棋局至 SQLite：{saved.Title}";
    }

    [RelayCommand]
    private async Task AnalyzeFullGameAsync()
    {
        if (IsOnlineMode)
        {
            StatusMessage = "请先切回单机模式或加载已保存的棋局进行整局复盘。";
            return;
        }
        if (IsAnalyzingGame || _history.Count < 2)
        {
            StatusMessage = "至少需要落子 1 手后才能进行整局复盘。";
            return;
        }

        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();
        CancellationToken ct = _analysisCts.Token;

        IsAnalyzingGame = true;
        AnalysisButtonText = "复盘分析中…";
        int totalPlies = _history.Count - 1;
        AnalysisProgressText = $"后台多核逐手评估中… 0 / {totalPlies}";
        int assistLv = XiangqiRules.GetAssistLevel(OpponentAiLevel);

        try
        {
            List<XiangqiSnapshot> snapshotCopy = [.. _history];
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                AnalysisProgressText = $"高一档 Lv.{assistLv} 逐手评估中… {p.Done} / {p.Total}";
            });

            GameAnalysisSummary summary = await XiangqiEngine.AnalyzeGameAsync(snapshotCopy, assistLv, progress, ct);
            ApplyAnalysisSummary(summary);
            StatusMessage = $"✅ 整局复盘完成（稳健率 {summary.AccuracyPercent}% · 好棋 {summary.GoodCount} · 失误 {summary.InaccuracyCount} · 漏着 {summary.BlunderCount}）";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "复盘分析已取消。";
        }
        finally
        {
            IsAnalyzingGame = false;
            AnalysisButtonText = HasAnalysisSummary ? "重新复盘分析" : "开始高一档复盘分析";
            AnalysisProgressText = string.Empty;
        }
    }

    private void ApplyAnalysisSummary(GameAnalysisSummary summary)
    {
        HasAnalysisSummary = true;
        AnalysisTotalText = summary.TotalPlies.ToString(CultureInfo.InvariantCulture);
        AnalysisAccuracyText = $"{summary.AccuracyPercent}%";
        AnalysisInaccText = summary.InaccuracyCount.ToString(CultureInfo.InvariantCulture);
        AnalysisBlunderText = summary.BlunderCount.ToString(CultureInfo.InvariantCulture);
        AnalysisBreakdownText = $"好 {summary.GoodCount} · 稳 {summary.OkCount} · 误 {summary.InaccuracyCount} · 漏 {summary.BlunderCount}";
        AnalysisWinRatePoints = [.. summary.RedWinRateCurve];

        ReviewPlyRows.Clear();
        XiangqiMode mode = CurrentSnapshot.Mode;
        foreach (MoveGradeResult ply in summary.Plies)
            ReviewPlyRows.Add(new XiangqiReviewPlyViewModel(ply, mode, JumpToReviewPly));
    }

    [RelayCommand]
    private void StepReviewBack()
    {
        if (_history.Count <= 1) return;
        int cur = _reviewIndex ?? (_history.Count - 1);
        if (cur > 0) JumpToReviewPly(cur - 1);
    }

    [RelayCommand]
    private void StepReviewForward()
    {
        if (_reviewIndex is not { } cur) return;
        if (cur + 1 >= _history.Count - 1)
            ExitReviewMode();
        else
            JumpToReviewPly(cur + 1);
    }

    [RelayCommand]
    private void ExitReviewMode()
    {
        _reviewIndex = null;
        RefreshAllUi();
    }

    private void JumpToReviewPly(int plyIndex)
    {
        if (IsOnlineMode || plyIndex < 0 || plyIndex >= _history.Count) return;
        _reviewIndex = plyIndex == _history.Count - 1 ? null : plyIndex;
        ClearSelectionAndHint();
        RefreshAllUi();
    }

    [RelayCommand]
    private void SquareClicked(int sq)
    {
        if (sq is < 0 or >= 90) return;
        if (_reviewIndex is not null)
        {
            StatusMessage = "当前处于历史回看模式，请先点击「返回对局」再落子。";
            return;
        }

        if (IsOnlineMode)
        {
            HandleOnlineSquareClick(sq);
            return;
        }

        HandleSinglePlayerSquareClick(sq);
    }

    private void HandleSinglePlayerSquareClick(int sq)
    {
        XiangqiSnapshot snap = CurrentSnapshot;
        if (IsAiThinking || snap.IsOver || snap.SideToMove != HumanSide)
            return;

        // Clicking a legal destination executes the move
        if (_selectedSquare >= 0)
        {
            int encoded = XiangqiRules.EncodeMove(_selectedSquare, sq);
            if (_legalForSelected.Contains(encoded))
            {
                ExecuteSinglePlayerMove(encoded);
                return;
            }
        }

        sbyte pc = snap.Board[sq];
        if (pc != 0 && XiangqiRules.SideOf(pc) == HumanSide)
        {
            _selectedSquare = sq;
            List<int> allLegal = XiangqiRules.GetLegalMoves(snap.Board, HumanSide, snap.Mode);
            _legalForSelected = allLegal.Where(m => XiangqiRules.MoveFrom(m) == sq).ToList();
        }
        else
        {
            _selectedSquare = -1;
            _legalForSelected = [];
        }

        RefreshBoardSnapshot();
    }

    private void HandleOnlineSquareClick(int sq)
    {
        if (!IsOnlineConnected || _onlineState is null || _onlineState.IsOver)
            return;

        if (_onlineState.YourRole == XiangqiSeatRole.Spectator)
        {
            StatusMessage = "当前处于观战席，不能落子。";
            return;
        }

        int mySide = _onlineState.YourRole == XiangqiSeatRole.Red ? XiangqiConst.Red : XiangqiConst.Black;
        if (_onlineState.SideToMove != mySide)
        {
            StatusMessage = "等待对方落子…";
            return;
        }

        if (_selectedSquare >= 0)
        {
            int encoded = XiangqiRules.EncodeMove(_selectedSquare, sq);
            if (_legalForSelected.Contains(encoded))
            {
                int from = _selectedSquare;
                ClearSelectionAndHint();
                RefreshBoardSnapshot();
                _onlineClient.SendMove(from, sq);
                return;
            }
        }

        sbyte pc = _onlineState.Board[sq];
        if (pc != 0 && XiangqiRules.SideOf(pc) == mySide)
        {
            _selectedSquare = sq;
            List<int> allLegal = XiangqiRules.GetLegalMoves(_onlineState.Board, mySide, _onlineState.Mode);
            _legalForSelected = allLegal.Where(m => XiangqiRules.MoveFrom(m) == sq).ToList();
        }
        else
        {
            _selectedSquare = -1;
            _legalForSelected = [];
        }

        RefreshBoardSnapshot();
    }

    private void ExecuteSinglePlayerMove(int encodedMove)
    {
        _assistCts?.Cancel();
        ClearSelectionAndHint();

        XiangqiSnapshot next = XiangqiRules.ApplyMoveToNewSnapshot(CurrentSnapshot, encodedMove, _history);
        _history.Add(next);
        HasAnalysisSummary = false;

        if (next.LastMove is { } mv)
        {
            if (mv.WasHidden)
            {
                string rs = mv.RevealedSide == XiangqiConst.Red ? "红" : "黑";
                string rn = XiangqiRules.PieceName(mv.RevealedType, mv.RevealedSide);
                StatusMessage = mv.Converted
                    ? $"⚡ 翻出敌子！控制权已转为 {rs}{rn}{(next.SelfExposed ? " · ⚠️ 自露将警报！" : string.Empty)}"
                    : $"翻开暗子：{rs}{rn}";
            }
            else
            {
                StatusMessage = $"{(mv.Side == XiangqiConst.Red ? "红方" : "黑方")}：{mv.ChineseNotation}";
            }
        }

        if (next.IsOver)
        {
            double finalWr = next.Winner == XiangqiConst.Red ? 1.0 : next.Winner == XiangqiConst.Black ? 0.0 : 0.5;
            _wrHistory.Add(finalWr);
            LiveWinRatePoints = [.. _wrHistory];
            StatusMessage = next.Winner == 0 ? $"和棋 · {next.Reason}" : $"{(next.Winner == XiangqiConst.Red ? "红方" : "黑方")}胜 · {next.Reason}";
            RefreshAllUi();
            return;
        }

        RefreshAllUi();

        if (next.SideToMove != HumanSide)
            TriggerOpponentAiMove();
        else if (AutoAssistEnabled)
            TriggerBackgroundAssist();
    }

    private void TriggerOpponentAiMove()
    {
        _aiCts?.Cancel();
        _aiCts?.Dispose();
        _aiCts = new CancellationTokenSource();
        CancellationToken ct = _aiCts.Token;

        XiangqiSnapshot snap = CurrentSnapshot.Clone();
        int lv = OpponentAiLevel;
        IsAiThinking = true;
        RefreshChromeAndStatus();

        _ = Task.Run(async () =>
        {
            try
            {
                XiangqiThinkResult res = await XiangqiEngine.ThinkAsync(snap, new XiangqiThinkOptions(Level: lv), ct);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || ct.IsCancellationRequested || !IsSinglePlayerMode) return;
                    IsAiThinking = false;
                    if (res.NoMoves || res.BestMove < 0)
                    {
                        RefreshAllUi();
                        return;
                    }

                    _wrHistory.Add(Math.Clamp(res.RedWinRate, 0.02, 0.98));
                    LiveWinRatePoints = [.. _wrHistory];
                    ExecuteSinglePlayerMove(res.BestMove);
                });
            }
            catch (OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() => IsAiThinking = false);
            }
        }, ct);
    }

    private void TriggerBackgroundAssist(bool forceShowBestArrow = false)
    {
        if (IsOnlineMode || CurrentSnapshot.IsOver) return;

        _assistCts?.Cancel();
        _assistCts?.Dispose();
        _assistCts = new CancellationTokenSource();
        CancellationToken ct = _assistCts.Token;

        XiangqiSnapshot snap = CurrentSnapshot.Clone();
        int assistLv = XiangqiRules.GetAssistLevel(OpponentAiLevel);
        IsAssistThinking = true;
        AssistDetailNote = $"高一档 Lv.{assistLv} {XiangqiRules.GetTier(assistLv).Name} 并行推演中…";

        _ = Task.Run(async () =>
        {
            try
            {
                XiangqiThinkResult res = await XiangqiEngine.ThinkAsync(
                    snap,
                    new XiangqiThinkOptions(Level: assistLv, WithPv: true, PvPlies: 5),
                    ct);

                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || ct.IsCancellationRequested || !IsSinglePlayerMode) return;
                    IsAssistThinking = false;
                    ApplyAssistResult(snap, res, forceShowBestArrow);
                });
            }
            catch (OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() => IsAssistThinking = false);
            }
        }, ct);
    }

    private void ApplyAssistResult(XiangqiSnapshot snap, XiangqiThinkResult res, bool showBestArrow)
    {
        int rPct = Math.Clamp((int)Math.Round(res.RedWinRate * 100.0), 1, 99);
        RedWinRatePercent = rPct;
        RedWinRateText = $"{rPct}%";
        BlackWinRateText = $"{100 - rPct}%";

        double redCp = snap.SideToMove == XiangqiConst.Red ? res.Score : -res.Score;
        AdvantageTagText = XiangqiEngine.FormatAdvantageText(redCp);
        AssistDetailNote = res.SamplesCompleted > 1
            ? $"辅助 Lv.{res.Level} {XiangqiRules.GetTier(res.Level).Name} · 深度 {res.AverageDepth:F1} · {res.SamplesCompleted} 并行世界 · {res.ElapsedMs}ms"
            : $"辅助 Lv.{res.Level} {XiangqiRules.GetTier(res.Level).Name} · 深度 {res.AverageDepth:F1} · {res.Nodes:N0} 节点 · {res.ElapsedMs}ms";

        if (_wrHistory.Count == _history.Count)
            _wrHistory[^1] = res.RedWinRate;
        else
            _wrHistory.Add(res.RedWinRate);
        LiveWinRatePoints = [.. _wrHistory];

        CandidateMoves.Clear();
        int rank = 1;
        foreach (CandidateMove cand in res.Candidates.Take(4))
        {
            MoveDescription desc = XiangqiRules.DescribeMove(snap.Board, cand.Move);
            int myPct = (int)Math.Round((snap.Mode == XiangqiMode.Normal ? XiangqiEngine.Sigmoid(cand.Score / 340.0) : cand.WinRate) * 100.0);
            string label = snap.Mode == XiangqiMode.Normal ? desc.ChineseNotation : $"{desc.PieceName} {desc.CoordNotation}";
            string cap = desc.HasCapture ? $"吃{desc.CapturedName}" : string.Empty;
            CandidateMoves.Add(new XiangqiCandidateRowViewModel(
                rank++,
                cand.Move,
                desc.From,
                desc.To,
                label,
                cap,
                Math.Clamp(myPct, 1, 99),
                PreviewCandidateArrow,
                ApplyCandidateMove));
        }

        PvSteps.Clear();
        foreach (PvStep step in res.PrincipalVariation)
        {
            PvSteps.Add(new XiangqiPvRowViewModel(
                step.Side == XiangqiConst.Red ? "红" : "黑",
                step.Side == XiangqiConst.Red ? "#991B1B" : "#1E293B",
                step.Label,
                snap.Mode == XiangqiMode.Normal ? string.Empty : step.Coord,
                string.IsNullOrWhiteSpace(step.CaptureLabel) ? string.Empty : $"吃{step.CaptureLabel}",
                step.IsCheck));
        }

        if (showBestArrow && res.BestMove >= 0)
        {
            _hintFrom = XiangqiRules.MoveFrom(res.BestMove);
            _hintTo = XiangqiRules.MoveTo(res.BestMove);
            RefreshBoardSnapshot();
        }
    }

    private void PreviewCandidateArrow(int from, int to)
    {
        _hintFrom = from;
        _hintTo = to;
        RefreshBoardSnapshot();
    }

    private void ApplyCandidateMove(int encodedMove)
    {
        if (!IsSinglePlayerMode || IsAiThinking || CurrentSnapshot.IsOver || _reviewIndex is not null)
            return;
        if (CurrentSnapshot.SideToMove != HumanSide)
            return;

        List<int> legal = XiangqiRules.GetLegalMoves(CurrentSnapshot.Board, HumanSide, CurrentSnapshot.Mode);
        if (legal.Contains(encodedMove))
            ExecuteSinglePlayerMove(encodedMove);
    }

    // Online WG Multiplayer commands
    [RelayCommand]
    private async Task ToggleOnlineConnectAsync()
    {
        if (IsOnlineConnected)
        {
            await _onlineClient.DisconnectAsync(clearToken: true);
            _onlineState = null;
            HasIncomingUndoRequest = false;
            RefreshAllUi();
            return;
        }

        string url = (OnlineHostUrl ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            url = ResolveDefaultHostUrl();
            OnlineHostUrl = url;
        }
        if (url.Length == 0)
        {
            StatusMessage = "请先填入 Homealo Host 地址（或先点击顶部「启停内嵌 Host」由本机建房）。";
            return;
        }

        string room = string.IsNullOrWhiteSpace(OnlineRoomId) ? "homealo-chess" : OnlineRoomId.Trim();
        string name = string.IsNullOrWhiteSpace(OnlinePlayerName) ? _services.SettingsStore.Current.DeviceName : OnlinePlayerName.Trim();
        string desiredRole = SelectedOnlineRole switch
        {
            "执红" => "red",
            "执黑" => "black",
            "观战" => "spectator",
            _ => "auto"
        };

        await _onlineClient.ConnectAsync(url, room, name, CurrentRuleMode, desiredRole);
    }

    [RelayCommand]
    private void AcceptIncomingUndo()
    {
        _onlineClient.SendUndoResponse(accept: true);
        HasIncomingUndoRequest = false;
    }

    [RelayCommand]
    private void RejectIncomingUndo()
    {
        _onlineClient.SendUndoResponse(accept: false);
        HasIncomingUndoRequest = false;
    }

    private void OnOnlineStateChanged(XiangqiOnlineConnectionState state, string? detail) =>
        Dispatcher.UIThread.Post(() =>
        {
            IsOnlineConnected = state == XiangqiOnlineConnectionState.Connected;
            OnlineConnectButtonText = state == XiangqiOnlineConnectionState.Disconnected ? "连接房间" : "断开房间";
            (OnlineBadgeText, OnlineBadgeBg) = state switch
            {
                XiangqiOnlineConnectionState.Connected => (detail ?? "已连接权威房", "#14532D"),
                XiangqiOnlineConnectionState.Connecting => (detail ?? "连接中…", "#78350F"),
                _ => ("未连接", "#1E293B")
            };
            if (!string.IsNullOrWhiteSpace(detail))
                StatusMessage = detail;
        });

    private void OnOnlinePublicStateReceived(XiangqiPublicStateDto state) =>
        Dispatcher.UIThread.Post(() =>
        {
            _onlineState = state;
            ClearSelectionAndHint();

            if (state.YourRole == XiangqiSeatRole.Black)
                IsBoardFlipped = true;
            else if (state.YourRole == XiangqiSeatRole.Red)
                IsBoardFlipped = false;

            string redSeat = string.IsNullOrWhiteSpace(state.RedPlayer) ? "空位" : state.RedPlayer;
            string blackSeat = string.IsNullOrWhiteSpace(state.BlackPlayer) ? "空位" : state.BlackPlayer;
            string myRoleText = state.YourRole switch
            {
                XiangqiSeatRole.Red => "你执红",
                XiangqiSeatRole.Black => "你执黑",
                _ => "观战席"
            };
            OnlineSeatsSummary = $"红方: {redSeat} · 黑方: {blackSeat} · 观战: {state.SpectatorCount} · ({myRoleText})";

            int mySide = state.YourRole == XiangqiSeatRole.Red ? XiangqiConst.Red : state.YourRole == XiangqiSeatRole.Black ? XiangqiConst.Black : 0;
            HasIncomingUndoRequest = mySide != 0 && state.PendingUndoFromSide != 0 && state.PendingUndoFromSide != mySide;
            if (HasIncomingUndoRequest)
                IncomingUndoText = $"{(state.PendingUndoFromSide == XiangqiConst.Red ? "红方" : "黑方")} 请求悔棋，是否同意？";

            if (!string.IsNullOrWhiteSpace(state.Notice))
                StatusMessage = state.Notice;

            RefreshAllUi();
        });

    private void OnOnlineErrorReceived(string err) =>
        Dispatcher.UIThread.Post(() => StatusMessage = $"⚠️ {err}");

    private void OnHostStatusChanged(EmbeddedHostStatus status) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(OnlineHostUrl) && status.IsRunning)
                OnlineHostUrl = ResolveDefaultHostUrl();
        });

    private string ResolveDefaultHostUrl()
    {
        EmbeddedHostStatus host = _services.HostController.GetStatus();
        if (host.IsRunning && host.HttpPort > 0)
            return $"http://127.0.0.1:{host.HttpPort}";
        return string.Empty;
    }

    private void LoadSavedGame(string saveId, bool openReview)
    {
        XiangqiSavePayload? payload = _saves.LoadSave(saveId);
        if (payload is null || payload.History.Count == 0)
        {
            StatusMessage = "读取存档失败。";
            return;
        }

        CancelAllSinglePlayerTasks();
        SelectedPlayKind = PlayKindOptions[0];
        _history.Clear();
        _history.AddRange(payload.History);
        _wrHistory.Clear();
        _wrHistory.AddRange(payload.WinRateHistory.Count > 0 ? payload.WinRateHistory : [0.5]);
        LiveWinRatePoints = [.. _wrHistory];

        SelectedRuleMode = payload.Mode switch
        {
            XiangqiMode.Normal => ModeOptions[0],
            XiangqiMode.FullBlind => ModeOptions[2],
            _ => ModeOptions[1]
        };
        OpponentAiLevel = Math.Clamp(payload.AiLevel, 1, 10);
        IsBoardFlipped = payload.HumanSide == XiangqiConst.Black;
        _reviewIndex = openReview && _history.Count > 1 ? 0 : null;
        ClearSelectionAndHint();
        RefreshAllUi();

        if (openReview)
        {
            SelectedTabIndex = 2;
            StatusMessage = "已加载存档进入复盘视图，可点击「开始高一档复盘分析」。";
        }
        else
        {
            SelectedTabIndex = 0;
            StatusMessage = $"已续接存档（共 {_history.Count - 1} 手）。";
        }
    }

    private void DeleteSavedGame(string saveId)
    {
        _saves.DeleteSave(saveId);
        RefreshSavedGames();
        StatusMessage = "已删除棋局存档。";
    }

    private void RefreshSavedGames()
    {
        SavedGames.Clear();
        foreach (XiangqiSaveSummary s in _saves.ListSaves())
            SavedGames.Add(new XiangqiSaveRowViewModel(s, LoadSavedGame, DeleteSavedGame));
    }

    private void RefreshAllUi()
    {
        RefreshBoardSnapshot();
        RefreshChromeAndStatus();
        RefreshPools();
        RefreshMoveHistoryList();
    }

    private void RefreshBoardSnapshot()
    {
        XiangqiSnapshot snap = DisplayedSnapshot;
        int chkGen = snap.InCheck ? XiangqiRules.FindGeneral(snap.Board, snap.SideToMove) : -1;
        int selfExpGen = snap.SelfExposed ? XiangqiRules.FindGeneral(snap.Board, -snap.SideToMove) : -1;

        BoardSnapshot = new XiangqiBoardRenderSnapshot(
            Board: [.. snap.Board],
            Mode: snap.Mode,
            Flipped: IsBoardFlipped,
            SelectedSquare: _reviewIndex is null ? _selectedSquare : -1,
            LegalTargets: _reviewIndex is null ? [.. _legalForSelected.Select(XiangqiRules.MoveTo)] : [],
            LastMoveFrom: snap.LastMove?.From ?? -1,
            LastMoveTo: snap.LastMove?.To ?? -1,
            HintFrom: _reviewIndex is null ? _hintFrom : -1,
            HintTo: _reviewIndex is null ? _hintTo : -1,
            CheckGeneralSquare: chkGen,
            SelfExposedGeneralSquare: selfExpGen);
    }

    private void RefreshChromeAndStatus()
    {
        XiangqiSnapshot snap = DisplayedSnapshot;
        HasSelfExposedAlert = snap.SelfExposed;
        if (snap.SelfExposed)
            SelfExposedAlertText = "⚠️ 全随机自露将警报：刚才翻出的敌子正直接威胁己方将帅！";

        int topSide = IsBoardFlipped ? XiangqiConst.Red : XiangqiConst.Black;
        int botSide = -topSide;

        (int th, int tr, int tt) = XiangqiRules.CountPieces(snap.Board, topSide);
        (int bh, int br, int bt) = XiangqiRules.CountPieces(snap.Board, botSide);

        TopAvatarText = topSide == XiangqiConst.Red ? "帅" : "将";
        TopAvatarBg = topSide == XiangqiConst.Red ? "#991B1B" : "#1E293B";
        BottomAvatarText = botSide == XiangqiConst.Red ? "帅" : "将";
        BottomAvatarBg = botSide == XiangqiConst.Red ? "#991B1B" : "#1E293B";

        if (IsOnlineMode && _onlineState is not null)
        {
            TopPlayerName = $"{(topSide == XiangqiConst.Red ? "红方" : "黑方")} · {(topSide == XiangqiConst.Red ? _onlineState.RedPlayer ?? "空位" : _onlineState.BlackPlayer ?? "空位")}";
            BottomPlayerName = $"{(botSide == XiangqiConst.Red ? "红方" : "黑方")} · {(botSide == XiangqiConst.Red ? _onlineState.RedPlayer ?? "空位" : _onlineState.BlackPlayer ?? "空位")}";
            TopPlayerBadge = "权威同步";
            BottomPlayerBadge = _onlineState.YourRole switch
            {
                XiangqiSeatRole.Red => "你执红",
                XiangqiSeatRole.Black => "你执黑",
                _ => "观战"
            };
        }
        else
        {
            bool topIsMe = topSide == HumanSide;
            TopPlayerName = $"{(topSide == XiangqiConst.Red ? "红方" : "黑方")} · {(topIsMe ? "你" : "电脑")}";
            BottomPlayerName = $"{(botSide == XiangqiConst.Red ? "红方" : "黑方")} · {(topIsMe ? "电脑" : "你")}";
            TopPlayerBadge = topIsMe ? AssistLevelLabel : OpponentLevelLabel;
            BottomPlayerBadge = topIsMe ? OpponentLevelLabel : AssistLevelLabel;
        }

        TopPlayerSub = snap.Mode == XiangqiMode.Normal ? $"存子 {tt}" : $"存子 {tt}（暗 {th} / 明 {tr}）";
        BottomPlayerSub = snap.Mode == XiangqiMode.Normal ? $"存子 {bt}" : $"存子 {bt}（暗 {bh} / 明 {br}）";

        IsReviewingHistory = !IsOnlineMode && _reviewIndex is not null;
        if (IsReviewingHistory)
        {
            ReviewBannerText = _reviewIndex == 0 ? "回看 · 初始局面" : $"回看第 {_reviewIndex} / {_history.Count - 1} 手";
            TurnBadgeText = $"回看第 {_reviewIndex} 手";
            TurnBadgeBg = "#78350F";
        }
        else if (snap.IsOver)
        {
            TurnBadgeText = snap.Winner == 0 ? $"和棋 · {snap.Reason}" : $"{(snap.Winner == XiangqiConst.Red ? "红方胜" : "黑方胜")} · {snap.Reason}";
            TurnBadgeBg = "#15803D";
        }
        else if (IsAiThinking)
        {
            TurnBadgeText = $"电脑 {OpponentLevelLabel} 思考中…";
            TurnBadgeBg = "#6B21A8";
        }
        else if (snap.InCheck)
        {
            TurnBadgeText = $"{(snap.SideToMove == XiangqiConst.Red ? "红方" : "黑方")}走棋 · 将军！";
            TurnBadgeBg = "#B91C1C";
        }
        else
        {
            TurnBadgeText = snap.SideToMove == XiangqiConst.Red ? "红方回合" : "黑方回合";
            TurnBadgeBg = snap.SideToMove == XiangqiConst.Red ? "#991B1B" : "#1E293B";
        }
    }

    private void RefreshPools()
    {
        XiangqiSnapshot snap = DisplayedSnapshot;
        RedPoolChips.Clear();
        BlackPoolChips.Clear();

        if (snap.Mode == XiangqiMode.Normal)
        {
            PoolSectionTitle = "场上剩余子力";
            PoolSectionSub = "普通明棋无暗子";
            int[] rc = new int[8];
            int[] bc = new int[8];
            for (int s = 0; s < 90; s++)
            {
                sbyte pc = snap.Board[s];
                if (pc == 0) continue;
                int t = Math.Abs(pc) - 10;
                if (t is >= 2 and <= 7)
                {
                    if (pc > 0) rc[t]++;
                    else bc[t]++;
                }
            }
            for (int ty = 5; ty >= 2; ty--)
            {
                if (rc[ty] > 0) RedPoolChips.Add(new($"{XiangqiRules.PieceName(ty, XiangqiConst.Red)}×{rc[ty]}", "#7F1D1D", "#FEE2E2"));
                if (bc[ty] > 0) BlackPoolChips.Add(new($"{XiangqiRules.PieceName(ty, XiangqiConst.Black)}×{bc[ty]}", "#1E293B", "#E2E8F0"));
            }
            if (rc[7] > 0) RedPoolChips.Add(new($"兵×{rc[7]}", "#7F1D1D", "#FEE2E2"));
            if (bc[7] > 0) BlackPoolChips.Add(new($"卒×{bc[7]}", "#1E293B", "#E2E8F0"));
            return;
        }

        PoolSectionTitle = snap.Mode == XiangqiMode.FullBlind ? "全局未明子力池（红黑混洗）" : "未明子力池";
        PoolSectionSub = "翻开即扣除 · 被吃暗子不亮明";

        foreach (UnknownPieceCount item in XiangqiRules.GetUnknownPool(snap.SeenRed, snap.SeenBlack, XiangqiConst.Red))
            RedPoolChips.Add(new($"{XiangqiRules.PieceName(item.PieceType, XiangqiConst.Red)}×{item.Count}", "#7F1D1D", "#FEE2E2"));
        foreach (UnknownPieceCount item in XiangqiRules.GetUnknownPool(snap.SeenRed, snap.SeenBlack, XiangqiConst.Black))
            BlackPoolChips.Add(new($"{XiangqiRules.PieceName(item.PieceType, XiangqiConst.Black)}×{item.Count}", "#1E293B", "#E2E8F0"));
    }

    private void RefreshMoveHistoryList()
    {
        MoveHistoryRows.Clear();

        if (IsOnlineMode && _onlineState is not null)
        {
            for (int i = 0; i < _onlineState.MoveHistory.Count; i++)
            {
                MoveRecord mv = _onlineState.MoveHistory[i];
                AddHistoryRow(i + 1, mv, _onlineState.Mode, isCheck: false, isCurrent: i == _onlineState.MoveHistory.Count - 1);
            }
            return;
        }

        int viewIdx = _reviewIndex ?? (_history.Count - 1);
        for (int i = 1; i < _history.Count; i++)
        {
            XiangqiSnapshot s = _history[i];
            if (s.LastMove is null) continue;
            AddHistoryRow(i, s.LastMove, s.Mode, s.InCheck || s.SelfExposed, i == viewIdx);
        }
    }

    private void AddHistoryRow(int ply, MoveRecord mv, XiangqiMode mode, bool isCheck, bool isCurrent)
    {
        string label = mode == XiangqiMode.Normal ? mv.ChineseNotation : $"{mv.PieceName} {mv.CoordNotation}";
        string cap = mv.CapturedSide != 0 ? $"吃{mv.CapturedName}" : string.Empty;
        string badge = string.Empty;
        string badgeBg = "#334155";
        if (mv.WasHidden)
        {
            string rName = XiangqiRules.PieceName(mv.RevealedType, mv.RevealedSide);
            if (mv.Converted)
            {
                badge = $"转{(mv.RevealedSide == XiangqiConst.Red ? "红" : "黑")}{rName}";
                badgeBg = "#B45309";
            }
            else
            {
                badge = $"翻{rName}";
                badgeBg = "#0F766E";
            }
        }
        else if (isCheck)
        {
            badge = "将";
            badgeBg = "#B91C1C";
        }

        MoveHistoryRows.Add(new XiangqiMoveHistoryRowViewModel(ply, mv.Side, label, cap, badge, badgeBg, isCurrent, JumpToReviewPly));
    }

    private void ClearSelectionAndHint()
    {
        _selectedSquare = -1;
        _legalForSelected = [];
        _hintFrom = -1;
        _hintTo = -1;
    }

    private void CancelAllSinglePlayerTasks()
    {
        _aiCts?.Cancel();
        _assistCts?.Cancel();
        _analysisCts?.Cancel();
        IsAiThinking = false;
        IsAssistThinking = false;
        IsAnalyzingGame = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAllSinglePlayerTasks();
        _aiCts?.Dispose();
        _assistCts?.Dispose();
        _analysisCts?.Dispose();
        _onlineClient.StateChanged -= OnOnlineStateChanged;
        _onlineClient.PublicStateReceived -= OnOnlinePublicStateReceived;
        _onlineClient.ErrorReceived -= OnOnlineErrorReceived;
        _services.HostController.StatusChanged -= OnHostStatusChanged;
        _ = _onlineClient.DisposeAsync().AsTask();
    }
}
