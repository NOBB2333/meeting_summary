using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using OpenCap.Core.Recording;

namespace OpenCap.Speech;

/// <summary>
/// First-principles, ultra-low-memory real-time streaming session for NVIDIA Nemotron-3-Diarization:
///   - Decimates 48 kHz interleaved stereo down to 16 kHz mono directly on input via a zero-allocation
///     3-tap boxcar filter (6x smaller than 48 kHz stereo; zero native SWR calls).
///   - Uses a bounded 16 s pool-backed ring (160 x 100 ms chunks = ~1.0 MB peak RAM); capture never blocks.
///   - Feeds 1 s coalesced batches into the native 16 kHz stream (zero internal resampling inside DLL).
///   - Emits progressive <see cref="OnlineSpeakerSnapshot"/> updates every ~2 s and flushes final turns on stop.
/// </summary>
public sealed class LiveNemotronSession : IDisposable
{
    private const int SampleRate16k = 16_000;
    private const int ChunkFrames16k = 1_600;       // 100 ms (6.4 KB)
    private const int PushBatchFrames16k = 16_000;  // 1.0 s push cadence
    private const int SnapshotInterval16k = 32_000; // 2.0 s UI snapshot cadence
    private const int MaxQueuedChunks = 160;        // 16 s max (~1.0 MB peak RAM)

    private readonly record struct Chunk(float[] Buffer, int Length);

    private readonly Channel<Chunk> _channel = Channel.CreateBounded<Chunk>(new BoundedChannelOptions(MaxQueuedChunks)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait
    });

    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<OnlineSpeakerSnapshot> _onSnapshot;
    private readonly Action<string>? _onStatus;
    private readonly string _libraryPath;
    private readonly string _modelPath;
    private readonly CancellationTokenSource _stopCts = new();

    // Capture-thread-only accumulator state (SingleWriter = true, zero allocations).
    private float[]? _pendingBuf;
    private int _pendingLen;
    private float _boxcarSum;
    private int _boxcarCount;
    private int _producerClosed;
    private int _degradedNotified;
    private long _droppedChunks;
    private int _disposed;

    public long DroppedChunks => Interlocked.Read(ref _droppedChunks);
    public double LastRealTimeFactor { get; private set; }
    public bool IsDegraded => Volatile.Read(ref _degradedNotified) != 0;

    private LiveNemotronSession(
        string libraryPath,
        string modelPath,
        Action<OnlineSpeakerSnapshot> onSnapshot,
        Action<string>? onStatus)
    {
        _libraryPath = libraryPath;
        _modelPath = modelPath;
        _onSnapshot = onSnapshot;
        _onStatus = onStatus;
        _ = Task.Factory.StartNew(
            RunConsumer,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public static async Task<LiveNemotronSession> StartAsync(
        NemotronDiarizationInstall install,
        Action<OnlineSpeakerSnapshot> onSnapshot,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(onSnapshot);
        cancellationToken.ThrowIfCancellationRequested();

        var session = new LiveNemotronSession(install.LibraryPath, install.ModelPath, onSnapshot, onStatus);
        try
        {
            await session._ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Cancel();
            throw;
        }
    }

    /// <summary>Zero-allocation capture callback: pushes already-decoded 16 kHz mono PCM directly (zero resampling).</summary>
    public void PushMono16k(ReadOnlySpan<float> mono16)
    {
        if (Volatile.Read(ref _producerClosed) != 0 || mono16.IsEmpty) return;
        float[]? buf = _pendingBuf;
        int len = _pendingLen;
        int srcOff = 0;

        while (srcOff < mono16.Length)
        {
            if (buf is null)
            {
                buf = ArrayPool<float>.Shared.Rent(ChunkFrames16k);
                len = 0;
            }
            int take = Math.Min(ChunkFrames16k - len, mono16.Length - srcOff);
            mono16.Slice(srcOff, take).CopyTo(buf.AsSpan(len));
            len += take;
            srcOff += take;

            if (len >= ChunkFrames16k)
            {
                EnqueueChunk(buf, len);
                buf = null;
                len = 0;
            }
        }

        _pendingBuf = buf;
        _pendingLen = len;
    }

    /// <summary>Zero-allocation capture callback: decimates 48 kHz stereo to 16 kHz mono and never blocks.</summary>
    public void PushStereo48k(ReadOnlySpan<float> interleaved, long _startSample)
    {
        if (Volatile.Read(ref _producerClosed) != 0 || interleaved.Length < 2) return;
        int frames = interleaved.Length / 2;
        float sum = _boxcarSum;
        int cnt = _boxcarCount;
        float[]? buf = _pendingBuf;
        int len = _pendingLen;

        for (int i = 0; i < frames; i++)
        {
            float mono = (interleaved[i * 2] + interleaved[i * 2 + 1]) * 0.5f;
            if (!float.IsFinite(mono)) mono = 0f;
            sum += mono;
            cnt++;
            if (cnt == 3)
            {
                if (buf is null)
                {
                    buf = ArrayPool<float>.Shared.Rent(ChunkFrames16k);
                    len = 0;
                }
                buf[len++] = sum * (1f / 3f);
                sum = 0f;
                cnt = 0;

                if (len >= ChunkFrames16k)
                {
                    EnqueueChunk(buf, len);
                    buf = null;
                    len = 0;
                }
            }
        }

        _boxcarSum = sum;
        _boxcarCount = cnt;
        _pendingBuf = buf;
        _pendingLen = len;
    }

    private void EnqueueChunk(float[] buffer, int length)
    {
        if (_channel.Writer.TryWrite(new Chunk(buffer, length)))
            return;

        // Bounded Wait channel returns false immediately without blocking when full (never leaks pooled buffers).
        Array.Clear(buffer, 0, length);
        ArrayPool<float>.Shared.Return(buffer);
        Interlocked.Increment(ref _droppedChunks);
        if (Interlocked.Exchange(ref _degradedNotified, 1) == 0)
            SafeStatus("实时 NVIDIA Nemotron-3-Diarization 算力紧张，已跳过部分帧（录后可补全）。");
    }

    /// <summary>Stops accepting new audio, flushes partial buffer, drains worker, and emits final snapshot.</summary>
    public async Task CompleteAsync(TimeSpan timeout)
    {
        FlushProducer();
        try
        {
            await _done.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _stopCts.Cancel();
            SafeStatus("实时 NVIDIA Nemotron-3-Diarization 收尾超时，已跳过尾部等待。");
        }
    }

    public void Cancel()
    {
        _stopCts.Cancel();
        FlushProducer();
    }

    private void FlushProducer()
    {
        if (Interlocked.Exchange(ref _producerClosed, 1) != 0) return;
        float[]? tail = _pendingBuf;
        int tailLen = _pendingLen;
        _pendingBuf = null;
        _pendingLen = 0;
        _boxcarSum = 0f;
        _boxcarCount = 0;
        if (tail is not null)
        {
            if (tailLen > 0) EnqueueChunk(tail, tailLen);
            else ArrayPool<float>.Shared.Return(tail);
        }
        _channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Cancel();
        _stopCts.Dispose();
    }

    private void RunConsumer()
    {
        OnlineSpeakerNemoBackend? backend = null;
        float[] batch = new float[PushBatchFrames16k];
        int batchLen = 0;
        long pushedSamples = 0;
        long nextSnapshotAt = SnapshotInterval16k;
        var sw = Stopwatch.StartNew();
        bool initialized = false;
        double emaRtf = 0;

        try
        {
            // Single SHA-256 check on load (verifyTwice: false) keeps startup fast and cuts 102 MB read overhead.
            backend = new OnlineSpeakerNemoBackend(
                _libraryPath,
                _modelPath,
                _stopCts.Token,
                sampleRate: SampleRate16k,
                verifyTwice: false);
            initialized = true;
            _ready.TrySetResult(true);
            SafeStatus("实时 NVIDIA Nemotron-3-Diarization 已就绪（16 kHz 单轨低内存流式）。");

            while (_channel.Reader.WaitToReadAsync(_stopCts.Token).AsTask().GetAwaiter().GetResult())
            {
                while (_channel.Reader.TryRead(out Chunk chunk))
                {
                    try
                    {
                        int srcOff = 0;
                        while (srcOff < chunk.Length)
                        {
                            if (_stopCts.IsCancellationRequested) break;
                            int take = Math.Min(PushBatchFrames16k - batchLen, chunk.Length - srcOff);
                            chunk.Buffer.AsSpan(srcOff, take).CopyTo(batch.AsSpan(batchLen));
                            batchLen += take;
                            srcOff += take;

                            if (batchLen >= PushBatchFrames16k)
                            {
                                PushBatchAndMaybeReport(backend, batch.AsSpan(0, batchLen), ref pushedSamples, ref nextSnapshotAt, ref emaRtf, sw);
                                batchLen = 0;
                            }
                        }
                    }
                    finally
                    {
                        Array.Clear(chunk.Buffer, 0, chunk.Length);
                        ArrayPool<float>.Shared.Return(chunk.Buffer);
                    }
                }
            }

            if (!_stopCts.IsCancellationRequested)
            {
                if (batchLen > 0)
                {
                    PushBatchAndMaybeReport(backend, batch.AsSpan(0, batchLen), ref pushedSamples, ref nextSnapshotAt, ref emaRtf, sw);
                    batchLen = 0;
                }
                if (pushedSamples > 0)
                {
                    OnlineSpeakerSnapshot finalSnap = backend.Snapshot(
                        pushedSamples,
                        finish: true,
                        sw.ElapsedMilliseconds,
                        0,
                        0);
                    SafeSnapshot(finalSnap);
                }
            }
        }
        catch (OperationCanceledException) when (_stopCts.IsCancellationRequested)
        {
            if (!initialized) _ready.TrySetCanceled(_stopCts.Token);
        }
        catch (Exception ex)
        {
            if (!initialized) _ready.TrySetException(ex);
            else SafeStatus("实时 NVIDIA Nemotron-3-Diarization 异常：" + ex.Message);
        }
        finally
        {
            while (_channel.Reader.TryRead(out Chunk leftover))
            {
                Array.Clear(leftover.Buffer, 0, leftover.Length);
                ArrayPool<float>.Shared.Return(leftover.Buffer);
            }
            Array.Clear(batch);
            try { backend?.Dispose(); } catch { }
            _done.TrySetResult(true);
        }
    }

    private void PushBatchAndMaybeReport(
        OnlineSpeakerNemoBackend backend,
        ReadOnlySpan<float> samples,
        ref long pushedSamples,
        ref long nextSnapshotAt,
        ref double emaRtf,
        Stopwatch sw)
    {
        long t0 = Stopwatch.GetTimestamp();
        backend.Push(samples, SampleRate16k);
        double pushMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        double durMs = samples.Length * 1000.0 / SampleRate16k;
        double rtf = durMs > 0 ? pushMs / durMs : 0;
        emaRtf = emaRtf <= 0 ? rtf : emaRtf * 0.7 + rtf * 0.3;
        LastRealTimeFactor = emaRtf;
        pushedSamples += samples.Length;

        if (pushedSamples >= nextSnapshotAt)
        {
            long pendingApprox = _channel.Reader.Count * ChunkFrames16k;
            OnlineSpeakerSnapshot snap = backend.Snapshot(
                pushedSamples,
                finish: false,
                sw.ElapsedMilliseconds,
                (long)pushMs,
                pendingApprox);
            SafeSnapshot(snap);
            nextSnapshotAt = pushedSamples + SnapshotInterval16k;
        }
    }

    private void SafeSnapshot(OnlineSpeakerSnapshot snap)
    {
        try { _onSnapshot(snap); } catch { }
    }

    private void SafeStatus(string msg)
    {
        try { _onStatus?.Invoke(msg); } catch { }
    }

    /// <summary>
    /// Resolves a segment's speaker label from overlapping Nemotron-3 slots, surfacing simultaneous overlap
    /// when a secondary speaker covers at least 400 ms and 30% of the utterance.
    /// </summary>
    public static string? ResolveSegmentSpeakerLabel(
        long segStartMs,
        long segEndMs,
        long baseOffsetMs,
        IReadOnlyList<OnlineSpeakerInterval> intervals,
        string prefix)
    {
        if (intervals.Count == 0) return null;
        long start = Math.Max(0, segStartMs - baseOffsetMs);
        long end = Math.Max(start + 1, segEndMs - baseOffsetMs);
        long segDur = end - start;

        Span<long> overlapBySlot = stackalloc long[9]; // 1-based slots 1..8
        for (int i = 0; i < intervals.Count; i++)
        {
            OnlineSpeakerInterval iv = intervals[i];
            if ((long)iv.EndMs <= start) continue;
            if ((long)iv.StartMs >= end) break;
            if (iv.Slot is < 1 or > 8) continue;
            long dur = Math.Min(end, (long)iv.EndMs) - Math.Max(start, (long)iv.StartMs);
            if (dur > 0) overlapBySlot[(int)iv.Slot] += dur;
        }

        int topSlot = 0;
        long topDur = 0;
        int secondSlot = 0;
        long secondDur = 0;
        for (int s = 1; s <= 8; s++)
        {
            long d = overlapBySlot[s];
            if (d > topDur)
            {
                secondSlot = topSlot; secondDur = topDur;
                topSlot = s; topDur = d;
            }
            else if (d > secondDur)
            {
                secondSlot = s; secondDur = d;
            }
        }

        if (topSlot == 0 || topDur < 120) return null;
        if (secondSlot > 0 && secondDur >= 400 && secondDur * 10 >= segDur * 3 && secondDur * 10 >= topDur * 4)
        {
            int a = Math.Min(topSlot, secondSlot);
            int b = Math.Max(topSlot, secondSlot);
            return $"{prefix}说话人 {a}+{b}";
        }
        return $"{prefix}说话人 {topSlot}";
    }
}
