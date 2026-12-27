using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ForzaTelemetry.Core;
using Homealo.Host.Core;

namespace ForzaTelemetry.Tests;

public sealed class UdpCaptureTests
{
    [Test]
    public async Task UdpRecorderWritesLosslesslyAndInspectsSummary()
    {
        string dir = Directory.CreateTempSubdirectory("fh-cap-test-").FullName;
        string file = Path.Combine(dir, "sample.fudp");
        try
        {
            var sim = new TelemetrySimulator("fh6");
            const long startEpoch = 1760000000000L;
            var sentPayloads = new List<byte[]>();

            using (var rec = new UdpRecorder(file, startEpoch))
            {
                for (int i = 0; i < 5; i++)
                {
                    byte[] pkt = sim.Step(1.0 / 60.0);
                    sentPayloads.Add(pkt);
                    bool ok = rec.Write(pkt, i % 2 == 0 ? 5555 : 5300, startEpoch + i * 20);
                    await Assert.That(ok).IsTrue();
                }

                // Backwards clock step is clamped monotonically to lastOffsetMs
                byte[] extra = sim.Step(1.0 / 60.0);
                sentPayloads.Add(extra);
                rec.Write(extra, 5555, startEpoch + 50);

                CaptureStatusDto status = rec.Stop();
                await Assert.That(status.Active).IsFalse();
                await Assert.That(status.PacketCount).IsEqualTo(6L);
                await Assert.That(status.DurationMs).IsEqualTo(80L);
            }

            ParsedCapture cap = UdpRecorder.ReadCaptureFile(file);
            await Assert.That(cap.Version).IsEqualTo((ushort)1);
            await Assert.That(cap.StartEpochMs).IsEqualTo(startEpoch);
            await Assert.That(cap.Truncated).IsFalse();
            await Assert.That(cap.Frames.Count).IsEqualTo(6);
            await Assert.That(cap.DurationMs).IsEqualTo(80L);
            await Assert.That(cap.Frames[0].Port).IsEqualTo((ushort)5555);
            await Assert.That(cap.Frames[1].Port).IsEqualTo((ushort)5300);
            await Assert.That(cap.Frames[5].OffsetMs).IsEqualTo(80u);

            for (int i = 0; i < sentPayloads.Count; i++)
                await Assert.That(cap.Frames[i].Payload.AsSpan().SequenceEqual(sentPayloads[i])).IsTrue();

            CaptureInspectSummaryDto summary = UdpRecorder.InspectCapture(cap);
            await Assert.That(summary.PacketCount).IsEqualTo(6);
            await Assert.That(summary.Ports).IsEquivalentTo([5300, 5555]);
            await Assert.That(summary.PacketSizes).IsEquivalentTo([324]);
            await Assert.That(summary.DetectedGames).Contains("FH6");
            await Assert.That(summary.CarOrdinals).IsEquivalentTo([3781]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ParseCaptureBufferHandlesTruncationAndRejectsBadHeaders()
    {
        string dir = Directory.CreateTempSubdirectory("fh-cap-trunc-").FullName;
        string file = Path.Combine(dir, "trunc.fudp");
        try
        {
            using (var rec = new UdpRecorder(file, 1000))
            {
                byte[] p1 = new byte[232];
                Array.Fill(p1, (byte)0xAA);
                byte[] p2 = new byte[232];
                Array.Fill(p2, (byte)0xBB);
                rec.Write(p1, 5555, 1000);
                rec.Write(p2, 5555, 1050);
                rec.Stop();
            }

            byte[] full = File.ReadAllBytes(file);
            ParsedCapture parsed = UdpRecorder.ParseCaptureBuffer(full.AsSpan(0, full.Length - 40));
            await Assert.That(parsed.Truncated).IsTrue();
            await Assert.That(parsed.Frames.Count).IsEqualTo(1);
            await Assert.That(parsed.Frames[0].Payload[0]).IsEqualTo((byte)0xAA);

            await Assert.That(() => UdpRecorder.ParseCaptureBuffer("NOPE0123456789abcdef"u8)).Throws<InvalidDataException>();
            await Assert.That(() => UdpRecorder.ParseCaptureBuffer(new byte[8])).Throws<ArgumentOutOfRangeException>();

            byte[] badVer = [.. full];
            BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
            await Assert.That(() => UdpRecorder.ParseCaptureBuffer(badVer)).Throws<InvalidDataException>();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task SanitizeCaptureNamePreventsPathTraversal()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "fh-rec-base");
        string p1 = UdpRecorder.SanitizeCaptureName("../../etc/passwd", baseDir);
        await Assert.That(Path.GetDirectoryName(p1)).IsEqualTo(baseDir);
        await Assert.That(Path.GetFileName(p1)).EndsWith(".fudp");
        await Assert.That(Path.GetFileName(p1)).DoesNotContain("..");

        string p2 = UdpRecorder.SanitizeCaptureName("my lap 01.fudp", baseDir);
        await Assert.That(p2).IsEqualTo(Path.Combine(baseDir, "my-lap-01.fudp"));

        string p3 = UdpRecorder.SanitizeCaptureName("   ", baseDir, new DateTime(2026, 1, 2, 3, 4, 5));
        await Assert.That(p3).IsEqualTo(Path.Combine(baseDir, "capture-20260102-030405.fudp"));
    }

    [Test]
    public async Task ReplayCaptureDeliversUdpAndSupportsAbort()
    {
        string dir = Directory.CreateTempSubdirectory("fh-cap-replay-").FullName;
        string file = Path.Combine(dir, "replay.fudp");
        using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;

        try
        {
            using (var rec = new UdpRecorder(file, 5000))
            {
                for (int i = 0; i < 4; i++)
                {
                    byte[] pkt = new byte[232];
                    Array.Fill(pkt, (byte)(i + 1));
                    rec.Write(pkt, 5555, 5000 + i * 25);
                }
                rec.Stop();
            }

            var received = new List<byte[]>();
            using var recvCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task recvTask = Task.Run(async () =>
            {
                while (received.Count < 4 && !recvCts.IsCancellationRequested)
                {
                    UdpReceiveResult r = await receiver.ReceiveAsync(recvCts.Token);
                    received.Add(r.Buffer);
                }
            }, recvCts.Token);

            ReplayResult res = await ReplayRunner.ReplayCaptureAsync(file, new ReplayOptions { Host = "127.0.0.1", Port = port, Speed = 5 });
            await Assert.That(res.Sent).IsEqualTo(4L);
            await Assert.That(res.Loops).IsEqualTo(1);
            await Assert.That(res.Aborted).IsFalse();

            await recvTask;
            await Assert.That(received.Count).IsEqualTo(4);
            await Assert.That(received[0][0]).IsEqualTo((byte)1);
            await Assert.That(received[3][0]).IsEqualTo((byte)4);

            // Verify cancellation stops a looped replay promptly
            using var loopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
            ReplayResult loopRes = await ReplayRunner.ReplayCaptureAsync(file, new ReplayOptions
            {
                Host = "127.0.0.1",
                Port = port,
                Speed = 2,
                Loop = true
            }, loopCts.Token);
            await Assert.That(loopRes.Aborted).IsTrue();
            await Assert.That(loopRes.Sent).IsGreaterThanOrEqualTo(1L);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
