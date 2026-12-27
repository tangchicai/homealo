using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Homealo.Core;
using Homealo.Video;

namespace Homealo.Modules.Tests;

public sealed class VideoMpvIpcAndThumbnailTests
{
    [Test]
    public async Task MpvLaunchArgumentsIncludeIpcServerWithoutOverridingMpvConf()
    {
        var req = new MpvLaunchRequest(
            MediaUrl: "http://10.240.0.2:7080/media/stream/abc12345",
            Title: "Dune Part Two",
            SubtitleUrl: "http://10.240.0.2:7080/media/sub/abc12345",
            StartSeconds: 312.4,
            IpcServerName: @"\\.\pipe\homealo-mpv-test123");

        List<string> args = DesktopMpvLauncher.BuildArguments(req);

        await Assert.That(args).Contains("--force-window=immediate");
        await Assert.That(args).Contains("--input-ipc-server=\\\\.\\pipe\\homealo-mpv-test123");
        await Assert.That(args).Contains("--start=312");
        await Assert.That(args.Any(static a => a.StartsWith("--no-config", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That(args.Any(static a => a.StartsWith("--vo=", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That(args.Any(static a => a.StartsWith("--hwdec=", StringComparison.OrdinalIgnoreCase))).IsFalse();
    }

    [Test]
    public async Task MpvJsonIpcClientQueriesTimePosAndDurationIgnoringUnsolicitedEventsOverNamedPipe()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string pipeName = $"homealo-mpv-unittest-{Guid.NewGuid():N}";
        string ipcPath = $@"\\.\pipe\{pipeName}";

        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Task serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(cts.Token);
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            // Emit an unsolicited MPV event before replying to client commands
            await writer.WriteLineAsync("""{"event":"playback-restart"}""");

            for (int i = 0; i < 2; i++)
            {
                string? line = await reader.ReadLineAsync(cts.Token);
                if (line is null) break;

                using JsonDocument doc = JsonDocument.Parse(line);
                int reqId = doc.RootElement.GetProperty("request_id").GetInt32();
                string prop = doc.RootElement.GetProperty("command")[1].GetString()!;

                // Emit another unsolicited property-change event to ensure client matches exact request_id
                await writer.WriteLineAsync("""{"event":"audio-reconfig"}""");

                double replyValue = prop == "time-pos" ? 2765.5 : 3000.0;
                await writer.WriteLineAsync($"{{\"data\":{replyValue.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"request_id\":{reqId},\"error\":\"success\"}}");
            }
        }, cts.Token);

        await using MpvJsonIpcClient client = await MpvJsonIpcClient.ConnectAsync(ipcPath, TimeSpan.FromSeconds(3), cts.Token);
        double? pos = await client.GetDoublePropertyAsync("time-pos", cts.Token);
        double? dur = await client.GetDoublePropertyAsync("duration", cts.Token);
        await serverTask;

        await Assert.That(pos).IsEqualTo(2765.5);
        await Assert.That(dur).IsEqualTo(3000.0);
        // 2765.5 / 3000 = 92.18% -> automatically marked watched (>= 92%)
        await Assert.That(VideoProgressRecord.ComputeWatched(pos!.Value, dur!.Value)).IsTrue();
        await Assert.That(VideoProgressRecord.ComputeWatched(1200.0, 3000.0)).IsFalse();
    }

    [Test]
    public async Task OfflineFfmpegThumbnailServiceStaysStrictlyDisabledWhenToggleIsOff()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-thumb-test-").FullName;
        try
        {
            string fakeVideo = Path.Combine(tmpDir, "demo.mkv");
            await File.WriteAllBytesAsync(fakeVideo, [1, 2, 3, 4]);

            var settings = new VideoSettings { EnableFfmpegThumbnailExtraction = false };
            using var service = new FfmpegThumbnailService(Path.Combine(tmpDir, "thumbs"), () => settings);

            var item = new VideoItem
            {
                Id = "test1234",
                FileName = "demo.mkv",
                LocalFilePath = fakeVideo,
                LastModifiedUtc = DateTimeOffset.UtcNow
            };

            string? extracted = await service.TryGetOrExtractThumbnailAsync(item);
            await Assert.That(extracted).IsNull();

            List<string> args = FfmpegThumbnailService.BuildFfmpegArguments(fakeVideo, Path.Combine(tmpDir, "out.jpg"));
            await Assert.That(args).Contains("-frames:v");
            await Assert.That(args).Contains(fakeVideo);
            await Assert.That(args.Any(static a => a.StartsWith("http", StringComparison.OrdinalIgnoreCase))).IsFalse();
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
