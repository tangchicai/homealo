using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace ForzaTelemetry.Core;

public static class DumpRunner
{
    private const int CaptureDelaySeconds = 5;
    private const int TotalCaptures = 3;

    public static async Task<int> RunCliAsync(string[] args, CancellationToken ct)
    {
        int port = 5555;
        string? rawPort = CliOptions.GetArg(args, "--port") ?? Environment.GetEnvironmentVariable("UDP_PORT");
        if (!string.IsNullOrWhiteSpace(rawPort) && int.TryParse(rawPort, out int parsed) && parsed is > 0 and <= 65535)
            port = parsed;

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));

        Console.WriteLine($"Listening UDP 0.0.0.0:{port}");
        Console.WriteLine("（如需抓取旧端口 5300，请运行: fh6-server dump --port 5300）");
        Console.WriteLine();
        Console.WriteLine("使用方法：");
        Console.WriteLine("1. 在此窗口按回车");
        Console.WriteLine($"2. 程序倒计时 {CaptureDelaySeconds} 秒");
        Console.WriteLine("3. 切回游戏保持目标状态，自动抓取最新数据包并解析");
        Console.WriteLine();
        Console.WriteLine("准备好后按回车开始第 1 次抓包。");

        byte[]? latestMsg = null;
        IPEndPoint? latestEp = null;
        var gate = new Lock();

        Task recvTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    UdpReceiveResult res = await udp.ReceiveAsync(ct);
                    lock (gate)
                    {
                        latestMsg = res.Buffer;
                        latestEp = res.RemoteEndPoint;
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
            }
        }, ct);

        int captureIndex = 0;
        while (!ct.IsCancellationRequested && captureIndex < TotalCaptures)
        {
            string? line = await Task.Run(Console.ReadLine, ct);
            if (line is null)
                break;

            byte[]? snapshot;
            lock (gate) snapshot = latestMsg;
            if (snapshot is null)
            {
                Console.WriteLine("还没收到任何 UDP 包，请确认：");
                Console.WriteLine("- FH4 / FH5 / FH6 的 Data Out 已开启");
                Console.WriteLine($"- 游戏内端口已填 {port}（FH6 推荐 5555，避开 5200-5300）");
                Console.WriteLine("- 电脑防火墙未拦截");
                continue;
            }

            Console.WriteLine($"开始倒计时 {CaptureDelaySeconds} 秒，请立刻切回游戏并保持目标状态...");
            for (int remain = CaptureDelaySeconds - 1; remain >= 1; remain--)
            {
                await Task.Delay(1000, ct);
                Console.WriteLine($"{remain}...");
            }
            await Task.Delay(1000, ct);

            IPEndPoint? ep;
            lock (gate)
            {
                snapshot = latestMsg;
                ep = latestEp;
            }

            if (snapshot is not null && ep is not null)
            {
                captureIndex++;
                PrintPacket(snapshot, ep, captureIndex);
                if (captureIndex >= TotalCaptures)
                    Console.WriteLine($"已抓满 {TotalCaptures} 包，程序退出。");
                else
                    Console.WriteLine($"请把车切到下一个状态后，再按回车抓第 {captureIndex + 1} 包。");
            }
        }

        udp.Dispose();
        try { await recvTask; } catch { }
        return 0;
    }

    private static void PrintPacket(byte[] msg, IPEndPoint ep, int index)
    {
        Console.WriteLine($"\n=== capture {index} len={msg.Length} from {ep.Address}:{ep.Port} ===");
        Console.WriteLine("HEX:");
        Console.WriteLine(Convert.ToHexStringLower(msg));

        if (msg.Length >= 232)
        {
            try
            {
                ParsedTelemetry p = ForzaParser.Parse(msg, "auto");
                Console.WriteLine("\nParsed summary:");
                Console.WriteLine($"  format={p.Format} game={p.DetectedGame} raceOn={p.IsRaceOn} speed={p.SpeedKph:F1} km/h rpm={Math.Round(p.CurrentEngineRpm)}/{Math.Round(p.EngineMaxRpm)} gear={p.GearText}");
                Console.WriteLine($"  class={p.CarClassText} (raw={p.CarClass}) pi={p.CarPerformanceIndex} ordinal={p.Ordinal} carGroup={p.CarGroup} smashDv={p.SmashableVelDiff:F2} smashMass={p.SmashableMass:F1}");
            }
            catch { }
        }

        Console.WriteLine("\n4-byte decode:");
        ReadOnlySpan<byte> span = msg;
        for (int i = 0; i + 4 <= span.Length; i += 4)
        {
            ReadOnlySpan<byte> slice = span.Slice(i, 4);
            string hex = Convert.ToHexStringLower(slice);
            float f = BinaryPrimitives.ReadSingleLittleEndian(slice);
            int si = BinaryPrimitives.ReadInt32LittleEndian(slice);
            uint ui = BinaryPrimitives.ReadUInt32LittleEndian(slice);
            Console.WriteLine($"@{i,3} hex={hex} f={f} i={si} u={ui}");
        }

        Console.WriteLine("\n--- end ---\n");
    }
}
