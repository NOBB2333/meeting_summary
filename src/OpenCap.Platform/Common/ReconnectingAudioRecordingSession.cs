using System.Collections.Concurrent;
using OpenCap.Core.Recording;
using OpenCap.Storage.Meetings;

namespace OpenCap.Platform;

/// <summary>
/// Reopens a failed endpoint as a new recording rather than inventing a sample offset between devices.
/// The original live observer is completed by the first segment and is never given later samples.
/// </summary>
public sealed class ReconnectingAudioRecordingSession : ISegmentedAudioRecordingSession
{
    private static readonly ConcurrentDictionary<ReconnectingAudioRecordingSession, byte> RetainedSessions = new();
    private static readonly ConcurrentBag<SegmentedAudioRecordingJournal> UndrainedJournals = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<AudioRecordingResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> _stopFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<string, IRecordedAudioObserver?, CancellationToken, Task<IAudioRecordingSession>> _start;
    private readonly Func<AudioDeviceRouteStatus?> _route;
    private readonly SegmentedAudioRecordingJournal _journal;
    private readonly string _source, _firstFragment;
    private readonly string? _clockDomain;
    private readonly bool _pauseSupported;
    private TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAudioRecordingSession? _active;
    private bool _stopping, _finished, _hasUnknownBoundary, _paused, _opening, _finalizationCancelled;

    private ReconnectingAudioRecordingSession(string source, IAudioRecordingSession first,
        SegmentedAudioRecordingJournal journal, Func<string, IRecordedAudioObserver?, CancellationToken, Task<IAudioRecordingSession>> start,
        Func<AudioDeviceRouteStatus?> route, string? clockDomain)
    {
        (_source, _active, _journal, _start, _route, _firstFragment) = (source, first, journal, start, route, first.FragmentPath);
        _clockDomain = clockDomain;
        _pauseSupported = first.CanPause;
    }

    public string FragmentPath => _firstFragment;
    public string SegmentJournalPath => _journal.Path;
    public bool HasUnknownBoundary { get { lock (_gate) return _hasUnknownBoundary; } }
    public AudioInputLevel InputLevel { get { lock (_gate) return _stopping ? default : _active?.InputLevel ?? default; } }
    public bool CanPause { get { lock (_gate) return !_stopping && !_opening && _pauseSupported; } }
    public bool IsPaused { get { lock (_gate) return _paused; } }
    public Task<AudioRecordingResult> Completion => _completion.Task;

    public static async Task<IAudioRecordingSession> StartAsync(string destination, string source, IRecordedAudioObserver? observer,
        Func<string, IRecordedAudioObserver?, CancellationToken, Task<IAudioRecordingSession>> start,
        Func<AudioDeviceRouteStatus?> route, CancellationToken cancellationToken = default, string? clockDomain = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(route);
        cancellationToken.ThrowIfCancellationRequested();
        SegmentedAudioRecordingJournal journal = SegmentedAudioRecordingJournal.Create(destination);
        IAudioRecordingSession? first = null;
        try
        {
            first = await start(destination, observer, cancellationToken).ConfigureAwait(false);
            journal.Begin(source, destination, first.FragmentPath, route(), (first as IConfiguredAudioDeviceSource)?.ConfiguredDeviceId, clockDomain);
            cancellationToken.ThrowIfCancellationRequested();
            var session = new ReconnectingAudioRecordingSession(source, first, journal, start, route, clockDomain);
            RetainedSessions.TryAdd(session, 0);
            _ = session.MonitorAsync(first);
            return session;
        }
        catch (Exception error)
        {
            string? partial = first?.FragmentPath;
            bool canRelease = error is not RecordingStartException { RequiresApplicationRestart: true };
            if (first is not null)
            {
                try { canRelease = !(await first.StopAsync().ConfigureAwait(false)).RequiresApplicationRestart; }
                catch (Exception) { canRelease = false; }
            }
            if (canRelease) journal.Dispose();
            // A failed start may leave an active native worker; keep its journal lock until exit.
            else UndrainedJournals.Add(journal);
            if (error is OperationCanceledException && canRelease) throw;
            throw new RecordingStartException("无法开始可恢复录音：" + error.Message + "；清单保留：" + journal.Path
                + (partial is null ? "" : "；分片保留：" + partial), error, !canRelease);
        }
    }

    public Task<AudioRecordingResult> StopAsync()
    {
        IAudioRecordingSession? active;
        lock (_gate)
        {
            if (_finished || _stopping) return _completion.Task;
            _stopping = true;
            _stop.Cancel();
            active = _active;
        }
        if (active is not null) _ = StopActiveAsync(active);
        return _completion.Task;
    }

    private async Task StopActiveAsync(IAudioRecordingSession active)
    {
        try { await active.StopAsync().ConfigureAwait(false); }
        catch (Exception error) { _stopFailure.TrySetResult(error); }
    }

    public void CancelFinalization()
    {
        lock (_gate)
        {
            _finalizationCancelled = true;
            _active?.CancelFinalization();
        }
    }

    public void ResetInputLevel() { lock (_gate) _active?.ResetInputLevel(); }
    public void Pause()
    {
        lock (_gate)
        {
            if (_stopping || _opening) throw new InvalidOperationException("音频设备正在重新连接，暂时不能暂停。");
            if (!_pauseSupported) throw new NotSupportedException("当前音源不支持暂停。");
            if (_paused) return;
            _active?.Pause();
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _paused = true;
        }
    }
    public void Resume()
    {
        lock (_gate)
        {
            if (_stopping || _opening) throw new InvalidOperationException("音频设备正在重新连接，暂时不能继续。");
            if (!_pauseSupported) throw new NotSupportedException("当前音源不支持继续。");
            if (!_paused) return;
            _active?.Resume();
            _paused = false;
            _resumed.TrySetResult();
        }
    }

    private async Task BeginOpeningAsync(CancellationToken token)
    {
        while (true)
        {
            Task resumed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!_paused) { _opening = true; return; }
                resumed = _resumed.Task;
            }
            await resumed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private async Task MonitorAsync(IAudioRecordingSession first)
    {
        IAudioRecordingSession active = first;
        AudioRecordingResult? last = null, initial = null;
        var fragments = new List<string>();
        bool interrupted = false, restart = false, journalFinished = false;
        string? problem = null;
        try
        {
            while (true)
            {
                Task finishedTask = await Task.WhenAny(active.Completion, _stopFailure.Task).ConfigureAwait(false);
                if (ReferenceEquals(finishedTask, _stopFailure.Task))
                {
                    restart = true;
                    problem = "无法确认采集已经停止；清单保持锁定至应用退出：" + (await _stopFailure.Task.ConfigureAwait(false)).Message;
                    break;
                }
                AudioRecordingResult result = await active.Completion.ConfigureAwait(false);
                last = result;
                initial ??= result;
                lock (_gate) { if (ReferenceEquals(_active, active)) _active = null; }
                fragments.Add(result.FragmentPath);
                if (result.RequiresApplicationRestart)
                {
                    restart = true;
                    problem = "采集线程尚未确认退出；清单保持锁定至应用退出。 " + result.Message;
                    break;
                }
                AudioDeviceRouteStatus? route = _route();
                bool evidenceFailed = false;
                if (interrupted || !result.Saved)
                {
                    try
                    {
                        AudioFragmentEvidence NewEvidence() => new()
                        {
                            Source = _source, TimelineFrames = result.OutputFrames,
                            SamplesTruncated = true, GapsTruncated = true, UpstreamContinuityKnown = false
                        };
                        // Failed captures normally already have the richer source-timeline evidence.
                        // If they do not, retain conservative incomplete evidence on the fragment itself.
                        if (!File.Exists(result.FragmentPath + AudioFragmentEvidenceStore.Suffix))
                            await AudioFragmentEvidenceStore.WriteAsync(result.FragmentPath, NewEvidence()).ConfigureAwait(false);
                        if (interrupted && result.Saved && result.Path is not null)
                            await AudioFragmentEvidenceStore.WriteAsync(result.Path, NewEvidence()).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                        or ArgumentException or NotSupportedException or OverflowException)
                    {
                        evidenceFailed = true;
                        problem = "分段的不完整证据未能保存；请通过恢复界面重新恢复后导入：" + error.Message;
                    }
                }
                _journal.End(result, route);
                bool stopping;
                lock (_gate) stopping = _stopping;
                if (evidenceFailed) break;
                if (stopping || result.Saved || route?.State != "failed") break;
                interrupted = true;
                // Always use a fresh writer and source. Neither wall time nor retry delay
                // is a validated device-clock interval, so no silence or offset is inserted.
                while (true)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                    try { await BeginOpeningAsync(_stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                    string target;
                    try { target = _journal.NextSegmentTarget(); }
                    catch (Exception error) { lock (_gate) _opening = false; problem = error.Message; break; }
                    IAudioRecordingSession next;
                    try { next = await _start(target, null, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { lock (_gate) _opening = false; break; }
                    catch (RecordingStartException error) when (error.RequiresApplicationRestart)
                    {
                        lock (_gate) _opening = false;
                        restart = true;
                        problem = "重新连接时采集资源未确认释放：" + error.Message;
                        break;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                        or ArgumentException or NotSupportedException or TimeoutException or DllNotFoundException
                        or EntryPointNotFoundException or BadImageFormatException)
                    {
                        lock (_gate) _opening = false;
                        problem = "等待音频设备重新出现：" + error.Message;
                        continue;
                    }
                    try
                    {
                        _journal.Begin(_source, target, next.FragmentPath, _route(), (next as IConfiguredAudioDeviceSource)?.ConfiguredDeviceId, _clockDomain);
                    }
                    catch (Exception error)
                    {
                        lock (_gate) _opening = false;
                        problem = "无法登记新分段：" + error.Message + "；分片保留：" + next.FragmentPath;
                        try { restart = (await next.StopAsync().ConfigureAwait(false)).RequiresApplicationRestart; }
                        catch (Exception) { restart = true; }
                        break;
                    }
                    bool stopNow;
                    lock (_gate)
                    {
                        _active = next;
                        _opening = false;
                        _hasUnknownBoundary = true;
                        if (_finalizationCancelled) next.CancelFinalization();
                        stopNow = _stopping;
                    }
                    active = next;
                    problem = null;
                    if (stopNow) _ = StopActiveAsync(next);
                    break;
                }
                lock (_gate) stopping = _stopping;
                if (ReferenceEquals(active, first) || !ReferenceEquals(_active, active)) break;
                // The next completion is observed even when stop raced its creation.
            }
        }
        catch (Exception error)
        {
            problem = "分段录音未能继续：" + error.Message;
            IAudioRecordingSession? remaining;
            lock (_gate) { remaining = _active; _active = null; }
            if (remaining is not null)
            {
                try { restart |= (await remaining.StopAsync().ConfigureAwait(false)).RequiresApplicationRestart; }
                catch (Exception) { restart = true; }
            }
        }
        finally
        {
            if (!restart)
            {
                try { _journal.Finish(interrupted || problem is not null || last?.Saved != true); journalFinished = true; }
                catch (Exception error) { problem = (problem is null ? "" : problem + " ") + "清单未能完成：" + error.Message; }
                _journal.Dispose();
                RetainedSessions.TryRemove(this, out _);
            }
            lock (_gate) { _finished = true; _active = null; }
            _stop.Dispose();
            if (!interrupted && problem is null && journalFinished && last is not null)
                _completion.TrySetResult(last);
            else
            {
                string message = "录音已保留为独立分段；段间时长未知，请在恢复录制中逐段恢复并导入。清单：" + _journal.Path
                    + (fragments.Count == 0 ? "" : "；原始分片：" + string.Join("、", fragments))
                    + (problem is null ? "" : "；" + problem)
                    + (_journal.DurabilityWarning is null ? "" : "；" + _journal.DurabilityWarning);
                // FragmentPath and these coordinates describe only the first fragment.
                // Adding frame counts from later independent clocks would invent a timeline
                // and cause live ASR / speaker evidence to report a fabricated missing tail.
                _completion.TrySetResult(new AudioRecordingResult(false, null, _firstFragment, initial?.RecoveryPartialPath, null,
                    initial?.CapturedFrames ?? 0, initial?.OutputFrames ?? 0, initial?.DroppedFrames ?? 0,
                    initial?.GapFrames ?? 0, initial?.GapCount ?? 0, initial?.OverlapFrames ?? 0,
                    initial?.Gaps ?? [], true, restart, message, initial?.StartedUnixMs, initial?.FinishedUnixMs,
                    initial?.HostOriginMicroseconds, initial?.HasPause ?? false, UpstreamContinuityKnown: false,
                    PauseTimelineId: initial?.PauseTimelineId));
            }
        }
    }
}
