using System.Diagnostics;
using Homealo.Core;

namespace Homealo.Video;

/// <summary>
/// Strictly offline local ffmpeg frame thumbnail cache.
/// Disabled unless VideoSettings.EnableFfmpegThumbnailExtraction is explicitly turned on.
/// Never performs any network request.
/// </summary>
public sealed class FfmpegThumbnailService : IDisposable
{
    private readonly string _cacheDirectory;
    private readonly Func<VideoSettings> _settingsProvider;
    private readonly SemaphoreSlim _concurrencyGate = new(2, 2);

    public FfmpegThumbnailService(string cacheDirectory, Func<VideoSettings> settingsProvider)
    {
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _settingsProvider = settingsProvider;
    }

    public static string? ResolveFfmpegExecutable(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string cleaned = configuredPath.Trim().Trim('"');
            if (File.Exists(cleaned))
                return cleaned;
        }

        string exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            foreach (string dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            [
                Path.Combine(userProfile, "scoop", "shims", "ffmpeg.exe"),
                Path.Combine(userProfile, "scoop", "apps", "ffmpeg", "current", "bin", "ffmpeg.exe"),
                @"C:\ffmpeg\bin\ffmpeg.exe",
                @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                @"D:\ffmpeg\bin\ffmpeg.exe"
            ];
            foreach (string c in candidates)
            {
                if (File.Exists(c))
                    return c;
            }
        }
        else
        {
            foreach (string c in new[] { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/snap/bin/ffmpeg" })
            {
                if (File.Exists(c))
                    return c;
            }
        }

        return null;
    }

    public static List<string> BuildFfmpegArguments(string localVideoPath, string outputJpegPath, string seekTimestamp = "00:01:30")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localVideoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputJpegPath);

        // Strictly local offline extraction; never touches network protocols
        return
        [
            "-hide_banner",
            "-loglevel", "error",
            "-y",
            "-ss", seekTimestamp,
            "-i", localVideoPath,
            "-frames:v", "1",
            "-vf", "scale=480:-2",
            "-q:v", "4",
            outputJpegPath
        ];
    }

    public string GetCacheFilePath(VideoItem item) =>
        Path.Combine(_cacheDirectory, $"{item.Id}_{item.LastModifiedUtc.UtcTicks}.jpg");

    public async Task<string?> TryGetOrExtractThumbnailAsync(VideoItem item, CancellationToken cancellationToken = default)
    {
        VideoSettings settings = _settingsProvider();
        if (!settings.EnableFfmpegThumbnailExtraction)
            return null;

        if (!string.IsNullOrWhiteSpace(item.PosterLocalPath) && File.Exists(item.PosterLocalPath))
            return item.PosterLocalPath;

        if (string.IsNullOrWhiteSpace(item.LocalFilePath) || !File.Exists(item.LocalFilePath))
            return null;

        string targetPath = GetCacheFilePath(item);
        if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
            return targetPath;

        string? ffmpegExe = ResolveFfmpegExecutable(settings.FfmpegPath);
        if (string.IsNullOrWhiteSpace(ffmpegExe))
            return null;

        await _concurrencyGate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                return targetPath;

            Directory.CreateDirectory(_cacheDirectory);
            string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp.jpg";

            try
            {
                bool extracted = await RunFfmpegOnceAsync(ffmpegExe, item.LocalFilePath, tmpPath, "00:01:30", cancellationToken);
                if (!extracted)
                    extracted = await RunFfmpegOnceAsync(ffmpegExe, item.LocalFilePath, tmpPath, "00:00:03", cancellationToken);

                if (!extracted || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
                    return null;

                File.Move(tmpPath, targetPath, overwrite: true);
                return targetPath;
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private static async Task<bool> RunFfmpegOnceAsync(
        string ffmpegExe,
        string inputPath,
        string outputPath,
        string seekTimestamp,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (string arg in BuildFfmpegArguments(inputPath, outputPath, seekTimestamp))
            psi.ArgumentList.Add(arg);

        using Process? proc = Process.Start(psi);
        if (proc is null)
            return false;

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
            return proc.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    public void Dispose() => _concurrencyGate.Dispose();
}
