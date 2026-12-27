using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Homealo.Core;
using Microsoft.Data.Sqlite;

namespace Homealo.Clipboard;

/// <summary>
/// SQLite WAL-backed clipboard history repository with auto-dedup bump-to-top, pinning,
/// expired stream cleanup, and 100% compatible legacy history.json import/export.
/// </summary>
public sealed class ClipboardRepository
{
    public const int MaxTextLength = 100_000;
    public const int MaxNoteLength = 120;

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly ClipboardJsonContext ExportJsonContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
    private readonly HomealoDatabase _database;
    private readonly Lock _gate = new();

    public ClipboardRepository(HomealoDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        _database.EnsureBaseSchema();
        using SqliteConnection conn = _database.OpenConnection();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS clipboard_items (
                id TEXT PRIMARY KEY,
                text TEXT NOT NULL,
                note TEXT NULL,
                created_at_utc TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                source_device TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_clipboard_sort
                ON clipboard_items (is_pinned DESC, updated_at_utc DESC);
            """;
        cmd.ExecuteNonQuery();
    }

    public List<ClipboardItem> GetAll()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, text, note, created_at_utc, updated_at_utc, source_device, is_pinned
                FROM clipboard_items
                ORDER BY is_pinned DESC, updated_at_utc DESC;
                """;
            var list = new List<ClipboardItem>();
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadItem(reader));
            return list;
        }
    }

    public ClipboardItem AddOrBump(string rawText, string? rawNote = null, string? sourceDevice = null, DateTimeOffset? nowUtc = null)
    {
        string text = (rawText ?? string.Empty).Trim();
        if (text.Length == 0)
            throw new ArgumentException("请输入要保存的内容。", nameof(rawText));
        if (text.Length > MaxTextLength)
            throw new ArgumentException($"内容过长（最多 {MaxTextLength} 字）。", nameof(rawText));

        string? note = NormalizeNote(rawNote);
        string device = string.IsNullOrWhiteSpace(sourceDevice) ? Environment.MachineName : sourceDevice.Trim();
        DateTimeOffset now = (nowUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();

            // Check existing exact text for auto-dedup bump-to-top
            ClipboardItem? existing = FindByExactText(conn, tx, text);
            bool pinned = existing?.IsPinned ?? false;
            string? effectiveNote = note ?? existing?.Note;
            string id = existing?.Id ?? Guid.NewGuid().ToString("N");
            DateTimeOffset created = existing?.CreatedAtUtc ?? now;

            if (existing is not null)
            {
                using SqliteCommand del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM clipboard_items WHERE text = $text;";
                del.Parameters.AddWithValue("$text", text);
                del.ExecuteNonQuery();
            }

            var item = new ClipboardItem(id, text, effectiveNote, created, now, device, pinned);
            InsertItem(conn, tx, item);
            tx.Commit();
            return item;
        }
    }

    public ClipboardItem? TogglePin(string id, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE clipboard_items SET is_pinned = $pin WHERE id = $id;";
            cmd.Parameters.AddWithValue("$pin", isPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteNonQuery() == 0)
                return null;

            return FindById(conn, null, id);
        }
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM clipboard_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public int DeleteMany(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var unique = new HashSet<string>(ids.Where(static s => !string.IsNullOrWhiteSpace(s)), StringComparer.Ordinal);
        if (unique.Count == 0)
            return 0;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            int removed = 0;
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM clipboard_items WHERE id = $id;";
            SqliteParameter pId = cmd.Parameters.Add("$id", SqliteType.Text);
            foreach (string id in unique)
            {
                pId.Value = id;
                removed += cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return removed;
        }
    }

    public (int RemovedCount, string[] RemovedIds) DeleteExpired(DateTimeOffset? nowUtc = null)
    {
        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        List<ClipboardItem> all = GetAll();
        var expiredIds = new List<string>();
        foreach (ClipboardItem item in all)
        {
            if (StreamLinkAnalyzer.Analyze(item.Text, now).IsExpired)
                expiredIds.Add(item.Id);
        }

        if (expiredIds.Count == 0)
            return (0, []);

        int removed = DeleteMany(expiredIds);
        return (removed, [.. expiredIds]);
    }

    public void ReplaceWithRemoteSnapshot(IReadOnlyList<ClipboardItem> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            using (SqliteCommand clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM clipboard_items;";
                clear.ExecuteNonQuery();
            }

            foreach (ClipboardItem item in snapshot)
                InsertItem(conn, tx, item);

            tx.Commit();
        }
    }

    public void UpsertRemoteItem(ClipboardItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            using (SqliteCommand del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM clipboard_items WHERE id = $id OR text = $text;";
                del.Parameters.AddWithValue("$id", item.Id);
                del.Parameters.AddWithValue("$text", item.Text);
                del.ExecuteNonQuery();
            }
            InsertItem(conn, tx, item);
            tx.Commit();
        }
    }

    public ClipboardImportResultDto ImportLegacyHistoryJsonFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string raw = File.ReadAllText(filePath, Utf8NoBom);
        return ImportLegacyHistoryJson(raw);
    }

    public ClipboardImportResultDto ImportLegacyHistoryJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ClipboardImportResultDto(0, 0, GetAll().Count);

        List<LegacyHistoryJsonItem>? parsed = JsonSerializer.Deserialize(json, ClipboardJsonContext.Default.ListLegacyHistoryJsonItem);
        if (parsed is null || parsed.Count == 0)
            return new ClipboardImportResultDto(0, 0, GetAll().Count);

        return ImportLegacyItems(parsed);
    }

    public ClipboardImportResultDto ImportLegacyItems(IReadOnlyList<LegacyHistoryJsonItem> legacyItems)
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();

            var existingTexts = new HashSet<string>(StringComparer.Ordinal);
            var existingIds = new HashSet<string>(StringComparer.Ordinal);
            using (SqliteCommand scan = conn.CreateCommand())
            {
                scan.Transaction = tx;
                scan.CommandText = "SELECT id, text FROM clipboard_items;";
                using SqliteDataReader reader = scan.ExecuteReader();
                while (reader.Read())
                {
                    existingIds.Add(reader.GetString(0));
                    existingTexts.Add(reader.GetString(1));
                }
            }

            int imported = 0;
            int skipped = 0;

            foreach (LegacyHistoryJsonItem raw in legacyItems)
            {
                string text = (raw.Text ?? string.Empty).Trim();
                if (text.Length == 0 || text.Length > MaxTextLength || !existingTexts.Add(text))
                {
                    skipped++;
                    continue;
                }

                string id = !string.IsNullOrWhiteSpace(raw.Id) && existingIds.Add(raw.Id.Trim())
                    ? raw.Id.Trim()
                    : Guid.NewGuid().ToString("N");

                DateTimeOffset created = DateTimeOffset.TryParse(raw.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset dt)
                    ? dt
                    : DateTimeOffset.UtcNow;

                var item = new ClipboardItem(id, text, NormalizeNote(raw.Note), created, created, "history.json", IsPinned: false);
                InsertItem(conn, tx, item);
                imported++;
            }

            tx.Commit();
            return new ClipboardImportResultDto(imported, skipped, existingTexts.Count);
        }
    }

    public string ExportLegacyHistoryJson()
    {
        List<ClipboardItem> all = GetAll();
        var legacy = new List<LegacyHistoryJsonItem>(all.Count);
        foreach (ClipboardItem item in all)
        {
            legacy.Add(new LegacyHistoryJsonItem
            {
                Id = item.Id,
                Text = item.Text,
                Note = item.Note,
                CreatedAt = item.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture)
            });
        }
        return JsonSerializer.Serialize(legacy, ExportJsonContext.ListLegacyHistoryJsonItem);
    }

    private static string? NormalizeNote(string? rawNote)
    {
        if (string.IsNullOrWhiteSpace(rawNote))
            return null;
        string trimmed = rawNote.Trim();
        return trimmed.Length > MaxNoteLength ? trimmed.Substring(0, MaxNoteLength) : trimmed;
    }

    private static ClipboardItem? FindByExactText(SqliteConnection conn, SqliteTransaction tx, string text)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, text, note, created_at_utc, updated_at_utc, source_device, is_pinned
            FROM clipboard_items WHERE text = $text LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$text", text);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    private static ClipboardItem? FindById(SqliteConnection conn, SqliteTransaction? tx, string id)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, text, note, created_at_utc, updated_at_utc, source_device, is_pinned
            FROM clipboard_items WHERE id = $id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadItem(reader) : null;
    }

    private static void InsertItem(SqliteConnection conn, SqliteTransaction tx, ClipboardItem item)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO clipboard_items (id, text, note, created_at_utc, updated_at_utc, source_device, is_pinned)
            VALUES ($id, $text, $note, $created, $updated, $device, $pinned);
            """;
        cmd.Parameters.AddWithValue("$id", item.Id);
        cmd.Parameters.AddWithValue("$text", item.Text);
        cmd.Parameters.AddWithValue("$note", item.Note is null ? DBNull.Value : item.Note);
        cmd.Parameters.AddWithValue("$created", item.CreatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$updated", item.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$device", item.SourceDevice);
        cmd.Parameters.AddWithValue("$pinned", item.IsPinned ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private static ClipboardItem ReadItem(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Text: reader.GetString(1),
        Note: reader.IsDBNull(2) ? null : reader.GetString(2),
        CreatedAtUtc: DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        UpdatedAtUtc: DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        SourceDevice: reader.GetString(5),
        IsPinned: reader.GetInt64(6) != 0);
}
