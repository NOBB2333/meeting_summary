using OpenCap.Core.Meetings;
using OpenCap.Core.Simple;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>Times are sample positions at 16 kHz; they are segment estimates, not word alignment.</summary>
public sealed record FileSpeechSegment(long StartSample, long EndSample, int Generation, bool TimelineAnchored, string Text);
public sealed record FileTranscriptionResult(DecodedAudioInfo Audio, int NonEmptySegments, OfflineModelKind? Model,
    FileRecognitionConfiguration? Configuration = null, OnlineFileRecognitionConfiguration? OnlineConfiguration = null)
{
    public string ModelLabel => OnlineConfiguration?.ModelId ?? Model?.ToString() ?? "未记录模型";
}

/// <summary>Language is a requested model mode, not a claim about the detected language.</summary>
public sealed record OfflineTranscriptionOptions(
    string Language = "auto",
    bool PunctuationRequested = false,
    string? PunctuationModelDirectory = null,
    string? ExpectedModelId = null,
    string Hotwords = "",
    int? Threads = null,
    VadProfile VadProfile = VadProfile.MeetingRobust,
    bool PreferTenVad = true,
    IReadOnlyList<(string Wrong, string Correct)>? Glossary = null);

public interface IOfflineFileTranscriber
{
    FileTranscriptionResult Transcribe(Stream source, int? streamIndex, string modelDirectory,
        Action<FileSpeechSegment> accept, CancellationToken cancellationToken = default);
    FileTranscriptionResult TranscribeWithProgress(Stream source, int? streamIndex, string modelDirectory,
        Action<FileSpeechSegment> accept, Action<DecodedAudioProgress>? progress, CancellationToken cancellationToken = default)
        => Transcribe(source, streamIndex, modelDirectory, accept, cancellationToken);
    FileTranscriptionResult TranscribeConfigured(Stream source, int? streamIndex, string modelDirectory,
        OfflineTranscriptionOptions options, Action<FileSpeechSegment> accept, Action<DecodedAudioProgress>? progress,
        CancellationToken cancellationToken = default)
        => options is { Language: "auto", PunctuationRequested: false, ExpectedModelId: null }
            ? TranscribeWithProgress(source, streamIndex, modelDirectory, accept, progress, cancellationToken)
            : throw new InvalidOperationException("当前识别服务不支持所选文件识别配置。");
}

public sealed class OfflineFileTranscriberService : IOfflineFileTranscriber
{
    public FileTranscriptionResult Transcribe(Stream source, int? streamIndex, string modelDirectory,
        Action<FileSpeechSegment> accept, CancellationToken cancellationToken = default)
        => OfflineFileTranscriber.Transcribe(source, streamIndex, modelDirectory, accept, cancellationToken);

    public FileTranscriptionResult TranscribeWithProgress(Stream source, int? streamIndex, string modelDirectory,
        Action<FileSpeechSegment> accept, Action<DecodedAudioProgress>? progress, CancellationToken cancellationToken = default)
        => OfflineFileTranscriber.Transcribe(source, streamIndex, modelDirectory, accept, cancellationToken, progress);

    public FileTranscriptionResult TranscribeConfigured(Stream source, int? streamIndex, string modelDirectory,
        OfflineTranscriptionOptions options, Action<FileSpeechSegment> accept, Action<DecodedAudioProgress>? progress,
        CancellationToken cancellationToken = default)
        => OfflineFileTranscriber.Transcribe(source, streamIndex, modelDirectory, accept, cancellationToken, progress, options);
}

/// <summary>
/// Streaming, read-only offline ASR/VAD transcription. Delivered segments are provisional:
/// callers must discard them if this method fails or if source identity changes.
/// </summary>
public static class OfflineFileTranscriber
{
    private const int SampleRate = 16000;
    // Sherpa's VAD segment offsets are int32. Reset long before overflow.
    private const long MaxEpochSamples = 6L * 60 * 60 * SampleRate;

    public static FileTranscriptionResult Transcribe(Stream source, int? streamIndex, string modelDirectory,
        Action<FileSpeechSegment> accept, CancellationToken cancellationToken = default, Action<DecodedAudioProgress>? progress = null,
        OfflineTranscriptionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ArgumentNullException.ThrowIfNull(accept);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new OfflineTranscriptionOptions();
        if (options.Language is not ("auto" or "zh" or "en"))
            throw new ArgumentException("识别语言只支持自动、中文或英文。", nameof(options));
        OfflineModelKind modelKind = OfflineModelValidation.Verify(modelDirectory, includeVad: true, cancellationToken);
        OfflineModelIdentity identity = OfflineModelValidation.Inspect(modelDirectory, modelKind, cancellationToken);
        if (options.ExpectedModelId is not null && !string.Equals(options.ExpectedModelId, identity.ModelId, StringComparison.Ordinal))
            throw new InvalidDataException("所选模型与原识别配置不一致；请选择原模型或关闭按原配置重转。");

        bool strictLegacy = options.ExpectedModelId is not null;
        int threads = OfflineModelRuntime.ResolveThreads(modelKind, options.Threads, strictLegacy);
        OfflineRecognizerConfig config = OfflineModelRuntime.CreateConfig(modelDirectory, modelKind, options.Language, threads, options.Hotwords);
        bool nativePunctuation = OfflineModelRuntime.HasNativePunctuation(modelKind);
        bool languageHint = OfflineModelRuntime.SupportsLanguageHint(modelKind);
        VadProfile effectiveProfile = strictLegacy ? VadProfile.StudioClean : options.VadProfile;
        bool effectivePreferTenVad = !strictLegacy && options.PreferTenVad;
        VadSelection vadSelection = VadModelFactory.Create(modelDirectory, effectiveProfile, effectivePreferTenVad, cancellationToken: cancellationToken);
        var glossary = new GlossaryPostProcessor(options.Glossary);

        using var recognizer = new OfflineRecognizer(config);
        using var vad = VadModelFactory.CreateDetector(vadSelection, 30);
        using VerifiedOfflinePunctuationSession? punctuation = !nativePunctuation && options.PunctuationRequested
            ? new VerifiedOfflinePunctuationSession(options.PunctuationModelDirectory
                ?? throw new InvalidDataException("当前模型的自动标点需要先安装并选择中英标点模型。"), cancellationToken)
            : null;
        if (OfflineModelValidation.Verify(modelDirectory, includeVad: true, cancellationToken) != modelKind)
            throw new IOException("离线模型在加载期间发生变化。");
        var configuration = new FileRecognitionConfiguration(options.Language,
            languageHint ? options.Language : "model_default",
            nativePunctuation ? true : null, options.PunctuationRequested,
            nativePunctuation ? "model_native" : punctuation is null ? "disabled" : "ct_transformer",
            punctuation is null ? null : OfflinePunctuation.ModelHash, identity.TokensSha256, vadSelection.VadSha256,
            vadSelection.Threshold, vadSelection.MinSilenceDuration, vadSelection.MinSpeechDuration,
            vadSelection.MaxSpeechDuration, vadSelection.WindowSize);
        long epochOrigin = 0, epochFed = 0;
        int generation = 0, count = 0;
        var window = new float[vadSelection.WindowSize];
        var history = new SpeechHistoryRing();
        int pending = 0;
        bool active = false, anchored = false;

        void Drain()
        {
            while (!vad.IsEmpty())
            {
                cancellationToken.ThrowIfCancellationRequested();
                SpeechSegment speech = vad.Front();
                if (speech.Start < 0 || speech.Samples.Length == 0 || speech.Samples.Length > 30 * SampleRate)
                    throw new InvalidDataException("语音活动检测返回了无效时间范围。");
                // The final window may have been padded; never expose synthetic tail samples.
                int realSamples = (int)Math.Min(speech.Samples.Length, Math.Max(0, epochFed - speech.Start));
                if (realSamples == 0) { vad.Pop(); continue; }
                float[] samples = history.ExtractPaddedSegment(
                    speech.Start,
                    speech.Samples.AsSpan(0, realSamples),
                    out long paddedStart,
                    out long paddedEnd);
                if (samples.Length == 0) { vad.Pop(); continue; }
                try
                {
                    using var stream = recognizer.CreateStream();
                    if (modelKind == OfflineModelKind.FireRedAsr2Ctc)
                    {
                        // FireRedASR2 CTC needs ~200 ms leading/trailing silence padding so speech starting at
                        // sample 0 (or tight VAD edges) never drops its opening/closing character!
                        const int pad = 3_200; // 200 ms @ 16 kHz
                        float[] padded = new float[samples.Length + pad * 2];
                        samples.CopyTo(padded, pad);
                        stream.AcceptWaveform(SampleRate, padded);
                        Array.Clear(padded);
                    }
                    else
                    {
                        stream.AcceptWaveform(SampleRate, samples);
                    }
                    recognizer.Decode(stream);
                    cancellationToken.ThrowIfCancellationRequested();
                    string text = SharedOfflineInferenceScheduler.StripControlTokens((stream.Result.Text ?? "").Trim());
                    if (text.Length > 0)
                    {
                        if (text.Length > 100_000) throw new InvalidDataException("单个识别句段超过长度限制。");
                        if (punctuation is not null) text = SharedOfflineInferenceScheduler.StripControlTokens(punctuation.Restore(text, cancellationToken));
                        if (!strictLegacy) text = SharedOfflineInferenceScheduler.StripControlTokens(glossary.Process(text));
                        long start = checked(epochOrigin + paddedStart);
                        long end = checked(epochOrigin + paddedEnd);
                        accept(new FileSpeechSegment(start, end, generation, anchored, text));
                        count = checked(count + 1);
                    }
                }
                finally { Array.Clear(samples); }
                vad.Pop();
            }
        }

        void FinishEpoch()
        {
            if (!active) return;
            cancellationToken.ThrowIfCancellationRequested();
            if (pending > 0)
            {
                Array.Clear(window, pending, window.Length - pending);
                vad.AcceptWaveform(window);
                pending = 0;
                Drain();
            }
            vad.Flush();
            Drain();
            vad.Reset();
            history.Reset();
            active = false;
        }

        try
        {
            DecodedAudioInfo info = FfmpegAudioDecoder.Decode(source, streamIndex, block =>
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int offset = 0;
                    while (offset < block.Samples.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (active && (block.Generation != generation || epochFed >= MaxEpochSamples)) FinishEpoch();
                        long position = checked(block.StartSample + offset);
                        if (!active)
                        {
                            active = true;
                            epochOrigin = position;
                            epochFed = 0;
                            generation = block.Generation;
                            anchored = block.TimelineAnchored;
                        }
                        else if (position != checked(epochOrigin + epochFed))
                            throw new InvalidDataException("音频时间线不连续，不能生成转写结果。");
                        anchored &= block.TimelineAnchored;
                        int length = Math.Min(window.Length - pending, block.Samples.Length - offset);
                        ReadOnlySpan<float> slice = block.Samples.AsSpan(offset, length);
                        history.Push(slice);
                        slice.CopyTo(window.AsSpan(pending));
                        pending += length;
                        offset += length;
                        epochFed = checked(epochFed + length);
                        if (pending == window.Length)
                        {
                            vad.AcceptWaveform(window);
                            pending = 0;
                            Drain();
                        }
                    }
                }
                finally { Array.Clear(block.Samples); }
            }, cancellationToken, progress);
            FinishEpoch();
            cancellationToken.ThrowIfCancellationRequested();
            if (OfflineModelValidation.Verify(modelDirectory, includeVad: true, cancellationToken) != modelKind)
                throw new IOException("离线模型在识别期间发生变化。");
            punctuation?.VerifyUnchanged(cancellationToken);
            return new FileTranscriptionResult(info, count, modelKind, configuration);
        }
        finally
        {
            history.Clear();
            Array.Clear(window);
        }
    }
}
