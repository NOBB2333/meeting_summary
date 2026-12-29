using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCap.Media;

namespace OpenCap.Speech.Channels;

#region NativeAOT-Safe JSON DTOs

internal sealed class OpenAiTranscriptionResponse
{
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("language")] public string? Language { get; set; }
    [JsonPropertyName("duration")] public double? Duration { get; set; }
    [JsonPropertyName("segments")] public List<OpenAiSegmentDto>? Segments { get; set; }
    [JsonPropertyName("words")] public List<OpenAiWordDto>? Words { get; set; }
}

internal sealed class OpenAiSegmentDto
{
    [JsonPropertyName("id")] public JsonElement? Id { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("speaker")] public string? Speaker { get; set; }
}

internal sealed class OpenAiWordDto
{
    [JsonPropertyName("word")] public string? Word { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
}

internal sealed class DashScopeCommandMessage
{
    [JsonPropertyName("header")] public DashScopeCommandHeader Header { get; set; } = new();
    [JsonPropertyName("payload")] public DashScopeCommandPayload Payload { get; set; } = new();
}

internal sealed class DashScopeCommandHeader
{
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
    [JsonPropertyName("streaming")] public string Streaming { get; set; } = "duplex";
}

internal sealed class DashScopeCommandPayload
{
    [JsonPropertyName("task_group")] public string? TaskGroup { get; set; }
    [JsonPropertyName("task")] public string? Task { get; set; }
    [JsonPropertyName("function")] public string? Function { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("parameters")] public DashScopeParameters? Parameters { get; set; }
    [JsonPropertyName("input")] public DashScopeEmptyObject Input { get; set; } = new();
}

internal sealed class DashScopeParameters
{
    [JsonPropertyName("format")] public string Format { get; set; } = "pcm";
    [JsonPropertyName("sample_rate")] public int SampleRate { get; set; } = 16_000;
    [JsonPropertyName("punctuation_prediction_enabled")] public bool PunctuationPredictionEnabled { get; set; } = true;
    [JsonPropertyName("inverse_text_normalization_enabled")] public bool InverseTextNormalizationEnabled { get; set; } = true;
    [JsonPropertyName("semantic_punctuation_enabled")] public bool SemanticPunctuationEnabled { get; set; }
    [JsonPropertyName("diarization_enabled")] public bool DiarizationEnabled { get; set; }
    [JsonPropertyName("language_hints")] public string[]? LanguageHints { get; set; }
}

internal sealed class DashScopeEmptyObject;

internal sealed class DashScopeEventMessage
{
    [JsonPropertyName("header")] public DashScopeEventHeader? Header { get; set; }
    [JsonPropertyName("payload")] public DashScopeEventPayload? Payload { get; set; }
}

internal sealed class DashScopeEventHeader
{
    [JsonPropertyName("event")] public string? Event { get; set; }
    [JsonPropertyName("task_id")] public string? TaskId { get; set; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
    [JsonPropertyName("error_message")] public string? ErrorMessage { get; set; }
}

internal sealed class DashScopeEventPayload
{
    [JsonPropertyName("output")] public DashScopeEventOutput? Output { get; set; }
}

internal sealed class DashScopeEventOutput
{
    [JsonPropertyName("sentence")] public DashScopeSentenceDto? Sentence { get; set; }
}

internal sealed class DashScopeSentenceDto
{
    [JsonPropertyName("sentence_id")] public long? SentenceId { get; set; }
    [JsonPropertyName("begin_time")] public long BeginTime { get; set; }
    [JsonPropertyName("end_time")] public long? EndTime { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("sentence_end")] public bool SentenceEnd { get; set; }
    [JsonPropertyName("speaker_id")] public int? SpeakerId { get; set; }
    [JsonPropertyName("words")] public List<DashScopeWordDto>? Words { get; set; }
}

internal sealed class DashScopeWordDto
{
    [JsonPropertyName("begin_time")] public long BeginTime { get; set; }
    [JsonPropertyName("end_time")] public long EndTime { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("punctuation")] public string? Punctuation { get; set; }
}

internal sealed class DashScopeUploadPolicyResponse
{
    [JsonPropertyName("data")] public DashScopeUploadPolicyData? Data { get; set; }
}

internal sealed class DashScopeUploadPolicyData
{
    [JsonPropertyName("upload_host")] public string? UploadHost { get; set; }
    [JsonPropertyName("upload_dir")] public string? UploadDir { get; set; }
    [JsonPropertyName("oss_access_key_id")] public string? OssAccessKeyId { get; set; }
    [JsonPropertyName("policy")] public string? Policy { get; set; }
    [JsonPropertyName("signature")] public string? Signature { get; set; }
    [JsonPropertyName("x_oss_object_acl")] public string? ObjectAcl { get; set; }
    [JsonPropertyName("x_oss_forbid_overwrite")] public string? ForbidOverwrite { get; set; }
}

internal sealed class DashScopeAsyncSubmitRequest
{
    [JsonPropertyName("model")] public string Model { get; set; } = "paraformer-v2";
    [JsonPropertyName("input")] public DashScopeAsyncInput Input { get; set; } = new();
    [JsonPropertyName("parameters")] public DashScopeAsyncParameters Parameters { get; set; } = new();
}

internal sealed class DashScopeAsyncInput
{
    [JsonPropertyName("file_urls")] public List<string> FileUrls { get; set; } = [];
}

internal sealed class DashScopeAsyncParameters
{
    [JsonPropertyName("diarization_enabled")] public bool DiarizationEnabled { get; set; } = true;
    [JsonPropertyName("language_hints")] public string[]? LanguageHints { get; set; }
}

internal sealed class DashScopeTaskResponse
{
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("output")] public DashScopeTaskOutput? Output { get; set; }
}

internal sealed class DashScopeTaskOutput
{
    [JsonPropertyName("task_id")] public string? TaskId { get; set; }
    [JsonPropertyName("task_status")] public string? TaskStatus { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("results")] public List<DashScopeTaskResultItem>? Results { get; set; }
}

internal sealed class DashScopeTaskResultItem
{
    [JsonPropertyName("file_url")] public string? FileUrl { get; set; }
    [JsonPropertyName("transcription_url")] public string? TranscriptionUrl { get; set; }
    [JsonPropertyName("subtask_status")] public string? SubtaskStatus { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}

internal sealed class DashScopeTranscriptionFile
{
    [JsonPropertyName("transcripts")] public List<DashScopeTranscriptChannel>? Transcripts { get; set; }
}

internal sealed class DashScopeTranscriptChannel
{
    [JsonPropertyName("channel_id")] public int ChannelId { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("sentences")] public List<DashScopeSentenceDto>? Sentences { get; set; }
}

internal sealed class VolcengineStartRequest
{
    [JsonPropertyName("user")] public VolcengineUserDto User { get; set; } = new();
    [JsonPropertyName("audio")] public VolcengineAudioDto Audio { get; set; } = new();
    [JsonPropertyName("request")] public VolcengineRequestDto Request { get; set; } = new();
}

internal sealed class VolcengineUserDto
{
    [JsonPropertyName("uid")] public string Uid { get; set; } = "opencap";
}

internal sealed class VolcengineAudioDto
{
    [JsonPropertyName("format")] public string Format { get; set; } = "pcm";
    [JsonPropertyName("rate")] public int Rate { get; set; } = 16_000;
    [JsonPropertyName("bits")] public int Bits { get; set; } = 16;
    [JsonPropertyName("channel")] public int Channel { get; set; } = 1;
    [JsonPropertyName("language")] public string? Language { get; set; }
}

internal sealed class VolcengineRequestDto
{
    [JsonPropertyName("model_name")] public string ModelName { get; set; } = "bigmodel";
    [JsonPropertyName("enable_itn")] public bool EnableItn { get; set; } = true;
    [JsonPropertyName("enable_punc")] public bool EnablePunc { get; set; } = true;
    [JsonPropertyName("enable_ddc")] public bool EnableDdc { get; set; } = true;
    [JsonPropertyName("show_utterances")] public bool ShowUtterances { get; set; } = true;
    [JsonPropertyName("enable_speaker_info")] public bool EnableSpeakerInfo { get; set; } = true;
    [JsonPropertyName("corpus")] public VolcengineCorpusDto? Corpus { get; set; }
}

internal sealed class VolcengineCorpusDto
{
    [JsonPropertyName("context")] public string Context { get; set; } = "";
}

internal sealed class VolcengineHotwordContextDto
{
    [JsonPropertyName("hotwords")] public List<VolcengineHotwordItemDto> Hotwords { get; set; } = [];
}

internal sealed class VolcengineHotwordItemDto
{
    [JsonPropertyName("word")] public string Word { get; set; } = "";
}

internal sealed class VolcengineServerResponse
{
    [JsonPropertyName("result")] public VolcengineResultDto? Result { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("code")] public int? Code { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("utterances")] public List<VolcengineUtteranceDto>? Utterances { get; set; }
}

internal sealed class VolcengineResultDto
{
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("utterances")] public List<VolcengineUtteranceDto>? Utterances { get; set; }
}

internal sealed class VolcengineUtteranceDto
{
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("start_time")] public long StartTime { get; set; }
    [JsonPropertyName("end_time")] public long EndTime { get; set; }
    [JsonPropertyName("definite")] public bool Definite { get; set; }
    [JsonPropertyName("speaker_id")] public string? SpeakerId { get; set; }
    [JsonPropertyName("additions")] public VolcengineAdditionsDto? Additions { get; set; }
    [JsonPropertyName("words")] public List<VolcengineWordDto>? Words { get; set; }
}

internal sealed class VolcengineAdditionsDto
{
    [JsonPropertyName("speaker")] public string? Speaker { get; set; }
}

internal sealed class VolcengineWordDto
{
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("start_time")] public long StartTime { get; set; }
    [JsonPropertyName("end_time")] public long EndTime { get; set; }
}

internal sealed class DeepgramLiveResponse
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("duration")] public double Duration { get; set; }
    [JsonPropertyName("is_final")] public bool IsFinal { get; set; }
    [JsonPropertyName("speech_final")] public bool SpeechFinal { get; set; }
    [JsonPropertyName("channel")] public DeepgramChannelDto? Channel { get; set; }
}

internal sealed class DeepgramBatchResponse
{
    [JsonPropertyName("results")] public DeepgramBatchResultsDto? Results { get; set; }
}

internal sealed class DeepgramBatchResultsDto
{
    [JsonPropertyName("channels")] public List<DeepgramChannelDto>? Channels { get; set; }
    [JsonPropertyName("utterances")] public List<DeepgramUtteranceDto>? Utterances { get; set; }
}

internal sealed class DeepgramChannelDto
{
    [JsonPropertyName("alternatives")] public List<DeepgramAlternativeDto>? Alternatives { get; set; }
}

internal sealed class DeepgramAlternativeDto
{
    [JsonPropertyName("transcript")] public string? Transcript { get; set; }
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
    [JsonPropertyName("words")] public List<DeepgramWordDto>? Words { get; set; }
}

internal sealed class DeepgramUtteranceDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
    [JsonPropertyName("transcript")] public string? Transcript { get; set; }
    [JsonPropertyName("speaker")] public int? Speaker { get; set; }
    [JsonPropertyName("words")] public List<DeepgramWordDto>? Words { get; set; }
}

internal sealed class DeepgramWordDto
{
    [JsonPropertyName("word")] public string? Word { get; set; }
    [JsonPropertyName("punctuated_word")] public string? PunctuatedWord { get; set; }
    [JsonPropertyName("start")] public double Start { get; set; }
    [JsonPropertyName("end")] public double End { get; set; }
    [JsonPropertyName("confidence")] public float Confidence { get; set; }
    [JsonPropertyName("speaker")] public int? Speaker { get; set; }
}

internal sealed class DeepgramCloseStreamMessage
{
    [JsonPropertyName("type")] public string Type { get; set; } = "CloseStream";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(OpenAiTranscriptionResponse))]
[JsonSerializable(typeof(DashScopeCommandMessage))]
[JsonSerializable(typeof(DashScopeEventMessage))]
[JsonSerializable(typeof(DashScopeUploadPolicyResponse))]
[JsonSerializable(typeof(DashScopeAsyncSubmitRequest))]
[JsonSerializable(typeof(DashScopeTaskResponse))]
[JsonSerializable(typeof(DashScopeTranscriptionFile))]
[JsonSerializable(typeof(VolcengineStartRequest))]
[JsonSerializable(typeof(VolcengineHotwordContextDto))]
[JsonSerializable(typeof(VolcengineServerResponse))]
[JsonSerializable(typeof(DeepgramLiveResponse))]
[JsonSerializable(typeof(DeepgramBatchResponse))]
[JsonSerializable(typeof(DeepgramCloseStreamMessage))]
internal partial class AsrChannelJsonContext : JsonSerializerContext;

#endregion

internal static class AsrAudioEncodingHelpers
{
    public const int SampleRate16k = 16_000;
    public const int MaxUploadChunkBytes = 23 * 1024 * 1024; // Safety margin below 24/25 MB cloud API limits

    public static byte[] FloatToPcm16Le(ReadOnlySpan<float> samples)
    {
        byte[] bytes = new byte[samples.Length * 2];
        FloatToPcm16Le(samples, bytes);
        return bytes;
    }

    public static void FloatToPcm16Le(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = float.IsFinite(samples[i]) ? Math.Clamp(samples[i], -1f, 1f) : 0f;
            short pcm = (short)MathF.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(i * 2, 2), pcm);
        }
    }

    public static byte[] EncodePcm16Wav(ReadOnlySpan<float> samples, int sampleRate = SampleRate16k)
    {
        int dataBytes = checked(samples.Length * 2);
        byte[] wav = new byte[44 + dataBytes];
        Span<byte> header = wav.AsSpan(0, 44);
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..24], 1); // Mono
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], sampleRate * 2); // ByteRate
        BinaryPrimitives.WriteInt16LittleEndian(header[32..34], 2); // BlockAlign
        BinaryPrimitives.WriteInt16LittleEndian(header[34..36], 16); // BitsPerSample
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..44], dataBytes);
        FloatToPcm16Le(samples, wav.AsSpan(44, dataBytes));
        return wav;
    }

    public static async Task<float[]> DecodeMono16kAsync(string mediaPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(mediaPath))
            throw new FileNotFoundException("找不到媒体文件。", mediaPath);
        string ffmpeg = FfmpegCli.FindFfmpeg()
            ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频文件。");

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string arg in new[] { "-v", "error", "-i", mediaPath, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "pipe:1" })
            proc.StartInfo.ArgumentList.Add(arg);

        proc.Start();
        using var ms = new MemoryStream();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string err = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg 解码音频失败：{err}");

        byte[] raw = ms.ToArray();
        int count = raw.Length / 4;
        float[] samples = new float[count];
        Buffer.BlockCopy(raw, 0, samples, 0, count * 4);
        return samples;
    }

    /// <summary>
    /// Splits a 16 kHz mono float array into WAV-sized chunks under <paramref name="maxWavBytes"/>
    /// by choosing the lowest-energy 100 ms silence point within the trailing 60 s search window.
    /// </summary>
    public static List<(int StartSample, int Length)> SplitOnSilence(
        float[] samples,
        int maxWavBytes = MaxUploadChunkBytes,
        int sampleRate = SampleRate16k)
    {
        var chunks = new List<(int StartSample, int Length)>();
        if (samples.Length == 0) return chunks;

        int maxSamplesPerChunk = Math.Max(sampleRate * 10, (maxWavBytes - 44) / 2);
        int windowSamples = sampleRate / 10; // 100 ms RMS window
        int searchBackSamples = Math.Min(sampleRate * 60, maxSamplesPerChunk / 3);

        int cursor = 0;
        while (cursor < samples.Length)
        {
            int remaining = samples.Length - cursor;
            if (remaining <= maxSamplesPerChunk)
            {
                chunks.Add((cursor, remaining));
                break;
            }

            int hardEnd = cursor + maxSamplesPerChunk;
            int searchStart = Math.Max(cursor + sampleRate * 5, hardEnd - searchBackSamples);
            int bestSplit = hardEnd;
            double lowestEnergy = double.MaxValue;

            for (int pos = searchStart; pos + windowSamples <= hardEnd; pos += windowSamples)
            {
                double energy = 0;
                for (int i = 0; i < windowSamples; i++)
                {
                    float s = samples[pos + i];
                    energy += (double)s * s;
                }
                if (energy < lowestEnergy)
                {
                    lowestEnergy = energy;
                    bestSplit = pos + windowSamples / 2;
                }
            }

            int len = Math.Max(sampleRate, bestSplit - cursor);
            chunks.Add((cursor, len));
            cursor += len;
        }

        return chunks;
    }

    public static string[] ParseHotwords(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split([',', '，', ';', '；', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.Ordinal)
                .Take(100)
                .ToArray();

    public static bool IsLoopbackEndpoint(string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl)) return false;
        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        return uri.IsLoopback
            || string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase);
    }

    public static HttpClient CreateHttpClient(TimeSpan timeout)
        => new() { Timeout = timeout };
}

/// <summary>
/// Lightweight 16 kHz energy-based VAD chunker used as a zero-dependency fallback for cloud live chunking
/// when no local ONNX VAD model is installed.
/// </summary>
internal sealed class EnergyVadSegmenter
{
    private const int SampleRate = 16_000;
    private const int FrameSamples = 320; // 20 ms
    private readonly SpeechHistoryRing _history = new();
    private readonly float _rmsThreshold;
    private readonly int _minSpeechFrames;
    private readonly int _minSilenceFrames;
    private readonly int _maxSpeechSamples;
    private readonly List<float> _currentUtterance = [];
    private readonly float[] _frame = new float[FrameSamples];
    private int _framePending;
    private bool _inSpeech;
    private int _speechFrames;
    private int _silenceFrames;
    private long _totalFed;
    private long _utteranceStart;

    public EnergyVadSegmenter(OpenCap.Core.Simple.VadProfile profile)
    {
        _rmsThreshold = profile == OpenCap.Core.Simple.VadProfile.MeetingRobust ? 0.012f : 0.020f;
        _minSpeechFrames = profile == OpenCap.Core.Simple.VadProfile.MeetingRobust ? 10 : 12; // 200-240 ms
        _minSilenceFrames = profile == OpenCap.Core.Simple.VadProfile.MeetingRobust ? 24 : 28; // 480-560 ms
        _maxSpeechSamples = (profile == OpenCap.Core.Simple.VadProfile.MeetingRobust ? 18 : 15) * SampleRate;
    }

    public void Feed(ReadOnlySpan<float> samples, Action<float[], long, long> onUtterance)
    {
        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(FrameSamples - _framePending, samples.Length - offset);
            ReadOnlySpan<float> slice = samples.Slice(offset, count);
            _history.Push(slice);
            slice.CopyTo(_frame.AsSpan(_framePending));
            _framePending += count;
            offset += count;
            _totalFed = checked(_totalFed + count);

            if (_framePending == FrameSamples)
            {
                ProcessFrame(_totalFed - FrameSamples, onUtterance);
                _framePending = 0;
            }
        }
    }

    public void Flush(Action<float[], long, long> onUtterance)
    {
        if (_framePending > 0 && _inSpeech)
        {
            for (int i = 0; i < _framePending; i++) _currentUtterance.Add(_frame[i]);
            _framePending = 0;
        }
        EmitIfValid(onUtterance);
        _history.Reset();
    }

    private void ProcessFrame(long frameStartSample, Action<float[], long, long> onUtterance)
    {
        double sumSq = 0;
        for (int i = 0; i < FrameSamples; i++) sumSq += (double)_frame[i] * _frame[i];
        float rms = MathF.Sqrt((float)(sumSq / FrameSamples));
        bool voiced = rms >= _rmsThreshold;

        if (voiced)
        {
            if (!_inSpeech)
            {
                _inSpeech = true;
                _utteranceStart = frameStartSample;
                _speechFrames = 0;
                _silenceFrames = 0;
                _currentUtterance.Clear();
            }
            _speechFrames++;
            _silenceFrames = 0;
            _currentUtterance.AddRange(_frame);
            if (_currentUtterance.Count >= _maxSpeechSamples)
                EmitIfValid(onUtterance);
        }
        else if (_inSpeech)
        {
            _silenceFrames++;
            _currentUtterance.AddRange(_frame);
            if (_silenceFrames >= _minSilenceFrames || _currentUtterance.Count >= _maxSpeechSamples)
                EmitIfValid(onUtterance);
        }
    }

    private void EmitIfValid(Action<float[], long, long> onUtterance)
    {
        if (!_inSpeech) return;
        int frames = _speechFrames;
        long start = _utteranceStart;
        float[] raw = _currentUtterance.ToArray();
        _inSpeech = false;
        _speechFrames = 0;
        _silenceFrames = 0;
        _currentUtterance.Clear();

        if (frames < _minSpeechFrames || raw.Length == 0)
        {
            Array.Clear(raw);
            return;
        }

        float[] padded = _history.ExtractPaddedSegment(start, raw, out long actualStart, out long actualEnd);
        Array.Clear(raw);
        if (padded.Length > 0)
            onUtterance(padded, actualStart, actualEnd);
    }
}
