using System.Diagnostics;
using System.Globalization;

namespace Homealo.Core;

/// <summary>
/// Cross-platform Desktop (Windows / Linux) native MPV process launcher.
/// Preserves the user's own mpv.conf (never overrides vo, hwdec, or tone-mapping settings).
/// </summary>
public sealed class DesktopMpvLauncher : IMpvLauncher
{
    private readonly Func<string?> _configuredPathProvider;

    public DesktopMpvLauncher(Func<string?> configuredPathProvider)
    {
        _configuredPathProvider = configuredPathProvider;
    }

    public static bool IsAllowedMediaTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;

        string trimmed = target.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("rtmp", StringComparison.OrdinalIgnoreCase) ||
                uri.Scheme.Equals("rtsp", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return File.Exists(trimmed);
    }

    public static List<string> BuildArguments(MpvLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsAllowedMediaTarget(request.MediaUrl))
            throw new ArgumentException($"不支持或不安全的媒体目标: '{request.MediaUrl}'", nameof(request));

        var args = new List<string>(8)
        {
            "--force-window=immediate"
        };

        if (!string.IsNullOrWhiteSpace(request.Title))
            args.Add($"--force-media-title={SanitizeSingleLine(request.Title)}");

        if (!string.IsNullOrWhiteSpace(request.SubtitleUrl) && IsAllowedMediaTarget(request.SubtitleUrl))
            args.Add($"--sub-file={request.SubtitleUrl.Trim()}");

        if (request.StartSeconds is { } start && double.IsFinite(start) && start > 5.0)
            args.Add($"--start={Math.Floor(start).ToString(CultureInfo.InvariantCulture)}");

        if (!string.IsNullOrWhiteSpace(request.IpcServerName))
            args.Add($"--input-ipc-server={SanitizeSingleLine(request.IpcServerName)}");

        args.Add("--");
        args.Add(request.MediaUrl.Trim());
        return args;
    }

    public static string? ResolveMpvExecutable(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string cleaned = configuredPath.Trim().Trim('"');
            if (File.Exists(cleaned))
                return cleaned;
        }

        string exeName = OperatingSystem.IsWindows() ? "mpv.exe" : "mpv";
        string? fromPath = FindInPath(exeName);
        if (fromPath is not null)
            return fromPath;

        if (OperatingSystem.IsWindows())
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates =
            [
                Path.Combine(userProfile, "scoop", "apps", "mpv", "current", "mpv.exe"),
                Path.Combine(userProfile, "scoop", "shims", "mpv.exe"),
                Path.Combine(localAppData, "Programs", "mpv", "mpv.exe"),
                @"C:\Program Files\mpv\mpv.exe",
                @"C:\Program Files (x86)\mpv\mpv.exe",
                @"C:\mpv\mpv.exe",
                @"D:\mpv\mpv.exe",
                @"D:\Program Files\mpv\mpv.exe",
                @"E:\mpv\mpv.exe"
            ];

            foreach (string c in candidates)
            {
                if (File.Exists(c))
                    return c;
            }
        }
        else
        {
            foreach (string c in new[] { "/usr/bin/mpv", "/usr/local/bin/mpv", "/snap/bin/mpv" })
            {
                if (File.Exists(c))
                    return c;
            }
        }

        return null;
    }

    public Process? StartProcess(MpvLaunchRequest request, out string message)
    {
        if (!IsAllowedMediaTarget(request.MediaUrl))
        {
            message = "链接协议不受支持（仅允许 http/https/rtmp/rtsp 或本地媒体文件）。";
            return null;
        }

        string? mpvExe = ResolveMpvExecutable(_configuredPathProvider());
        if (string.IsNullOrWhiteSpace(mpvExe))
        {
            message = "未找到本地 mpv，请在页面中配置 mpv.exe / mpv 路径或将其加入 PATH。";
            return null;
        }

        try
        {
            List<string> args = BuildArguments(request);
            var psi = new ProcessStartInfo
            {
                FileName = mpvExe,
                UseShellExecute = false
            };
            foreach (string a in args)
                psi.ArgumentList.Add(a);

            Process? proc = Process.Start(psi);
            if (proc is null)
            {
                message = $"启动 MPV 失败: {mpvExe}";
                return null;
            }

            message = $"已启动本地 MPV（沿用你的 mpv.conf）: {Path.GetFileName(mpvExe)}";
            return proc;
        }
        catch (Exception ex)
        {
            message = $"启动 MPV 异常: {ex.Message}";
            return null;
        }
    }

    public Task<(bool Launched, string Message)> LaunchAsync(MpvLaunchRequest request, CancellationToken cancellationToken = default)
    {
        Process? proc = StartProcess(request, out string message);
        if (proc is null)
            return Task.FromResult((false, message));

        proc.Dispose();
        return Task.FromResult((true, message));
    }

    private static string SanitizeSingleLine(string raw)
    {
        string trimmed = raw.Trim();
        return trimmed.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string? FindInPath(string fileName)
    {
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath))
            return null;

        foreach (string dir in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string full = Path.Combine(dir, fileName);
                if (File.Exists(full))
                    return full;
            }
            catch
            {
            }
        }
        return null;
    }
}
