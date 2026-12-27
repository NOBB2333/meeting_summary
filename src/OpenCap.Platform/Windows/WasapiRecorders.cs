using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

public sealed class WasapiSystemAudioRecorder : ISystemAudioRecorder, IRealtimeAudioRecorder, ISharedClockAudioRecorder, IAudioDeviceSelector, ISystemAudioGainControl, IAudioEncodingControl, IAudioLevelMonitor, IDefaultAudioDeviceNameProvider
{
    private readonly AudioDeviceRouteState _device = new();
    private readonly AudioEncodingState _encoding = new();
    public AudioEncodingOptions AudioEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    private readonly SystemAudioGainState _gain = new();
    public float SystemAudioGain { get => _gain.Value; set => _gain.Value = value; }
    public string? RequestedDeviceId { get => _device.RequestedId; set => _device.RequestedId = value; }
    public AudioDeviceRouteStatus? DeviceStatus => _device.Status;
    public Task<IReadOnlyList<AudioDevice>> GetDevicesAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => WasapiDevices.Enumerate(true, cancellationToken), cancellationToken);
    public Task<string?> GetDefaultDeviceNameAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => WasapiDevices.TryGetDefaultName(true, cancellationToken), cancellationToken);
    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId = null)
        => new WasapiAudioLevelMonitorSession(loopback: true, deviceId ?? RequestedDeviceId, () => _gain.Value);
    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId, IRecordedAudioObserver? observer)
        => new WasapiAudioLevelMonitorSession(loopback: true, deviceId ?? RequestedDeviceId, () => _gain.Value, observer);
    private Task<IAudioRecordingSession> StartCore(string destination, IRecordedAudioObserver? observer, CancellationToken token, SharedRecordingClock? clock = null)
    {
        AudioEncodingOptions encoding = AudioEncoding;
        Task<IAudioRecordingSession> StartSegment(string target, IRecordedAudioObserver? segmentObserver, CancellationToken segmentToken)
        {
            (long generation, string? selected) = _device.Begin();
            return WasapiStart.StartAsync(target, true, segmentObserver, segmentToken, clock, selected: selected, route: _device,
                generation: generation, systemGain: () => _gain.Value, encoding: encoding);
        }
        return clock is null
            ? ReconnectingAudioRecordingSession.StartAsync(destination, "system", observer, StartSegment, () => _device.Status, token, "windows-qpc")
            : StartSegment(destination, observer, token);
    }
    public string? SharedClockDomain => OperatingSystem.IsWindows() ? "windows-qpc" : null;
    public long SharedClockNowMicroseconds() => WasapiStart.HostNowMicroseconds();
    public Task<IAudioRecordingSession> StartWithSharedClockAsync(string destination, SharedRecordingClock clock,
        IRecordedAudioObserver? observer, CancellationToken cancellationToken = default)
    {
        if (clock.Domain != SharedClockDomain) throw new ArgumentException("音频采集时钟域不匹配。", nameof(clock));
        return StartCore(destination, observer, cancellationToken, clock);
    }
    public bool HasPermission => OperatingSystem.IsWindows();
    public bool SupportsSynchronizedRecording => OperatingSystem.IsWindows();
    public bool PermissionIsProvisional => true;
    public string CaptureNotice => "系统回环包括 OpenCap 播放；系统静音时可能没有回环包。设备中断时独立录音会尝试分段续录，无法核验的段间时长不作推算。" + WasapiStart.RouteNotice(DeviceStatus);
    public bool RequestPermission() => HasPermission;
    public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
        => StartCore(destination, null, cancellationToken);
    public Task<IAudioRecordingSession> StartAsync(string destination, IRecordedAudioObserver observer, CancellationToken cancellationToken = default)
        => StartCore(destination, observer, cancellationToken);
}

public sealed class WasapiMicrophoneRecorder : IMicrophoneRecorder, IRealtimeAudioRecorder, ISharedClockAudioRecorder, IMicrophoneDenoiseControl, IAudioDeviceSelector, IAudioEncodingControl, IAudioLevelMonitor, IDefaultAudioDeviceNameProvider
{
    private readonly AudioDeviceRouteState _device = new();
    private readonly AudioEncodingState _encoding = new();
    public AudioEncodingOptions AudioEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public string? RequestedDeviceId { get => _device.RequestedId; set => _device.RequestedId = value; }
    public AudioDeviceRouteStatus? DeviceStatus => _device.Status;
    public Task<IReadOnlyList<AudioDevice>> GetDevicesAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => WasapiDevices.Enumerate(false, cancellationToken), cancellationToken);
    public Task<string?> GetDefaultDeviceNameAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => WasapiDevices.TryGetDefaultName(false, cancellationToken), cancellationToken);
    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId = null)
        => new WasapiAudioLevelMonitorSession(loopback: false, deviceId ?? RequestedDeviceId);
    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId, IRecordedAudioObserver? observer)
        => new WasapiAudioLevelMonitorSession(loopback: false, deviceId ?? RequestedDeviceId, observer: observer);
    private Task<IAudioRecordingSession> StartCore(string destination, IRecordedAudioObserver? observer, CancellationToken token, SharedRecordingClock? clock = null)
    {
        AudioEncodingOptions encoding = AudioEncoding;
        Task<IAudioRecordingSession> StartSegment(string target, IRecordedAudioObserver? segmentObserver, CancellationToken segmentToken)
        {
            (long generation, string? selected) = _device.Begin();
            return WasapiStart.StartAsync(target, false, segmentObserver, segmentToken, clock, () => MicrophoneDenoiseEnabled, selected, _device, generation, encoding: encoding);
        }
        return clock is null
            ? ReconnectingAudioRecordingSession.StartAsync(destination, "microphone", observer, StartSegment, () => _device.Status, token, "windows-qpc")
            : StartSegment(destination, observer, token);
    }
    private int _microphoneDenoiseEnabled = 1;
    public bool MicrophoneDenoiseEnabled
    {
        get => Volatile.Read(ref _microphoneDenoiseEnabled) != 0;
        set => Volatile.Write(ref _microphoneDenoiseEnabled, value ? 1 : 0);
    }
    public string? SharedClockDomain => OperatingSystem.IsWindows() ? "windows-qpc" : null;
    public long SharedClockNowMicroseconds() => WasapiStart.HostNowMicroseconds();
    public Task<IAudioRecordingSession> StartWithSharedClockAsync(string destination, SharedRecordingClock clock,
        IRecordedAudioObserver? observer, CancellationToken cancellationToken = default)
    {
        if (clock.Domain != SharedClockDomain) throw new ArgumentException("麦克风采集时钟域不匹配。", nameof(clock));
        return StartCore(destination, observer, cancellationToken, clock);
    }
    public bool IsSupported => OperatingSystem.IsWindows();
    public bool SupportsSynchronizedRecording => IsSupported;
    public bool HasScreenPermission => true;
    public bool HasMicrophonePermission => IsSupported;
    public bool PermissionIsProvisional => true;
    public string CaptureNotice => "录制所选麦克风；设备中断时独立录音会尝试分段续录，无法核验的段间时长不作推算。" + WasapiStart.RouteNotice(DeviceStatus);
    public bool RequestScreenPermission() => true;
    public Task<bool> RequestMicrophonePermissionAsync() => Task.FromResult(IsSupported);
    public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
        => StartCore(destination, null, cancellationToken);
    public Task<IAudioRecordingSession> StartAsync(string destination, IRecordedAudioObserver observer, CancellationToken cancellationToken = default)
        => StartCore(destination, observer, cancellationToken);
}

internal static class WasapiStart
{
    public static string RouteNotice(AudioDeviceRouteStatus? status)
        => status is null ? "" : " 请求：" + (status.RequestedId ?? "跟随系统默认")
            + "；实际：" + (status.ActualName ?? "尚未确认") + (status.State == "failed" ? "（设备中断）" : "") + "。";
    public static long HostNowMicroseconds()
        => checked((long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 / System.Diagnostics.Stopwatch.Frequency));
    public static Task<IAudioRecordingSession> StartAsync(string destination, bool loopback, IRecordedAudioObserver? observer,
        CancellationToken cancellationToken, SharedRecordingClock? clock = null, Func<bool>? microphoneDenoiseEnabled = null,
        string? selected = null, AudioDeviceRouteState? route = null, long generation = 0, Func<float>? systemGain = null,
        AudioEncodingOptions? encoding = null)
        => Task.Run<IAudioRecordingSession>(() =>
        {
            WasapiPacketSource? source = null;
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI 需要 Windows。");
                clock ??= new SharedRecordingClock("windows-qpc", HostNowMicroseconds);
                if (!string.Equals(Path.GetExtension(destination), ".m4a", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("音频目标必须使用 .m4a 扩展名。", nameof(destination));
                cancellationToken.ThrowIfCancellationRequested();
                source = new WasapiPacketSource(loopback, selected,
                    (id, name) => route?.Report(generation, id, name, "open"),
                    error =>
                    {
                        if (route is null) return;
                        AudioDeviceRouteStatus? status = route.Status;
                        route.Report(generation, status?.ActualId, status?.ActualName, "failed", error);
                    });
                BufferedAudioRecordingSession result = BufferedAudioRecordingSession.Start(source, destination, observer, clock, microphoneDenoiseEnabled, systemGain, encoding);
                source = null;
                return result;
            }
            catch (Exception error)
            {
                AudioDeviceRouteStatus? status = route?.Status;
                route?.Report(generation, status?.ActualId, status?.ActualName, "failed", error.Message);
                throw;
            }
            finally { source?.Dispose(); }
        });
}
