namespace OpenCap.Core.Recording;

/// <summary>A host-clock domain shared by independently captured media streams.</summary>
public interface ISharedClockSource
{
    string? SharedClockDomain { get; }
    long SharedClockNowMicroseconds();
}

public interface ISharedClockScreenRecorder : ISharedClockSource
{
    Task<IScreenRecordingSession> StartWithSharedClockAsync(string targetId, string destination, int framesPerSecond,
        ScreenRecordingRegion? region, VideoEncoderPreference encoderPreference, SharedRecordingClock clock,
        CancellationToken cancellationToken = default);
}

public interface ISharedClockAudioRecorder : ISharedClockSource
{
    Task<IAudioRecordingSession> StartWithSharedClockAsync(string destination, SharedRecordingClock clock,
        IRecordedAudioObserver? observer, CancellationToken cancellationToken = default);
}

public readonly record struct SharedAudioRun(int Offset, int Frames, long StartSample);

/// <summary>
/// Removes the same host-time intervals from every track. Capture callbacks may arrive after a
/// transition, so completed intervals are retained until the session finishes.
/// </summary>
public sealed class SharedRecordingClock
{
    private readonly Func<long> _now;
    private readonly List<Interval> _pauses = [];
    private long? _pauseStart, _stop;
    private long _lastTransition = -1;
    private long _removed;

    public SharedRecordingClock(string domain, Func<long> now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentNullException.ThrowIfNull(now);
        Domain = domain;
        _now = now;
        Id = Guid.NewGuid().ToString("N");
    }

    public string Domain { get; }
    public string Id { get; }
    // Hold this gate through the nonblocking copy to a capture queue. A transition then cannot
    // overtake a callback that has already been admitted to the old interval.
    public object Gate { get; } = new();
    public bool IsPaused { get { lock (Gate) return _pauseStart.HasValue && !_stop.HasValue; } }
    public bool HasPause { get { lock (Gate) return _pauseStart.HasValue || _pauses.Count != 0; } }
    public long? StopHostMicroseconds { get { lock (Gate) return _stop; } }

    public void Pause()
    {
        lock (Gate)
        {
            if (_stop.HasValue) throw new InvalidOperationException("录制已经停止。");
            if (_pauseStart.HasValue) return;
            if (_pauses.Count >= 100_000) throw new InvalidOperationException("暂停次数超过安全上限。");
            _pauseStart = TransitionTime();
        }
    }

    public void Resume()
    {
        lock (Gate)
        {
            if (_stop.HasValue) throw new InvalidOperationException("录制已经停止。");
            if (_pauseStart is not long start) return;
            long end = TransitionTime();
            _pauses.Add(new Interval(start, end, _removed));
            _removed = checked(_removed + end - start);
            _pauseStart = null;
        }
    }

    /// <summary>Stops once and returns the adjusted host timestamp at the shared boundary.</summary>
    public long Stop()
    {
        lock (Gate)
        {
            if (!_stop.HasValue) _stop = TransitionTime();
            long end = _pauseStart ?? _stop.Value;
            return checked(end - _removed);
        }
    }

    /// <summary>
    /// Reads the current host &amp; pause-adjusted timestamps WITHOUT stopping this shared clock,
    /// used when hot-switching an individual track segment while sibling tracks stay live.
    /// </summary>
    public (long HostMicroseconds, long AdjustedMicroseconds) SnapshotCurrentBoundary()
    {
        lock (Gate)
        {
            long host = _stop ?? TransitionTime();
            long effective = _pauseStart ?? host;
            return (host, checked(effective - _removed));
        }
    }

    /// <summary>Gets a checked host and pause-adjusted boundary on this same clock.</summary>
    public (long HostMicroseconds, long AdjustedMicroseconds) CaptureBoundary()
    {
        lock (Gate)
        {
            if (_stop.HasValue) throw new InvalidOperationException("录制已经停止。");
            if (_pauseStart.HasValue) throw new InvalidOperationException("录制暂停时不能切换画面。");
            long host = TransitionTime();
            if (!TryMap(host, out long adjusted)) throw new InvalidOperationException("无法核验画面切换时间。");
            return (host, adjusted);
        }
    }

    public bool TryMap(long hostMicroseconds, out long adjustedMicroseconds)
    {
        lock (Gate)
        {
            adjustedMicroseconds = 0;
            if (hostMicroseconds < 0 || (_stop is long stop && hostMicroseconds >= stop)) return false;
            int low = 0, high = _pauses.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (_pauses[mid].Start <= hostMicroseconds) low = mid + 1; else high = mid;
            }
            long removed = 0;
            if (low > 0)
            {
                Interval pause = _pauses[low - 1];
                if (hostMicroseconds < pause.End) return false;
                removed = checked(pause.RemovedBefore + pause.End - pause.Start);
            }
            if (_pauseStart is long active && hostMicroseconds >= active) return false;
            adjustedMicroseconds = checked(hostMicroseconds - removed);
            return true;
        }
    }

    /// <summary>
    /// Splits an audio packet at every pause and stop boundary. Host samples and output positions
    /// use 48 kHz; inputRate describes the original input buffer.
    /// </summary>
    public void MapAudio(long hostStartSample, int frames, int inputRate, List<SharedAudioRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (hostStartSample < 0 || frames < 0 || inputRate <= 0) throw new ArgumentOutOfRangeException(nameof(frames));
        lock (Gate)
        {
            runs.Clear();
            int limit = _stop is long stop ? LowerBound(hostStartSample, frames, inputRate, ToSamples(stop)) : frames;
            int cursor = 0;
            int low = 0, high = _pauses.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (ToSamples(_pauses[mid].End) <= hostStartSample) low = mid + 1; else high = mid;
            }
            long removed = low == 0 ? 0 : checked(_pauses[low - 1].RemovedBefore + _pauses[low - 1].End - _pauses[low - 1].Start);
            for (int index = low; index < _pauses.Count; index++)
            {
                Interval pause = _pauses[index];
                int start = LowerBound(hostStartSample, limit, inputRate, ToSamples(pause.Start));
                int end = LowerBound(hostStartSample, limit, inputRate, ToSamples(pause.End));
                if (start > cursor) AddRun(cursor, start, removed);
                cursor = Math.Max(cursor, end);
                removed = checked(removed + pause.End - pause.Start);
                if (start == limit) break;
            }
            if (_pauseStart is long open)
            {
                int start = LowerBound(hostStartSample, limit, inputRate, ToSamples(open));
                if (start > cursor) AddRun(cursor, start, removed);
            }
            else if (cursor < limit) AddRun(cursor, limit, removed);

            void AddRun(int first, int end, long removedMicroseconds)
            {
                long sample = checked(hostStartSample + SampleOffset(first, inputRate) - ToSamples(removedMicroseconds));
                runs.Add(new SharedAudioRun(first, end - first, sample));
            }
        }
    }

    public static long ToSamples(long microseconds)
    {
        if (microseconds < 0) throw new ArgumentOutOfRangeException(nameof(microseconds));
        return checked((long)(((Int128)microseconds * 48_000 + 500_000) / 1_000_000));
    }

    public static long ToMicroseconds(long samples)
    {
        if (samples < 0) throw new ArgumentOutOfRangeException(nameof(samples));
        return checked((long)(((Int128)samples * 1_000_000 + 24_000) / 48_000));
    }

    private long TransitionTime()
    {
        long value = _now();
        if (value < 0 || value < _lastTransition) throw new InvalidOperationException("录制主机时钟发生回退。");
        _lastTransition = value;
        return value;
    }

    private static long SampleOffset(int index, int inputRate)
        => checked((long)(((Int128)index * 48_000 + inputRate / 2) / inputRate));

    private static int LowerBound(long start, int count, int rate, long boundary)
    {
        int low = 0, high = count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if ((Int128)start + SampleOffset(mid, rate) < boundary) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private readonly record struct Interval(long Start, long End, long RemovedBefore);
}
