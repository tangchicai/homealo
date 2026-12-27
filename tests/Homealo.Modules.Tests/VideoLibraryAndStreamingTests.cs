using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Homealo.Core;
using Homealo.Host.Core;
using Homealo.Networking;
using Homealo.Video;
using Microsoft.Data.Sqlite;

namespace Homealo.Modules.Tests;

public sealed class VideoLibraryAndStreamingTests
{
    [Test]
    public async Task LocalScannerAggregatesSeriesFiltersJunkAndStreamsHttpRange206WithCrossDeviceSync()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-video-e2e-").FullName;
        string mediaRoot = Path.Combine(tmpDir, "MediaLibrary");
        string dataDir = Path.Combine(tmpDir, "Data");
        Directory.CreateDirectory(mediaRoot);
        Directory.CreateDirectory(dataDir);

        try
        {
            // 1. Create a realistic Jellyfin-like media folder layout:
            //    - Series with 2 seasons, local poster.jpg, tvshow.nfo, Subs/ folder, and Extras/ junk folder
            //    - Standalone 4K DV movie with same-name junk subfolder and sibling .srt
            string showDir = Path.Combine(mediaRoot, "Severance");
            string s1Dir = Path.Combine(showDir, "Season 1");
            string s2Dir = Path.Combine(showDir, "Season 2");
            string extrasDir = Path.Combine(showDir, "Extras");
            string subsDir = Path.Combine(s1Dir, "Subs");
            Directory.CreateDirectory(s1Dir);
            Directory.CreateDirectory(s2Dir);
            Directory.CreateDirectory(extrasDir);
            Directory.CreateDirectory(subsDir);

            byte[] fakePosterBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
            await File.WriteAllBytesAsync(Path.Combine(showDir, "poster.jpg"), fakePosterBytes);
            await File.WriteAllTextAsync(Path.Combine(showDir, "tvshow.nfo"), """
                <tvshow>
                  <title>人生切割术</title>
                  <year>2022</year>
                  <rating>8.9</rating>
                  <plot>记忆分离职场悬疑剧。</plot>
                </tvshow>
                """);

            // Deterministic 1024-byte payload for exact HTTP Range verification
            byte[] mediaPayload = new byte[1024];
            for (int i = 0; i < mediaPayload.Length; i++)
                mediaPayload[i] = (byte)(i % 251);

            await File.WriteAllBytesAsync(Path.Combine(s1Dir, "Severance.S01E01.2160p.DV.Atmos.mkv"), mediaPayload);
            await File.WriteAllBytesAsync(Path.Combine(s1Dir, "Severance.S01E02.2160p.DV.mkv"), mediaPayload);
            await File.WriteAllBytesAsync(Path.Combine(s2Dir, "Severance.S02E01.2160p.HDR.mkv"), mediaPayload);
            await File.WriteAllBytesAsync(Path.Combine(extrasDir, "Behind.The.Scenes.mkv"), mediaPayload);
            await File.WriteAllTextAsync(Path.Combine(subsDir, "Severance.S01E01.2160p.DV.Atmos.zh.srt"),
                "1\r\n00:00:01,000 --> 00:00:04,500\r\n你好，欢迎来到卢蒙公司。\r\n");

            // Standalone movie + same-name junk subfolder
            string movieFile = Path.Combine(mediaRoot, "Dune.Part.Two.2024.2160p.DV.Atmos.mkv");
            string sameNameJunkDir = Path.Combine(mediaRoot, "Dune.Part.Two.2024.2160p.DV.Atmos");
            Directory.CreateDirectory(sameNameJunkDir);
            await File.WriteAllBytesAsync(movieFile, mediaPayload);
            await File.WriteAllBytesAsync(Path.Combine(sameNameJunkDir, "clip01.mkv"), mediaPayload);

            // 2. Spin up real HomealoHostServer on 127.0.0.1 ephemeral port
            var paths = new AppPaths(explicitDataDir: dataDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Current.Video.LocalLibraryDirectories = [mediaRoot];
            settingsStore.Current.Video.EnableFfmpegThumbnailExtraction = false;
            settingsStore.Save(settingsStore.Current);

            using var coordinator = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            var hostDb = new HomealoDatabase(paths.DatabasePath);
            var mpvLauncher = new DesktopMpvLauncher(() => string.Empty);
            await using var hostVideo = new VideoLibraryService(
                paths,
                settingsStore,
                new VideoLibraryRepository(hostDb),
                new ExternalMpvPlayerAdapter(mpvLauncher));

            VideoScanResponseDto scanRes = await hostVideo.ScanLocalLibraryAsync();
            await Assert.That(scanRes.Ok).IsTrue();
            await Assert.That(scanRes.SeriesCount).IsEqualTo(1);
            await Assert.That(scanRes.MovieCount).IsEqualTo(1);

            await using var host = new HomealoHostServer(paths, settingsStore, coordinator, sharedVideoService: hostVideo);
            EmbeddedHostStatus status = await host.StartAsync();
            string baseUrl = $"http://127.0.0.1:{status.HttpPort}";

            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // 3. Verify GET /api/video/library (aggregation + junk filtered + no disk path leakage!)
            string libraryJson = await http.GetStringAsync("/api/video/library");
            await Assert.That(libraryJson).DoesNotContain(mediaRoot);
            VideoLibraryResponseDto? libDto = JsonSerializer.Deserialize(libraryJson, VideoJsonContext.Default.VideoLibraryResponseDto);
            await Assert.That(libDto).IsNotNull();
            await Assert.That(libDto!.Series.Count).IsEqualTo(1);
            await Assert.That(libDto.Series[0].Title).IsEqualTo("人生切割术");
            await Assert.That(libDto.Series[0].Seasons).IsEquivalentTo([1, 2]);
            await Assert.That(libDto.Series[0].TotalEpisodes).IsEqualTo(3);
            await Assert.That(libDto.Series[0].BestTags.IsDolbyVision).IsTrue();
            await Assert.That(libDto.Series[0].BestTags.HasSubtitle).IsTrue();
            await Assert.That(libDto.Movies.Count).IsEqualTo(1);
            await Assert.That(libDto.Movies[0].CleanTitle).IsEqualTo("Dune Part Two");

            // Raw view with filterJunk=false still preserves junk items so user can toggle back to raw directory tree
            string rawJson = await http.GetStringAsync("/api/video/library?filterJunk=false");
            VideoLibraryResponseDto? rawDto = JsonSerializer.Deserialize(rawJson, VideoJsonContext.Default.VideoLibraryResponseDto);
            await Assert.That(rawDto!.Items.Any(static i => i.IsJunk)).IsTrue();

            VideoItem ep1 = libDto.Series[0].Episodes[0];

            // 4. Verify HTTP Range 200 OK, 206 Partial Content, suffix range, HEAD, and 416 Range Not Satisfiable
            using (HttpResponseMessage fullRes = await http.GetAsync(ep1.StreamUrl))
            {
                await Assert.That(fullRes.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(fullRes.Headers.AcceptRanges).Contains("bytes");
                await Assert.That(fullRes.Content.Headers.ContentType?.MediaType).IsEqualTo("video/x-matroska");
                byte[] fullBytes = await fullRes.Content.ReadAsByteArrayAsync();
                await Assert.That(fullBytes).IsEquivalentTo(mediaPayload);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, ep1.StreamUrl))
            {
                req.Headers.Range = new RangeHeaderValue(100, 199);
                using HttpResponseMessage rangeRes = await http.SendAsync(req);
                await Assert.That(rangeRes.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                await Assert.That(rangeRes.Content.Headers.ContentRange?.ToString()).IsEqualTo("bytes 100-199/1024");
                byte[] slice = await rangeRes.Content.ReadAsByteArrayAsync();
                await Assert.That(slice.Length).IsEqualTo(100);
                await Assert.That(slice).IsEquivalentTo(mediaPayload[100..200]);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, ep1.StreamUrl))
            {
                req.Headers.Range = new RangeHeaderValue(null, 64);
                using HttpResponseMessage suffixRes = await http.SendAsync(req);
                await Assert.That(suffixRes.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                await Assert.That(suffixRes.Content.Headers.ContentRange?.ToString()).IsEqualTo("bytes 960-1023/1024");
                byte[] tail = await suffixRes.Content.ReadAsByteArrayAsync();
                await Assert.That(tail).IsEquivalentTo(mediaPayload[^64..]);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Get, ep1.StreamUrl))
            {
                req.Headers.Range = new RangeHeaderValue(5000, 5100);
                using HttpResponseMessage badRange = await http.SendAsync(req);
                await Assert.That(badRange.StatusCode).IsEqualTo(HttpStatusCode.RequestedRangeNotSatisfiable);
            }

            using (var headReq = new HttpRequestMessage(HttpMethod.Head, ep1.StreamUrl))
            {
                using HttpResponseMessage headRes = await http.SendAsync(headReq);
                await Assert.That(headRes.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(headRes.Content.Headers.ContentLength).IsEqualTo(1024);
                await Assert.That((await headRes.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
            }

            // 5. Verify subtitle endpoint (raw SRT + ?format=vtt conversion)
            string vttText = await http.GetStringAsync($"{ep1.SubtitleUrl}?format=vtt");
            await Assert.That(vttText).StartsWith("WEBVTT");
            await Assert.That(vttText).Contains("00:00:01.000 --> 00:00:04.500");
            await Assert.That(vttText).Contains("卢蒙公司");

            // 6. Verify local poster endpoint + ETag 304 caching
            EntityTagHeaderValue? posterEtag;
            using (HttpResponseMessage posterRes = await http.GetAsync(ep1.PosterUrl))
            {
                await Assert.That(posterRes.StatusCode).IsEqualTo(HttpStatusCode.OK);
                posterEtag = posterRes.Headers.ETag;
                byte[] posterData = await posterRes.Content.ReadAsByteArrayAsync();
                await Assert.That(posterData).IsEquivalentTo(fakePosterBytes);
            }
            using (var condReq = new HttpRequestMessage(HttpMethod.Get, ep1.PosterUrl))
            {
                condReq.Headers.IfNoneMatch.Add(posterEtag!);
                using HttpResponseMessage notMod = await http.SendAsync(condReq);
                await Assert.That(notMod.StatusCode).IsEqualTo(HttpStatusCode.NotModified);
            }

            // 7. Verify dynamic .m3u8 playlist endpoint
            string m3u8 = await http.GetStringAsync("/api/video/playlist.m3u8");
            await Assert.That(m3u8).StartsWith("#EXTM3U");
            await Assert.That(m3u8).Contains($"{baseUrl}/media/stream/{ep1.Id}");

            // 8. Verify real-time WebSocket /ws/video cross-device watch progress sync & >=92% auto-watched
            await using var remoteSync = new VideoSyncClient();
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receivedWatched = new TaskCompletionSource<VideoProgressRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            remoteSync.StateChanged += (s, _) => { if (s == VideoSyncState.Connected) connected.TrySetResult(); };
            remoteSync.ProgressUpserted += rec => { if (rec.IsWatched) receivedWatched.TrySetResult(rec); };

            await remoteSync.ConnectAsync(baseUrl);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

            VideoProgressRecord? pushed = await remoteSync.PushProgressAsync(baseUrl, new VideoProgressUpsertRequest(
                ProgressKey: ep1.ProgressKey,
                Title: ep1.CleanTitle,
                ItemId: ep1.Id,
                PositionSeconds: 2800,
                DurationSeconds: 3000, // 93.3% >= 92% -> auto IsWatched = true!
                SourceDevice: "AndroidPhone"));

            await Assert.That(pushed).IsNotNull();
            await Assert.That(pushed!.IsWatched).IsTrue();

            VideoProgressRecord wsBroadcast = await receivedWatched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(wsBroadcast.ProgressKey).IsEqualTo(ep1.ProgressKey);
            await Assert.That(wsBroadcast.IsWatched).IsTrue();
            await Assert.That(wsBroadcast.SourceDevice).IsEqualTo("AndroidPhone");

            await host.StopAsync();
            hostDb.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
