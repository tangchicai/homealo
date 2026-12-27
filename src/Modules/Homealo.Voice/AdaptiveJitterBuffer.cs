namespace Homealo.Voice;

public enum JitterPopStatus
{
    /// <summary>Buffer is empty / idle (no active speech stream).</summary>
    Empty,
    /// <summary>Exact sequence frame popped and ready for normal Opus decoding.</summary>
    FrameReady,
    /// <summary>Expected sequence missing, but next frame (seq+1) is buffered so In-Band FEC decoding can recover it.</summary>
    UseInbandFec,
    /// <summary>Expected sequence missing with no FEC lookahead available; run Opus PLC.</summary>
    PacketLossConcealment
}

/// <summary>
/// Per-peer adaptive jitter buffer (20ms..120ms target playout depth) for 48kHz 20ms Opus frames.
/// Tracks wrapping uint16 sequence numbers, RFC 3550 inter-arrival jitter, rolling 2-second packet loss %,
/// and supports In-Band FEC lookahead + PLC fallback with minimal allocations.
/// </summary>
public sealed class AdaptiveJitterBuffer
{
    public const int FrameDurationMs = 20;
    public const int MinDepthFrames = 1;  // 20ms
    public const int MaxDepthFrames = 6;  // 120ms
    private const int SlotCount = 32;     // Power-of-two ring covering 640ms
    private const int SlotMask = SlotCount - 1;
    private const int LossWindowBuckets = 100; // 100 frames = 2.0 seconds @ 50 fps

    private struct Slot
    {
        public bool Occupied;
        public ushort Sequence;
        public byte[] Data;
        public int Length;
    }

    private readonly Lock _gate = new();
    private readonly Slot[] _slots = new Slot[SlotCount];
    private readonly bool[] _lossWindow = new bool[LossWindowBuckets];

    private bool _initialized;
    private bool _priming = true;
    private ushort _nextPlaySeq;
    private ushort _highestReceivedSeq;
    private int _bufferedCount;
    private int _targetDepthFrames = 2; // Start smoothly at 40ms
    private int _cleanFramesSinceShrink;
    private int _consecutiveMissing;

    // RFC 3550 jitter estimation
    private bool _hasPrevArrival;
    private long _prevArrivalMs;
    private ushort _prevTimestampMs16;
    private double _jitterMs;

    // Rolling 2s loss tracking (true = lost, false = received)
    private int _lossWindowPos;
    private int _lossWindowFilled;
    private int _lossCountInWindow;

    public int TargetDepthMs { get { lock (_gate) return _targetDepthFrames * FrameDurationMs; } }
    public int BufferedFrames { get { lock (_gate) return _bufferedCount; } }
    public double JitterMs { get { lock (_gate) return _jitterMs; } }
    public double LossPercent2s
    {
        get
        {
            lock (_gate)
            {
                if (_lossWindowFilled == 0) return 0.0;
                return Math.Clamp(_lossCountInWindow * 100.0 / _lossWindowFilled, 0.0, 100.0);
            }
        }
    }

    public AdaptiveJitterBuffer()
    {
        for (int i = 0; i < SlotCount; i++)
            _slots[i].Data = new byte[512];
    }

    public void Reset()
    {
        lock (_gate)
        {
            for (int i = 0; i < SlotCount; i++)
                _slots[i].Occupied = false;
            _initialized = false;
            _priming = true;
            _bufferedCount = 0;
            _targetDepthFrames = 2;
            _cleanFramesSinceShrink = 0;
            _consecutiveMissing = 0;
            _hasPrevArrival = false;
            _jitterMs = 0;
            Array.Clear(_lossWindow);
            _lossWindowPos = 0;
            _lossWindowFilled = 0;
            _lossCountInWindow = 0;
        }
    }

    public void Push(ushort sequence, ushort timestampMs16, ReadOnlySpan<byte> opusPayload, long arrivalNowMs)
    {
        if (opusPayload.IsEmpty)
            return;

        lock (_gate)
        {
            UpdateJitterEstimateLocked(timestampMs16, arrivalNowMs);

            if (!_initialized)
            {
                _initialized = true;
                _priming = true;
                _nextPlaySeq = sequence;
                _highestReceivedSeq = sequence;
            }
            else
            {
                short deltaFromPlay = unchecked((short)(sequence - _nextPlaySeq));
                if (deltaFromPlay < 0)
                {
                    // Packet arrived too late (already played or superseded)
                    if (deltaFromPlay < -250)
                    {
                        // Stream restarted / sequence jumped far away: resync cleanly
                        ClearSlotsLocked();
                        _priming = true;
                        _nextPlaySeq = sequence;
                        _highestReceivedSeq = sequence;
                    }
                    else
                    {
                        return;
                    }
                }
                else if (deltaFromPlay >= SlotCount)
                {
                    // Large forward jump: fast-forward playout pointer
                    ClearSlotsLocked();
                    _priming = true;
                    _nextPlaySeq = sequence;
                    _highestReceivedSeq = sequence;
                }

                short deltaFromHigh = unchecked((short)(sequence - _highestReceivedSeq));
                if (deltaFromHigh > 0)
                    _highestReceivedSeq = sequence;
            }

            int idx = sequence & SlotMask;
            ref Slot slot = ref _slots[idx];
            if (slot.Data.Length < opusPayload.Length)
                slot.Data = new byte[Math.Max(512, opusPayload.Length)];

            opusPayload.CopyTo(slot.Data);
            slot.Length = opusPayload.Length;
            slot.Sequence = sequence;
            if (!slot.Occupied)
            {
                slot.Occupied = true;
                _bufferedCount++;
            }

            // If buffer grows way beyond adaptive target (e.g. burst delivery), trim oldest to keep latency crisp
            int maxAllowed = Math.Max(_targetDepthFrames + 3, MaxDepthFrames);
            while (_bufferedCount > maxAllowed)
            {
                int dropIdx = _nextPlaySeq & SlotMask;
                if (_slots[dropIdx].Occupied && _slots[dropIdx].Sequence == _nextPlaySeq)
                {
                    _slots[dropIdx].Occupied = false;
                    _bufferedCount--;
                }
                _nextPlaySeq = unchecked((ushort)(_nextPlaySeq + 1));
            }
        }
    }

    public JitterPopStatus PopNext(Span<byte> outputBuffer, out int length)
    {
        length = 0;
        lock (_gate)
        {
            if (!_initialized)
                return JitterPopStatus.Empty;

            if (_priming)
            {
                if (_bufferedCount < _targetDepthFrames)
                    return JitterPopStatus.Empty;
                _priming = false;
            }

            int idx = _nextPlaySeq & SlotMask;
            ref Slot cur = ref _slots[idx];
            if (cur.Occupied && cur.Sequence == _nextPlaySeq)
            {
                int copyLen = Math.Min(cur.Length, outputBuffer.Length);
                cur.Data.AsSpan(0, copyLen).CopyTo(outputBuffer);
                length = copyLen;
                cur.Occupied = false;
                _bufferedCount--;
                _nextPlaySeq = unchecked((ushort)(_nextPlaySeq + 1));
                _consecutiveMissing = 0;

                RecordLossSampleLocked(lost: false);
                _cleanFramesSinceShrink++;
                if (_cleanFramesSinceShrink >= 75 && _targetDepthFrames > MinDepthFrames && _jitterMs < (_targetDepthFrames - 1) * FrameDurationMs * 0.55)
                {
                    _targetDepthFrames--;
                    _cleanFramesSinceShrink = 0;
                }
                return JitterPopStatus.FrameReady;
            }

            // Expected packet missing — check if stream simply went silent (DTX / PTT release)
            if (_bufferedCount == 0)
            {
                _consecutiveMissing++;
                if (_consecutiveMissing <= 2)
                {
                    // Run PLC to smoothly fade out the talkspurt tail, without counting normal silence as network packet loss
                    _nextPlaySeq = unchecked((ushort)(_nextPlaySeq + 1));
                    return JitterPopStatus.PacketLossConcealment;
                }

                // End of talkspurt: re-anchor cleanly on the next arriving frame so DTX/VAD pauses never drop initial syllables
                _initialized = false;
                _priming = true;
                _consecutiveMissing = 0;
                return JitterPopStatus.Empty;
            }

            // Expected packet missing while newer packets are already buffered -> true network loss/reorder
            RecordLossSampleLocked(lost: true);
            _cleanFramesSinceShrink = 0;
            if (_targetDepthFrames < MaxDepthFrames)
                _targetDepthFrames = Math.Min(MaxDepthFrames, _targetDepthFrames + 1);

            ushort lookaheadSeq = unchecked((ushort)(_nextPlaySeq + 1));
            int nextIdx = lookaheadSeq & SlotMask;
            ref Slot nextSlot = ref _slots[nextIdx];
            _nextPlaySeq = lookaheadSeq;

            if (nextSlot.Occupied && nextSlot.Sequence == lookaheadSeq)
            {
                // Peek next packet (keep it occupied for next tick!) so Opus decoder can extract its In-Band FEC for the lost frame
                int copyLen = Math.Min(nextSlot.Length, outputBuffer.Length);
                nextSlot.Data.AsSpan(0, copyLen).CopyTo(outputBuffer);
                length = copyLen;
                return JitterPopStatus.UseInbandFec;
            }

            return JitterPopStatus.PacketLossConcealment;
        }
    }

    private void UpdateJitterEstimateLocked(ushort tsMs16, long arrivalNowMs)
    {
        if (!_hasPrevArrival)
        {
            _hasPrevArrival = true;
            _prevArrivalMs = arrivalNowMs;
            _prevTimestampMs16 = tsMs16;
            return;
        }

        double arrivalDelta = arrivalNowMs - _prevArrivalMs;
        short tsDelta = unchecked((short)(tsMs16 - _prevTimestampMs16));
        _prevArrivalMs = arrivalNowMs;
        _prevTimestampMs16 = tsMs16;

        if (tsDelta is <= 0 or > 2000)
            return;

        double transitDiff = Math.Abs(arrivalDelta - tsDelta);
        _jitterMs += (transitDiff - _jitterMs) / 16.0;

        int desiredFromJitter = Math.Clamp((int)Math.Ceiling((_jitterMs * 2.0 + FrameDurationMs) / FrameDurationMs), MinDepthFrames, MaxDepthFrames);
        if (desiredFromJitter > _targetDepthFrames)
        {
            _targetDepthFrames = desiredFromJitter;
            _cleanFramesSinceShrink = 0;
        }
    }

    private void RecordLossSampleLocked(bool lost)
    {
        if (_lossWindowFilled < LossWindowBuckets)
        {
            _lossWindow[_lossWindowPos] = lost;
            if (lost) _lossCountInWindow++;
            _lossWindowPos = (_lossWindowPos + 1) % LossWindowBuckets;
            _lossWindowFilled++;
        }
        else
        {
            bool old = _lossWindow[_lossWindowPos];
            if (old) _lossCountInWindow--;
            _lossWindow[_lossWindowPos] = lost;
            if (lost) _lossCountInWindow++;
            _lossWindowPos = (_lossWindowPos + 1) % LossWindowBuckets;
        }
    }

    private void ClearSlotsLocked()
    {
        for (int i = 0; i < SlotCount; i++)
            _slots[i].Occupied = false;
        _bufferedCount = 0;
    }
}
