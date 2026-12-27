namespace Homealo.Video;

/// <summary>
/// Jellyfin-style library aggregator: folds multi-episode series into poster cards with Season/Episode
/// hierarchy, separates standalone movies, merges best DV/HDR/4K/Atmos/CC badges, and computes watch counts.
/// </summary>
public static class VideoLibraryAggregator
{
    public static (List<VideoSeriesGroup> Series, List<VideoItem> Movies) Aggregate(
        IReadOnlyList<VideoItem> items,
        IReadOnlyDictionary<string, VideoProgressRecord>? progressByKey = null,
        bool filterJunk = true)
    {
        var seriesBuckets = new Dictionary<string, List<VideoItem>>(StringComparer.OrdinalIgnoreCase);
        var movies = new List<VideoItem>();

        foreach (VideoItem item in items)
        {
            if (item.Kind != MediaEntryKind.Video)
                continue;
            if (filterJunk && item.IsJunk)
                continue;

            if (item.IsSeriesEpisode && !string.IsNullOrWhiteSpace(item.SeriesTitle))
            {
                string seriesKey = BuildSeriesKey(item.LibraryRootName, item.SeriesTitle);
                if (!seriesBuckets.TryGetValue(seriesKey, out List<VideoItem>? list))
                {
                    list = [];
                    seriesBuckets[seriesKey] = list;
                }
                list.Add(item);
            }
            else
            {
                movies.Add(item);
            }
        }

        var seriesList = new List<VideoSeriesGroup>(seriesBuckets.Count);
        foreach ((string key, List<VideoItem> episodes) in seriesBuckets)
        {
            episodes.Sort(static (a, b) =>
            {
                int sc = (a.SeasonNumber ?? 1).CompareTo(b.SeasonNumber ?? 1);
                if (sc != 0) return sc;
                int ec = (a.EpisodeNumber ?? int.MaxValue).CompareTo(b.EpisodeNumber ?? int.MaxValue);
                if (ec != 0) return ec;
                return StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
            });

            VideoItem first = episodes[0];
            VideoMediaTags bestTags = VideoMediaTags.Empty;
            int watchedCount = 0;
            DateTimeOffset latestMod = DateTimeOffset.MinValue;
            string? posterUrl = null;
            string? posterLocalPath = null;
            string? plot = null;
            int? year = null;
            double? rating = null;
            var seasonsSet = new SortedSet<int>();

            foreach (VideoItem ep in episodes)
            {
                bestTags = VideoMediaTags.MergeBest(bestTags, ep.Tags);
                seasonsSet.Add(ep.SeasonNumber ?? 1);
                if (ep.LastModifiedUtc > latestMod) latestMod = ep.LastModifiedUtc;
                posterUrl ??= ep.PosterUrl;
                posterLocalPath ??= ep.PosterLocalPath;
                plot ??= ep.Plot;
                year ??= ep.Year;
                rating ??= ep.Rating;

                if (progressByKey is not null &&
                    progressByKey.TryGetValue(ep.ProgressKey, out VideoProgressRecord? prog) &&
                    prog.IsWatched)
                {
                    watchedCount++;
                }
            }

            seriesList.Add(new VideoSeriesGroup
            {
                SeriesKey = key,
                Title = first.SeriesTitle ?? first.CleanTitle,
                LibraryRootName = first.LibraryRootName,
                Year = year,
                Plot = plot,
                Rating = rating,
                PosterUrl = posterUrl,
                PosterLocalPath = posterLocalPath,
                BestTags = bestTags,
                TotalEpisodes = episodes.Count,
                WatchedEpisodes = watchedCount,
                Seasons = [.. seasonsSet],
                LatestModifiedUtc = latestMod,
                Episodes = episodes
            });
        }

        seriesList.Sort(static (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title));
        movies.Sort(static (a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.CleanTitle, b.CleanTitle));
        return (seriesList, movies);
    }

    public static string BuildSeriesKey(string libraryRootName, string seriesTitle) =>
        $"{libraryRootName.Trim()}::{seriesTitle.Trim().ToLowerInvariant()}";
}
