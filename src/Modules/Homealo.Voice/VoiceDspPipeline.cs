using System.Buffers.Binary;
using Concentus;
using Concentus.Enums;
using SoundFlow.Extensions.WebRtc.Apm;

namespace Homealo.Voice;

public sealed record VoiceDspOptions(
    bool EnableAec = true,
    bool EnableNs = true,
    bool EnableAgc = true,
    bool EnablePostAecDenoiser = false,
    int NsLevel = 2,
    int BitrateKbps = 128,
    bool UsePushToTalk = false,
    double VadThresholdDb = -42.0,
    int VadHangoverMs = 250);

/// <summary>
/// Real-time 48kHz 20ms (960 frames) voice &amp; Hi-Res stereo DSP pipeline:
/// Far-end speaker loopback -> optional WebRTC APM (48kHz Stereo/Mono AEC3 + NS + AGC + HPF) ->
/// optional Post-AEC stationary noise gate -> VAD (250ms hangover tail) / PTT gate ->
/// Concentus Opus (32..64k Mono VOIP / 128..510k Stereo Fullband Audio) or 48kHz Stereo Lossless PCM (16-bit 1536k / 24-bit 2304k).
/// </summary>
public sealed class VoiceDspPipeline : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 1;
    public const int StereoChannels = 2;
    public const int FrameDurationMs = 20;
    public const int FrameSamples = 960;               // 20ms @ 48kHz per channel
    public const int StereoFrameSamples = FrameSamples * StereoChannels; // 1920 interleaved L/R floats
    public const int ApmSubFrameSamples = 480;         // 10ms @ 48kHz per channel

    public const int Lossless24BitrateKbps = -24;      // 48kHz 24-bit Stereo PCM (2,304 kbps)
    public const int Lossless16BitrateKbps = 0;        // 48kHz 16-bit Stereo PCM (1,536 kbps)
    public const int LosslessBitrateKbps = Lossless16BitrateKbps;
    public const int HighFidelityOpusThresholdKbps = 96;
    public const int MaxOpusBitrateKbps = 510;

    public const byte LosslessJitterMarker = 0xFE;
    public const byte LosslessFormatPcm16Mono = 0x11;   // Legacy 960 * 2 = 1,920 B (2 chunks of 960 B)
    public const byte LosslessFormatPcm16Stereo = 0x12; // 1920 * 2 = 3,840 B (4 chunks of 960 B)
    public const byte LosslessFormatPcm24Stereo = 0x22; // 1920 * 3 = 5,760 B (6 chunks of 960 B)

    public const int LosslessChunkBytes = 960;
    public const int LosslessFragmentHeaderBytes = 2;   // [formatCode, (totalParts << 4) | partIndex]
    public const int LosslessFragmentPayloadBytes = LosslessFragmentHeaderBytes + LosslessChunkBytes; // 962 B (< MTU!)
    public const int LosslessFrameBytes = FrameSamples * sizeof(short); // 1,920 B (legacy mono compat)
    public const int LosslessPcm16StereoFrameBytes = StereoFrameSamples * 2; // 3,840 B
    public const int LosslessPcm24StereoFrameBytes = StereoFrameSamples * 3; // 5,760 B
    public const int LosslessHalfPayloadBytes = 1 + ApmSubFrameSamples * sizeof(short); // Legacy v0.1.4 961 B

    private readonly Lock _apmLock = new();
    private readonly Lock _encLock = new();

    private AudioProcessingModule? _monoApm;
    private StreamConfig? _monoStreamConfig;
    private readonly float[][] _monoSrcBuf = [new float[ApmSubFrameSamples]];
    private readonly float[][] _monoDstBuf = [new float[ApmSubFrameSamples]];
    private readonly float[][] _monoRevBuf = [new float[ApmSubFrameSamples]];

    private AudioProcessingModule? _stereoApm;
    private StreamConfig? _stereoStreamConfig;
    private readonly float[][] _stereoSrcBuf = [new float[ApmSubFrameSamples], new float[ApmSubFrameSamples]];
    private readonly float[][] _stereoDstBuf = [new float[ApmSubFrameSamples], new float[ApmSubFrameSamples]];
    private readonly float[][] _stereoRevBuf = [new float[ApmSubFrameSamples], new float[ApmSubFrameSamples]];

    private IOpusEncoder _monoEncoder;
    private IOpusEncoder _stereoEncoder;
    private readonly float[] _monoDownmixScratch = new float[FrameSamples];
    private VoiceDspOptions _options;
    private bool _apmAvailable;
    private bool _disposed;

    // Post-AEC adaptive noise floor estimator (runs strictly AFTER AEC so echo cancellation stays linear)
    private float _noiseFloorRms = 0.0025f;
    private float _postGainSmooth = 1.0f;

    // VAD / PTT 250ms hangover tail state
    private int _hangoverFramesRemaining;
    private bool _pttHeld;

    public bool IsWebRtcApmActive => _apmAvailable;
    public bool IsLosslessMode => _options.BitrateKbps <= Lossless16BitrateKbps;
    public bool IsLossless24Mode => _options.BitrateKbps == Lossless24BitrateKbps;
    public bool IsStereoMode => _options.BitrateKbps <= Lossless16BitrateKbps || _options.BitrateKbps >= HighFidelityOpusThresholdKbps;
    public bool IsPttHeld { get => Volatile.Read(ref _pttHeld); set => Volatile.Write(ref _pttHeld, value); }

    public string CurrentTxCodecLabel => DescribeBitrateMode(_options.BitrateKbps);

    public VoiceDspPipeline(VoiceDspOptions? options = null)
    {
        _options = options ?? new VoiceDspOptions();
        int monoBitrate = _options.BitrateKbps is > 0 and < HighFidelityOpusThresholdKbps ? _options.BitrateKbps : 64;
        int stereoBitrate = _options.BitrateKbps >= HighFidelityOpusThresholdKbps ? _options.BitrateKbps : 256;
        _monoEncoder = CreateOpusEncoder(monoBitrate, channels: 1);
        _stereoEncoder = CreateOpusEncoder(stereoBitrate, channels: 2);
        TryInitializeWebRtcApm();
    }

    public static string DescribeBitrateMode(int bitrateKbps) => bitrateKbps switch
    {
        <= Lossless24BitrateKbps => "24-bit 立体声无损",
        <= Lossless16BitrateKbps => "16-bit 立体声无损",
        >= HighFidelityOpusThresholdKbps => $"Opus 立体声 {Math.Clamp(bitrateKbps, HighFidelityOpusThresholdKbps, MaxOpusBitrateKbps)}k",
        _ => $"Opus 语音 {Math.Clamp(bitrateKbps, 16, 96)}k"
    };

    public static IOpusEncoder CreateOpusEncoder(int bitrateKbps = 128, int channels = 1)
    {
        int clamped = Math.Clamp(bitrateKbps, 16, MaxOpusBitrateKbps);
        int ch = channels >= 2 ? 2 : 1;
        bool highFidelity = ch == 2 || clamped >= HighFidelityOpusThresholdKbps;
        OpusApplication app = highFidelity ? OpusApplication.OPUS_APPLICATION_AUDIO : OpusApplication.OPUS_APPLICATION_VOIP;

        IOpusEncoder enc = OpusCodecFactory.CreateEncoder(SampleRate, ch, app);
        enc.Bitrate = clamped * 1000;
        enc.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_FULLBAND;
        enc.UseInbandFEC = true;
        // VAD/PTT already gates silence at the pipeline level; disable Opus DTX so Concentus never emits
        // 1-byte DTX suppression frames (0x78) that trigger OpusDecoder OPUS_BAD_ARG exceptions.
        enc.UseDTX = false;
        enc.PacketLossPercent = highFidelity ? 5 : 10;
        enc.Complexity = highFidelity ? 8 : 6;
        enc.SignalType = highFidelity ? OpusSignal.OPUS_SIGNAL_AUTO : OpusSignal.OPUS_SIGNAL_VOICE;
        return enc;
    }

    public static IOpusDecoder CreateOpusDecoder() =>
        OpusCodecFactory.CreateDecoder(SampleRate, Channels);

    public static IOpusDecoder CreateStereoOpusDecoder() =>
        OpusCodecFactory.CreateDecoder(SampleRate, StereoChannels);

    public void UpdateOptions(VoiceDspOptions next)
    {
        _options = next;
        if (next.BitrateKbps > Lossless16BitrateKbps)
        {
            int clamped = Math.Clamp(next.BitrateKbps, 16, MaxOpusBitrateKbps);
            lock (_encLock)
            {
                if (clamped >= HighFidelityOpusThresholdKbps)
                {
                    _stereoEncoder.Bitrate = clamped * 1000;
                    _stereoEncoder.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_FULLBAND;
                }
                else
                {
                    _monoEncoder.Bitrate = clamped * 1000;
                    _monoEncoder.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_FULLBAND;
                }
            }
        }

        lock (_apmLock)
        {
            if (!_disposed)
            {
                if (_monoApm is not null)
                    ApplyApmConfigLocked(_monoApm, next);
                if (_stereoApm is not null)
                    ApplyApmConfigLocked(_stereoApm, next);
            }
        }
    }

    /// <summary>
    /// Feeds mono 960-sample speaker playback audio as AEC reference (legacy/test path).
    /// </summary>
    public void FeedPlaybackReference(ReadOnlySpan<float> farEndFrame960)
    {
        if (farEndFrame960.Length < FrameSamples || !_apmAvailable)
            return;

        lock (_apmLock)
        {
            if (_monoApm is null || _monoStreamConfig is null || _disposed)
                return;

            for (int chunk = 0; chunk < 2; chunk++)
            {
                farEndFrame960.Slice(chunk * ApmSubFrameSamples, ApmSubFrameSamples).CopyTo(_monoRevBuf[0]);
                _monoApm.AnalyzeReverseStream(_monoRevBuf, _monoStreamConfig);
            }
        }
    }

    /// <summary>
    /// Feeds interleaved stereo 1920-sample (960 frames x 2ch) speaker playback audio as AEC reference.
    /// </summary>
    public void FeedStereoPlaybackReference(ReadOnlySpan<float> farEndStereo1920)
    {
        if (farEndStereo1920.Length < StereoFrameSamples || !_apmAvailable)
            return;

        lock (_apmLock)
        {
            if (_stereoApm is null || _stereoStreamConfig is null || _disposed)
                return;

            for (int chunk = 0; chunk < 2; chunk++)
            {
                int frameBase = chunk * ApmSubFrameSamples;
                float[] revL = _stereoRevBuf[0];
                float[] revR = _stereoRevBuf[1];
                for (int i = 0; i < ApmSubFrameSamples; i++)
                {
                    int idx = (frameBase + i) * 2;
                    revL[i] = farEndStereo1920[idx];
                    revR[i] = farEndStereo1920[idx + 1];
                }
                _stereoApm.AnalyzeReverseStream(_stereoRevBuf, _stereoStreamConfig);
            }
        }
    }

    /// <summary>
    /// Processes a mono 20ms (960 samples) microphone capture frame (used by mono unit tests and legacy callers).
    /// </summary>
    public bool ProcessAndEncodeCapture(
        ReadOnlySpan<float> rawMic960,
        Span<float> processedScratch960,
        Span<byte> opusOutput,
        bool isMicMuted,
        out int encodedBytes,
        out float rmsLevel,
        out double levelDb,
        out bool gateOpen)
    {
        encodedBytes = 0;
        if (rawMic960.Length < FrameSamples || processedScratch960.Length < FrameSamples)
        {
            rmsLevel = 0f;
            levelDb = -90.0;
            gateOpen = false;
            return false;
        }

        VoiceDspOptions opts = _options;

        // 1. WebRTC APM (AEC3 + NS + AGC + HPF)
        if (_apmAvailable && (opts.EnableAec || opts.EnableNs || opts.EnableAgc))
        {
            lock (_apmLock)
            {
                if (_monoApm is not null && _monoStreamConfig is not null && !_disposed)
                {
                    _monoApm.SetStreamDelayMs(40);
                    for (int chunk = 0; chunk < 2; chunk++)
                    {
                        rawMic960.Slice(chunk * ApmSubFrameSamples, ApmSubFrameSamples).CopyTo(_monoSrcBuf[0]);
                        _monoApm.ProcessStream(_monoSrcBuf, _monoStreamConfig, _monoStreamConfig, _monoDstBuf);
                        Span<float> dstSlice = processedScratch960.Slice(chunk * ApmSubFrameSamples, ApmSubFrameSamples);
                        _monoDstBuf[0].AsSpan().CopyTo(dstSlice);
                        if (!AllFinite(dstSlice))
                            rawMic960.Slice(chunk * ApmSubFrameSamples, ApmSubFrameSamples).CopyTo(dstSlice);
                    }
                }
                else
                {
                    rawMic960.Slice(0, FrameSamples).CopyTo(processedScratch960);
                }
            }
        }
        else
        {
            rawMic960.Slice(0, FrameSamples).CopyTo(processedScratch960);
        }

        if (opts.EnablePostAecDenoiser)
            ApplyPostAecDenoiser(processedScratch960.Slice(0, FrameSamples));

        rmsLevel = ComputeRms(processedScratch960.Slice(0, FrameSamples));
        levelDb = rmsLevel > 1e-6f ? 20.0 * Math.Log10(rmsLevel) : -96.0;

        if (!EvaluateGate(opts, levelDb, isMicMuted, out gateOpen))
            return false;

        if (opts.BitrateKbps <= Lossless16BitrateKbps)
        {
            if (opusOutput.Length < LosslessFrameBytes)
                return false;
            EncodePcm16(processedScratch960.Slice(0, FrameSamples), opusOutput);
            encodedBytes = LosslessFrameBytes;
            return true;
        }

        lock (_encLock)
        {
            encodedBytes = _monoEncoder.Encode(processedScratch960.Slice(0, FrameSamples), FrameSamples, opusOutput, opusOutput.Length);
        }
        return encodedBytes > 2;
    }

    /// <summary>
    /// Full end-to-end 48kHz Stereo (960 frames x 2ch = 1920 interleaved floats) capture DSP &amp; encoding:
    /// Supports 24-bit Stereo Lossless PCM (2304k), 16-bit Stereo Lossless PCM (1536k),
    /// 128..510k Stereo Fullband Opus Audio, and 32..64k Mono VOIP Opus.
    /// </summary>
    public bool ProcessAndEncodeStereoCapture(
        ReadOnlySpan<float> rawStereo1920,
        Span<float> processedStereo1920,
        Span<byte> payloadOutput,
        bool isMicMuted,
        out int encodedBytes,
        out byte losslessFormatCode,
        out float rmsLevel,
        out double levelDb,
        out bool gateOpen)
    {
        encodedBytes = 0;
        losslessFormatCode = 0;
        if (rawStereo1920.Length < StereoFrameSamples || processedStereo1920.Length < StereoFrameSamples)
        {
            rmsLevel = 0f;
            levelDb = -90.0;
            gateOpen = false;
            return false;
        }

        VoiceDspOptions opts = _options;

        // 1. Optional Stereo WebRTC APM (completely bypassed when all APM checkboxes are off for pure studio passthrough!)
        if (_apmAvailable && (opts.EnableAec || opts.EnableNs || opts.EnableAgc))
        {
            lock (_apmLock)
            {
                if (_stereoApm is not null && _stereoStreamConfig is not null && !_disposed)
                {
                    _stereoApm.SetStreamDelayMs(40);
                    for (int chunk = 0; chunk < 2; chunk++)
                    {
                        int frameBase = chunk * ApmSubFrameSamples;
                        float[] srcL = _stereoSrcBuf[0];
                        float[] srcR = _stereoSrcBuf[1];
                        for (int i = 0; i < ApmSubFrameSamples; i++)
                        {
                            int idx = (frameBase + i) * 2;
                            srcL[i] = rawStereo1920[idx];
                            srcR[i] = rawStereo1920[idx + 1];
                        }

                        _stereoApm.ProcessStream(_stereoSrcBuf, _stereoStreamConfig, _stereoStreamConfig, _stereoDstBuf);

                        float[] dstL = _stereoDstBuf[0];
                        float[] dstR = _stereoDstBuf[1];
                        Span<float> dstInterleaved = processedStereo1920.Slice(frameBase * 2, ApmSubFrameSamples * 2);
                        bool valid = true;
                        for (int i = 0; i < ApmSubFrameSamples; i++)
                        {
                            float l = dstL[i];
                            float r = dstR[i];
                            if (!float.IsFinite(l) || !float.IsFinite(r))
                            {
                                valid = false;
                                break;
                            }
                            dstInterleaved[i * 2] = l;
                            dstInterleaved[i * 2 + 1] = r;
                        }

                        if (!valid)
                            rawStereo1920.Slice(frameBase * 2, ApmSubFrameSamples * 2).CopyTo(dstInterleaved);
                    }
                }
                else
                {
                    rawStereo1920.Slice(0, StereoFrameSamples).CopyTo(processedStereo1920);
                }
            }
        }
        else
        {
            rawStereo1920.Slice(0, StereoFrameSamples).CopyTo(processedStereo1920);
        }

        // 2. Optional Post-AEC Denoiser
        if (opts.EnablePostAecDenoiser)
            ApplyPostAecDenoiser(processedStereo1920.Slice(0, StereoFrameSamples));

        // 3. Measure RMS & dBFS across stereo frame
        rmsLevel = ComputeRms(processedStereo1920.Slice(0, StereoFrameSamples));
        levelDb = rmsLevel > 1e-6f ? 20.0 * Math.Log10(rmsLevel) : -96.0;

        if (!EvaluateGate(opts, levelDb, isMicMuted, out gateOpen))
            return false;

        // 4. Encode according to selected quality tier
        if (opts.BitrateKbps <= Lossless24BitrateKbps)
        {
            if (payloadOutput.Length < LosslessPcm24StereoFrameBytes)
                return false;
            EncodePcm24(processedStereo1920.Slice(0, StereoFrameSamples), payloadOutput);
            encodedBytes = LosslessPcm24StereoFrameBytes;
            losslessFormatCode = LosslessFormatPcm24Stereo;
            return true;
        }

        if (opts.BitrateKbps <= Lossless16BitrateKbps)
        {
            if (payloadOutput.Length < LosslessPcm16StereoFrameBytes)
                return false;
            EncodePcm16(processedStereo1920.Slice(0, StereoFrameSamples), payloadOutput);
            encodedBytes = LosslessPcm16StereoFrameBytes;
            losslessFormatCode = LosslessFormatPcm16Stereo;
            return true;
        }

        if (opts.BitrateKbps >= HighFidelityOpusThresholdKbps)
        {
            lock (_encLock)
            {
                encodedBytes = _stereoEncoder.Encode(processedStereo1920.Slice(0, StereoFrameSamples), FrameSamples, payloadOutput, payloadOutput.Length);
            }
            return encodedBytes > 2;
        }

        // Low-bitrate VOIP mode (32k/64k): downmix stereo -> mono for maximum voice clarity per bit
        for (int i = 0; i < FrameSamples; i++)
            _monoDownmixScratch[i] = 0.5f * (processedStereo1920[i * 2] + processedStereo1920[i * 2 + 1]);

        lock (_encLock)
        {
            encodedBytes = _monoEncoder.Encode(_monoDownmixScratch, FrameSamples, payloadOutput, payloadOutput.Length);
        }
        return encodedBytes > 2;
    }

    private bool EvaluateGate(VoiceDspOptions opts, double levelDb, bool isMicMuted, out bool gateOpen)
    {
        if (isMicMuted)
        {
            _hangoverFramesRemaining = 0;
            gateOpen = false;
            return false;
        }

        int hangoverFrames = Math.Max(1, (int)Math.Ceiling(Math.Clamp(opts.VadHangoverMs, 60, 1000) / (double)FrameDurationMs));
        bool triggered = opts.UsePushToTalk
            ? IsPttHeld
            : levelDb >= opts.VadThresholdDb;

        if (triggered)
        {
            _hangoverFramesRemaining = hangoverFrames;
            gateOpen = true;
            return true;
        }

        if (_hangoverFramesRemaining > 0)
        {
            _hangoverFramesRemaining--;
            gateOpen = true;
            return true;
        }

        gateOpen = false;
        return false;
    }

    public static void EncodePcm16(ReadOnlySpan<float> pcmFloat, Span<byte> pcm16Out)
    {
        for (int i = 0; i < pcmFloat.Length; i++)
        {
            float clamped = Math.Clamp(pcmFloat[i], -1.0f, 1.0f);
            short sample = (short)MathF.Round(clamped * 32767.0f);
            BinaryPrimitives.WriteInt16LittleEndian(pcm16Out.Slice(i * 2, 2), sample);
        }
    }

    public static int DecodePcm16(ReadOnlySpan<byte> pcm16In, Span<float> pcmFloatOut)
    {
        int count = Math.Min(pcm16In.Length / 2, pcmFloatOut.Length);
        const float InvScale = 1.0f / 32768.0f;
        for (int i = 0; i < count; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16In.Slice(i * 2, 2));
            pcmFloatOut[i] = sample * InvScale;
        }
        return count;
    }

    public static void EncodePcm24(ReadOnlySpan<float> pcmFloat, Span<byte> pcm24Out)
    {
        for (int i = 0; i < pcmFloat.Length; i++)
        {
            float clamped = Math.Clamp(pcmFloat[i], -1.0f, 1.0f);
            int sample = (int)MathF.Round(clamped * 8388607.0f);
            sample = Math.Clamp(sample, -8388608, 8388607);
            int offset = i * 3;
            pcm24Out[offset] = (byte)(sample & 0xFF);
            pcm24Out[offset + 1] = (byte)((sample >> 8) & 0xFF);
            pcm24Out[offset + 2] = (byte)((sample >> 16) & 0xFF);
        }
    }

    public static int DecodePcm24(ReadOnlySpan<byte> pcm24In, Span<float> pcmFloatOut)
    {
        int count = Math.Min(pcm24In.Length / 3, pcmFloatOut.Length);
        const float InvScale = 1.0f / 8388608.0f;
        for (int i = 0; i < count; i++)
        {
            int offset = i * 3;
            int raw = pcm24In[offset] | (pcm24In[offset + 1] << 8) | ((sbyte)pcm24In[offset + 2] << 16);
            pcmFloatOut[i] = raw * InvScale;
        }
        return count;
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return 0f;
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            sumSq += s * s;
        }
        return MathF.Sqrt((float)(sumSq / samples.Length));
    }

    /// <summary>
    /// Soft-limiting gain stage (Tanh knee above 0.85) so boosting individual peers up to 200% never clips harshly.
    /// </summary>
    public static void ApplyMasterGainAndSoftLimit(Span<float> mixBuffer, float masterGain)
    {
        for (int i = 0; i < mixBuffer.Length; i++)
        {
            float v = mixBuffer[i] * masterGain;
            if (MathF.Abs(v) > 0.85f)
            {
                float sign = MathF.Sign(v);
                float excess = MathF.Abs(v) - 0.85f;
                v = sign * (0.85f + 0.15f * MathF.Tanh(excess / 0.15f));
            }
            mixBuffer[i] = Math.Clamp(v, -1.0f, 1.0f);
        }
    }

    private static bool AllFinite(ReadOnlySpan<float> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (!float.IsFinite(span[i]))
                return false;
        }
        return true;
    }

    private void ApplyPostAecDenoiser(Span<float> frame)
    {
        float rms = ComputeRms(frame);
        if (rms < _noiseFloorRms)
            _noiseFloorRms = _noiseFloorRms * 0.85f + rms * 0.15f;
        else
            _noiseFloorRms = MathF.Min(0.025f, _noiseFloorRms * 0.992f + rms * 0.008f);

        float snr = rms / MathF.Max(1e-5f, _noiseFloorRms);
        float targetGain = snr < 1.6f
            ? 0.08f
            : snr > 3.2f
                ? 1.0f
                : 0.08f + 0.92f * ((snr - 1.6f) / 1.6f);

        _postGainSmooth = _postGainSmooth * 0.65f + targetGain * 0.35f;
        if (_postGainSmooth < 0.995f)
        {
            for (int i = 0; i < frame.Length; i++)
                frame[i] *= _postGainSmooth;
        }
    }

    private void TryInitializeWebRtcApm()
    {
        try
        {
            var monoApm = new AudioProcessingModule();
            var monoCfg = new StreamConfig(SampleRate, Channels);
            ApplyApmConfigLocked(monoApm, _options);
            monoApm.Initialize();

            var stereoApm = new AudioProcessingModule();
            var stereoCfg = new StreamConfig(SampleRate, StereoChannels);
            ApplyApmConfigLocked(stereoApm, _options);
            stereoApm.Initialize();

            _monoApm = monoApm;
            _monoStreamConfig = monoCfg;
            _stereoApm = stereoApm;
            _stereoStreamConfig = stereoCfg;
            _apmAvailable = true;
        }
        catch
        {
            _apmAvailable = false;
        }
    }

    private static void ApplyApmConfigLocked(AudioProcessingModule apm, VoiceDspOptions opts)
    {
        using var config = new ApmConfig();
        // Always use fullband 48kHz AEC3 (mobileMode: false); legacy AECM downsamples to 16kHz and produces NaN on 48kHz float streams.
        config.SetEchoCanceller(opts.EnableAec, mobileMode: false);
        NoiseSuppressionLevel nsLevel = opts.NsLevel switch
        {
            0 => NoiseSuppressionLevel.Low,
            1 => NoiseSuppressionLevel.Moderate,
            3 => NoiseSuppressionLevel.VeryHigh,
            _ => NoiseSuppressionLevel.High
        };
        config.SetNoiseSuppression(opts.EnableNs, nsLevel);
        config.SetGainController1(opts.EnableAgc, GainControlMode.AdaptiveDigital, targetLevelDbfs: 3, compressionGainDb: 9, enableLimiter: true);
        config.SetGainController2(opts.EnableAgc);
        config.SetHighPassFilter(true);
        apm.ApplyConfig(config);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_apmLock)
        {
            _monoApm?.Dispose();
            _monoApm = null;
            _monoStreamConfig?.Dispose();
            _monoStreamConfig = null;
            _stereoApm?.Dispose();
            _stereoApm = null;
            _stereoStreamConfig?.Dispose();
            _stereoStreamConfig = null;
            _apmAvailable = false;
        }
    }
}
