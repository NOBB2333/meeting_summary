using OpenCap.Core.Meetings;
using OpenCap.Media;

namespace OpenCap.Speech;

public sealed record OnlineFileTranscriptionOptions(string Hotwords = "", bool PunctuationRequested = false,
    string? PunctuationModelDirectory = null, string? ExpectedModelId = null, string[]? ExpectedAcceptedHotwords = null);

public interface IOnlineFileTranscriber
{
    FileTranscriptionResult Transcribe(Stream source, int? streamIndex, InstalledOnlineModel model,
        OnlineFileTranscriptionOptions options, Action<FileSpeechSegment> accept,
        Action<DecodedAudioProgress>? progress, CancellationToken cancellationToken = default);
}

public sealed class OnlineFileTranscriberService : IOnlineFileTranscriber
{
    public FileTranscriptionResult Transcribe(Stream source, int? streamIndex, InstalledOnlineModel model,
        OnlineFileTranscriptionOptions options, Action<FileSpeechSegment> accept,
        Action<DecodedAudioProgress>? progress, CancellationToken cancellationToken = default)
        => OnlineFileTranscriber.Transcribe(source, streamIndex, model, options, accept, progress, cancellationToken);
}

/// <summary>Decodes file audio into a real Zipformer stream, preserving discontinuities and estimated segment bounds.</summary>
public static class OnlineFileTranscriber
{
    public static FileTranscriptionResult Transcribe(Stream source, int? streamIndex, InstalledOnlineModel model,
        OnlineFileTranscriptionOptions options, Action<FileSpeechSegment> accept,
        Action<DecodedAudioProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(accept);
        cancellationToken.ThrowIfCancellationRequested();
        OnlineModelIdentity identity = InstalledOnlineModelCatalog.Verify(model, cancellationToken);
        if (options.ExpectedModelId is not null && options.ExpectedModelId != identity.ModelId)
            throw new InvalidDataException("所选实时模型与原识别配置不一致。 ");
        HotwordSelection hotwords = HotwordVocabulary.Read(identity, options.Hotwords, cancellationToken);
        if (options.ExpectedAcceptedHotwords is { } expected && !expected.SequenceEqual(hotwords.Accepted, StringComparer.Ordinal))
            throw new InvalidDataException("当前模型接受的热词与原识别记录不一致。 ");
        using var native = new ManagedOnlineRecognizer(identity, hotwords, rule3MinUtteranceLength: float.MaxValue, numThreads: 1);
        using VerifiedOfflinePunctuationSession? punctuation = options.PunctuationRequested
            ? new VerifiedOfflinePunctuationSession(options.PunctuationModelDirectory
                ?? throw new InvalidDataException("Zipformer 自动标点需要先安装并选择中英标点模型。"), cancellationToken)
            : null;
        if (InstalledOnlineModelCatalog.Verify(model, cancellationToken) != identity)
            throw new IOException("实时模型在加载期间发生变化。 ");
        var configuration = new OnlineFileRecognitionConfiguration(identity.ModelId, identity.EncoderSha256,
            identity.DecoderSha256, identity.JoinerSha256, identity.TokensSha256, hotwords.Requested,
            hotwords.Accepted.ToArray(), hotwords.Skipped, options.PunctuationRequested,
            punctuation is null ? "disabled" : "ct_transformer", punctuation is null ? null : OfflinePunctuation.ModelHash);
        int count = 0;
        var segmenter = new OnlineFileSegmenter(new OnlineFileNativeAdapter(native), segment =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = punctuation is null ? segment.Text : punctuation.Restore(segment.Text, cancellationToken).Trim();
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("标点模型返回了空句段。 ");
            accept(segment with { Text = text });
            count = checked(count + 1);
        }, cancellationToken);
        DecodedAudioInfo info = FfmpegAudioDecoder.Decode(source, streamIndex, block =>
        {
            try { segmenter.Push(block); }
            finally { Array.Clear(block.Samples); }
        }, cancellationToken, progress);
        segmenter.Finish();
        cancellationToken.ThrowIfCancellationRequested();
        if (InstalledOnlineModelCatalog.Verify(model, cancellationToken) != identity)
            throw new IOException("实时模型在识别期间发生变化。 ");
        punctuation?.VerifyUnchanged(cancellationToken);
        return new FileTranscriptionResult(info, count, null, OnlineConfiguration: configuration);
    }
}

internal interface IOnlineFileRecognizer
{
    bool IsEndpoint { get; }
    string Text { get; }
    void Accept(ReadOnlySpan<float> samples);
    void DecodeReady();
    void FinishInput();
    void Reset();
    void NewStream();
}

internal sealed class OnlineFileNativeAdapter(ManagedOnlineRecognizer recognizer) : IOnlineFileRecognizer
{
    public bool IsEndpoint => recognizer.IsEndpoint;
    public string Text => recognizer.Text;
    public void Accept(ReadOnlySpan<float> samples) => recognizer.Accept(samples);
    public void DecodeReady() => recognizer.DecodeReady();
    public void FinishInput() => recognizer.FinishInput();
    public void Reset() => recognizer.Reset();
    public void NewStream() => recognizer.NewStream();
}

/// <summary>Feeds fixed-size blocks and flushes each timestamp generation independently.</summary>
internal sealed class OnlineFileSegmenter(IOnlineFileRecognizer recognizer, Action<FileSpeechSegment> accept, CancellationToken token)
{
    private const int ChunkSamples = 3200; // 200 ms at the decoder's 16 kHz output rate.
    private bool _active, _anchored, _finished;
    private int _generation;
    private long _expected, _segmentStart;

    public void Push(DecodedAudioBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (_finished) throw new InvalidOperationException("文件识别已经结束。 ");
        token.ThrowIfCancellationRequested();
        if (block.Samples.Length == 0) return;
        if (_active && block.Generation != _generation) FinishEpoch(restart: true);
        if (!_active)
        {
            _active = true;
            _generation = block.Generation;
            _expected = _segmentStart = block.StartSample;
            _anchored = block.TimelineAnchored;
        }
        if (block.StartSample != _expected) throw new InvalidDataException("音频时间线不连续，不能生成转写结果。 ");
        _anchored &= block.TimelineAnchored;
        for (int offset = 0; offset < block.Samples.Length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(ChunkSamples, block.Samples.Length - offset);
            recognizer.Accept(block.Samples.AsSpan(offset, count));
            _expected = checked(_expected + count);
            offset += count;
            recognizer.DecodeReady();
            if (!recognizer.IsEndpoint) continue;
            Emit();
            recognizer.Reset();
            _segmentStart = _expected;
            _anchored = block.TimelineAnchored;
        }
    }

    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        FinishEpoch(restart: false);
    }

    private void FinishEpoch(bool restart)
    {
        if (!_active) return;
        token.ThrowIfCancellationRequested();
        recognizer.FinishInput();
        recognizer.DecodeReady();
        Emit();
        if (restart) recognizer.NewStream();
        _active = false;
    }

    private void Emit()
    {
        string text = recognizer.Text.Trim();
        if (text.Length == 0 || _expected <= _segmentStart) return;
        if (text.Length > 100_000) throw new InvalidDataException("单个识别句段超过长度限制。 ");
        accept(new FileSpeechSegment(_segmentStart, _expected, _generation, _anchored, text));
    }
}
