using OpenCap.Core.Recording;

namespace OpenCap.Platform.MacOS;

public sealed class MacSystemAudioRecorder :
    ISystemAudioRecorder,
    IRealtimeAudioRecorder,
    ISharedClockAudioRecorder,
    ISystemAudioGainControl,
    IAudioEncodingControl,
    IAudioLevelMonitor
{
    private readonly AudioDeviceRouteState _device = new();
    private readonly AudioEncodingState _encoding = new();
    private readonly SystemAudioGainState _gain = new();

    public AudioEncodingOptions AudioEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public float SystemAudioGain { get => _gain.Value; set => _gain.Value = value; }
    public string? SharedClockDomain => OperatingSystem.IsMacOS() ? "macos-mach" : null;
    public long SharedClockNowMicroseconds()
    {
        MacNativeBridge.EnsureMacOS();
        return MacNativeBridge.HostNowMicroseconds();
    }

    public bool HasPermission => OperatingSystem.IsMacOS() && MacNativeBridge.HasScreenPermission();
    public bool SupportsSynchronizedRecording => OperatingSystem.IsMacOS();
    public bool PermissionIsProvisional => true;
    public string CaptureNotice => "使用 macOS ScreenCaptureKit 采集系统所有输出音频，与画面/麦克风共享 mach 时钟。";

    public bool RequestPermission()
        => OperatingSystem.IsMacOS() && MacNativeBridge.RequestScreenPermission();

    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId = null)
        => new MacAudioLevelMonitorSession(isSystemAudio: true, deviceId: null, systemGain: () => _gain.Value);

    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId, IRecordedAudioObserver? observer)
        => new MacAudioLevelMonitorSession(isSystemAudio: true, deviceId: null, systemGain: () => _gain.Value, observer: observer);

    public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
        => StartCoreAsync(destination, null, cancellationToken);

    public Task<IAudioRecordingSession> StartAsync(string destination, IRecordedAudioObserver observer, CancellationToken cancellationToken = default)
        => StartCoreAsync(destination, observer, cancellationToken);

    public Task<IAudioRecordingSession> StartWithSharedClockAsync(string destination, SharedRecordingClock clock,
        IRecordedAudioObserver? observer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (clock.Domain != SharedClockDomain)
            throw new ArgumentException("音频采集时钟域不匹配。", nameof(clock));
        return StartCoreAsync(destination, observer, cancellationToken, clock);
    }

    private Task<IAudioRecordingSession> StartCoreAsync(
        string destination,
        IRecordedAudioObserver? observer,
        CancellationToken cancellationToken,
        SharedRecordingClock? sharedClock = null)
    {
        AudioEncodingOptions encoding = AudioEncoding;
        Task<IAudioRecordingSession> StartSegment(string target, IRecordedAudioObserver? segmentObserver, CancellationToken segmentToken)
        {
            (long generation, _) = _device.Begin();
            return MacAudioStart.StartAsync(
                target,
                isSystemAudio: true,
                segmentObserver,
                segmentToken,
                sharedClock,
                microphoneDenoiseEnabled: null,
                selectedDeviceId: null,
                route: _device,
                generation: generation,
                systemGain: () => _gain.Value,
                encoding: encoding);
        }

        return sharedClock is null
            ? ReconnectingAudioRecordingSession.StartAsync(destination, "system", observer, StartSegment, () => _device.Status, cancellationToken, "macos-mach")
            : StartSegment(destination, observer, cancellationToken);
    }
}

public sealed class MacMicrophoneRecorder :
    IMicrophoneRecorder,
    IRealtimeAudioRecorder,
    ISharedClockAudioRecorder,
    IMicrophoneDenoiseControl,
    IAudioDeviceSelector,
    IAudioEncodingControl,
    IAudioLevelMonitor,
    IDefaultAudioDeviceNameProvider
{
    private readonly AudioDeviceRouteState _device = new();
    private readonly AudioEncodingState _encoding = new();
    private int _microphoneDenoiseEnabled = 1;

    public AudioEncodingOptions AudioEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public string? RequestedDeviceId { get => _device.RequestedId; set => _device.RequestedId = value; }
    public AudioDeviceRouteStatus? DeviceStatus => _device.Status;

    public bool MicrophoneDenoiseEnabled
    {
        get => Volatile.Read(ref _microphoneDenoiseEnabled) != 0;
        set => Volatile.Write(ref _microphoneDenoiseEnabled, value ? 1 : 0);
    }

    public string? SharedClockDomain => OperatingSystem.IsMacOS() ? "macos-mach" : null;
    public long SharedClockNowMicroseconds()
    {
        MacNativeBridge.EnsureMacOS();
        return MacNativeBridge.HostNowMicroseconds();
    }

    public bool IsSupported => OperatingSystem.IsMacOS();
    public bool SupportsSynchronizedRecording => IsSupported;
    public bool RequiresScreenPermission => false;
    public bool HasScreenPermission => true;
    public bool HasMicrophonePermission => OperatingSystem.IsMacOS() && MacNativeBridge.HasMicrophonePermission();
    public bool PermissionIsProvisional => false;
    public string CaptureNotice => "使用 macOS CoreAudio / AVAudioEngine 采集所选麦克风，与系统音频共享 mach 单调时钟。";

    public bool RequestScreenPermission() => true;

    public Task<bool> RequestMicrophonePermissionAsync()
        => Task.Run(() => OperatingSystem.IsMacOS() && MacNativeBridge.RequestMicrophonePermission());

    public Task<IReadOnlyList<AudioDevice>> GetDevicesAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<AudioDevice>>(() =>
        {
            MacNativeBridge.EnsureMacOS();
            cancellationToken.ThrowIfCancellationRequested();
            return MacNativeBridge.ListAudioDevices()
                .Select(d => new AudioDevice(d.Id, d.Name))
                .ToArray();
        }, cancellationToken);

    public Task<string?> GetDefaultDeviceNameAsync(CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            MacNativeBridge.EnsureMacOS();
            cancellationToken.ThrowIfCancellationRequested();
            return MacNativeBridge.TryGetDefaultMicrophone()?.Name;
        }, cancellationToken);

    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId = null)
        => new MacAudioLevelMonitorSession(isSystemAudio: false, deviceId: deviceId ?? RequestedDeviceId);

    public IAudioLevelMonitorSession StartLevelMonitor(string? deviceId, IRecordedAudioObserver? observer)
        => new MacAudioLevelMonitorSession(isSystemAudio: false, deviceId: deviceId ?? RequestedDeviceId, observer: observer);

    public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
        => StartCoreAsync(destination, null, cancellationToken);

    public Task<IAudioRecordingSession> StartAsync(string destination, IRecordedAudioObserver observer, CancellationToken cancellationToken = default)
        => StartCoreAsync(destination, observer, cancellationToken);

    public Task<IAudioRecordingSession> StartWithSharedClockAsync(string destination, SharedRecordingClock clock,
        IRecordedAudioObserver? observer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (clock.Domain != SharedClockDomain)
            throw new ArgumentException("麦克风采集时钟域不匹配。", nameof(clock));
        return StartCoreAsync(destination, observer, cancellationToken, clock);
    }

    private Task<IAudioRecordingSession> StartCoreAsync(
        string destination,
        IRecordedAudioObserver? observer,
        CancellationToken cancellationToken,
        SharedRecordingClock? sharedClock = null)
    {
        AudioEncodingOptions encoding = AudioEncoding;
        Task<IAudioRecordingSession> StartSegment(string target, IRecordedAudioObserver? segmentObserver, CancellationToken segmentToken)
        {
            (long generation, string? selected) = _device.Begin();
            return MacAudioStart.StartAsync(
                target,
                isSystemAudio: false,
                segmentObserver,
                segmentToken,
                sharedClock,
                microphoneDenoiseEnabled: () => MicrophoneDenoiseEnabled,
                selectedDeviceId: selected,
                route: _device,
                generation: generation,
                systemGain: null,
                encoding: encoding);
        }

        return sharedClock is null
            ? ReconnectingAudioRecordingSession.StartAsync(destination, "microphone", observer, StartSegment, () => _device.Status, cancellationToken, "macos-mach")
            : StartSegment(destination, observer, cancellationToken);
    }
}

internal static class MacAudioStart
{
    public static Task<IAudioRecordingSession> StartAsync(
        string destination,
        bool isSystemAudio,
        IRecordedAudioObserver? observer,
        CancellationToken cancellationToken,
        SharedRecordingClock? clock,
        Func<bool>? microphoneDenoiseEnabled,
        string? selectedDeviceId,
        AudioDeviceRouteState? route,
        long generation,
        Func<float>? systemGain,
        AudioEncodingOptions? encoding)
        => Task.Run<IAudioRecordingSession>(() =>
        {
            MacAudioPacketSource? source = null;
            try
            {
                MacNativeBridge.EnsureMacOS();
                clock ??= new SharedRecordingClock("macos-mach", MacNativeBridge.HostNowMicroseconds);
                if (!string.Equals(Path.GetExtension(destination), ".m4a", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("音频目标必须使用 .m4a 扩展名。", nameof(destination));
                cancellationToken.ThrowIfCancellationRequested();

                source = new MacAudioPacketSource(
                    isSystemAudio,
                    selectedDeviceId,
                    (id, name) => route?.Report(generation, id, name, "open"),
                    error =>
                    {
                        if (route is null) return;
                        AudioDeviceRouteStatus? status = route.Status;
                        route.Report(generation, status?.ActualId, status?.ActualName, "failed", error);
                    });

                BufferedAudioRecordingSession session = BufferedAudioRecordingSession.Start(
                    source, destination, observer, clock, microphoneDenoiseEnabled, systemGain, encoding);
                source = null;
                return session;
            }
            catch (Exception error)
            {
                AudioDeviceRouteStatus? status = route?.Status;
                route?.Report(generation, status?.ActualId, status?.ActualName, "failed", error.Message);
                throw;
            }
            finally
            {
                source?.Dispose();
            }
        }, cancellationToken);
}
