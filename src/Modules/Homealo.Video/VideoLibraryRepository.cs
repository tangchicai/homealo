using System.Globalization;
using System.Text.Json;
using Homealo.Core;
using Microsoft.Data.Sqlite;

namespace Homealo.Video;

/// <summary>
/// SQLite WAL repository storing local video library metadata index and cross-device watch progress.
/// </summary>
public sealed class VideoLibraryRepository
{
    private readonly HomealoDatabase _database;
    private readonly Lock _gate = new();

    public VideoLibraryRepository(HomealoDatabase database)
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
                CREATE TABLE IF NOT EXISTS video_items (
                    id TEXT PRIMARY KEY,
                    progress_key TEXT NOT NULL,
                    source_kind TEXT NOT NULL,
                    library_root_name TEXT NOT NULL,
                    relative_path TEXT NOT NULL,
                    parent_relative_path TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    extension TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    last_modified_utc TEXT NOT NULL,
                    clean_title TEXT NOT NULL,
                    series_title TEXT,
                    season_number INTEGER,
                    episode_number INTEGER,
                    year INTEGER,
                    plot TEXT,
                    rating REAL,
                    is_series_episode INTEGER NOT NULL DEFAULT 0,
                    is_junk INTEGER NOT NULL DEFAULT 0,
                    tags_json TEXT NOT NULL,
                    local_file_path TEXT,
                    poster_local_path TEXT,
                    stream_url TEXT,
                    subtitle_url TEXT,
                    subtitle_name TEXT,
                    poster_url TEXT,
                    subtitles_json TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_video_items_progress_key ON video_items(progress_key);
                CREATE INDEX IF NOT EXISTS idx_video_items_series ON video_items(series_title);

                CREATE TABLE IF NOT EXISTS video_progress (
                    progress_key TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    series_title TEXT,
                    season_number INTEGER,
                    episode_number INTEGER,
                    item_id TEXT,
                    media_url TEXT,
                    position_seconds REAL NOT NULL DEFAULT 0,
                    duration_seconds REAL NOT NULL DEFAULT 0,
                    is_watched INTEGER NOT NULL DEFAULT 0,
                    mpv_played_at_utc TEXT,
                    updated_at_utc TEXT NOT NULL,
                    source_device TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_video_progress_updated ON video_progress(updated_at_utc DESC);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public void ReplaceLocalItems(IReadOnlyList<VideoItem> items)
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();

            using (SqliteCommand del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM video_items WHERE source_kind = $kind;";
                del.Parameters.AddWithValue("$kind", VideoSourceKind.Local.ToString());
                del.ExecuteNonQuery();
            }

            using SqliteCommand ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO video_items (
                    id, progress_key, source_kind, library_root_name, relative_path, parent_relative_path,
                    file_name, extension, kind, size_bytes, last_modified_utc, clean_title, series_title,
                    season_number, episode_number, year, plot, rating, is_series_episode, is_junk,
                    tags_json, local_file_path, poster_local_path, stream_url, subtitle_url, subtitle_name,
                    poster_url, subtitles_json
                ) VALUES (
                    $id, $pk, $sk, $root, $rel, $parentRel,
                    $fn, $ext, $kind, $size, $mtime, $clean, $series,
                    $season, $ep, $year, $plot, $rating, $isEp, $isJunk,
                    $tags, $localPath, $posterLocal, $streamUrl, $subUrl, $subName,
                    $posterUrl, $subs
                );
                """;

            foreach (VideoItem item in items)
            {
                ins.Parameters.Clear();
                ins.Parameters.AddWithValue("$id", item.Id);
                ins.Parameters.AddWithValue("$pk", item.ProgressKey);
                ins.Parameters.AddWithValue("$sk", item.SourceKind.ToString());
                ins.Parameters.AddWithValue("$root", item.LibraryRootName);
                ins.Parameters.AddWithValue("$rel", item.RelativePath);
                ins.Parameters.AddWithValue("$parentRel", item.ParentRelativePath);
                ins.Parameters.AddWithValue("$fn", item.FileName);
                ins.Parameters.AddWithValue("$ext", item.Extension);
                ins.Parameters.AddWithValue("$kind", item.Kind.ToString());
                ins.Parameters.AddWithValue("$size", item.SizeBytes);
                ins.Parameters.AddWithValue("$mtime", item.LastModifiedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                ins.Parameters.AddWithValue("$clean", item.CleanTitle);
                ins.Parameters.AddWithValue("$series", (object?)item.SeriesTitle ?? DBNull.Value);
                ins.Parameters.AddWithValue("$season", (object?)item.SeasonNumber ?? DBNull.Value);
                ins.Parameters.AddWithValue("$ep", (object?)item.EpisodeNumber ?? DBNull.Value);
                ins.Parameters.AddWithValue("$year", (object?)item.Year ?? DBNull.Value);
                ins.Parameters.AddWithValue("$plot", (object?)item.Plot ?? DBNull.Value);
                ins.Parameters.AddWithValue("$rating", (object?)item.Rating ?? DBNull.Value);
                ins.Parameters.AddWithValue("$isEp", item.IsSeriesEpisode ? 1 : 0);
                ins.Parameters.AddWithValue("$isJunk", item.IsJunk ? 1 : 0);
                ins.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(item.Tags, VideoJsonContext.Default.VideoMediaTags));
                ins.Parameters.AddWithValue("$localPath", (object?)item.LocalFilePath ?? DBNull.Value);
                ins.Parameters.AddWithValue("$posterLocal", (object?)item.PosterLocalPath ?? DBNull.Value);
                ins.Parameters.AddWithValue("$streamUrl", (object?)item.StreamUrl ?? DBNull.Value);
                ins.Parameters.AddWithValue("$subUrl", (object?)item.SubtitleUrl ?? DBNull.Value);
                ins.Parameters.AddWithValue("$subName", (object?)item.SubtitleName ?? DBNull.Value);
                ins.Parameters.AddWithValue("$posterUrl", (object?)item.PosterUrl ?? DBNull.Value);
                ins.Parameters.AddWithValue("$subs", JsonSerializer.Serialize(item.Subtitles, VideoJsonContext.Default.VideoSubtitleTrackArray));
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public List<VideoItem> GetLocalItems()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM video_items WHERE source_kind = $kind ORDER BY relative_path ASC;";
            cmd.Parameters.AddWithValue("$kind", VideoSourceKind.Local.ToString());

            var list = new List<VideoItem>();
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadVideoItem(reader));
            return list;
        }
    }

    public VideoItem? GetLocalItemById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM video_items WHERE id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", id);

            using SqliteDataReader reader = cmd.ExecuteReader();
            return reader.Read() ? ReadVideoItem(reader) : null;
        }
    }

    public void UpdatePosterPath(string itemId, string posterLocalPath, string posterUrl)
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE video_items SET poster_local_path = $pl, poster_url = $pu WHERE id = $id;";
            cmd.Parameters.AddWithValue("$pl", posterLocalPath);
            cmd.Parameters.AddWithValue("$pu", posterUrl);
            cmd.Parameters.AddWithValue("$id", itemId);
            cmd.ExecuteNonQuery();
        }
    }

    public VideoProgressRecord UpsertProgress(VideoProgressUpsertRequest req, string defaultDevice = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(req.ProgressKey);

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            VideoProgressRecord? existing = ReadProgressByKey(conn, req.ProgressKey);
            DateTimeOffset now = DateTimeOffset.UtcNow;

            double pos = req.PositionSeconds > 0
                ? req.PositionSeconds
                : req.IsWatched is false ? 0 : (existing?.PositionSeconds ?? 0);
            double dur = req.DurationSeconds > 0
                ? req.DurationSeconds
                : existing?.DurationSeconds ?? 0;

            bool isWatched = req.IsWatched ?? VideoProgressRecord.ComputeWatched(pos, dur, existing?.IsWatched ?? false);
            DateTimeOffset? mpvPlayedAt = req.MarkMpvPlayed ? now : existing?.MpvPlayedAtUtc;

            var record = new VideoProgressRecord
            {
                ProgressKey = req.ProgressKey,
                Title = !string.IsNullOrWhiteSpace(req.Title) ? req.Title.Trim() : existing?.Title ?? req.ProgressKey,
                SeriesTitle = !string.IsNullOrWhiteSpace(req.SeriesTitle) ? req.SeriesTitle.Trim() : existing?.SeriesTitle,
                SeasonNumber = req.SeasonNumber ?? existing?.SeasonNumber,
                EpisodeNumber = req.EpisodeNumber ?? existing?.EpisodeNumber,
                ItemId = !string.IsNullOrWhiteSpace(req.ItemId) ? req.ItemId : existing?.ItemId,
                MediaUrl = !string.IsNullOrWhiteSpace(req.MediaUrl) ? req.MediaUrl : existing?.MediaUrl,
                PositionSeconds = pos,
                DurationSeconds = dur,
                IsWatched = isWatched,
                MpvPlayedAtUtc = mpvPlayedAt,
                UpdatedAtUtc = now,
                SourceDevice = !string.IsNullOrWhiteSpace(req.SourceDevice) ? req.SourceDevice.Trim() : defaultDevice
            };

            WriteProgress(conn, record);
            return record;
        }
    }

    public void MergeRemoteProgressSnapshot(IReadOnlyList<VideoProgressRecord> records)
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteTransaction tx = conn.BeginTransaction();
            foreach (VideoProgressRecord incoming in records)
            {
                if (string.IsNullOrWhiteSpace(incoming.ProgressKey))
                    continue;
                VideoProgressRecord? existing = ReadProgressByKey(conn, incoming.ProgressKey, tx);
                if (existing is null || incoming.UpdatedAtUtc >= existing.UpdatedAtUtc)
                    WriteProgress(conn, incoming, tx);
            }
            tx.Commit();
        }
    }

    public List<VideoProgressRecord> GetAllProgress()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM video_progress ORDER BY updated_at_utc DESC;";

            var list = new List<VideoProgressRecord>();
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                list.Add(ReadProgressRecord(reader));
            return list;
        }
    }

    public VideoProgressRecord? GetProgress(string progressKey)
    {
        if (string.IsNullOrWhiteSpace(progressKey))
            return null;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            return ReadProgressByKey(conn, progressKey);
        }
    }

    public bool DeleteProgress(string progressKey)
    {
        if (string.IsNullOrWhiteSpace(progressKey))
            return false;

        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM video_progress WHERE progress_key = $pk;";
            cmd.Parameters.AddWithValue("$pk", progressKey);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public int ClearAllProgress()
    {
        lock (_gate)
        {
            using SqliteConnection conn = _database.OpenConnection();
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM video_progress;";
            return cmd.ExecuteNonQuery();
        }
    }

    private static VideoProgressRecord? ReadProgressByKey(SqliteConnection conn, string progressKey, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT * FROM video_progress WHERE progress_key = $pk LIMIT 1;";
        cmd.Parameters.AddWithValue("$pk", progressKey);
        using SqliteDataReader reader = cmd.ExecuteReader();
        return reader.Read() ? ReadProgressRecord(reader) : null;
    }

    private static void WriteProgress(SqliteConnection conn, VideoProgressRecord record, SqliteTransaction? tx = null)
    {
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO video_progress (
                progress_key, title, series_title, season_number, episode_number, item_id, media_url,
                position_seconds, duration_seconds, is_watched, mpv_played_at_utc, updated_at_utc, source_device
            ) VALUES (
                $pk, $title, $series, $season, $ep, $itemId, $mediaUrl,
                $pos, $dur, $watched, $mpvAt, $updated, $device
            );
            """;
        cmd.Parameters.AddWithValue("$pk", record.ProgressKey);
        cmd.Parameters.AddWithValue("$title", record.Title);
        cmd.Parameters.AddWithValue("$series", (object?)record.SeriesTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$season", (object?)record.SeasonNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ep", (object?)record.EpisodeNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$itemId", (object?)record.ItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mediaUrl", (object?)record.MediaUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pos", record.PositionSeconds);
        cmd.Parameters.AddWithValue("$dur", record.DurationSeconds);
        cmd.Parameters.AddWithValue("$watched", record.IsWatched ? 1 : 0);
        cmd.Parameters.AddWithValue("$mpvAt", record.MpvPlayedAtUtc is { } mpv ? mpv.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.Parameters.AddWithValue("$updated", record.UpdatedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$device", record.SourceDevice);
        cmd.ExecuteNonQuery();
    }

    private static VideoItem ReadVideoItem(SqliteDataReader r)
    {
        string? localPoster = r.IsDBNull(22) ? null : r.GetString(22);
        string? posterUrl = r.IsDBNull(26) ? null : r.GetString(26);

        VideoMediaTags tags;
        try { tags = JsonSerializer.Deserialize(r.GetString(20), VideoJsonContext.Default.VideoMediaTags) ?? VideoMediaTags.Empty; }
        catch { tags = VideoMediaTags.Empty; }

        VideoSubtitleTrack[] subs;
        try { subs = JsonSerializer.Deserialize(r.GetString(27), VideoJsonContext.Default.VideoSubtitleTrackArray) ?? []; }
        catch { subs = []; }

        // Restore local subtitle paths from directory when deserialized (since LocalPath is [JsonIgnore])
        string? localFile = r.IsDBNull(21) ? null : r.GetString(21);
        if (!string.IsNullOrWhiteSpace(localFile) && subs.Length > 0)
        {
            string? dir = Path.GetDirectoryName(localFile);
            if (!string.IsNullOrEmpty(dir))
            {
                for (int i = 0; i < subs.Length; i++)
                {
                    string direct = Path.Combine(dir, subs[i].FileName);
                    if (File.Exists(direct))
                    {
                        subs[i] = subs[i] with { LocalPath = direct };
                        continue;
                    }
                    foreach (string subFolder in new[] { "Subs", "Subtitles", "字幕" })
                    {
                        string nested = Path.Combine(dir, subFolder, subs[i].FileName);
                        if (File.Exists(nested))
                        {
                            subs[i] = subs[i] with { LocalPath = nested };
                            break;
                        }
                    }
                }
            }
        }

        return new VideoItem
        {
            Id = r.GetString(0),
            ProgressKey = r.GetString(1),
            SourceKind = Enum.TryParse(r.GetString(2), out VideoSourceKind sk) ? sk : VideoSourceKind.Local,
            LibraryRootName = r.GetString(3),
            RelativePath = r.GetString(4),
            ParentRelativePath = r.GetString(5),
            FileName = r.GetString(6),
            Extension = r.GetString(7),
            Kind = Enum.TryParse(r.GetString(8), out MediaEntryKind mk) ? mk : MediaEntryKind.Video,
            SizeBytes = r.GetInt64(9),
            LastModifiedUtc = DateTimeOffset.TryParse(r.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dt) ? dt : DateTimeOffset.MinValue,
            CleanTitle = r.GetString(11),
            SeriesTitle = r.IsDBNull(12) ? null : r.GetString(12),
            SeasonNumber = r.IsDBNull(13) ? null : r.GetInt32(13),
            EpisodeNumber = r.IsDBNull(14) ? null : r.GetInt32(14),
            Year = r.IsDBNull(15) ? null : r.GetInt32(15),
            Plot = r.IsDBNull(16) ? null : r.GetString(16),
            Rating = r.IsDBNull(17) ? null : r.GetDouble(17),
            IsSeriesEpisode = r.GetInt32(18) != 0,
            IsJunk = r.GetInt32(19) != 0,
            Tags = tags,
            LocalFilePath = localFile,
            PosterLocalPath = localPoster,
            HasPoster = !string.IsNullOrWhiteSpace(localPoster) || !string.IsNullOrWhiteSpace(posterUrl),
            StreamUrl = r.IsDBNull(23) ? null : r.GetString(23),
            SubtitleUrl = r.IsDBNull(24) ? null : r.GetString(24),
            SubtitleName = r.IsDBNull(25) ? null : r.GetString(25),
            PosterUrl = posterUrl,
            Subtitles = subs
        };
    }

    private static VideoProgressRecord ReadProgressRecord(SqliteDataReader r) => new()
    {
        ProgressKey = r.GetString(0),
        Title = r.GetString(1),
        SeriesTitle = r.IsDBNull(2) ? null : r.GetString(2),
        SeasonNumber = r.IsDBNull(3) ? null : r.GetInt32(3),
        EpisodeNumber = r.IsDBNull(4) ? null : r.GetInt32(4),
        ItemId = r.IsDBNull(5) ? null : r.GetString(5),
        MediaUrl = r.IsDBNull(6) ? null : r.GetString(6),
        PositionSeconds = r.GetDouble(7),
        DurationSeconds = r.GetDouble(8),
        IsWatched = r.GetInt32(9) != 0,
        MpvPlayedAtUtc = !r.IsDBNull(10) && DateTimeOffset.TryParse(r.GetString(10), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset mpvAt) ? mpvAt : null,
        UpdatedAtUtc = DateTimeOffset.TryParse(r.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset upd) ? upd : DateTimeOffset.UtcNow,
        SourceDevice = r.GetString(12)
    };
}
