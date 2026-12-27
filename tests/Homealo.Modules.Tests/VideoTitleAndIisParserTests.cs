using Homealo.Video;

namespace Homealo.Modules.Tests;

public sealed class VideoTitleAndIisParserTests
{
    [Test]
    [Arguments("Severance.S02E03.2160p.ATVP.WEB-DL.DDP5.1.Atmos.DV.H.265.mkv", null, null, "Severance", 2, 3, true)]
    [Arguments("Breaking.Bad.1x05.1080p.BluRay.mkv", null, null, "Breaking Bad", 1, 5, true)]
    [Arguments("三体.第01集.4K.HDR10+.杜比视界.mp4", null, null, "三体", 1, 1, true)]
    [Arguments("庆余年.第二季.第12集.2160p.mp4", null, null, "庆余年", 2, 12, true)]
    [Arguments("大明王朝1566.EP05.1080p.mp4", null, null, "大明王朝1566", 1, 5, true)]
    [Arguments("[LoliHouse] Frieren - 07 [1080p][HEVC].mkv", null, null, "Frieren", 1, 7, true)]
    [Arguments("04.mkv", "Season 2", "Andor", "Andor", 2, 4, true)]
    public async Task ParsesSeriesAndEpisodePatternsAccurately(
        string fileName,
        string? parentFolder,
        string? grandParentFolder,
        string expectedSeries,
        int expectedSeason,
        int expectedEpisode,
        bool expectedIsSeries)
    {
        ParsedMediaInfo parsed = MediaTitleParser.Parse(fileName, parentFolder, grandParentFolder);

        await Assert.That(parsed.IsSeriesEpisode).IsEqualTo(expectedIsSeries);
        await Assert.That(parsed.SeriesTitle).IsEqualTo(expectedSeries);
        await Assert.That(parsed.SeasonNumber).IsEqualTo(expectedSeason);
        await Assert.That(parsed.EpisodeNumber).IsEqualTo(expectedEpisode);
    }

    [Test]
    public async Task StripsTechnicalReleaseTailFromEpisodeTitleWhileKeepingRealEpisodeTitle()
    {
        ParsedMediaInfo noEpTitle = MediaTitleParser.Parse("Severance.S01E01.2160p.DV.Atmos.mkv");
        await Assert.That(noEpTitle.EpisodeTitle).IsNull();
        await Assert.That(noEpTitle.CleanTitle).IsEqualTo("Severance S01E01");

        ParsedMediaInfo withEpTitle = MediaTitleParser.Parse("Severance.S01E01.Good.News.About.Hell.2160p.DV.Atmos.mkv");
        await Assert.That(withEpTitle.EpisodeTitle).IsEqualTo("Good News About Hell");
        await Assert.That(withEpTitle.CleanTitle).IsEqualTo("S01E01 · Good News About Hell");
    }

    [Test]
    [Arguments("Dune.Part.Two.2024.2160p.DV.HDR.Atmos.TrueHD.mkv", "Dune Part Two", 2024)]
    [Arguments("某纪录片.全12集.合集.1080p.H265.mp4", "某纪录片 全12集 合集", null)]
    [Arguments("Oppenheimer.(2023).UHD.BluRay.REMUX.2160p.HDR10+.DTS-HD.MA.mkv", "Oppenheimer", 2023)]
    public async Task DoesNotMisclassifyMoviesOrFullSetTitlesAsEpisodes(string fileName, string expectedTitle, int? expectedYear)
    {
        ParsedMediaInfo parsed = MediaTitleParser.Parse(fileName);

        await Assert.That(parsed.IsSeriesEpisode).IsFalse();
        await Assert.That(parsed.CleanTitle).IsEqualTo(expectedTitle);
        await Assert.That(parsed.Year).IsEqualTo(expectedYear);
    }

    [Test]
    public async Task DetectsDolbyVisionHdrResolutionAudioAndPreferMpvBadges()
    {
        VideoMediaTags dvTags = MediaTitleParser.DetectMediaTags("Dune.Part.Two.2024.2160p.DV.Atmos.mkv", "mkv", hasSubtitle: true);
        await Assert.That(dvTags.IsDolbyVision).IsTrue();
        await Assert.That(dvTags.Resolution).IsEqualTo("4K");
        await Assert.That(dvTags.IsAtmos).IsTrue();
        await Assert.That(dvTags.HasSubtitle).IsTrue();
        await Assert.That(dvTags.PreferMpv).IsTrue();
        await Assert.That(dvTags.GetDisplayBadges()).IsEquivalentTo(["DV", "4K", "Atmos", "CC"]);

        VideoMediaTags hdrPlus = MediaTitleParser.DetectMediaTags("Planet.Earth.2160p.HDR10+.TrueHD.mp4", "mp4", hasSubtitle: false);
        await Assert.That(hdrPlus.IsDolbyVision).IsFalse();
        await Assert.That(hdrPlus.IsHdr10Plus).IsTrue();
        await Assert.That(hdrPlus.IsTrueHd).IsTrue();
        await Assert.That(hdrPlus.GetDisplayBadges()).IsEquivalentTo(["HDR10+", "4K", "TrueHD"]);

        VideoMediaTags plainSdr = MediaTitleParser.DetectMediaTags("holiday_clip_1080p.mp4", "mp4");
        await Assert.That(plainSdr.PreferMpv).IsFalse();
    }

    [Test]
    public async Task FiltersJunkDirectoriesAndSampleFiles()
    {
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("Extras")).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("Featurettes")).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("Subs")).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("Sample")).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("花絮")).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkDirectoryName("Season 1")).IsFalse();

        await Assert.That(MediaTitleParser.IsJunkVideoFile("Dune.2024.sample.mkv", 25 * 1024 * 1024)).IsTrue();
        await Assert.That(MediaTitleParser.IsJunkVideoFile("Dune.2024.Trailer.mp4", 40 * 1024 * 1024)).IsTrue();
        // Large real movie (> 250MB) whose title happens to contain "Sample" is preserved
        await Assert.That(MediaTitleParser.IsJunkVideoFile("The.Sample.Movie.2024.mkv", 4L * 1024 * 1024 * 1024)).IsFalse();
    }

    [Test]
    public async Task ParsesNfoOfflineAndRejectsRemoteThumbUrlsAndDtd()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-nfo-test-").FullName;
        try
        {
            string nfoPath = Path.Combine(tmpDir, "tvshow.nfo");
            await File.WriteAllTextAsync(nfoPath, """
                <?xml version="1.0" encoding="UTF-8"?>
                <tvshow>
                  <title>人生切割术</title>
                  <year>2022</year>
                  <rating>8.94</rating>
                  <plot>一家神秘公司的记忆分离实验。</plot>
                  <thumb>https://image.tmdb.org/t/p/original/remote.jpg</thumb>
                  <thumb>poster.jpg</thumb>
                </tvshow>
                """);

            NfoMetadata? meta = MediaTitleParser.TryParseNfoFile(nfoPath);
            await Assert.That(meta).IsNotNull();
            await Assert.That(meta!.Title).IsEqualTo("人生切割术");
            await Assert.That(meta.Year).IsEqualTo(2022);
            await Assert.That(meta.Rating).IsEqualTo(8.9);
            await Assert.That(meta.Plot).Contains("记忆分离");
            // Must skip remote https:// URL and pick only local poster.jpg
            await Assert.That(meta.LocalThumbFileName).IsEqualTo("poster.jpg");

            string xxePath = Path.Combine(tmpDir, "xxe.nfo");
            await File.WriteAllTextAsync(xxePath, """
                <?xml version="1.0"?>
                <!DOCTYPE foo [ <!ENTITY xxe SYSTEM "file:///C:/Windows/win.ini"> ]>
                <movie><title>&xxe;</title></movie>
                """);
            await Assert.That(MediaTitleParser.TryParseNfoFile(xxePath)).IsNull();
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task ParsesChineseAndEnglishIisDirectoryHtmlWithSubtitlePairing()
    {
        const string html = """
            <html><head><title>10.240.0.2 - /video/</title></head><body><H1>10.240.0.2 - /video/</H1><hr><pre><A HREF="/">[转到父目录]</A><br><br>
             2026/12/23    23:12        &lt;dir&gt; <A HREF="/video/Extras/">Extras</A><br>
             2026/12/24    10:05        &lt;dir&gt; <A HREF="/video/Severance/">Severance</A><br>
             12/23/2026  11:12 PM  28,450,560,000 <A HREF="/video/Dune.Part.Two.2024.2160p.DV.Atmos.mkv">Dune.Part.Two.2024.2160p.DV.Atmos.mkv</A><br>
             12/23/2026  11:12 PM          45,210 <A HREF="/video/Dune.Part.Two.2024.2160p.DV.Atmos.zh.srt">Dune.Part.Two.2024.2160p.DV.Atmos.zh.srt</A><br>
             2026/12/25    08:30     1,284,505,600 <A HREF="/video/%E4%B8%89%E4%BD%93.%E7%AC%AC01%E9%9B%86.4K.mp4">三体.第01集.4K.mp4</A><br>
             2026/12/25    08:30            18,420 <A HREF="/video/%E4%B8%89%E4%BD%93.%E7%AC%AC01%E9%9B%86.4K.ass">三体.第01集.4K.ass</A><br>
            </pre><hr></body></html>
            """;

        List<VideoItem> items = IisDirectoryParser.ParseDirectoryHtml(html, "http://10.240.0.2/video/");

        // Parent link [转到父目录] must be skipped -> 6 real entries
        await Assert.That(items.Count).IsEqualTo(6);

        VideoItem extras = items.Single(static x => x.FileName == "Extras");
        await Assert.That(extras.Kind).IsEqualTo(MediaEntryKind.Directory);
        await Assert.That(extras.IsJunk).IsTrue();

        VideoItem severance = items.Single(static x => x.FileName == "Severance");
        await Assert.That(severance.Kind).IsEqualTo(MediaEntryKind.Directory);
        await Assert.That(severance.IsJunk).IsFalse();

        VideoItem dune = items.Single(static x => x.FileName.StartsWith("Dune.Part.Two", StringComparison.Ordinal) && x.Kind == MediaEntryKind.Video);
        await Assert.That(dune.SizeBytes).IsEqualTo(28_450_560_000L);
        await Assert.That(dune.Tags.IsDolbyVision).IsTrue();
        await Assert.That(dune.Tags.IsAtmos).IsTrue();
        await Assert.That(dune.Tags.HasSubtitle).IsTrue();
        await Assert.That(dune.SubtitleUrl).IsEqualTo("http://10.240.0.2/video/Dune.Part.Two.2024.2160p.DV.Atmos.zh.srt");
        await Assert.That(dune.StreamUrl).IsEqualTo("http://10.240.0.2/video/Dune.Part.Two.2024.2160p.DV.Atmos.mkv");

        VideoItem threeBody = items.Single(static x => x.FileName == "三体.第01集.4K.mp4");
        await Assert.That(threeBody.IsSeriesEpisode).IsTrue();
        await Assert.That(threeBody.SeriesTitle).IsEqualTo("三体");
        await Assert.That(threeBody.EpisodeNumber).IsEqualTo(1);
        await Assert.That(threeBody.Tags.HasSubtitle).IsTrue();
        await Assert.That(threeBody.SubtitleName).IsEqualTo("三体.第01集.4K.ass");
    }
}
