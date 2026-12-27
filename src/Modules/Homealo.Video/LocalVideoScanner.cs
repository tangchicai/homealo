namespace Homealo.Video;

/// <summary>
/// Asynchronous local filesystem video library scanner with subtitle pairing (same folder + Subs/),
/// local poster discovery (poster/folder/cover/video-poster), and offline .nfo metadata parsing.
/// </summary>
public sealed class LocalVideoScanner : IVideoSourceProvider
{
    private static readonly string[] FolderPosterStems = ["poster", "folder", "cover", "fanart", "backdrop"];
    private static readonly string[] PosterExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private readonly Func<IReadOnlyList<string>> _directoriesProvider;

    public VideoSourceKind Kind => VideoSourceKind.Local;

    public LocalVideoScanner(Func<IReadOnlyList<string>> directoriesProvider)
    {
        _directoriesProvider = directoriesProvider;
    }

    public Task<List<VideoItem>> LoadItemsAsync(string? relativePath = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanDirectories(_directoriesProvider(), cancellationToken), cancellationToken);

    public static List<VideoItem> ScanDirectories(IReadOnlyList<string> rootDirectories, CancellationToken cancellationToken = default)
    {
        var results = new List<VideoItem>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawRoot in rootDirectories)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;

            string fullRoot;
            try { fullRoot = Path.GetFullPath(rawRoot.Trim()); }
            catch { continue; }

            if (!Directory.Exists(fullRoot) || !seenRoots.Add(fullRoot))
                continue;

            string rootName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(rootName))
                rootName = fullRoot;

            ScanDirectoryRecursive(fullRoot, fullRoot, rootName, parentMarkedJunk: false, results, cancellationToken);
        }

        // Mark same-name junk subfolders (e.g., MovieName/ next to MovieName.mkv that only contains junk/no non-junk video)
        MarkSameNameJunkSubfolders(results);
        return results;
    }

    private static void ScanDirectoryRecursive(
        string rootFullPath,
        string currentDir,
        string rootName,
        bool parentMarkedJunk,
        List<VideoItem> results,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string[] files;
        string[] subDirs;
        try
        {
            files = Directory.GetFiles(currentDir);
            subDirs = Directory.GetDirectories(currentDir);
        }
        catch
        {
            return;
        }

        // Index subtitle files in this directory + optional Subs/Subtitles child folder
        var subtitleMap = IndexSubtitles(currentDir, subDirs, rootFullPath, rootName);

        // Locate directory-level poster and .nfo
        string? folderPoster = FindFolderPoster(currentDir) ?? FindParentFolderPoster(currentDir, rootFullPath);
        NfoMetadata? tvShowNfo = TryReadNfoInDirectory(currentDir, "tvshow.nfo")
            ?? TryReadParentNfo(currentDir, rootFullPath, "tvshow.nfo");
        NfoMetadata? movieNfo = TryReadNfoInDirectory(currentDir, "movie.nfo");

        string? parentFolderName = string.Equals(currentDir, rootFullPath, StringComparison.OrdinalIgnoreCase)
            ? null
            : Path.GetFileName(currentDir);
        string? grandParentFolderName = null;
        if (parentFolderName is not null)
        {
            string? gpDir = Path.GetDirectoryName(currentDir);
            if (!string.IsNullOrEmpty(gpDir) && !string.Equals(gpDir, rootFullPath, StringComparison.OrdinalIgnoreCase))
                grandParentFolderName = Path.GetFileName(gpDir);
        }

        foreach (string filePath in files)
        {
            ct.ThrowIfCancellationRequested();

            string fileName = Path.GetFileName(filePath);
            string ext = MediaTitleParser.GetExtensionNoDot(fileName);
            if (!MediaTitleParser.IsVideoExtension(ext))
                continue;

            FileInfo fi;
            try { fi = new FileInfo(filePath); }
            catch { continue; }

            string relPath = Path.GetRelativePath(rootFullPath, filePath).Replace('\\', '/');
            string parentRelPath = Path.GetDirectoryName(relPath)?.Replace('\\', '/') ?? string.Empty;
            string stem = MediaTitleParser.GetBaseNameNoExt(fileName);

            List<VideoSubtitleTrack> matchedSubs = MatchSubtitles(subtitleMap, stem);
            bool hasSub = matchedSubs.Count > 0;

            ParsedMediaInfo parsed = MediaTitleParser.Parse(fileName, parentFolderName, grandParentFolderName, hasSub);

            // Check per-video .nfo
            NfoMetadata? itemNfo = MediaTitleParser.TryParseNfoFile(Path.Combine(currentDir, stem + ".nfo"));
            NfoMetadata? effectiveNfo = itemNfo ?? (parsed.IsSeriesEpisode ? tvShowNfo : movieNfo);

            // Poster priority: item-specific image / item NFO local thumb > folder poster > parent show poster
            string? posterPath = FindItemPoster(currentDir, stem, itemNfo ?? effectiveNfo) ?? folderPoster;

            string id = IisDirectoryParser.ComputeStableId("local", $"{rootName}/{relPath}");
            string progressKey = $"local:{rootName}/{relPath}";

            string? seriesTitle = parsed.SeriesTitle;
            int? season = parsed.SeasonNumber;
            int? episode = parsed.EpisodeNumber;
            if (itemNfo?.Season is not null && itemNfo.Episode is not null)
            {
                season = itemNfo.Season;
                episode = itemNfo.Episode;
                seriesTitle ??= itemNfo.ShowTitle ?? tvShowNfo?.Title ?? parentFolderName;
            }
            if (parsed.IsSeriesEpisode && !string.IsNullOrWhiteSpace(tvShowNfo?.Title))
                seriesTitle = tvShowNfo.Title;

            string cleanTitle = !string.IsNullOrWhiteSpace(itemNfo?.Title) && !parsed.IsSeriesEpisode
                ? itemNfo.Title
                : !string.IsNullOrWhiteSpace(itemNfo?.Title) && parsed.IsSeriesEpisode && season is not null && episode is not null
                    ? $"S{season:D2}E{episode:D2} · {itemNfo.Title}"
                    : parsed.CleanTitle;

            bool isJunk = parentMarkedJunk || MediaTitleParser.IsJunkVideoFile(fileName, fi.Length);

            VideoSubtitleTrack[] orderedSubs =
            [
                .. matchedSubs
                    .DistinctBy(static t => t.LocalPath, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static t => IisDirectoryParser.SubtitlePriority(t.Extension))
                    .Select((t, idx) => t with { RelativeUrl = idx == 0 ? $"/media/sub/{id}" : $"/media/sub/{id}?track={idx}" })
            ];

            results.Add(new VideoItem
            {
                Id = id,
                ProgressKey = progressKey,
                SourceKind = VideoSourceKind.Local,
                LibraryRootName = rootName,
                RelativePath = relPath,
                ParentRelativePath = parentRelPath,
                FileName = fileName,
                Extension = ext,
                Kind = MediaEntryKind.Video,
                SizeBytes = fi.Length,
                LastModifiedUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                CleanTitle = cleanTitle,
                SeriesTitle = seriesTitle,
                SeasonNumber = season,
                EpisodeNumber = episode,
                Year = itemNfo?.Year ?? effectiveNfo?.Year ?? parsed.Year,
                Plot = itemNfo?.Plot ?? effectiveNfo?.Plot,
                Rating = itemNfo?.Rating ?? effectiveNfo?.Rating,
                IsSeriesEpisode = parsed.IsSeriesEpisode || (season is not null && episode is not null),
                IsJunk = isJunk,
                Tags = parsed.Tags with { HasSubtitle = orderedSubs.Length > 0 },
                LocalFilePath = filePath,
                PosterLocalPath = posterPath,
                HasPoster = posterPath is not null,
                StreamUrl = $"/media/stream/{id}",
                SubtitleUrl = orderedSubs.Length > 0 ? orderedSubs[0].RelativeUrl : null,
                SubtitleName = orderedSubs.Length > 0 ? orderedSubs[0].FileName : null,
                PosterUrl = posterPath is not null ? $"/media/poster/{id}" : null,
                Subtitles = orderedSubs
            });
        }

        foreach (string subDir in subDirs)
        {
            string dirName = Path.GetFileName(subDir);
            if (dirName.StartsWith('.') || dirName.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                dirName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                continue;

            bool subIsJunk = parentMarkedJunk || MediaTitleParser.IsJunkDirectoryName(dirName);
            ScanDirectoryRecursive(rootFullPath, subDir, rootName, subIsJunk, results, ct);
        }
    }

    private static Dictionary<string, List<VideoSubtitleTrack>> IndexSubtitles(
        string currentDir,
        string[] subDirs,
        string rootFullPath,
        string rootName)
    {
        var map = new Dictionary<string, List<VideoSubtitleTrack>>(StringComparer.OrdinalIgnoreCase);

        void CollectFrom(string dir)
        {
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { return; }

            foreach (string path in files)
            {
                string fileName = Path.GetFileName(path);
                string ext = MediaTitleParser.GetExtensionNoDot(fileName);
                if (!MediaTitleParser.IsSubtitleExtension(ext))
                    continue;

                string stem = MediaTitleParser.GetBaseNameNoExt(fileName);
                string baseStem = IisDirectoryParser.StripSubtitleLanguageSuffix(stem, out string? lang);
                string rel = Path.GetRelativePath(rootFullPath, path).Replace('\\', '/');
                string subId = IisDirectoryParser.ComputeStableId("sub", $"{rootName}/{rel}");
                var track = new VideoSubtitleTrack(subId, fileName, ext, lang, path, null);

                AddMap(map, stem, track);
                if (!string.Equals(baseStem, stem, StringComparison.OrdinalIgnoreCase))
                    AddMap(map, baseStem, track);
            }
        }

        CollectFrom(currentDir);

        foreach (string subDir in subDirs)
        {
            string name = Path.GetFileName(subDir);
            if (name.Equals("Subs", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Subtitles", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("字幕", StringComparison.OrdinalIgnoreCase))
            {
                CollectFrom(subDir);
            }
        }

        return map;
    }

    private static List<VideoSubtitleTrack> MatchSubtitles(Dictionary<string, List<VideoSubtitleTrack>> map, string videoStem)
    {
        if (map.TryGetValue(videoStem, out List<VideoSubtitleTrack>? exact))
            return [.. exact];

        var matches = new List<VideoSubtitleTrack>();
        foreach ((string key, List<VideoSubtitleTrack> tracks) in map)
        {
            if (key.StartsWith(videoStem + ".", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith(videoStem + "_", StringComparison.OrdinalIgnoreCase))
                matches.AddRange(tracks);
        }
        return matches;
    }

    private static void AddMap(Dictionary<string, List<VideoSubtitleTrack>> map, string key, VideoSubtitleTrack track)
    {
        if (!map.TryGetValue(key, out List<VideoSubtitleTrack>? list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(track);
    }

    private static string? FindItemPoster(string currentDir, string videoStem, NfoMetadata? nfo)
    {
        if (!string.IsNullOrWhiteSpace(nfo?.LocalThumbFileName))
        {
            string nfoThumb = Path.Combine(currentDir, nfo.LocalThumbFileName);
            if (File.Exists(nfoThumb))
                return nfoThumb;
        }

        string[] prefixes = [$"{videoStem}-poster", $"{videoStem}-thumb", videoStem];
        foreach (string prefix in prefixes)
        {
            foreach (string ext in PosterExtensions)
            {
                string candidate = Path.Combine(currentDir, prefix + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static string? FindFolderPoster(string dir)
    {
        foreach (string stem in FolderPosterStems)
        {
            foreach (string ext in PosterExtensions)
            {
                string candidate = Path.Combine(dir, stem + ext);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static string? FindParentFolderPoster(string currentDir, string rootFullPath)
    {
        if (string.Equals(currentDir, rootFullPath, StringComparison.OrdinalIgnoreCase))
            return null;
        string? parent = Path.GetDirectoryName(currentDir);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, rootFullPath, StringComparison.OrdinalIgnoreCase))
            return null;
        return FindFolderPoster(parent);
    }

    private static NfoMetadata? TryReadNfoInDirectory(string dir, string fileName) =>
        MediaTitleParser.TryParseNfoFile(Path.Combine(dir, fileName));

    private static NfoMetadata? TryReadParentNfo(string currentDir, string rootFullPath, string fileName)
    {
        if (string.Equals(currentDir, rootFullPath, StringComparison.OrdinalIgnoreCase))
            return null;
        string? parent = Path.GetDirectoryName(currentDir);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, rootFullPath, StringComparison.OrdinalIgnoreCase))
            return null;
        return TryReadNfoInDirectory(parent, fileName);
    }

    private static void MarkSameNameJunkSubfolders(List<VideoItem> items)
    {
        // If there is a primary movie file `dir/Foo.mkv`, any small clip inside `dir/Foo/` is likely extras/featurettes
        var primaryMovieDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (VideoItem item in items)
        {
            if (item.Kind == MediaEntryKind.Video && !item.IsJunk && !item.IsSeriesEpisode)
            {
                string stem = MediaTitleParser.GetBaseNameNoExt(item.FileName);
                string sameNameSub = string.IsNullOrEmpty(item.ParentRelativePath)
                    ? stem
                    : $"{item.ParentRelativePath}/{stem}";
                primaryMovieDirs.Add($"{item.LibraryRootName}/{sameNameSub}");
            }
        }

        if (primaryMovieDirs.Count == 0)
            return;

        foreach (VideoItem item in items)
        {
            if (item.IsJunk || item.Kind != MediaEntryKind.Video)
                continue;

            string key = $"{item.LibraryRootName}/{item.ParentRelativePath}";
            if (primaryMovieDirs.Contains(key))
                item.IsJunk = true;
        }
    }
}
