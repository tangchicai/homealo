using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ForzaTelemetry.Core;

public static class SimRunner
{
    public static async Task<int> RunCliAsync(string[] args, CancellationToken ct)
    {
        if (CliOptions.HasFlag(args, "--help") || CliOptions.HasFlag(args, "-h"))
        {
            PrintUsage();
            return 0;
        }

        string rawGame = CliOptions.GetArg(args, "--game") ?? Environment.GetEnvironmentVariable("GAME_PROFILE") ?? "fh6";
        string profile = string.Equals(rawGame, "fh5", StringComparison.OrdinalIgnoreCase) ? "fh5" : "fh6";
        int defaultPort = profile == "fh6" ? 5555 : 5300;
        string host = CliOptions.GetArg(args, "--host") ?? Environment.GetEnvironmentVariable("UDP_HOST") ?? "127.0.0.1";

        int port = defaultPort;
        string? rawPort = CliOptions.GetArg(args, "--port") ?? Environment.GetEnvironmentVariable("UDP_PORT");
        if (!string.IsNullOrWhiteSpace(rawPort) && int.TryParse(rawPort, out int parsedPort) && parsedPort is > 0 and <= 65535)
            port = parsedPort;

        int hz = 120;
        string? rawHz = CliOptions.GetArg(args, "--hz") ?? Environment.GetEnvironmentVariable("SIM_HZ");
        if (!string.IsNullOrWhiteSpace(rawHz) && int.TryParse(rawHz, out int parsedHz))
            hz = Math.Clamp(parsedHz, 10, ForzaTelemetryEngine.MaxWsTargetHz);

        bool dual = CliOptions.HasFlag(args, "--dual");
        string? sourceIpA = CliOptions.GetArg(args, "--source-ip-a") ?? CliOptions.GetArg(args, "--source-ip") ?? (dual ? "127.0.0.1" : null);
        string? sourceIpB = CliOptions.GetArg(args, "--source-ip-b") ?? (dual ? "127.0.0.2" : null);

        using UdpClient sockA = CreateBoundUdp(sourceIpA);
        using UdpClient? sockB = dual ? CreateBoundUdp(sourceIpB) : null;

        var simA = new TelemetrySimulator(profile, TelemetrySimulator.DefaultGt3Rs);
        var simB = dual ? new TelemetrySimulator(profile, TelemetrySimulator.RivalHuracanSto) : null;

        Console.WriteLine(dual
            ? $"[sim] Dual PK mode: Car A ({sourceIpA ?? "auto"}, 911 GT3 RS) & Car B ({sourceIpB ?? "auto"}, Huracan STO) -> {host}:{port} at {hz} Hz ({profile.ToUpperInvariant()})"
            : $"[sim] Sending 324-byte {profile.ToUpperInvariant()} telemetry packets to {host}:{port} at {hz} Hz");
        Console.WriteLine("[sim] Press Ctrl+C to stop.");

        byte[] bufA = new byte[324];
        byte[] bufB = new byte[324];
        using var pacer = new HighResFramePacer();
        double periodTicks = Stopwatch.Frequency / (double)hz;
        long lastTick = Stopwatch.GetTimestamp();
        long nextTick = lastTick + (long)periodTicks;
        long lastStatsTick = Environment.TickCount64;
        long sent = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await pacer.WaitUntilAsync(nextTick, ct);
                long nowTs = Stopwatch.GetTimestamp();

                double dt = Math.Min(0.1, Math.Max(0.0005, (double)(nowTs - lastTick) / Stopwatch.Frequency));
                lastTick = nowTs;
                nextTick += (long)periodTicks;
                if (nextTick < nowTs - Stopwatch.Frequency / 10)
                    nextTick = nowTs + (long)periodTicks;

                simA.StepInto(bufA, dt);
                await sockA.SendAsync(bufA, host, port, ct);
                sent++;

                if (dual && simB is not null && sockB is not null)
                {
                    simB.StepInto(bufB, dt);
                    await sockB.SendAsync(bufB, host, port, ct);
                    sent++;
                }

                long nowMs = Environment.TickCount64;
                if (nowMs - lastStatsTick >= 3000)
                {
                    lastStatsTick = nowMs;
                    if (dual && simB is not null)
                    {
                        Console.WriteLine($"[sim:{profile}:dual] packets={sent} | A: {simA.Speed * 3.6:F0} km/h G{simA.Gear} | B: {simB.Speed * 3.6:F0} km/h G{simB.Gear}");
                    }
                    else
                    {
                        Console.WriteLine($"[sim:{profile}] packets={sent} speed={simA.Speed * 3.6:F0} km/h rpm={Math.Round(simA.Rpm)} gear={simA.Gear} lap={simA.LapNumber + 1}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    private static UdpClient CreateBoundUdp(string? bindIp)
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        if (!string.IsNullOrWhiteSpace(bindIp) && IPAddress.TryParse(bindIp, out IPAddress? ip))
        {
            try
            {
                client.Client.Bind(new IPEndPoint(ip, 0));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[sim] Warning: failed to bind source IP {bindIp} ({ex.Message}); falling back to default interface.");
            }
        }
        return client;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: fh6-server sim [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --game <fh6|fh5>    Simulated game profile (default: fh6)");
        Console.WriteLine("  --host <ip>         Target server IP (default: 127.0.0.1)");
        Console.WriteLine("  --port <n>          Target UDP port (default: 5555 for fh6, 5300 for fh5)");
        Console.WriteLine("  --hz <n>            Packet rate 10-240 (default: 120)");
        Console.WriteLine("  --dual              Simulate two racing cars concurrently (from 127.0.0.1 & 127.0.0.2)");
        Console.WriteLine("  --source-ip-a <ip>  Local source IP for Car A (default: 127.0.0.1 in --dual)");
        Console.WriteLine("  --source-ip-b <ip>  Local source IP for Car B (default: 127.0.0.2 in --dual)");
    }
}
