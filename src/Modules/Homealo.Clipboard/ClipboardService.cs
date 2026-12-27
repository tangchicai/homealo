namespace Homealo.Clipboard;

/// <summary>
/// Thread-safe domain service combining local SQLite persistence, broadcast events for Host/UI,
/// and optional remote WebSocket synchronization.
/// </summary>
public sealed class ClipboardService : IAsyncDisposable
{
    private readonly ClipboardRepository _repository;
    private readonly ClipboardSyncClient _syncClient = new();
    private bool _disposed;

    public ClipboardRepository Repository => _repository;
    public ClipboardSyncState RemoteSyncState => _syncClient.State;
    public bool IsConnectedToRemote => _syncClient.State == ClipboardSyncState.Connected;

    public event Action<ClipboardItem>? ItemUpserted;
    public event Action<string[]>? ItemsDeleted;
    public event Action<List<ClipboardItem>>? SnapshotReplaced;
    public event Action<ClipboardSyncState, string?>? SyncStateChanged;

    public ClipboardService(ClipboardRepository repository)
    {
        _repository = repository;

        _syncClient.StateChanged += (state, msg) => SyncStateChanged?.Invoke(state, msg);
        _syncClient.SnapshotReceived += list =>
        {
            _repository.ReplaceWithRemoteSnapshot(list);
            SnapshotReplaced?.Invoke(_repository.GetAll());
        };
        _syncClient.ItemUpserted += item =>
        {
            _repository.UpsertRemoteItem(item);
            ItemUpserted?.Invoke(item);
        };
        _syncClient.ItemsDeleted += ids =>
        {
            _repository.DeleteMany(ids);
            ItemsDeleted?.Invoke(ids);
        };
    }

    public List<ClipboardItem> GetAll() => _repository.GetAll();

    public ClipboardItem AddOrBump(string text, string? note = null, string? sourceDevice = null, DateTimeOffset? nowUtc = null)
    {
        string device = string.IsNullOrWhiteSpace(sourceDevice) ? Environment.MachineName : sourceDevice.Trim();
        if (IsConnectedToRemote)
        {
            ClipboardItem optimistic = _repository.AddOrBump(text, note, device, nowUtc);
            ItemUpserted?.Invoke(optimistic);
            _syncClient.SendAdd(optimistic.Text, optimistic.Note, device);
            return optimistic;
        }

        ClipboardItem saved = _repository.AddOrBump(text, note, device, nowUtc);
        ItemUpserted?.Invoke(saved);
        return saved;
    }

    public ClipboardItem? TogglePin(string id, bool isPinned)
    {
        ClipboardItem? updated = _repository.TogglePin(id, isPinned);
        if (updated is not null)
        {
            ItemUpserted?.Invoke(updated);
            if (IsConnectedToRemote)
                _syncClient.SendTogglePin(id, isPinned);
        }
        return updated;
    }

    public bool Delete(string id)
    {
        bool removed = _repository.Delete(id);
        if (removed)
        {
            ItemsDeleted?.Invoke([id]);
            if (IsConnectedToRemote)
                _syncClient.SendDelete(id);
        }
        return removed;
    }

    public int DeleteMany(string[] ids)
    {
        int removed = _repository.DeleteMany(ids);
        if (removed > 0)
        {
            ItemsDeleted?.Invoke(ids);
            if (IsConnectedToRemote)
                _syncClient.SendDeleteMany(ids);
        }
        return removed;
    }

    public (int RemovedCount, string[] RemovedIds) DeleteExpired(DateTimeOffset? nowUtc = null)
    {
        (int count, string[] ids) = _repository.DeleteExpired(nowUtc);
        if (count > 0)
        {
            ItemsDeleted?.Invoke(ids);
            if (IsConnectedToRemote)
                _syncClient.SendDeleteMany(ids);
        }
        return (count, ids);
    }

    public ClipboardImportResultDto ImportLegacyHistoryFile(string filePath)
    {
        ClipboardImportResultDto result = _repository.ImportLegacyHistoryJsonFile(filePath);
        if (result.Imported > 0)
            SnapshotReplaced?.Invoke(_repository.GetAll());
        return result;
    }

    public ClipboardImportResultDto ImportLegacyItems(IReadOnlyList<LegacyHistoryJsonItem> items)
    {
        ClipboardImportResultDto result = _repository.ImportLegacyItems(items);
        if (result.Imported > 0)
            SnapshotReplaced?.Invoke(_repository.GetAll());
        return result;
    }

    public Task ConnectRemoteAsync(string hostUrl, CancellationToken ct = default) =>
        _syncClient.ConnectAsync(hostUrl, ct);

    public Task DisconnectRemoteAsync() =>
        _syncClient.DisconnectAsync();

    public void RequestRemoteRefresh()
    {
        if (IsConnectedToRemote)
            _syncClient.SendRefresh();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _syncClient.DisposeAsync();
    }
}
