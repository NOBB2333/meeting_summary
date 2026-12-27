using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.MacOS;

/// <summary>
/// Full macOS desktop capture &amp; OS integration implementation backed by ScreenCaptureKit,
/// CoreAudio, AVAudioEngine, SCScreenshotManager, and AppKit.
/// </summary>
public sealed class MacCapturePlatformServices : ICapturePlatformServices
{
    private const int ThumbnailMaxWidth = 320;
    private const int ThumbnailMaxHeight = 180;

    private readonly MacScreenRecorder _screenRecorder = new();
    private readonly MacSystemAudioRecorder _systemAudioRecorder = new();
    private readonly MacMicrophoneRecorder _microphoneRecorder = new();

    public string PlatformName => "macOS (ScreenCaptureKit / CoreAudio)";
    public bool IsSupported => OperatingSystem.IsMacOS();
    public string PermissionTargetAppHint => MacNativeBridge.GetPermissionHostHint();
    public void OpenScreenPermissionSettings()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try { MacNativeBridge.OpenScreenPermissionSettings(); } catch { }
    }
    public IScreenRecorder ScreenRecorder => _screenRecorder;
    public IScreenPreviewRecorder? ScreenPreviewRecorder => _screenRecorder;
    public ISystemAudioRecorder SystemAudioRecorder => _systemAudioRecorder;
    public IMicrophoneRecorder MicrophoneRecorder => _microphoneRecorder;

    public SharedRecordingClock CreateSharedClock()
    {
        MacNativeBridge.EnsureMacOS();
        return new SharedRecordingClock("macos-mach", MacNativeBridge.HostNowMicroseconds);
    }

    public void SetCaptureExclusion(bool exclude)
    {
        _screenRecorder.ExcludeApplication = exclude;
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            MacNativeBridge.SetCaptureExclusion(exclude);
        }
        catch
        {
            // Best-effort when invoked outside an AppKit window loop (e.g. headless tests).
        }
    }

    public unsafe CapturedThumbnailImage? CaptureTargetThumbnail(ScreenRecordingTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!OperatingSystem.IsMacOS()) return null;

        try
        {
            int targetKind;
            uint targetId;
            if (target.Id.StartsWith("mac-window:", StringComparison.Ordinal))
            {
                targetKind = 1;
                targetId = MacScreenRecorder.ParseNumericId(target.Id, "mac-window:");
            }
            else if (target.Id.StartsWith("mac-display:", StringComparison.Ordinal))
            {
                targetKind = 0;
                targetId = MacScreenRecorder.ParseNumericId(target.Id, "mac-display:");
            }
            else if (target.DisplayIdentity is { HandleKind: "CGDirectDisplayID" } identity && identity.Handle >= 0)
            {
                targetKind = 0;
                targetId = (uint)identity.Handle;
            }
            else
            {
                targetKind = 0;
                targetId = 0;
            }

            nint buffer = MacNativeBridge.CaptureThumbnail(
                targetKind, targetId, ThumbnailMaxWidth, ThumbnailMaxHeight,
                out int width, out int height, out int byteLength);
            if (buffer == 0 || width <= 0 || height <= 0 || byteLength < width * height * 4)
            {
                if (buffer != 0) MacNativeBridge.Free(buffer);
                return null;
            }

            try
            {
                byte[] rgba = new byte[checked(width * height * 4)];
                new ReadOnlySpan<byte>((void*)buffer, rgba.Length).CopyTo(rgba);
                return new CapturedThumbnailImage(width, height, rgba);
            }
            finally
            {
                MacNativeBridge.Free(buffer);
            }
        }
        catch
        {
            return null;
        }
    }

    public async Task<ScreenRecordingRegion?> PickRegionAsync(
        int maxWidth,
        int maxHeight,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS() || cancellationToken.IsCancellationRequested)
            return null;

        var state = new RegionPickState();
        GCHandle gcHandle = GCHandle.Alloc(state);
        CancellationTokenRegistration registration = default;
        try
        {
            nint nativeHandle = StartRegionPicker(
                Math.Max(64, maxWidth),
                Math.Max(64, maxHeight),
                GCHandle.ToIntPtr(gcHandle));
            if (nativeHandle == 0)
                return null;

            state.NativeHandle = nativeHandle;
            registration = cancellationToken.Register(static obj =>
            {
                var s = (RegionPickState)obj!;
                nint h = Interlocked.Exchange(ref s.NativeHandle, 0);
                if (h != 0) MacNativeBridge.CancelPickRegion(h);
            }, state);

            return await state.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
            nint remaining = Interlocked.Exchange(ref state.NativeHandle, 0);
            if (remaining != 0)
                MacNativeBridge.CancelPickRegion(remaining);
            if (gcHandle.IsAllocated)
                gcHandle.Free();
        }
    }

    private static unsafe nint StartRegionPicker(int maxWidth, int maxHeight, nint user)
        => MacNativeBridge.PickRegion(maxWidth, maxHeight, &OnRegionPicked, user);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRegionPicked(nint user, int confirmed, int x, int y, int width, int height)
    {
        if (user == 0) return;
        if (GCHandle.FromIntPtr(user).Target is not RegionPickState state) return;

        if (confirmed != 0 && width >= 2 && height >= 2)
            state.Completion.TrySetResult(new ScreenRecordingRegion(x, y, width & ~1, height & ~1));
        else
            state.Completion.TrySetResult(null);
    }

    public void Dispose()
    {
        // Recorders are stateless factories; active sessions manage their own native resources.
    }

    private sealed class RegionPickState
    {
        public TaskCompletionSource<ScreenRecordingRegion?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public nint NativeHandle;
    }
}
