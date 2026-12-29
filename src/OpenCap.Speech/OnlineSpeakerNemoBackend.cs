using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenCap.Core.Recording;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

/// <summary>Opt-in pinned NeMo-Speech.cpp C ABI, with one native stream retained for the full input.</summary>
internal sealed unsafe class OnlineSpeakerNemoBackend : IOnlineSpeakerBackend
{
    private static readonly ConcurrentDictionary<string, Lazy<nint>> PinnedLibraries = new(StringComparer.OrdinalIgnoreCase);
    internal const string ModelHash = "08456d9e22cd9a323c0364d98375f3746d6e68507ebb705cd46438c534c7a3a1";
    private const long ModelBytes = 107_012_128;
    private nint _library, _model, _stream, _modelPath;
    private ReadOnlyMediaSession? _modelFile, _libraryFile;
    private readonly OpenCap.Core.Meetings.MediaFingerprint _libraryFingerprint;
    private delegate* unmanaged[Cdecl]<nint, void> _destroy;
    private delegate* unmanaged[Cdecl]<nint, void> _close;
    private delegate* unmanaged[Cdecl]<nint, float*, nuint, int, int> _push;
    private delegate* unmanaged[Cdecl]<nint, int> _finish;
    private delegate* unmanaged[Cdecl]<nint, nint, Segment*, nuint, nuint*, int> _segments;
    private delegate* unmanaged[Cdecl]<nint> _error;
    private delegate* unmanaged[Cdecl]<nint, long> _retainedFrameStart;
    private readonly int _sampleRate;
    private double _secondsPerFrame;
    private long _revision;
    private bool _finished;

    [StructLayout(LayoutKind.Sequential)] private struct Config
    {
        public nuint Size;
        public nint ModelPath;
        public int Gpu;
        public nint Preset;
        public int ChunkFrames, RightContextFrames, LeftContextFrames, FifoFrames, SpeakerCacheFrames, UpdatePeriodFrames;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Segment { public double Start, End; public int Speaker; }

    public string LibrarySha256 => _libraryFingerprint.Sha256;
    public string LibraryVersion { get; private set; } = "";
    public bool UsingGpu { get; private set; }
    public string ComputeBackend { get; private set; } = "CPU";

    public OnlineSpeakerNemoBackend(string libraryPath, string modelPath, CancellationToken token, int sampleRate = 48_000, bool verifyTwice = true, bool preferGpu = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (sampleRate is not (16_000 or 48_000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "仅支持 16000 Hz 或 48000 Hz。");
        _sampleRate = sampleRate;
        _libraryFingerprint = new OpenCap.Core.Meetings.MediaFingerprint("", 0);
        try
        {
            string model = Path.GetFullPath(modelPath), library = Path.GetFullPath(libraryPath);
            _modelFile = ReadOnlyMediaFile.OpenSession(model);
            var fingerprint = _modelFile.Fingerprint(token);
            if (fingerprint.SizeBytes != ModelBytes || !string.Equals(fingerprint.Sha256, ModelHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("在线说话人模型大小或 SHA-256 不匹配。");
            _libraryFile = ReadOnlyMediaFile.OpenSession(library);
            if (_libraryFile.Stream.Length is <= 0 or > 1024L * 1024 * 1024) throw new InvalidDataException("在线说话人库大小无效。");
            _libraryFingerprint = _libraryFile.Fingerprint(token);
            token.ThrowIfCancellationRequested();
            // Pin native library for process lifetime on Windows: unloading ggml/OpenMP (vcomp140.dll)
            // via FreeLibrary triggers 0xC0000005 access violation when worker threads detach.
            _library = PinnedLibraries.GetOrAdd(
                library,
                static path => new Lazy<nint>(() => NativeLibrary.Load(path), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            var version = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(_library, "nemo_speech_asr_version");
            LibraryVersion = Marshal.PtrToStringUTF8(version()) ?? "";
            string normalizedVersion = LibraryVersion.StartsWith("nemo-speech-asr ", StringComparison.OrdinalIgnoreCase)
                ? LibraryVersion["nemo-speech-asr ".Length..]
                : LibraryVersion;
            if (normalizedVersion != "0.3.0" && !(normalizedVersion.Length <= 128 && normalizedVersion.StartsWith("0.3.0+", StringComparison.Ordinal)))
                throw new InvalidDataException($"NeMo 原生库版本不匹配（实际 {LibraryVersion}，预期 0.3.0）。");
            var create = (delegate* unmanaged[Cdecl]<Config*, nint*, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_create");
            _destroy = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "nemo_speech_diar_destroy");
            var capacity = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_num_speakers");
            var cadence = (delegate* unmanaged[Cdecl]<nint, double>)NativeLibrary.GetExport(_library, "nemo_speech_diar_seconds_per_frame");
            var open = (delegate* unmanaged[Cdecl]<nint, nint*, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_stream_open");
            _push = (delegate* unmanaged[Cdecl]<nint, float*, nuint, int, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_stream_push_f32");
            _finish = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_stream_finish");
            _close = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(_library, "nemo_speech_diar_stream_close");
            _segments = (delegate* unmanaged[Cdecl]<nint, nint, Segment*, nuint, nuint*, int>)NativeLibrary.GetExport(_library, "nemo_speech_diar_segments");
            _retainedFrameStart = (delegate* unmanaged[Cdecl]<nint, long>)NativeLibrary.GetExport(_library, "nemo_speech_diar_frame_probs_start");
            _error = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(_library, "nemo_speech_asr_last_error");
            _modelPath = Marshal.StringToCoTaskMemUTF8(model);
            (bool hasGpu, string gpuName) = NemotronDiarizationRunner.DetectGpuBackend(library);
            nint modelHandle = 0;
            int status = -1;
            if (preferGpu && hasGpu)
            {
                var gpuConfig = new Config { Size = (nuint)sizeof(Config), ModelPath = _modelPath, Gpu = 0, LeftContextFrames = -1 };
                status = create(&gpuConfig, &modelHandle);
                if (status == 0 && modelHandle != 0)
                {
                    UsingGpu = true;
                    ComputeBackend = gpuName;
                }
                else
                {
                    if (modelHandle != 0) { _destroy(modelHandle); modelHandle = 0; }
                }
            }
            if (modelHandle == 0)
            {
                var cpuConfig = new Config { Size = (nuint)sizeof(Config), ModelPath = _modelPath, Gpu = -1, LeftContextFrames = -1 };
                status = create(&cpuConfig, &modelHandle);
                UsingGpu = false;
                ComputeBackend = "CPU";
            }
            _model = modelHandle;
            Check(status, "加载在线说话人模型");
            if (_model == 0) throw new InvalidOperationException("在线说话人模型未返回有效句柄。");
            if (capacity(_model) != 8) throw new InvalidDataException("在线模型说话人槽容量不匹配，预期 8 个。");
            _secondsPerFrame = cadence(_model);
            if (!double.IsFinite(_secondsPerFrame) || _secondsPerFrame <= 0 || _secondsPerFrame > 1)
                throw new InvalidDataException("在线说话人模型时间步长无效。");
            nint stream = 0;
            status = open(_model, &stream);
            _stream = stream;
            Check(status, "创建在线说话人流");
            if (_stream == 0) throw new InvalidOperationException("在线说话人流未返回有效句柄。");
            if (verifyTwice && !VerifyFiles(token)) throw new IOException("在线说话人模型或动态库在加载期间发生变化。");
        }
        catch { Dispose(); throw; }
    }

    public void Push(ReadOnlySpan<float> mono) => Push(mono, _sampleRate);

    public void Push(ReadOnlySpan<float> mono, int sampleRate)
    {
        if (_finished) throw new InvalidOperationException("在线说话人流已经结束。");
        fixed (float* samples = mono) Check(_push(_stream, samples, (nuint)mono.Length, sampleRate), "输入在线说话人音频");
    }

    public OnlineSpeakerSnapshot Snapshot(long inputEndSample, bool finish, long elapsedMs, long lastPushMs, long pendingFrames)
    {
        if (finish && !_finished) { Check(_finish(_stream), "结束在线说话人流"); _finished = true; }
        nuint count = 0;
        Check(_segments(_stream, 0, null, 0, &count), "读取在线说话人区间数量");
        if (count > 100_000) throw new InvalidDataException("在线说话人区间超过限制。");
        var native = new Segment[(int)count];
        if (count > 0)
        {
            fixed (Segment* pointer = native) Check(_segments(_stream, 0, pointer, count, &count), "读取在线说话人区间");
            if (count > (nuint)native.Length) throw new InvalidDataException("在线说话人区间数量无效。");
        }
        double inputEndMs = inputEndSample * 1000.0 / _sampleRate;
        ulong inputEndMsRounded = checked((ulong)(inputEndSample * 1000L / _sampleRate));
        ulong upper = checked(inputEndMsRounded + 1000);
        long retained = _retainedFrameStart(_stream);
        double retainedMs = retained * _secondsPerFrame * 1000;
        if (retained < 0 || !double.IsFinite(retainedMs) || retainedMs > inputEndMs + 100)
            throw new InvalidDataException("在线说话人稳定时间界限无效。");
        ulong stableBefore = _finished ? inputEndMsRounded
            : Math.Min(inputEndMsRounded, (ulong)retainedMs);
        var turns = new List<OnlineSpeakerInterval>((int)count);
        for (int i = 0; i < (int)count; i++)
        {
            Segment item = native[i];
            if (!double.IsFinite(item.Start) || !double.IsFinite(item.End) || item.Start < 0 || item.End <= item.Start
                || item.Speaker is < 1 or > 8 || item.End * 1000 > upper)
                throw new InvalidDataException("在线模型返回了无效或超出已处理时间的说话人区间。");
            ulong start = checked((ulong)(item.Start * 1000));
            ulong end = Math.Min(checked((ulong)(item.End * 1000)), inputEndMsRounded);
            if (end > start) turns.Add(new OnlineSpeakerInterval(start, end, (uint)item.Speaker, end <= stableBefore));
        }
        return new OnlineSpeakerSnapshot(checked(++_revision), inputEndSample, _finished,
            turns.OrderBy(t => t.StartMs).ThenBy(t => t.EndMs).ThenBy(t => t.Slot).ToArray(), elapsedMs, lastPushMs, pendingFrames);
    }

    public bool VerifyFiles(CancellationToken token)
    {
        if (_modelFile is null || _libraryFile is null) return false;
        var model = _modelFile.Fingerprint(token);
        return model.SizeBytes == ModelBytes && string.Equals(model.Sha256, ModelHash, StringComparison.OrdinalIgnoreCase)
            && _libraryFile.Fingerprint(token) == _libraryFingerprint;
    }

    private void Check(int status, string action)
    {
        if (status == 0) return;
        string? message = _error == null ? null : Marshal.PtrToStringUTF8(_error());
        throw new InvalidOperationException($"{action}失败 ({status})：{message ?? "未知错误"}");
    }

    public void Dispose()
    {
        if (_stream != 0 && _close != null) { _close(_stream); _stream = 0; }
        if (_model != 0 && _destroy != null) { _destroy(_model); _model = 0; }
        // Keep _library pinned in PinnedLibraries (never FreeLibrary ggml/vcomp140 on Windows).
        _library = 0;
        if (_modelPath != 0) { Marshal.FreeCoTaskMem(_modelPath); _modelPath = 0; }
        _modelFile?.Dispose(); _modelFile = null;
        _libraryFile?.Dispose(); _libraryFile = null;
    }
}
