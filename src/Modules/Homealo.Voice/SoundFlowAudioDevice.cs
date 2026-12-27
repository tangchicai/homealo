using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace Homealo.Voice;

public sealed record AudioDeviceOption(string Name, bool IsDefault)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Name)
        ? "系统默认设备 (自动)"
        : IsDefault ? $"{Name} (默认)" : Name;

    public override string ToString() => DisplayLabel;
}

public interface IVoiceAudioDevice : IDisposable
{
    bool IsRunning { get; }
    string StatusMessage { get; }
    (List<AudioDeviceOption> CaptureDevices, List<AudioDeviceOption> PlaybackDevices) EnumerateDevices();
    bool StartAudio(
        string? captureDeviceName,
        string? playbackDeviceName,
        Action<ReadOnlySpan<float>> onCaptureFrame,
        Action<Span<float>> onPullPlaybackFrame);
    void StopAudio();
}

/// <summary>
/// Cross-platform full-duplex 48kHz Stereo (F32 / 24-bit mantissa) audio device powered by SoundFlow (miniaudio).
/// Normalizes arbitrary OS audio callback block sizes and channel counts into exact 960-frame interleaved stereo blocks (1920 floats = 20ms @ 48kHz Stereo).
/// </summary>
public sealed class SoundFlowVoiceAudioDevice : IVoiceAudioDevice
{
    private const int FrameSamples = VoiceDspPipeline.FrameSamples;
    private const int StereoFrameSamples = VoiceDspPipeline.StereoFrameSamples;

    private sealed class VoicePlaybackSource : SoundComponent
    {
        private readonly Action<Span<float>> _pullStereo1920;
        private readonly float[] _ring = new float[StereoFrameSamples * 4];
        private int _readPos;
        private int _availableFrames;
        private readonly float[] _pullScratch = new float[StereoFrameSamples];

        public VoicePlaybackSource(AudioEngine engine, AudioFormat format, Action<Span<float>> pullStereo1920)
            : base(engine, format)
        {
            _pullStereo1920 = pullStereo1920;
            Name = "HomealoVoicePlayback";
        }

        protected override void GenerateAudio(Span<float> buffer, int channels)
        {
            try
            {
                int chCount = Math.Max(1, channels);
                int framesNeeded = Math.Max(0, buffer.Length / chCount);
                for (int f = 0; f < framesNeeded; f++)
                {
                    if (_availableFrames == 0)
                    {
                        _pullScratch.AsSpan().Clear();
                        _pullStereo1920(_pullScratch);
                        _pullScratch.AsSpan().CopyTo(_ring);
                        _readPos = 0;
                        _availableFrames = FrameSamples;
                    }

                    float left = _ring[_readPos++];
                    float right = _ring[_readPos++];
                    _availableFrames--;

                    if (chCount == 2)
                    {
                        int baseIdx = f * 2;
                        buffer[baseIdx] = left;
                        buffer[baseIdx + 1] = right;
                    }
                    else if (chCount == 1)
                    {
                        buffer[f] = 0.5f * (left + right);
                    }
                    else
                    {
                        int baseIdx = f * chCount;
                        buffer[baseIdx] = left;
                        buffer[baseIdx + 1] = right;
                        for (int ch = 2; ch < chCount; ch++)
                            buffer[baseIdx + ch] = 0f;
                    }
                }
            }
            catch
            {
                buffer.Clear();
            }
        }
    }

    private readonly Lock _gate = new();
    private MiniAudioEngine? _engine;
    private AudioCaptureDevice? _captureDevice;
    private AudioPlaybackDevice? _playbackDevice;
    private VoicePlaybackSource? _playbackSource;

    private readonly float[] _captureStereoAccum = new float[StereoFrameSamples];
    private float[] _captureStereoScratch = new float[StereoFrameSamples * 2];
    private int _captureAccumFloats;
    private int _captureChannels = 2;
    private Action<ReadOnlySpan<float>>? _onCaptureFrame;
    private bool _running;
    private bool _disposed;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public string StatusMessage { get; private set; } = "音频引擎待启动";

    public (List<AudioDeviceOption> CaptureDevices, List<AudioDeviceOption> PlaybackDevices) EnumerateDevices()
    {
        var captures = new List<AudioDeviceOption>();
        var playbacks = new List<AudioDeviceOption>();
        lock (_gate)
        {
            if (_disposed) return (captures, playbacks);
            try
            {
                EnsureEngineLocked();
                _engine!.UpdateAudioDevicesInfo();
                foreach (DeviceInfo d in _engine.CaptureDevices)
                {
                    if (!string.IsNullOrWhiteSpace(d.Name))
                        captures.Add(new AudioDeviceOption(d.Name, d.IsDefault));
                }
                foreach (DeviceInfo d in _engine.PlaybackDevices)
                {
                    if (!string.IsNullOrWhiteSpace(d.Name))
                        playbacks.Add(new AudioDeviceOption(d.Name, d.IsDefault));
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"音频设备枚举异常（将使用系统默认）: {ex.Message}";
            }
        }

        // Always keep an automatic OS-default option (especially important on Android AAudio where device lists may be empty)
        if (captures.Count == 0)
            captures.Add(new AudioDeviceOption(string.Empty, true));
        if (playbacks.Count == 0)
            playbacks.Add(new AudioDeviceOption(string.Empty, true));

        return (captures, playbacks);
    }

    public bool StartAudio(
        string? captureDeviceName,
        string? playbackDeviceName,
        Action<ReadOnlySpan<float>> onCaptureFrame,
        Action<Span<float>> onPullPlaybackFrame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopLocked();

            try
            {
                EnsureEngineLocked();
                try { _engine!.UpdateAudioDevicesInfo(); } catch { }

                DeviceInfo? capInfo = ResolveDevice(_engine!.CaptureDevices, captureDeviceName);
                DeviceInfo? playInfo = ResolveDevice(_engine.PlaybackDevices, playbackDeviceName);

                _onCaptureFrame = onCaptureFrame;
                _captureAccumFloats = 0;
                _captureChannels = 2;

                string? playError = null;
                string? capError = null;

                // 1. Initialize Playback independently (prefer 2ch stereo 48kHz F32, fallback 1ch)
                try
                {
                    _playbackDevice = OpenPlaybackWithFallback(_engine, playInfo);
                    _playbackSource = new VoicePlaybackSource(_engine, _playbackDevice.Format, onPullPlaybackFrame);
                    _playbackDevice.MasterMixer.AddComponent(_playbackSource);
                    _playbackDevice.Start();
                }
                catch (Exception ex)
                {
                    playError = ex.Message;
                    CleanupPlaybackLocked();
                }

                // 2. Initialize Capture independently (prefer 2ch stereo 48kHz F32 to preserve true L/R sources, fallback 1ch mono)
                try
                {
                    _captureDevice = OpenCaptureWithFallback(_engine, capInfo);
                    _captureChannels = Math.Max(1, _captureDevice.Format.Channels);
                    _captureDevice.OnAudioProcessed += HandleCaptureSamples;
                    _captureDevice.Start();
                }
                catch (Exception ex)
                {
                    capError = ex.Message;
                    CleanupCaptureLocked();
                }

                _running = _captureDevice is not null || _playbackDevice is not null;

                string capLabel = _captureDevice is not null
                    ? $"{capInfo?.Name ?? "系统默认"} ({_captureChannels}ch)"
                    : $"未启动({capError ?? "无设备"})";
                string playLabel = _playbackDevice is not null
                    ? $"{playInfo?.Name ?? "系统默认"} ({_playbackDevice.Format.Channels}ch)"
                    : $"未启动({playError ?? "无设备"})";

                StatusMessage = _running
                    ? $"SoundFlow 48kHz · 麦: {capLabel} / 放: {playLabel}"
                    : $"音频启动失败 · 麦: {capError ?? "无"} / 放: {playError ?? "无"}";

                return _running;
            }
            catch (Exception ex)
            {
                StopLocked();
                StatusMessage = $"音频启动失败: {ex.Message}";
                return false;
            }
        }
    }

    public void StopAudio()
    {
        lock (_gate)
            StopLocked();
    }

    internal static int DownmixToMono(ReadOnlySpan<float> interleaved, int channels, Span<float> monoOut)
    {
        if (channels <= 1)
        {
            int n = Math.Min(interleaved.Length, monoOut.Length);
            interleaved.Slice(0, n).CopyTo(monoOut);
            return n;
        }

        int frames = Math.Min(interleaved.Length / channels, monoOut.Length);
        float invChannels = 1.0f / channels;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int baseIdx = f * channels;
            for (int ch = 0; ch < channels; ch++)
                sum += interleaved[baseIdx + ch];
            monoOut[f] = sum * invChannels;
        }
        return frames;
    }

    internal static int NormalizeToStereo(ReadOnlySpan<float> input, int channels, Span<float> stereoOut)
    {
        if (channels == 2)
        {
            int n = Math.Min(input.Length & ~1, stereoOut.Length & ~1);
            input.Slice(0, n).CopyTo(stereoOut);
            return n;
        }

        if (channels <= 1)
        {
            int frames = Math.Min(input.Length, stereoOut.Length / 2);
            for (int f = 0; f < frames; f++)
            {
                float s = input[f];
                stereoOut[f * 2] = s;
                stereoOut[f * 2 + 1] = s;
            }
            return frames * 2;
        }

        int multiFrames = Math.Min(input.Length / channels, stereoOut.Length / 2);
        for (int f = 0; f < multiFrames; f++)
        {
            int srcIdx = f * channels;
            stereoOut[f * 2] = input[srcIdx];
            stereoOut[f * 2 + 1] = input[srcIdx + 1];
        }
        return multiFrames * 2;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1517", Justification = "Matches SoundFlow AudioProcessCallback delegate signature")]
    private void HandleCaptureSamples(Span<float> samples, Capability capability)
    {
        try
        {
            Action<ReadOnlySpan<float>>? cb = _onCaptureFrame;
            if (cb is null || samples.IsEmpty)
                return;

            ReadOnlySpan<float> stereo;
            int channels = _captureChannels;
            if (channels == 2)
            {
                stereo = samples.Slice(0, samples.Length & ~1);
            }
            else
            {
                int frames = channels <= 1 ? samples.Length : samples.Length / channels;
                int stereoFloats = frames * 2;
                if (stereoFloats <= 0)
                    return;
                if (_captureStereoScratch.Length < stereoFloats)
                    _captureStereoScratch = new float[stereoFloats];
                int written = NormalizeToStereo(samples, channels, _captureStereoScratch);
                stereo = _captureStereoScratch.AsSpan(0, written);
            }

            int offset = 0;
            while (offset < stereo.Length)
            {
                int need = StereoFrameSamples - _captureAccumFloats;
                int take = Math.Min(need, stereo.Length - offset);
                stereo.Slice(offset, take).CopyTo(_captureStereoAccum.AsSpan(_captureAccumFloats, take));
                _captureAccumFloats += take;
                offset += take;

                if (_captureAccumFloats == StereoFrameSamples)
                {
                    _captureAccumFloats = 0;
                    cb(_captureStereoAccum);
                }
            }
        }
        catch
        {
            // Never let managed exceptions escape across native miniaudio audio callback boundaries
        }
    }

    private static AudioPlaybackDevice OpenPlaybackWithFallback(MiniAudioEngine engine, DeviceInfo? preferred)
    {
        AudioFormat stereo = new() { SampleRate = VoiceDspPipeline.SampleRate, Channels = 2, Format = SampleFormat.F32 };
        AudioFormat mono = new() { SampleRate = VoiceDspPipeline.SampleRate, Channels = 1, Format = SampleFormat.F32 };

        try { return engine.InitializePlaybackDevice(preferred, stereo); }
        catch
        {
            try { return engine.InitializePlaybackDevice(preferred, mono); }
            catch when (preferred is not null)
            {
                try { return engine.InitializePlaybackDevice(null, stereo); }
                catch { return engine.InitializePlaybackDevice(null, mono); }
            }
        }
    }

    private static AudioCaptureDevice OpenCaptureWithFallback(MiniAudioEngine engine, DeviceInfo? preferred)
    {
        AudioFormat stereo = new() { SampleRate = VoiceDspPipeline.SampleRate, Channels = 2, Format = SampleFormat.F32 };
        AudioFormat mono = new() { SampleRate = VoiceDspPipeline.SampleRate, Channels = 1, Format = SampleFormat.F32 };

        try { return engine.InitializeCaptureDevice(preferred, stereo); }
        catch
        {
            try { return engine.InitializeCaptureDevice(preferred, mono); }
            catch when (preferred is not null)
            {
                try { return engine.InitializeCaptureDevice(null, stereo); }
                catch { return engine.InitializeCaptureDevice(null, mono); }
            }
        }
    }

    private void EnsureEngineLocked() => _engine ??= new MiniAudioEngine();

    private static DeviceInfo? ResolveDevice(DeviceInfo[] devices, string? preferredName)
    {
        if (devices.Length == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            foreach (DeviceInfo d in devices)
            {
                if (string.Equals(d.Name, preferredName.Trim(), StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }
        foreach (DeviceInfo d in devices)
        {
            if (d.IsDefault) return d;
        }
        return devices[0];
    }

    private void CleanupCaptureLocked()
    {
        if (_captureDevice is not null)
        {
            _captureDevice.OnAudioProcessed -= HandleCaptureSamples;
            try { _captureDevice.Stop(); } catch { }
            try { _captureDevice.Dispose(); } catch { }
            _captureDevice = null;
        }
    }

    private void CleanupPlaybackLocked()
    {
        if (_playbackDevice is not null)
        {
            if (_playbackSource is not null)
            {
                try { _playbackDevice.MasterMixer.RemoveComponent(_playbackSource); } catch { }
                try { _playbackSource.Dispose(); } catch { }
                _playbackSource = null;
            }
            try { _playbackDevice.Stop(); } catch { }
            try { _playbackDevice.Dispose(); } catch { }
            _playbackDevice = null;
        }
    }

    private void StopLocked()
    {
        _running = false;
        _onCaptureFrame = null;
        CleanupCaptureLocked();
        CleanupPlaybackLocked();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
            try { _engine?.Dispose(); } catch { }
            _engine = null;
        }
    }
}
