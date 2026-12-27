using System.Globalization;
using System.Text.Json;
using Homealo.Core;
using Microsoft.Data.Sqlite;

namespace Homealo.Games.Xiangqi;

/// <summary>
/// SQLite WAL repository storing single-player Xiangqi game saves across all three modes (Normal/SemiBlind/FullBlind).
/// </summary>
public sealed class XiangqiSaveRepository
{
    private readonly HomealoDatabase _database;
    private readonly Lock _gate = new();

    public XiangqiSaveRepository(HomealoDatabase database)
    {
        _database = database;
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS xiangqi_saves (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    mode TEXT NOT NULL,
                    ai_level INTEGER NOT NULL,
                    move_count INTEGER NOT NULL,
                    is_over INTEGER NOT NULL DEFAULT 0,
                    winner INTEGER NOT NULL DEFAULT 0,
                    reason TEXT NOT NULL DEFAULT '',
                    saved_at_utc TEXT NOT NULL,
                    payload_json TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_xiangqi_saves_time ON xiangqi_saves(saved_at_utc DESC);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public XiangqiSaveSummary SaveGame(XiangqiSavePayload payload, string? customTitle = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.History.Count == 0)
            throw new ArgumentException("存档历史不能为空", nameof(payload));

        XiangqiSnapshot latest = payload.History[^1];
        string id = Guid.NewGuid().ToString("N")[..12];
        DateTimeOffset now = DateTimeOffset.UtcNow;
        int moveCount = Math.Max(0, payload.History.Count - 1);
        string modeLabel = payload.Mode switch
        {
            XiangqiMode.Normal => "普通象棋",
            XiangqiMode.SemiBlind => "半盲揭棋",
            _ => "全随机盲棋"
        };
        string title = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle.Trim()
            : $"{modeLabel} · Lv.{payload.AiLevel} · {moveCount}手";

        string json = JsonSerializer.Serialize(payload, XiangqiJsonContext.Default.XiangqiSavePayload);

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO xiangqi_saves (
                    id, title, mode, ai_level, move_count, is_over, winner, reason, saved_at_utc, payload_json
                ) VALUES (
                    $id, $title, $mode, $lv, $moves, $over, $winner, $reason, $ts, $json
                );
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$mode", payload.Mode.ToString());
            cmd.Parameters.AddWithValue("$lv", payload.AiLevel);
            cmd.Parameters.AddWithValue("$moves", moveCount);
            cmd.Parameters.AddWithValue("$over", latest.IsOver ? 1 : 0);
            cmd.Parameters.AddWithValue("$winner", latest.Winner);
            cmd.Parameters.AddWithValue("$reason", latest.Reason ?? string.Empty);
            cmd.Parameters.AddWithValue("$ts", now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$json", json);
            cmd.ExecuteNonQuery();
        }

        return new XiangqiSaveSummary(id, title, payload.Mode, payload.AiLevel, moveCount, latest.IsOver, latest.Winner, latest.Reason ?? string.Empty, now);
    }

    public List<XiangqiSaveSummary> ListSaves()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, title, mode, ai_level, move_count, is_over, winner, reason, saved_at_utc
                FROM xiangqi_saves
                ORDER BY saved_at_utc DESC;
                """;

            var list = new List<XiangqiSaveSummary>();
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                XiangqiMode mode = Enum.TryParse(r.GetString(2), out XiangqiMode parsed) ? parsed : XiangqiMode.SemiBlind;
                DateTimeOffset ts = DateTimeOffset.TryParse(r.GetString(8), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dt)
                    ? dt
                    : DateTimeOffset.UtcNow;
                list.Add(new XiangqiSaveSummary(
                    r.GetString(0),
                    r.GetString(1),
                    mode,
                    r.GetInt32(3),
                    r.GetInt32(4),
                    r.GetInt32(5) != 0,
                    r.GetInt32(6),
                    r.GetString(7),
                    ts));
            }
            return list;
        }
    }

    public XiangqiSavePayload? LoadSave(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM xiangqi_saves WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);

            object? scalar = cmd.ExecuteScalar();
            if (scalar is not string json || string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize(json, XiangqiJsonContext.Default.XiangqiSavePayload);
        }
    }

    public bool DeleteSave(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM xiangqi_saves WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }
}
