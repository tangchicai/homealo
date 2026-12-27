using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Homealo.Clipboard;
using Homealo.Core;

namespace Homealo.UI.ViewModels;

public sealed partial class ClipboardEntryViewModel : ObservableObject
{
    private readonly Func<ClipboardEntryViewModel, Task> _onPlayMpv;
    private readonly Action<ClipboardEntryViewModel> _onCopy;
    private readonly Action<ClipboardEntryViewModel> _onTogglePin;
    private readonly Action<ClipboardEntryViewModel> _onDelete;

    public ClipboardItem Item { get; }
    public StreamLinkInfo StreamInfo { get; private set; }

    public string Id => Item.Id;
    public string Text => Item.Text;
    public string? Note => Item.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Item.Note);
    public bool IsPinned => Item.IsPinned;
    public string PinButtonText => Item.IsPinned ? "取消置顶" : "置顶";
    public string SourceDevice => Item.SourceDevice;
    public string TimestampText => Item.UpdatedAtUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture);

    public bool HasUrl => !string.IsNullOrWhiteSpace(StreamInfo.Url);
    public bool IsDouyin => StreamInfo.IsDouyin;
    public bool IsMedia => StreamInfo.IsMedia;
    public bool IsNonDouyinMedia => StreamInfo.IsMedia && !StreamInfo.IsDouyin;
    public bool HasSpecSummary => !string.IsNullOrWhiteSpace(StreamInfo.SpecSummary);
    public string? SpecSummary => StreamInfo.SpecSummary;
    public string? ProtocolLabel => StreamInfo.ProtocolLabel;

    [ObservableProperty] private bool _isExpired;
    [ObservableProperty] private bool _hasExpiry;
    [ObservableProperty] private string _expiryText = string.Empty;
    [ObservableProperty] private string _expiryBackground = "#14532D";
    [ObservableProperty] private string _cardBorderBrush = "#1E293B";
    [ObservableProperty] private double _cardOpacity = 1.0;

    public ClipboardEntryViewModel(
        ClipboardItem item,
        DateTimeOffset nowUtc,
        Func<ClipboardEntryViewModel, Task> onPlayMpv,
        Action<ClipboardEntryViewModel> onCopy,
        Action<ClipboardEntryViewModel> onTogglePin,
        Action<ClipboardEntryViewModel> onDelete)
    {
        Item = item;
        _onPlayMpv = onPlayMpv;
        _onCopy = onCopy;
        _onTogglePin = onTogglePin;
        _onDelete = onDelete;
        StreamInfo = StreamLinkAnalyzer.Analyze(item.Text, nowUtc);
        RefreshStreamVisuals(nowUtc);
    }

    public void RefreshStreamVisuals(DateTimeOffset nowUtc)
    {
        StreamInfo = StreamLinkAnalyzer.Analyze(Item.Text, nowUtc);
        IsExpired = StreamInfo.IsExpired;
        HasExpiry = !string.IsNullOrWhiteSpace(StreamInfo.RemainingText);
        ExpiryText = StreamInfo.RemainingText ?? string.Empty;
        ExpiryBackground = StreamInfo.IsExpired ? "#475569" : "#14532D";
        CardBorderBrush = Item.IsPinned
            ? "#0EA5E9"
            : StreamInfo.IsExpired
                ? "#334155"
                : StreamInfo.IsMedia
                    ? "#7E22CE"
                    : "#1E293B";
        CardOpacity = StreamInfo.IsExpired ? 0.72 : 1.0;
    }

    [RelayCommand]
    private Task PlayMpvAsync() => _onPlayMpv(this);

    [RelayCommand]
    private void Copy() => _onCopy(this);

    [RelayCommand]
    private void TogglePin() => _onTogglePin(this);

    [RelayCommand]
    private void Delete() => _onDelete(this);
}

public sealed partial class ClipboardPageViewModel : ObservableObject, IDisposable
{
    private readonly HomealoAppServices _services;
    private readonly ClipboardService _clipboard;
    private readonly List<ClipboardEntryViewModel> _allEntries = [];
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _autoWatchTimer;
    private string? _lastSeenSystemClipboard;
    private string? _lastWrittenByApp;
    private bool _disposed;

    public ObservableCollection<ClipboardEntryViewModel> FilteredItems { get; } = [];

    public static string[] FilterOptions { get; } = ["全部", "直播/视频流", "有效中", "已过期", "已置顶"];

    [ObservableProperty] private string _draftNote = string.Empty;
    [ObservableProperty] private string _draftText = string.Empty;
    [ObservableProperty] private string _draftCharCountText = "0 个字符";
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedFilter = "全部";
    [ObservableProperty] private string _statusMessage = "就绪（支持自动去重、抖音/直播流过期解析与无损 MPV 播放）";
    [ObservableProperty] private string _countSummaryText = "共 0 条记录";
    [ObservableProperty] private int _expiredCount;
    [ObservableProperty] private bool _hasExpiredItems;
    [ObservableProperty] private string _cleanExpiredButtonText = "清理已过期";

    // Sync controls
    [ObservableProperty] private string _remoteHostUrl = string.Empty;
    [ObservableProperty] private string _syncBadgeText = "本地 / 内嵌 Host";
    [ObservableProperty] private string _syncBadgeBackground = "#1E293B";
    [ObservableProperty] private bool _isRemoteConnected;
    [ObservableProperty] private bool _autoWatchSystemClipboard;

    // MPV settings
    [ObservableProperty] private string _mpvPathInput = string.Empty;
    [ObservableProperty] private string _mpvDetectedHint = string.Empty;

    public ClipboardPageViewModel(HomealoAppServices services)
    {
        _services = services;
        _clipboard = services.ClipboardService;

        RemoteHostUrl = services.SettingsStore.Current.Network.RemoteHostUrl;
        MpvPathInput = services.SettingsStore.Current.Video.MpvPath;
        UpdateMpvHint();

        _clipboard.ItemUpserted += OnServiceMutated;
        _clipboard.ItemsDeleted += OnServiceDeleted;
        _clipboard.SnapshotReplaced += OnServiceSnapshot;
        _clipboard.SyncStateChanged += OnSyncStateChanged;

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _countdownTimer.Tick += (_, _) => RefreshExpiryCountdowns();
        _countdownTimer.Start();

        _autoWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _autoWatchTimer.Tick += async (_, _) => await PollSystemClipboardAsync();

        ReloadFromRepository();
    }

    partial void OnDraftTextChanged(string value)
    {
        DraftCharCountText = $"{(value ?? string.Empty).Length} 个字符";
    }

    partial void OnSearchQueryChanged(string value) => ApplyFilter();
    partial void OnSelectedFilterChanged(string value) => ApplyFilter();

    partial void OnAutoWatchSystemClipboardChanged(bool value)
    {
        if (value)
        {
            _autoWatchTimer.Start();
            StatusMessage = "已开启系统剪贴板自动同步监听（仅同步非空文本，已防自写回环）。";
        }
        else
        {
            _autoWatchTimer.Stop();
            StatusMessage = "已关闭系统剪贴板自动同步监听。";
        }
    }

    [RelayCommand]
    private void SaveDraft()
    {
        string text = (DraftText ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            StatusMessage = "请先输入或粘贴文字/直播链接。";
            return;
        }

        try
        {
            string device = _services.SettingsStore.Current.DeviceName;
            _clipboard.AddOrBump(text, DraftNote, device);
            DraftText = string.Empty;
            DraftNote = string.Empty;
            StatusMessage = "已保存并同步（相同内容自动去重置顶）。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PasteFromSystemClipboardAndSaveAsync()
    {
        if (_services.ReadTextFromClipboardAsync is null)
        {
            StatusMessage = "当前窗口尚未就绪，无法读取系统剪贴板。";
            return;
        }

        string? text = await _services.ReadTextFromClipboardAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusMessage = "系统剪贴板为空或不是文本。";
            return;
        }

        _lastSeenSystemClipboard = text.Trim();
        DraftText = text;
        SaveDraft();
    }

    [RelayCommand]
    private void ClearDraft()
    {
        DraftText = string.Empty;
        DraftNote = string.Empty;
    }

    [RelayCommand]
    private void RefreshList()
    {
        if (_clipboard.IsConnectedToRemote)
            _clipboard.RequestRemoteRefresh();
        ReloadFromRepository();
        StatusMessage = "已刷新剪贴板列表。";
    }

    [RelayCommand]
    private void CleanExpired()
    {
        (int removed, _) = _clipboard.DeleteExpired();
        StatusMessage = removed > 0 ? $"已清理 {removed} 条已过期的流媒体链接。" : "没有已过期的链接。";
    }

    [RelayCommand]
    private async Task ImportHistoryJsonAsync()
    {
        string? filePath = null;
        if (_services.PickJsonFileAsync is not null)
            filePath = await _services.PickJsonFileAsync();

        if (string.IsNullOrWhiteSpace(filePath))
        {
            StatusMessage = "已取消导入。";
            return;
        }

        try
        {
            ClipboardImportResultDto res = _clipboard.ImportLegacyHistoryFile(filePath);
            ReloadFromRepository();
            StatusMessage = $"已导入 {res.Imported} 条记录（跳过重复/无效 {res.Skipped} 条，当前共 {res.TotalAfter} 条）。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导入失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleRemoteSyncAsync()
    {
        if (IsRemoteConnected)
        {
            await _clipboard.DisconnectRemoteAsync();
            StatusMessage = "已断开远端剪贴板同步，切回本地模式。";
            return;
        }

        string url = (RemoteHostUrl ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            StatusMessage = "请输入主机地址（例如 http://10.240.0.2:7080）。";
            return;
        }

        _services.SettingsStore.Current.Network.RemoteHostUrl = url;
        _services.SettingsStore.Save(_services.SettingsStore.Current);

        try
        {
            await _clipboard.ConnectRemoteAsync(url);
        }
        catch (Exception ex)
        {
            StatusMessage = $"连接远端主机失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveMpvPath()
    {
        _services.SettingsStore.Current.Video.MpvPath = (MpvPathInput ?? string.Empty).Trim();
        _services.SettingsStore.Save(_services.SettingsStore.Current);
        UpdateMpvHint();
        StatusMessage = "已保存 MPV 路径设置。";
    }

    private void UpdateMpvHint()
    {
        string? resolved = DesktopMpvLauncher.ResolveMpvExecutable(MpvPathInput);
        MpvDetectedHint = resolved is not null
            ? $"当前可用 MPV: {resolved}（将完整保留用户 mpv.conf）"
            : "尚未自动检测到 mpv，可留空走 PATH 或手动填写 mpv.exe 完整路径";
    }

    private async Task PollSystemClipboardAsync()
    {
        if (!AutoWatchSystemClipboard || _services.ReadTextFromClipboardAsync is null)
            return;

        try
        {
            string? raw = await _services.ReadTextFromClipboardAsync();
            if (string.IsNullOrWhiteSpace(raw))
                return;

            string trimmed = raw.Trim();
            if (trimmed.Length > 20_000)
                return;
            if (string.Equals(trimmed, _lastSeenSystemClipboard, StringComparison.Ordinal) ||
                string.Equals(trimmed, _lastWrittenByApp, StringComparison.Ordinal))
                return;

            _lastSeenSystemClipboard = trimmed;
            _clipboard.AddOrBump(trimmed, null, _services.SettingsStore.Current.DeviceName);
            StatusMessage = $"已自动同步系统剪贴板（{trimmed.Length} 字）。";
        }
        catch
        {
            // Ignore transient OS clipboard lock errors
        }
    }

    private async Task PlayEntryInMpvAsync(ClipboardEntryViewModel entry)
    {
        if (string.IsNullOrWhiteSpace(entry.StreamInfo.Url))
            return;

        string title = !string.IsNullOrWhiteSpace(entry.Note)
            ? entry.Note
            : entry.IsDouyin ? "抖音直播" : "网络视频流";

        (bool ok, string msg) = await _services.MpvLauncher.LaunchAsync(new MpvLaunchRequest(entry.StreamInfo.Url, Title: title));
        StatusMessage = ok ? $"▶ {msg}" : $"⚠ {msg}";
    }

    private void CopyEntry(ClipboardEntryViewModel entry)
    {
        _lastWrittenByApp = entry.Text.Trim();
        _lastSeenSystemClipboard = _lastWrittenByApp;
        _services.CopyTextToClipboard?.Invoke(entry.Text);
        StatusMessage = "✅ 已复制到系统剪贴板。";
    }

    private void TogglePinEntry(ClipboardEntryViewModel entry)
    {
        _clipboard.TogglePin(entry.Id, !entry.IsPinned);
    }

    private void DeleteEntry(ClipboardEntryViewModel entry)
    {
        _clipboard.Delete(entry.Id);
        StatusMessage = "已删除记录。";
    }

    private void OnServiceMutated(ClipboardItem _) => Dispatcher.UIThread.Post(ReloadFromRepository);
    private void OnServiceDeleted(string[] _) => Dispatcher.UIThread.Post(ReloadFromRepository);
    private void OnServiceSnapshot(List<ClipboardItem> _) => Dispatcher.UIThread.Post(ReloadFromRepository);

    private void OnSyncStateChanged(ClipboardSyncState state, string? detail)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsRemoteConnected = state == ClipboardSyncState.Connected;
            (SyncBadgeText, SyncBadgeBackground) = state switch
            {
                ClipboardSyncState.Connected => (detail ?? "已连接远端主机", "#14532D"),
                ClipboardSyncState.Connecting => (detail ?? "正在连接...", "#78350F"),
                _ => ("本地 / 内嵌 Host", "#1E293B")
            };
            if (!string.IsNullOrWhiteSpace(detail))
                StatusMessage = detail;
        });
    }

    private void ReloadFromRepository()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<ClipboardItem> items = _clipboard.GetAll();
        _allEntries.Clear();
        foreach (ClipboardItem item in items)
        {
            _allEntries.Add(new ClipboardEntryViewModel(
                item, now,
                PlayEntryInMpvAsync,
                CopyEntry,
                TogglePinEntry,
                DeleteEntry));
        }

        UpdateExpiredMetrics();
        ApplyFilter();
    }

    private void RefreshExpiryCountdowns()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (ClipboardEntryViewModel vm in _allEntries)
            vm.RefreshStreamVisuals(now);
        UpdateExpiredMetrics();
        if (SelectedFilter is "有效中" or "已过期")
            ApplyFilter();
    }

    private void UpdateExpiredMetrics()
    {
        int expired = 0;
        foreach (ClipboardEntryViewModel vm in _allEntries)
        {
            if (vm.IsExpired)
                expired++;
        }
        ExpiredCount = expired;
        HasExpiredItems = expired > 0;
        CleanExpiredButtonText = $"清理已过期 ({expired})";
    }

    private void ApplyFilter()
    {
        string q = (SearchQuery ?? string.Empty).Trim();
        FilteredItems.Clear();

        foreach (ClipboardEntryViewModel vm in _allEntries)
        {
            bool matchFilter = SelectedFilter switch
            {
                "直播/视频流" => vm.IsMedia,
                "有效中" => vm.HasExpiry && !vm.IsExpired,
                "已过期" => vm.IsExpired,
                "已置顶" => vm.IsPinned,
                _ => true
            };
            if (!matchFilter)
                continue;

            if (q.Length > 0 &&
                !vm.Text.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(vm.Note?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;

            FilteredItems.Add(vm);
        }

        CountSummaryText = FilteredItems.Count == _allEntries.Count
            ? $"共 {_allEntries.Count} 条记录"
            : $"显示 {FilteredItems.Count} / 共 {_allEntries.Count} 条";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _countdownTimer.Stop();
        _autoWatchTimer.Stop();
        _clipboard.ItemUpserted -= OnServiceMutated;
        _clipboard.ItemsDeleted -= OnServiceDeleted;
        _clipboard.SnapshotReplaced -= OnServiceSnapshot;
        _clipboard.SyncStateChanged -= OnSyncStateChanged;
    }
}
