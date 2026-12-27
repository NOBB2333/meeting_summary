using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;

namespace OpenCap.Platform;

/// <summary>Runs a single-threaded read-only screen preview at a bounded rate before recording starts.</summary>
public sealed class BufferedScreenPreviewSession : IScreenPreviewSession
{
    private readonly Func<IScreenFrameSource> _createSource;
    private readonly int _fps;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly object _gate = new();
    private readonly Thread _thread;
    private byte[]? _preview;
    private ScreenPreviewInfo _info;
    private bool _pending;
    private string? _error;
    private int _disposed;
    private int _releaseCount;

    private BufferedScreenPreviewSession(Func<IScreenFrameSource> createSource, int fps)
    {
        _createSource = createSource;
        _fps = Math.Clamp(fps, 1, 5);
        _thread = new Thread(Run) { IsBackground = true, Name = "OpenCap screen preview" };
        _thread.Start();
    }

    public static BufferedScreenPreviewSession Start(Func<IScreenFrameSource> createSource, int fps = 2)
    {
        ArgumentNullException.ThrowIfNull(createSource);
        return new BufferedScreenPreviewSession(createSource, fps);
    }

    public string? Error => Volatile.Read(ref _error);

    public bool TryCopyPreview(Span<byte> destination, out ScreenPreviewInfo info)
    {
        lock (_gate)
        {
            info = default;
            if (!_pending || _preview is null) return false;
            if (destination.Length < _preview.Length) throw new ArgumentException("预览目标缓冲区太小。", nameof(destination));
            _preview.AsSpan().CopyTo(destination);
            info = _info;
            _pending = false;
            return true;
        }
    }

    private void Run()
    {
        IScreenFrameSource? source = null;
        try
        {
            source = _createSource();
            if (_stop.IsSet) return;
            var scaler = new ScreenPreviewScaler(source.Width, source.Height);
            byte[] scratch = new byte[scaler.ByteLength];
            long interval = Math.Max(1, Stopwatch.Frequency / _fps);

            void Accept(ReadOnlySpan<byte> pixels, int stride, long timestamp)
            {
                if (_stop.IsSet) return;
                ScreenPreviewInfo info = scaler.Scale(pixels, stride, scratch, timestamp);
                lock (_gate)
                {
                    _preview ??= new byte[scaler.ByteLength];
                    Buffer.BlockCopy(scratch, 0, _preview, 0, scaler.ByteLength);
                    _info = info;
                    _pending = true;
                }
            }

            if (source is IEventDrivenScreenFrameSource eventSource)
            {
                while (!_stop.IsSet) eventSource.Read(Accept, _stop.WaitHandle);
            }
            else
            {
                ScreenFrameReceiver receiver = (pixels, stride) =>
                    Accept(pixels, stride, checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency)));
                while (!_stop.IsSet)
                {
                    long began = Stopwatch.GetTimestamp();
                    source.Read(receiver);
                    long remaining = interval - (Stopwatch.GetTimestamp() - began);
                    if (remaining > 0)
                    {
                        int milliseconds = (int)Math.Clamp((remaining * 1000L + Stopwatch.Frequency - 1) / Stopwatch.Frequency, 1, 1000);
                        _stop.Wait(milliseconds);
                    }
                }
            }
        }
        catch (Exception error) when (!_stop.IsSet)
        {
            Volatile.Write(ref _error, error.Message);
        }
        finally
        {
            try { source?.Dispose(); } catch (Exception) { }
            if (Interlocked.Increment(ref _releaseCount) == 2) _stop.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(2));
        if (Interlocked.Increment(ref _releaseCount) == 2) _stop.Dispose();
    }
}
