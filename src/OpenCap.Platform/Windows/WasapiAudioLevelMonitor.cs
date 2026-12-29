using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;

namespace OpenCap.Platform.Windows;

/// <summary>Reads WASAPI audio packets on a background thread purely for idle level metering.</summary>
internal sealed class WasapiAudioLevelMonitorSession : IAudioLevelMonitorSession
{
    private const int BlockFrames = 480;
    private readonly CancellationTokenSource _stop = new();
    private readonly InputAudioMeter _meter = new();
    private readonly Func<float>? _gain;
    private readonly IRecordedAudioObserver? _observer;
    private readonly bool _loopback;
    private readonly string? _requestedDevice;
    private readonly Thread _thread;
    private volatile string? _error;
    private long _sampleCursor;
    private int _disposed;
    private int _threadExited;
    private int _ctsDisposed;

    public WasapiAudioLevelMonitorSession(bool loopback, string? requestedDevice, Func<float>? gain = null, IRecordedAudioObserver? observer = null)
    {
        _loopback = loopback;
        _requestedDevice = string.IsNullOrWhiteSpace(requestedDevice) ? null : requestedDevice;
        _gain = gain;
        _observer = observer;
        _thread = new Thread(Run) { IsBackground = true, Name = loopback ? "opencap-wasapi-system-meter" : "opencap-wasapi-mic-meter" };
        _thread.Start();
    }

    public AudioInputLevel InputLevel => Volatile.Read(ref _disposed) != 0 ? default : _meter.Read(Stopwatch.GetTimestamp());
    public string? Error => _error;

    private void Run()
    {
        var left = new float[BlockFrames];
        var right = new float[BlockFrames];
        var interleaved = _observer is not null ? new float[BlockFrames * 2] : null;
        int retryDelayMs = 400;
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && !_stop.IsCancellationRequested)
            {
                try
                {
                    using var source = new WasapiPacketSource(_loopback, _requestedDevice, failureChanged: message => _error = message);
                    while (Volatile.Read(ref _disposed) == 0 && !_stop.IsCancellationRequested)
                    {
                        CapturedAudioPacket packet = source.Read(left, right, _stop.Token);
                        if (packet.Frames <= 0) continue;
                        retryDelayMs = 400;
                        int frames = Math.Min(packet.Frames, BlockFrames);
                        if (_gain is { } getGain)
                        {
                            float gain = Math.Clamp(getGain(), 0.25f, 4f);
                            if (Math.Abs(gain - 1f) > 0.001f)
                            {
                                for (int i = 0; i < frames; i++)
                                {
                                    left[i] = Math.Clamp(left[i] * gain, -1f, 1f);
                                    right[i] = Math.Clamp(right[i] * gain, -1f, 1f);
                                }
                            }
                        }
                        _meter.Submit(left.AsSpan(0, frames), right.AsSpan(0, frames), Stopwatch.GetTimestamp());
                        if (_observer is { } obs && interleaved is not null)
                        {
                            for (int i = 0; i < frames; i++)
                            {
                                interleaved[i * 2] = left[i];
                                interleaved[i * 2 + 1] = right[i];
                            }
                            long pos = _sampleCursor;
                            _sampleCursor = checked(pos + frames);
                            try { obs.OnSamples(interleaved.AsSpan(0, frames * 2), pos); } catch { }
                        }
                        if (_error is not null) _error = null;
                    }
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                catch (Exception error)
                {
                    _error = error.Message;
                    _meter.Reset();
                    if (Volatile.Read(ref _disposed) != 0) break;
                    try
                    {
                        if (_stop.Token.WaitHandle.WaitOne(retryDelayMs))
                            break;
                    }
                    catch (ObjectDisposedException) { break; }
                    retryDelayMs = Math.Min(2000, retryDelayMs * 2);
                }
            }
        }
        finally
        {
            try { _observer?.OnCompleted(_sampleCursor, null); } catch { }
            Volatile.Write(ref _threadExited, 1);
            if (Volatile.Read(ref _disposed) != 0) TryDisposeCts();
        }
    }

    private void TryDisposeCts()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            try { _stop.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch { }
        if (Thread.CurrentThread != _thread && _thread.IsAlive)
            _thread.Join(TimeSpan.FromMilliseconds(500));
        _meter.Reset();
        // Only dispose CTS immediately if the worker thread has actually exited;
        // otherwise let the worker's finally block dispose it safely.
        if (Volatile.Read(ref _threadExited) != 0 || !_thread.IsAlive)
            TryDisposeCts();
    }
}
