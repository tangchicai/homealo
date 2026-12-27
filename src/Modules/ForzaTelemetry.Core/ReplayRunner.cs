using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ForzaTelemetry.Core;

public sealed record ReplayResult(long Sent, int Loops, bool Aborted);

public sealed record ReplayProgress(long Sent, int Index, int Total, int Loop, uint OffsetMs, long DurationMs, int Port);

public sealed class ReplayOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int? Port { get; init; }
    public int DefaultPort { get; init; } = 5555;
    public double Speed { get; init; } = 1.0;
    public bool Loop { get; init; }
    public Action<ReplayProgress>? OnProgress { get; init; }
}

public static class ReplayRunner
{
    public static string? GetPositionalFile(string[] args)
    {
        HashSet<string> valueFlags = new(StringComparer.Ordinal) { "--host", "--port", "--speed", "--default-port" };
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (valueFlags.Contains(arg))
            {
                i++;
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
                continue;
            return arg;
        }
        return null;
    }

    public static async Task<ReplayResult> ReplayCaptureAsync(string filePath, ReplayOptions? options = null, CancellationToken cancellationToken = default) =>
        await ReplayCaptureAsync(UdpRecorder.ReadCaptureFile(filePath), options, cancellationToken);

    public static async Task<ReplayResult> ReplayCaptureAsync(ParsedCapture capture, ReplayOptions? options = null, CancellationToken cancellationToken = default)
    {
        ReplayOptions opts = options ?? new ReplayOptions();
        double speed = double.IsFinite(opts.Speed) && opts.Speed > 0 ? opts.Speed : 1.0;
        int defaultPort = opts.DefaultPort is > 0 and <= 65535 ? opts.DefaultPort : 5555;
        int? overridePort = opts.Port is > 0 and <= 65535 ? opts.Port : null;

        List<CaptureFrame> frames = capture.Frames;
        if (frames.Count == 0)
            return new ReplayResult(0, 0, false);

        using var socket = new UdpClient(AddressFamily.InterNetwork);
        long sent = 0;
        int loops = 0;

        do
        {
            loops++;
            uint baseOffsetMs = frames[0].OffsetMs;
            long loopStartTs = Stopwatch.GetTimestamp();
            long lastProgressAt = Environment.TickCount64;

            for (int i = 0; i < frames.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new ReplayResult(sent, loops, true);

                CaptureFrame frame = frames[i];
                double targetMs = (frame.OffsetMs - baseOffsetMs) / speed;
                double elapsedMs = (double)(Stopwatch.GetTimestamp() - loopStartTs) * 1000.0 / Stopwatch.Frequency;
                double waitMs = targetMs - elapsedMs;

                if (waitMs > 1.5)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(waitMs), cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return new ReplayResult(sent, loops, true);
                    }
                }
                else if (i > 0 && i % 256 == 0)
                {
                    await Task.Yield();
                }

                int targetPort = overridePort ?? (frame.Port > 0 ? frame.Port : defaultPort);
                try
                {
                    await socket.SendAsync(frame.Payload, opts.Host, targetPort, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return new ReplayResult(sent, loops, true);
                }
                sent++;

                if (opts.OnProgress is not null)
                {
                    long nowTick = Environment.TickCount64;
                    if (nowTick - lastProgressAt >= 2000 || i == frames.Count - 1)
                    {
                        lastProgressAt = nowTick;
                        opts.OnProgress(new ReplayProgress(sent, i + 1, frames.Count, loops, frame.OffsetMs - baseOffsetMs, capture.DurationMs, targetPort));
                    }
                }
            }
        }
        while (opts.Loop && !cancellationToken.IsCancellationRequested);

        return new ReplayResult(sent, loops, cancellationToken.IsCancellationRequested);
    }

    public static async Task<int> RunCliAsync(string[] args, CancellationToken ct)
    {
        if (CliOptions.HasFlag(args, "--help") || CliOptions.HasFlag(args, "-h"))
        {
            PrintUsage();
            return 0;
        }

        string? fileArg = GetPositionalFile(args);
        if (string.IsNullOrWhiteSpace(fileArg))
        {
            PrintUsage();
            return 1;
        }

        string resolvedFile = Path.GetFullPath(fileArg);
        ParsedCapture capture = UdpRecorder.ReadCaptureFile(resolvedFile);
        CaptureInspectSummaryDto summary = UdpRecorder.InspectCapture(capture, resolvedFile);

        if (CliOptions.HasFlag(args, "--info"))
        {
            Console.WriteLine(JsonSerializer.Serialize(summary, TelemetryPrettyJsonContext.Default.CaptureInspectSummaryDto));
            return 0;
        }

        string host = CliOptions.GetArg(args, "--host") ?? Environment.GetEnvironmentVariable("UDP_HOST") ?? "127.0.0.1";
        string? rawPort = CliOptions.GetArg(args, "--port");
        int? port = null;
        if (rawPort is not null)
        {
            if (!int.TryParse(rawPort, out int p) || p is <= 0 or > 65535)
            {
                Console.Error.WriteLine($"[replay] Invalid --port: {rawPort}");
                return 1;
            }
            port = p;
        }

        string rawSpeed = CliOptions.GetArg(args, "--speed") ?? "1";
        if (!double.TryParse(rawSpeed, System.Globalization.CultureInfo.InvariantCulture, out double speed) || speed is <= 0 or > 100)
        {
            Console.Error.WriteLine($"[replay] Invalid --speed: {rawSpeed} (expected 0 < speed <= 100)");
            return 1;
        }

        bool loop = CliOptions.HasFlag(args, "--loop");
        string durSec = (summary.DurationMs / 1000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string portLabel = port.HasValue
            ? $":{port.Value}"
            : summary.Ports.Length > 0
                ? string.Join(',', Array.ConvertAll(summary.Ports, static p => $":{p}"))
                : ":5555";

        Console.WriteLine($"[replay] {Path.GetFileName(resolvedFile)} | {summary.PacketCount} packets | {durSec}s (~{summary.AvgHz} Hz) | target {host} {portLabel} | speed={speed}x{(loop ? " | loop=ON" : "")}");
        if (summary.Truncated)
            Console.WriteLine("[replay] Warning: capture file had an incomplete trailing frame (ignored).");

        ReplayResult res = await ReplayCaptureAsync(capture, new ReplayOptions
        {
            Host = host,
            Port = port,
            Speed = speed,
            Loop = loop,
            OnProgress = static p =>
            {
                int pct = (int)Math.Round(p.Index * 100.0 / p.Total);
                Console.WriteLine($"[replay] loop={p.Loop} {p.Index}/{p.Total} ({pct}%) sent={p.Sent} -> :{p.Port}");
            }
        }, ct);

        Console.WriteLine($"[replay] Done: sent {res.Sent} packets across {res.Loops} loop(s){(res.Aborted ? " (aborted)" : "")}.");
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: fh6-server replay <file.fudp> [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --host <ip>      Target IP (default: 127.0.0.1)");
        Console.WriteLine("  --port <n>       Override target UDP port (default: use recorded port, fallback 5555)");
        Console.WriteLine("  --speed <factor> Playback speed multiplier, e.g. 0.5, 1, 2 (default: 1)");
        Console.WriteLine("  --loop           Loop playback until Ctrl+C");
        Console.WriteLine("  --info           Print capture summary without sending UDP packets");
    }
}
