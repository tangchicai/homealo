using System.Buffers.Binary;
using System.Text;

namespace ForzaTelemetry.Core;

public sealed record CaptureFrame(uint OffsetMs, ushort Port, byte[] Payload);

public sealed record ParsedCapture(
    ushort Version,
    ushort Flags,
    long StartEpochMs,
    List<CaptureFrame> Frames,
    long DurationMs,
    bool Truncated);

public sealed class UdpRecorder : IDisposable
{
    public static readonly byte[] Magic = "FUDP"u8.ToArray();
    public const ushort FormatVersion = 1;
    public const int HeaderSize = 16;
    public const int FrameHeaderSize = 8;

    private readonly Lock _gate = new();
    private readonly Action<Exception>? _onError;
    private FileStream? _stream;
    private uint _lastOffsetMs;
    private long _packetCount;
    private long _bytesWritten;
    private bool _active;
    private string? _error;

    public string FilePath { get; }
    public long StartedAtMs { get; }
    public bool Active { get { lock (_gate) return _active; } }

    public UdpRecorder(string filePath, long? startedAtMs = null, Action<Exception>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Capture filePath must be a non-empty string", nameof(filePath));

        FilePath = Path.GetFullPath(filePath);
        StartedAtMs = startedAtMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _onError = onError;

        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 16384);
        Span<byte> header = stackalloc byte[HeaderSize];
        BuildFileHeader(header, StartedAtMs, 0);
        _stream.Write(header);
        _bytesWritten = HeaderSize;
        _active = true;
    }

    public static void BuildFileHeader(Span<byte> dest, long startEpochMs, ushort flags = 0)
    {
        Magic.AsSpan().CopyTo(dest.Slice(0, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(4, 2), FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(6, 2), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(8, 8), (ulong)Math.Max(0L, startEpochMs));
    }

    public bool Write(ReadOnlySpan<byte> packetBuffer, int listenPort = 0, long? nowMs = null)
    {
        if (packetBuffer.Length is 0 or > ushort.MaxValue)
            return false;

        lock (_gate)
        {
            if (!_active || _stream is null)
                return false;

            try
            {
                long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long rawOffset = now - StartedAtMs;
                uint offsetMs = rawOffset <= 0
                    ? 0
                    : rawOffset >= uint.MaxValue
                        ? uint.MaxValue
                        : (uint)rawOffset;

                if (offsetMs < _lastOffsetMs)
                    offsetMs = _lastOffsetMs;
                _lastOffsetMs = offsetMs;

                ushort port = listenPort is >= 0 and <= ushort.MaxValue ? (ushort)listenPort : (ushort)0;
                Span<byte> frameHeader = stackalloc byte[FrameHeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(frameHeader.Slice(0, 4), offsetMs);
                BinaryPrimitives.WriteUInt16LittleEndian(frameHeader.Slice(4, 2), port);
                BinaryPrimitives.WriteUInt16LittleEndian(frameHeader.Slice(6, 2), (ushort)packetBuffer.Length);

                _stream.Write(frameHeader);
                _stream.Write(packetBuffer);
                _packetCount++;
                _bytesWritten += FrameHeaderSize + packetBuffer.Length;
                return true;
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                _active = false;
                _onError?.Invoke(ex);
                return false;
            }
        }
    }

    public CaptureStatusDto GetStatus()
    {
        lock (_gate)
        {
            long durationMs = _active
                ? Math.Max(_lastOffsetMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - StartedAtMs)
                : _lastOffsetMs;

            return new CaptureStatusDto(_active, Path.GetFileName(FilePath), _packetCount, _bytesWritten, durationMs);
        }
    }

    public CaptureStatusDto Stop()
    {
        lock (_gate)
        {
            _active = false;
            if (_stream is not null)
            {
                try
                {
                    _stream.Flush();
                    _stream.Dispose();
                }
                catch (Exception ex)
                {
                    _error = ex.Message;
                }
                _stream = null;
            }

            return new CaptureStatusDto(false, Path.GetFileName(FilePath), _packetCount, _bytesWritten, _lastOffsetMs);
        }
    }

    public void Dispose() => Stop();

    public static string FormatTimestamp(DateTime? now = null)
    {
        DateTime dt = now ?? DateTime.Now;
        return $"{dt:yyyyMMdd-HHmmss}";
    }

    public static string DefaultCapturePath(string baseDir, DateTime? now = null) =>
        Path.Combine(baseDir, $"capture-{FormatTimestamp(now)}.fudp");

    public static string SanitizeCaptureName(string? rawName, string baseDir, DateTime? now = null)
    {
        string input = (rawName ?? string.Empty).Trim();
        if (input.EndsWith(".fudp", StringComparison.OrdinalIgnoreCase))
            input = input.Substring(0, input.Length - 5);

        var sb = new StringBuilder(Math.Min(input.Length, 60));
        bool lastDash = false;
        foreach (char ch in input)
        {
            bool valid = (ch is >= 'a' and <= 'z') || (ch is >= 'A' and <= 'Z') || (ch is >= '0' and <= '9') || ch is '_' or '-';
            if (valid)
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 60)
                break;
        }

        string cleaned = sb.ToString().Trim('-');
        return cleaned.Length == 0
            ? DefaultCapturePath(baseDir, now)
            : Path.Combine(baseDir, $"{cleaned}.fudp");
    }

    public static ParsedCapture ParseCaptureBuffer(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < HeaderSize)
            throw new ArgumentOutOfRangeException(nameof(buffer), $"Capture file too short ({buffer.Length} bytes)");

        if (!buffer.Slice(0, 4).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid capture file magic (expected FUDP)");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(4, 2));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported capture version: {version}");

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(6, 2));
        long startEpochMs = (long)BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(8, 8));

        var frames = new List<CaptureFrame>();
        int pos = HeaderSize;
        bool truncated = false;

        while (pos + FrameHeaderSize <= buffer.Length)
        {
            uint offsetMs = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(pos, 4));
            ushort port = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(pos + 4, 2));
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(pos + 6, 2));
            int payloadStart = pos + FrameHeaderSize;
            int payloadEnd = payloadStart + len;

            if (len == 0 || payloadEnd > buffer.Length)
            {
                truncated = true;
                break;
            }

            frames.Add(new CaptureFrame(offsetMs, port, buffer.Slice(payloadStart, len).ToArray()));
            pos = payloadEnd;
        }

        if (pos < buffer.Length && !truncated)
            truncated = true;

        long durationMs = frames.Count >= 2
            ? Math.Max(0L, (long)frames[^1].OffsetMs - frames[0].OffsetMs)
            : 0L;

        return new ParsedCapture(version, flags, startEpochMs, frames, durationMs, truncated);
    }

    public static ParsedCapture ReadCaptureFile(string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        return ParseCaptureBuffer(bytes);
    }

    public static CaptureInspectSummaryDto InspectCapture(ParsedCapture capture, string? filePath = null)
    {
        var ports = new HashSet<int>();
        var sizes = new HashSet<int>();
        var formats = new HashSet<string>(StringComparer.Ordinal);
        var games = new HashSet<string>(StringComparer.Ordinal);
        var carOrdinals = new HashSet<int>();
        int raceOnFrames = 0;

        int total = capture.Frames.Count;
        int sampleStride = Math.Max(1, total / 500);
        int sampledCount = 0;

        for (int i = 0; i < total; i++)
        {
            CaptureFrame f = capture.Frames[i];
            if (f.Port > 0) ports.Add(f.Port);
            sizes.Add(f.Payload.Length);

            if (i % sampleStride == 0 || i == total - 1)
            {
                sampledCount++;
                if (f.Payload.Length >= 232)
                {
                    try
                    {
                        ParsedTelemetry p = ForzaParser.Parse(f.Payload, "auto");
                        formats.Add(p.Format);
                        games.Add(p.DetectedGame);
                        if (p.Ordinal > 0) carOrdinals.Add(p.Ordinal);
                        if (p.IsRaceOn) raceOnFrames++;
                    }
                    catch
                    {
                        // Ignore malformed sampled frames during inspection
                    }
                }
            }
        }

        int[] sortedPorts = [.. ports];
        Array.Sort(sortedPorts);
        int[] sortedSizes = [.. sizes];
        Array.Sort(sortedSizes);
        int[] sortedOrdinals = [.. carOrdinals];
        Array.Sort(sortedOrdinals);

        string? recordedAt = capture.StartEpochMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(capture.StartEpochMs).ToString("O")
            : null;

        double avgHz = capture.DurationMs > 0
            ? Math.Round(total * 1000.0 / capture.DurationMs, 1)
            : 0.0;

        double raceOnRatio = sampledCount > 0
            ? Math.Round((double)raceOnFrames / sampledCount, 2)
            : 0.0;

        return new CaptureInspectSummaryDto(
            filePath,
            capture.Version,
            recordedAt,
            total,
            capture.DurationMs,
            avgHz,
            sortedPorts,
            sortedSizes,
            [.. formats],
            [.. games],
            sortedOrdinals,
            raceOnRatio,
            capture.Truncated);
    }
}
