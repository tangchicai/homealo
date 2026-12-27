using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Concentus;
using Homealo.Core;
using Homealo.Host.Core;
using Homealo.Networking;
using Homealo.UI.Controls.Voice;
using Homealo.Voice;
using SkiaSharp;

namespace Homealo.Modules.Tests;

public sealed class VoiceModuleTests
{
    private sealed class SyntheticVoiceAudioDevice : IVoiceAudioDevice
    {
        private Action<ReadOnlySpan<float>>? _onCapture;
        private Action<Span<float>>? _onPullPlayback;
        public bool IsRunning { get; private set; }
        public string StatusMessage => "Synthetic Test Audio Device";

        public (List<AudioDeviceOption> CaptureDevices, List<AudioDeviceOption> PlaybackDevices) EnumerateDevices() =>
            ([new("Test Mic", true)], [new("Test Speaker", true)]);

        public bool StartAudio(string? captureDeviceName, string? playbackDeviceName, Action<ReadOnlySpan<float>> onCaptureFrame960, Action<Span<float>> onPullPlaybackFrame960)
        {
            _onCapture = onCaptureFrame960;
            _onPullPlayback = onPullPlaybackFrame960;
            IsRunning = true;
            return true;
        }

        public void StopAudio()
        {
            IsRunning = false;
            _onCapture = null;
            _onPullPlayback = null;
        }

        public void InjectCaptureFrame(ReadOnlySpan<float> pcm) => _onCapture?.Invoke(pcm);

        public float PullPlaybackAndMeasureRms()
        {
            float[] buf = new float[VoiceDspPipeline.FrameSamples];
            _onPullPlayback?.Invoke(buf);
            return VoiceDspPipeline.ComputeRms(buf);
        }

        public (float LeftRms, float RightRms) PullStereoPlaybackAndMeasureChannels()
        {
            float[] buf = new float[VoiceDspPipeline.StereoFrameSamples];
            _onPullPlayback?.Invoke(buf);
            double sumL = 0, sumR = 0;
            for (int i = 0; i < VoiceDspPipeline.FrameSamples; i++)
            {
                float l = buf[i * 2];
                float r = buf[i * 2 + 1];
                sumL += l * l;
                sumR += r * r;
            }
            return (MathF.Sqrt((float)(sumL / VoiceDspPipeline.FrameSamples)), MathF.Sqrt((float)(sumR / VoiceDspPipeline.FrameSamples)));
        }

        public void Dispose() => StopAudio();
    }

    private static float[] GenerateTone960(double freqHz, float amplitude, int frameIndex)
    {
        float[] frame = new float[VoiceDspPipeline.FrameSamples];
        int baseSample = frameIndex * VoiceDspPipeline.FrameSamples;
        for (int i = 0; i < frame.Length; i++)
        {
            double t = (baseSample + i) / (double)VoiceDspPipeline.SampleRate;
            frame[i] = (float)(Math.Sin(2.0 * Math.PI * freqHz * t) * amplitude);
        }
        return frame;
    }

    [Test]
    public async Task VoicePacketCodecSupports16BytePlaintextAndChaCha20Poly1305Aead()
    {
        byte[] sampleOpus = [0xAA, 0xBB, 0xCC, 0xDD, 0x11, 0x22, 0x33, 0x44, 0x55];
        byte[] wire = new byte[128];
        byte[] decoded = new byte[128];

        // 1. Plaintext WireGuard mode (exact 16-byte header)
        int plainLen = VoicePacketCodec.WritePacket(
            wire,
            VoicePacketType.Audio,
            VoicePacketOptions.HasFec,
            senderPeerId: 42,
            targetPeerId: 0,
            sequence: 1024,
            timestampMs16: 5000,
            payload: sampleOpus);
        await Assert.That(plainLen).IsEqualTo(VoicePacketCodec.HeaderSize + sampleOpus.Length);

        bool plainOk = VoicePacketCodec.TryDecodePayload(wire.AsSpan(0, plainLen), decoded, ReadOnlySpan<byte>.Empty, out VoicePacketHeader ph, out int decPlainLen);
        await Assert.That(plainOk).IsTrue();
        await Assert.That(ph.SenderPeerId).IsEqualTo(42u);
        await Assert.That(ph.Sequence).IsEqualTo((ushort)1024);
        await Assert.That(ph.Type).IsEqualTo(VoicePacketType.Audio);
        await Assert.That(decoded.AsSpan(0, decPlainLen).SequenceEqual(sampleOpus)).IsTrue();

        // 2. LAN PSK ChaCha20Poly1305 AEAD mode
        byte[] key = VoicePacketCodec.DeriveRoomKey("squad-1", "my-lan-secret")!;
        byte[] wrongKey = VoicePacketCodec.DeriveRoomKey("squad-1", "wrong-secret")!;

        int encLen = VoicePacketCodec.WritePacket(
            wire,
            VoicePacketType.Audio,
            VoicePacketOptions.HasFec | VoicePacketOptions.Relayed,
            senderPeerId: 7,
            targetPeerId: 9,
            sequence: 55,
            timestampMs16: 1234,
            payload: sampleOpus,
            roomKey: key,
            nonceCounter: 99);
        await Assert.That(encLen).IsEqualTo(VoicePacketCodec.HeaderSize + VoicePacketCodec.EncryptionOverhead + sampleOpus.Length);

        bool decOk = VoicePacketCodec.TryDecodePayload(wire.AsSpan(0, encLen), decoded, key, out VoicePacketHeader eh, out int decEncLen);
        await Assert.That(decOk).IsTrue();
        await Assert.That((eh.Options & VoicePacketOptions.Encrypted) != 0).IsTrue();
        await Assert.That(eh.TargetPeerId).IsEqualTo(9u);
        await Assert.That(decoded.AsSpan(0, decEncLen).SequenceEqual(sampleOpus)).IsTrue();

        // Wrong PSK rejected
        await Assert.That(VoicePacketCodec.TryDecodePayload(wire.AsSpan(0, encLen), decoded, wrongKey, out _, out _)).IsFalse();

        // Tampered AAD header byte rejected
        byte[] tampered = wire.AsSpan(0, encLen).ToArray();
        tampered[13] ^= 0x01; // flip sequence LSB in AAD
        await Assert.That(VoicePacketCodec.TryDecodePayload(tampered, decoded, key, out _, out _)).IsFalse();

        // Plaintext audio rejected when room requires PSK
        await Assert.That(VoicePacketCodec.TryDecodePayload(wire.AsSpan(0, plainLen), decoded, key, out _, out _)).IsFalse();
    }

    [Test]
    public async Task AdaptiveJitterBufferHandlesReorderInbandFecPlcRolloverAndAdaptiveDepth()
    {
        var jb = new AdaptiveJitterBuffer();
        byte[] outBuf = new byte[128];

        // Out-of-order push: 10, 12, 11 -> pops cleanly in order 10, 11, 12
        jb.Push(10, 200, [10], 1000);
        jb.Push(12, 240, [12], 1042);
        jb.Push(11, 220, [11], 1025);

        await Assert.That(jb.PopNext(outBuf, out int l0)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(l0).IsEqualTo(1);
        await Assert.That(outBuf[0]).IsEqualTo((byte)10);

        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)11);

        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)12);

        // Simulate missing seq 13 while seq 14 already arrived -> triggers UseInbandFec with seq 14's bytes, then FrameReady for seq 14!
        jb.Push(14, 280, [14, 99], 1080);
        await Assert.That(jb.PopNext(outBuf, out int fecLen)).IsEqualTo(JitterPopStatus.UseInbandFec);
        await Assert.That(fecLen).IsEqualTo(2);
        await Assert.That(outBuf[0]).IsEqualTo((byte)14);

        await Assert.That(jb.PopNext(outBuf, out int nextLen)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(nextLen).IsEqualTo(2);
        await Assert.That(outBuf[0]).IsEqualTo((byte)14);

        await Assert.That(jb.LossPercent2s).IsGreaterThan(0.0);
        await Assert.That(jb.TargetDepthMs).IsGreaterThanOrEqualTo(40);
        await Assert.That(jb.TargetDepthMs).IsLessThanOrEqualTo(120);

        // Verify uint16 rollover (65535 -> 0 -> 1)
        jb.Reset();
        jb.Push(65535, 65500, [0xF1], 2000);
        jb.Push(0, 65520, [0xF2], 2020);
        jb.Push(1, 4, [0xF3], 2040);

        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)0xF1);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)0xF2);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)0xF3);
    }

    [Test]
    public async Task DspPipelineRunsWebRtcApmOpusCodecVadHangoverPttAndSoftLimiter()
    {
        using var dsp = new VoiceDspPipeline(new VoiceDspOptions(
            EnableAec: true,
            EnableNs: true,
            EnableAgc: true,
            EnablePostAecDenoiser: true,
            VadThresholdDb: -40.0,
            VadHangoverMs: 240));

        if (OperatingSystem.IsWindows())
            await Assert.That(dsp.IsWebRtcApmActive).IsTrue();

        IOpusDecoder decoder = VoiceDspPipeline.CreateOpusDecoder();
        float[] processed = new float[VoiceDspPipeline.FrameSamples];
        float[] decoded = new float[VoiceDspPipeline.FrameSamples];
        byte[] opusOut = new byte[512];
        float[] silence = new float[VoiceDspPipeline.FrameSamples];

        // Feed speaker echo reference + active 440Hz voice frames
        int encodedFrames = 0;
        float maxDecodedRms = 0f;
        for (int i = 0; i < 6; i++)
        {
            float[] farEnd = GenerateTone960(880.0, 0.15f, i);
            float[] mic = GenerateTone960(440.0, 0.35f, i);
            dsp.FeedPlaybackReference(farEnd);

            bool ok = dsp.ProcessAndEncodeCapture(mic, processed, opusOut, isMicMuted: false, out int bytes, out _, out _, out bool gateOpen);
            if (ok && bytes > 0)
            {
                encodedFrames++;
                await Assert.That(gateOpen).IsTrue();
                int samples = decoder.Decode(opusOut.AsSpan(0, bytes), decoded, VoiceDspPipeline.FrameSamples, decode_fec: false);
                await Assert.That(samples).IsEqualTo(VoiceDspPipeline.FrameSamples);
                maxDecodedRms = MathF.Max(maxDecodedRms, VoiceDspPipeline.ComputeRms(decoded));
            }
        }

        await Assert.That(encodedFrames).IsGreaterThanOrEqualTo(4);
        await Assert.That(maxDecodedRms).IsGreaterThan(0.02f);

        // Verify VAD hangover (~240ms = 12 frames) keeps gate open on trailing silence, then closes!
        int openDuringSilence = 0;
        for (int i = 0; i < 20; i++)
        {
            dsp.ProcessAndEncodeCapture(silence, processed, opusOut, isMicMuted: false, out _, out _, out _, out bool gateOpen);
            if (gateOpen) openDuringSilence++;
        }
        await Assert.That(openDuringSilence).IsGreaterThanOrEqualTo(10);
        await Assert.That(openDuringSilence).IsLessThanOrEqualTo(14);

        // Verify PTT mode blocks speech unless IsPttHeld == true
        dsp.UpdateOptions(new VoiceDspOptions(UsePushToTalk: true, VadHangoverMs: 60));
        float[] loud = GenerateTone960(440.0, 0.4f, 10);
        dsp.IsPttHeld = false;
        bool pttOff = dsp.ProcessAndEncodeCapture(loud, processed, opusOut, isMicMuted: false, out _, out _, out _, out bool pttOffGate);
        await Assert.That(pttOff).IsFalse();
        await Assert.That(pttOffGate).IsFalse();

        dsp.IsPttHeld = true;
        bool pttOn = dsp.ProcessAndEncodeCapture(loud, processed, opusOut, isMicMuted: false, out int pttBytes, out _, out _, out bool pttOnGate);
        await Assert.That(pttOn).IsTrue();
        await Assert.That(pttOnGate).IsTrue();
        await Assert.That(pttBytes).IsGreaterThan(0);

        // Verify Tanh soft-limiter keeps 200% hot mix safely within [-1.0, 1.0]
        float[] hotMix = [1.8f, -2.5f, 0.4f, -0.3f];
        VoiceDspPipeline.ApplyMasterGainAndSoftLimit(hotMix, 2.0f);
        foreach (float s in hotMix)
            await Assert.That(MathF.Abs(s)).IsLessThanOrEqualTo(1.0f);
        await Assert.That(hotMix[0]).IsGreaterThan(0.95f);
    }

    [Test]
    public async Task SignalingHubHandlesConcurrentPeersDuplicateNamesAndCleanShutdown()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-voice-hub-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.VoiceUdpPort = 0;
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Save(settingsStore.Current);

            using var netCoord = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            await using var host = new HomealoHostServer(paths, settingsStore, netCoord);
            EmbeddedHostStatus started = await host.StartAsync();
            await Assert.That(started.IsRunning).IsTrue();
            await Assert.That(host.VoiceRelayUdpPort).IsGreaterThan(0);

            string baseHttp = $"http://127.0.0.1:{started.HttpPort}";
            string baseWs = $"ws://127.0.0.1:{started.HttpPort}/ws/voice";

            // Connect 6 concurrent clients into room "guild"
            var sockets = new List<ClientWebSocket>();
            try
            {
                for (int i = 1; i <= 6; i++)
                {
                    var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri($"{baseWs}?room=guild&name=user{i}"), CancellationToken.None);
                    sockets.Add(ws);
                }

                // Query /api/voice/rooms
                using var http = new HttpClient { BaseAddress = new Uri(baseHttp) };
                using HttpResponseMessage roomsRes = await http.GetAsync("/api/voice/rooms");
                await Assert.That((int)roomsRes.StatusCode).IsEqualTo(200);
                using JsonDocument doc = JsonDocument.Parse(await roomsRes.Content.ReadAsStringAsync());
                await Assert.That(doc.RootElement.GetProperty("udpRelayPort").GetInt32()).IsEqualTo(host.VoiceRelayUdpPort);
                JsonElement rooms = doc.RootElement.GetProperty("rooms");
                await Assert.That(rooms.GetArrayLength()).IsEqualTo(1);
                await Assert.That(rooms[0].GetProperty("roomId").GetString()).IsEqualTo("guild");
                await Assert.That(rooms[0].GetProperty("users").GetInt32()).IsEqualTo(6);

                // Attempt duplicate display name -> server sends error JSON & closes cleanly
                using var dupWs = new ClientWebSocket();
                await dupWs.ConnectAsync(new Uri($"{baseWs}?room=guild&name=user1"), CancellationToken.None);
                byte[] buf = new byte[4096];
                WebSocketReceiveResult r = await dupWs.ReceiveAsync(buf, CancellationToken.None);
                string errText = Encoding.UTF8.GetString(buf, 0, r.Count);
                await Assert.That(errText).Contains("\"type\":\"error\"");
                await Assert.That(errText).Contains("user1");
            }
            finally
            {
                foreach (ClientWebSocket ws in sockets)
                {
                    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
                    ws.Dispose();
                }
            }
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task VoiceSessionEndToEndSupportsDirectP2PAndAutomaticHostRelayWithEncryptedOpusAudio()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-voice-e2e-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.VoiceUdpPort = 0;
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Current.Voice.UsePushToTalk = false;
            settingsStore.Current.Voice.VadThresholdDb = -55.0;
            settingsStore.Current.Voice.EnableAec = true;
            settingsStore.Current.Voice.EnableNs = false;
            settingsStore.Save(settingsStore.Current);

            using var netCoord = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            await using var host = new HomealoHostServer(paths, settingsStore, netCoord);
            EmbeddedHostStatus started = await host.StartAsync();
            string hostUrl = $"http://127.0.0.1:{started.HttpPort}";

            using var audioA = new SyntheticVoiceAudioDevice();
            using var audioB = new SyntheticVoiceAudioDevice();
            await using var peerA = new VoiceSessionService(settingsStore, netCoord, audioA);
            await using var peerB = new VoiceSessionService(settingsStore, netCoord, audioB);

            // Part 1: Direct P2P + LAN ChaCha20Poly1305 PSK encryption
            await peerA.JoinRoomAsync(hostUrl, "racing", "DriverA", roomPsk: "lan-psk-2026");
            await peerB.JoinRoomAsync(hostUrl, "racing", "DriverB", roomPsk: "lan-psk-2026");

            long waitDeadline = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < waitDeadline)
            {
                VoiceSessionSnapshot sa = peerA.GetSnapshot();
                VoiceSessionSnapshot sb = peerB.GetSnapshot();
                if (sa.Peers.Count == 1 && sb.Peers.Count == 1 &&
                    sa.Peers[0].TransportPath == VoiceTransportPath.DirectP2P &&
                    sb.Peers[0].TransportPath == VoiceTransportPath.DirectP2P)
                    break;
                await Task.Delay(40);
            }

            VoiceSessionSnapshot snapADirect = peerA.GetSnapshot();
            VoiceSessionSnapshot snapBDirect = peerB.GetSnapshot();
            await Assert.That(snapADirect.Peers.Count).IsEqualTo(1);
            await Assert.That(snapADirect.Peers[0].TransportPath).IsEqualTo(VoiceTransportPath.DirectP2P);
            await Assert.That(snapBDirect.Peers[0].TransportPath).IsEqualTo(VoiceTransportPath.DirectP2P);

            // Stream 12 frames of 440Hz speech from PeerA -> PeerB over Direct P2P UDP
            float peakHeardDirect = 0f;
            for (int i = 0; i < 12; i++)
            {
                audioA.InjectCaptureFrame(GenerateTone960(440.0, 0.45f, i));
                await Task.Delay(15);
                peakHeardDirect = MathF.Max(peakHeardDirect, audioB.PullPlaybackAndMeasureRms());
            }
            for (int i = 0; i < 6; i++)
                peakHeardDirect = MathF.Max(peakHeardDirect, audioB.PullPlaybackAndMeasureRms());

            await Assert.That(peakHeardDirect).IsGreaterThan(0.02f);

            // Verify per-peer Local Mute silences PeerA on PeerB immediately
            uint peerAId = snapBDirect.Peers[0].PeerId;
            peerB.SetPeerMuted(peerAId, true);
            for (int i = 0; i < 5; i++)
                audioA.InjectCaptureFrame(GenerateTone960(440.0, 0.45f, 20 + i));
            await Task.Delay(40);
            await Assert.That(audioB.PullPlaybackAndMeasureRms()).IsEqualTo(0f);
            peerB.SetPeerMuted(peerAId, false);

            // Part 2: Forced Host-Relay fallback (simulating WireGuard star topology without peer-to-peer forwarding)
            peerA.ForceRelayForTesting = true;
            peerB.ForceRelayForTesting = true;

            long relayDeadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < relayDeadline)
            {
                if (peerA.GetSnapshot().Peers.Count == 1 &&
                    peerA.GetSnapshot().Peers[0].TransportPath == VoiceTransportPath.HostRelay &&
                    peerB.GetSnapshot().Peers[0].TransportPath == VoiceTransportPath.HostRelay)
                    break;
                await Task.Delay(50);
            }

            await Assert.That(peerA.GetSnapshot().Peers[0].TransportPath).IsEqualTo(VoiceTransportPath.HostRelay);
            await Assert.That(peerB.GetSnapshot().Peers[0].TransportPath).IsEqualTo(VoiceTransportPath.HostRelay);

            float peakHeardRelay = 0f;
            for (int i = 0; i < 12; i++)
            {
                audioA.InjectCaptureFrame(GenerateTone960(520.0, 0.45f, 40 + i));
                await Task.Delay(15);
                peakHeardRelay = MathF.Max(peakHeardRelay, audioB.PullPlaybackAndMeasureRms());
            }
            for (int i = 0; i < 6; i++)
                peakHeardRelay = MathF.Max(peakHeardRelay, audioB.PullPlaybackAndMeasureRms());

            await Assert.That(peakHeardRelay).IsGreaterThan(0.02f);

            // Part 3: Verify VoiceMetricsSkiaView renders cleanly with live metrics history
            using var metricsView = new VoiceMetricsSkiaView { VoiceService = peerA, VadThresholdDb = -42.0 };
            using var surface = SKSurface.Create(new SKImageInfo(600, 168, SKColorType.Rgba8888, SKAlphaType.Premul));
            surface.Canvas.Clear(SKColors.Transparent);
            metricsView.RenderSkia(surface.Canvas, new SKRect(0, 0, 600, 168));
            surface.Canvas.Flush();
            using SKImage img = surface.Snapshot();
            using SKPixmap pix = img.PeekPixels();
            ReadOnlySpan<byte> px = pix.GetPixelSpan();
            int nonZero = 0;
            for (int i = 3; i < px.Length; i += 4)
            {
                if (px[i] > 0) nonZero++;
            }
            await Assert.That(nonZero).IsGreaterThan(3000);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task JitterBufferResyncsCleanlyAfterVadSilenceAndEndpointSelectionNeverRoutesLanViaLoopback()
    {
        // 1. After a talkspurt ends and silence drains the jitter buffer, the next talkspurt starting at seq=4 must NOT drop seq=4..5
        var jb = new AdaptiveJitterBuffer();
        byte[] outBuf = new byte[64];

        jb.Push(1, 20, [1], 1000);
        jb.Push(2, 40, [2], 1020);
        jb.Push(3, 60, [3], 1040);

        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);

        // Drain through end-of-talkspurt silence
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.PacketLossConcealment);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.PacketLossConcealment);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.Empty);

        // Next talkspurt resumes immediately at seq=4,5 (because _txSeq only increments on transmitted frames)
        jb.Push(4, 2000, [4], 3000);
        jb.Push(5, 2020, [5], 3020);

        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)4);
        await Assert.That(jb.PopNext(outBuf, out _)).IsEqualTo(JitterPopStatus.FrameReady);
        await Assert.That(outBuf[0]).IsEqualTo((byte)5);

        // 2. Endpoint selection: never select 127.0.0.1 for a non-loopback target; select 0.0.0.0 wildcard when available
        var loOnly = new BoundUdpEndpoint[] { new(System.Net.IPAddress.Loopback, 40001, 1, "lo") };
        await Assert.That(VoiceSessionService.ChooseLocalEndpointForRemote(loOnly, [], System.Net.IPAddress.Parse("192.168.10.114"))).IsNull();

        var withWildcard = new BoundUdpEndpoint[]
        {
            new(System.Net.IPAddress.Loopback, 40001, 1, "lo"),
            new(System.Net.IPAddress.Any, 40002, 0, "Any")
        };
        BoundUdpEndpoint? picked = VoiceSessionService.ChooseLocalEndpointForRemote(withWildcard, [], System.Net.IPAddress.Parse("192.168.10.114"));
        await Assert.That(picked.HasValue).IsTrue();
        await Assert.That(picked!.Value.LocalAddress).IsEqualTo(System.Net.IPAddress.Any);

        // 3. Stereo-to-mono downmix averages L+R cleanly
        float[] stereo = [0.2f, 0.6f, -0.4f, 0.4f];
        float[] mono = new float[2];
        int frames = SoundFlowVoiceAudioDevice.DownmixToMono(stereo, 2, mono);
        await Assert.That(frames).IsEqualTo(2);
        await Assert.That(MathF.Abs(mono[0] - 0.4f)).IsLessThan(1e-5f);
        await Assert.That(MathF.Abs(mono[1])).IsLessThan(1e-5f);
    }

    [Test]
    public async Task OpusEncoderNeverEmitsCrashingDtxFramesAndDecoderSafelyHandlesOneByteAndCorruptPackets()
    {
        using var dsp = new VoiceDspPipeline(new VoiceDspOptions(
            EnableAec: false,
            EnableNs: false,
            EnableAgc: false,
            UsePushToTalk: true));
        dsp.IsPttHeld = true;

        IOpusDecoder decoder = VoiceDspPipeline.CreateOpusDecoder();
        float[] silence = new float[VoiceDspPipeline.FrameSamples];
        float[] processed = new float[VoiceDspPipeline.FrameSamples];
        float[] decoded = new float[VoiceDspPipeline.FrameSamples];
        byte[] opusOut = new byte[512];

        // Previously with UseDTX=true, frame #10 of silence emitted a 1-byte 0x78 DTX marker that crashed Concentus OpusDecoder.Decode
        for (int i = 0; i < 30; i++)
        {
            bool emitted = dsp.ProcessAndEncodeCapture(silence, processed, opusOut, isMicMuted: false, out int len, out _, out _, out _);
            if (emitted)
            {
                await Assert.That(len).IsGreaterThan(2);
                int samples = VoiceSessionService.SafeDecodePeerFrame(decoder, JitterPopStatus.FrameReady, opusOut, len, decoded);
                await Assert.That(samples).IsEqualTo(VoiceDspPipeline.FrameSamples);
            }
        }

        // Explicitly verify SafeDecodePeerFrame handles legacy 1-byte 0x78 DTX frames and corrupt bytes without throwing
        byte[] dtxOneByte = [0x78];
        int dtxSamples = VoiceSessionService.SafeDecodePeerFrame(decoder, JitterPopStatus.FrameReady, dtxOneByte, 1, decoded);
        await Assert.That(dtxSamples).IsEqualTo(VoiceDspPipeline.FrameSamples);

        int dtxFecSamples = VoiceSessionService.SafeDecodePeerFrame(decoder, JitterPopStatus.UseInbandFec, dtxOneByte, 1, decoded);
        await Assert.That(dtxFecSamples).IsEqualTo(VoiceDspPipeline.FrameSamples);

        byte[] corrupt = [0xFF, 0xFE, 0x00, 0x13, 0x77, 0x99, 0x42];
        int corruptSamples = VoiceSessionService.SafeDecodePeerFrame(decoder, JitterPopStatus.FrameReady, corrupt, corrupt.Length, decoded);
        await Assert.That(corruptSamples).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task VoiceSessionSupportsHighBitrateFullbandOpusAndEndToEndLosslessPcm16OverEncryptedUdp()
    {
        // 1. Verify high-bitrate Opus Audio mode (128k / 256k / 510k) and Lossless PCM16 roundtrip in DSP pipeline
        using var dsp = new VoiceDspPipeline(new VoiceDspOptions(
            EnableAec: false, EnableNs: false, EnableAgc: false, BitrateKbps: 256, UsePushToTalk: true));
        dsp.IsPttHeld = true;

        float[] processed = new float[VoiceDspPipeline.FrameSamples];
        byte[] encoded = new byte[2048];
        float[] decoded = new float[VoiceDspPipeline.FrameSamples];
        IOpusDecoder dec = VoiceDspPipeline.CreateOpusDecoder();

        float[] tone = GenerateTone960(1000.0, 0.35f, 0);
        await Assert.That(dsp.ProcessAndEncodeCapture(tone, processed, encoded, false, out int len256, out _, out _, out _)).IsTrue();
        await Assert.That(len256).IsGreaterThan(150);
        await Assert.That(VoiceSessionService.SafeDecodePeerFrame(dec, JitterPopStatus.FrameReady, encoded, len256, decoded)).IsEqualTo(VoiceDspPipeline.FrameSamples);

        // Switch live to Lossless PCM16 (BitrateKbps = 0)
        dsp.UpdateOptions(new VoiceDspOptions(EnableAec: false, EnableNs: false, EnableAgc: false, BitrateKbps: 0, UsePushToTalk: true));
        await Assert.That(dsp.IsLosslessMode).IsTrue();
        await Assert.That(dsp.ProcessAndEncodeCapture(tone, processed, encoded, false, out int lenLossless, out _, out _, out _)).IsTrue();
        await Assert.That(lenLossless).IsEqualTo(VoiceDspPipeline.LosslessFrameBytes);

        int decN = VoiceDspPipeline.DecodePcm16(encoded.AsSpan(0, lenLossless), decoded);
        await Assert.That(decN).IsEqualTo(VoiceDspPipeline.FrameSamples);
        for (int i = 0; i < VoiceDspPipeline.FrameSamples; i++)
            await Assert.That(MathF.Abs(tone[i] - decoded[i])).IsLessThan(0.0002f);

        // 2. End-to-end Lossless PCM16 over real UDP + ChaCha20Poly1305 encryption between two peers
        string tmpDir = Directory.CreateTempSubdirectory("homealo-voice-lossless-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.VoiceUdpPort = 0;
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Current.Voice.BitrateKbps = VoiceDspPipeline.LosslessBitrateKbps;
            settingsStore.Current.Voice.EnableAec = false;
            settingsStore.Current.Voice.EnableNs = false;
            settingsStore.Current.Voice.EnableAgc = false;
            settingsStore.Current.Voice.UsePushToTalk = false;
            settingsStore.Current.Voice.VadThresholdDb = -55.0;
            settingsStore.Save(settingsStore.Current);

            using var netCoord = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            await using var host = new HomealoHostServer(paths, settingsStore, netCoord);
            EmbeddedHostStatus started = await host.StartAsync();
            string hostUrl = $"http://127.0.0.1:{started.HttpPort}";

            using var audioA = new SyntheticVoiceAudioDevice();
            using var audioB = new SyntheticVoiceAudioDevice();
            await using var peerA = new VoiceSessionService(settingsStore, netCoord, audioA);
            await using var peerB = new VoiceSessionService(settingsStore, netCoord, audioB);

            await peerA.JoinRoomAsync(hostUrl, "hifi-room", "StudioA", roomPsk: "lossless-psk");
            await peerB.JoinRoomAsync(hostUrl, "hifi-room", "StudioB", roomPsk: "lossless-psk");

            long deadline = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < deadline)
            {
                if (peerA.GetSnapshot().Peers.Count == 1 && peerB.GetSnapshot().Peers.Count == 1 &&
                    peerA.GetSnapshot().Peers[0].TransportPath == VoiceTransportPath.DirectP2P)
                    break;
                await Task.Delay(40);
            }

            float peakLosslessRms = 0f;
            for (int i = 0; i < 10; i++)
            {
                audioA.InjectCaptureFrame(GenerateTone960(1000.0, 0.4f, i));
                await Task.Delay(15);
                peakLosslessRms = MathF.Max(peakLosslessRms, audioB.PullPlaybackAndMeasureRms());
            }
            for (int i = 0; i < 6; i++)
                peakLosslessRms = MathF.Max(peakLosslessRms, audioB.PullPlaybackAndMeasureRms());

            // 0.4 amplitude sine wave has RMS = 0.4 / sqrt(2) ~= 0.2828
            await Assert.That(peakLosslessRms).IsGreaterThan(0.25f);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task VoiceSessionSupports24BitStereoLosslessWithTrueLeftRightSeparationAndLiveCodecTelemetry()
    {
        // 1. Verify bit-level 24-bit PCM roundtrip precision (< 1e-6 error, 144dB dynamic range!)
        float[] srcStereo = new float[VoiceDspPipeline.StereoFrameSamples];
        byte[] pcm24 = new byte[VoiceDspPipeline.LosslessPcm24StereoFrameBytes];
        float[] decStereo = new float[VoiceDspPipeline.StereoFrameSamples];
        for (int i = 0; i < VoiceDspPipeline.FrameSamples; i++)
        {
            double t = i / 48000.0;
            srcStereo[i * 2] = (float)(0.5 * Math.Sin(2 * Math.PI * 440 * t));      // Loud Left
            srcStereo[i * 2 + 1] = (float)(0.05 * Math.Sin(2 * Math.PI * 1000 * t)); // Quiet Right
        }

        VoiceDspPipeline.EncodePcm24(srcStereo, pcm24);
        int decodedFloats = VoiceDspPipeline.DecodePcm24(pcm24, decStereo);
        await Assert.That(decodedFloats).IsEqualTo(VoiceDspPipeline.StereoFrameSamples);
        for (int i = 0; i < VoiceDspPipeline.StereoFrameSamples; i++)
            await Assert.That(MathF.Abs(srcStereo[i] - decStereo[i])).IsLessThan(1e-5f);

        // 2. End-to-end 24-bit Stereo Lossless (2,304 kbps, 6 MTU-safe fragments per 20ms) with true L/R stereo preservation!
        string tmpDir = Directory.CreateTempSubdirectory("homealo-voice-24bit-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.VoiceUdpPort = 0;
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Current.Voice.BitrateKbps = VoiceDspPipeline.Lossless24BitrateKbps;
            settingsStore.Current.Voice.EnableAec = false;
            settingsStore.Current.Voice.EnableNs = false;
            settingsStore.Current.Voice.EnableAgc = false;
            settingsStore.Current.Voice.UsePushToTalk = false;
            settingsStore.Current.Voice.VadThresholdDb = -55.0;
            settingsStore.Save(settingsStore.Current);

            using var netCoord = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            await using var host = new HomealoHostServer(paths, settingsStore, netCoord);
            EmbeddedHostStatus started = await host.StartAsync();
            string hostUrl = $"http://127.0.0.1:{started.HttpPort}";

            using var audioA = new SyntheticVoiceAudioDevice();
            using var audioB = new SyntheticVoiceAudioDevice();
            await using var peerA = new VoiceSessionService(settingsStore, netCoord, audioA);
            await using var peerB = new VoiceSessionService(settingsStore, netCoord, audioB);

            await peerA.JoinRoomAsync(hostUrl, "hires-room", "HiResA", roomPsk: "hires-24bit");
            await peerB.JoinRoomAsync(hostUrl, "hires-room", "HiResB", roomPsk: "hires-24bit");

            long deadline = Environment.TickCount64 + 4000;
            while (Environment.TickCount64 < deadline)
            {
                if (peerA.GetSnapshot().Peers.Count == 1 && peerB.GetSnapshot().Peers.Count == 1 &&
                    peerA.GetSnapshot().Peers[0].TransportPath == VoiceTransportPath.DirectP2P)
                    break;
                await Task.Delay(40);
            }

            float maxLeft = 0f, maxRight = 0f;
            for (int f = 0; f < 10; f++)
            {
                audioA.InjectCaptureFrame(srcStereo);
                await Task.Delay(15);
                (float l, float r) = audioB.PullStereoPlaybackAndMeasureChannels();
                maxLeft = MathF.Max(maxLeft, l);
                maxRight = MathF.Max(maxRight, r);
            }
            for (int f = 0; f < 6; f++)
            {
                (float l, float r) = audioB.PullStereoPlaybackAndMeasureChannels();
                maxLeft = MathF.Max(maxLeft, l);
                maxRight = MathF.Max(maxRight, r);
            }

            // Left channel (~0.35 RMS) must stay clearly separated from Right channel (~0.035 RMS) -> true stereo, NOT downmixed!
            await Assert.That(maxLeft).IsGreaterThan(0.30f);
            await Assert.That(maxRight).IsGreaterThan(0.02f);
            await Assert.That(maxRight).IsLessThan(0.08f);

            // Live receiver telemetry must report exact 24-bit Stereo Lossless codec label
            VoiceSessionSnapshot snapB = peerB.GetSnapshot();
            await Assert.That(snapB.Peers[0].RxCodecLabel).IsEqualTo("24-bit 立体声无损");
            await Assert.That(peerA.GetSnapshot().TxCodecLabel).IsEqualTo("24-bit 立体声无损");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
