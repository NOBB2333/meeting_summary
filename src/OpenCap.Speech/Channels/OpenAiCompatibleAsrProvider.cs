using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using OpenCap.Core.Simple;
using SherpaOnnx;

namespace OpenCap.Speech.Channels;

/// <summary>
/// OpenAI-compatible HTTP multipart ASR provider (<c>POST {endpoint}/audio/transcriptions</c>).
/// Supports OpenAI (<c>gpt-4o-transcribe</c>, <c>gpt-4o-transcribe-diarize</c>), Groq (<c>whisper-large-v3-turbo</c>),
/// SiliconFlow, and self-hosted Faster-Whisper / vLLM endpoints.
/// Provides both VAD-chunked live streaming and auto-split batch file transcription (&lt; 24 MB chunks split on silence).
/// </summary>
public sealed class OpenAiCompatibleAsrProvider : IAsrChannelProvider
{
    public const string DefaultEndpoint = "https://api.openai.com/v1";
    public const string DefaultModel = "gpt-4o-transcribe";

    public AsrChannelKind Kind => AsrChannelKind.CloudOpenAiCompatible;
    public string DisplayName => "OpenAI / Groq / Whisper 兼容通道";
    public AsrCapabilities Capabilities =>
        AsrCapabilities.LiveSentenceVad
        | AsrCapabilities.BatchFile
        | AsrCapabilities.NativeDiarization
        | AsrCapabilities.NativePunctuation
        | AsrCapabilities.NativeHotwords
        | AsrCapabilities.WordTimestamps
        | AsrCapabilities.RequiresNetwork;

    public async Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string baseUrl = ResolveBaseUrl(request.Profile.EndpointUrl);
        bool isLocal = AsrAudioEncodingHelpers.IsLoopbackEndpoint(baseUrl);
        if (!isLocal && string.IsNullOrWhiteSpace(request.ApiKey))
            return new AsrChannelHealth(false, "未配置 API Key");

        var sw = Stopwatch.StartNew();
        try
        {
            using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromSeconds(8));
            using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
            if (!string.IsNullOrWhiteSpace(request.ApiKey))
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey.Trim());

            using HttpResponseMessage resp = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            if (resp.IsSuccessStatusCode)
                return new AsrChannelHealth(true, $"连接正常 ({(int)resp.StatusCode})", sw.ElapsedMilliseconds);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return new AsrChannelHealth(false, "鉴权失败 (401)，请检查 API Key", sw.ElapsedMilliseconds);
            return new AsrChannelHealth(false, $"服务返回 HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new AsrChannelHealth(false, "无法连接服务", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateCredentials(request);
        ILiveAsrChannelSession session = new OpenAiLiveVadSession(request, progress);
        return Task.FromResult(session);
    }

    public async Task<IReadOnlyList<AsrTranscriptSegment>> TranscribeFileAsync(
        string mediaPath,
        AsrTranscriptionRequest request,
        IProgress<AsrBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentNullException.ThrowIfNull(request);
        ValidateCredentials(request);

        progress?.Report(new AsrBatchProgress("decode", 5, 0, "正在解码为 16 kHz 单声道并切分静音段…"));
        float[] samples = await AsrAudioEncodingHelpers.DecodeMono16kAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        var glossary = new GlossaryPostProcessor(request.Glossary);
        var allSegments = new List<AsrTranscriptSegment>();
        int nextId = 1;

        try
        {
            if (samples.Length == 0)
                return allSegments;

            List<(int StartSample, int Length)> chunks = AsrAudioEncodingHelpers.SplitOnSilence(samples);
            using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromMinutes(5));

            for (int i = 0; i < chunks.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (int startSample, int length) = chunks[i];
                long chunkOffsetMs = (long)startSample * 1000 / AsrAudioEncodingHelpers.SampleRate16k;
                long chunkDurationMs = (long)length * 1000 / AsrAudioEncodingHelpers.SampleRate16k;

                double pct = 10.0 + (85.0 * i / chunks.Count);
                progress?.Report(new AsrBatchProgress("upload", pct, allSegments.Count,
                    chunks.Count > 1 ? $"正在转写第 {i + 1}/{chunks.Count} 段…" : "正在上传并转写音频…"));

                byte[] wav = AsrAudioEncodingHelpers.EncodePcm16Wav(samples.AsSpan(startSample, length));
                List<AsrTranscriptSegment> chunkSegments = await TranscribeWavChunkAsync(
                    client, wav, chunkOffsetMs, chunkDurationMs, request, glossary, () => $"oai-{nextId++}", cancellationToken)
                    .ConfigureAwait(false);
                allSegments.AddRange(chunkSegments);
            }

            progress?.Report(new AsrBatchProgress("done", 100, allSegments.Count, $"转写完成，共 {allSegments.Count} 句。"));
            return allSegments;
        }
        finally
        {
            Array.Clear(samples);
        }
    }

    internal static async Task<List<AsrTranscriptSegment>> TranscribeWavChunkAsync(
        HttpClient client,
        byte[] wavBytes,
        long offsetMs,
        long fallbackDurationMs,
        AsrTranscriptionRequest request,
        GlossaryPostProcessor glossary,
        Func<string> nextId,
        CancellationToken cancellationToken)
    {
        string baseUrl = ResolveBaseUrl(request.Profile.EndpointUrl);
        string endpoint = baseUrl.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/audio/transcriptions";
        string model = string.IsNullOrWhiteSpace(request.Profile.ModelId) ? DefaultModel : request.Profile.ModelId.Trim();

        string preferredFormat = model.Contains("diarize", StringComparison.OrdinalIgnoreCase) && request.EnableDiarization
            ? "diarized_json"
            : model.StartsWith("gpt-4o", StringComparison.OrdinalIgnoreCase)
                ? "json"
                : "verbose_json";

        (HttpStatusCode status, string body) = await PostMultipartAsync(client, endpoint, wavBytes, model, preferredFormat, request, cancellationToken)
            .ConfigureAwait(false);

        if (status == HttpStatusCode.BadRequest && preferredFormat != "json")
        {
            (status, body) = await PostMultipartAsync(client, endpoint, wavBytes, model, "json", request, cancellationToken)
                .ConfigureAwait(false);
        }

        if ((int)status < 200 || (int)status >= 300)
            throw new HttpRequestException($"OpenAI 兼容 ASR 返回 HTTP {(int)status}：{Truncate(body, 280)}");

        return ParseResponse(body, offsetMs, fallbackDurationMs, request.TrackName, glossary, nextId);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostMultipartAsync(
        HttpClient client,
        string endpoint,
        byte[] wavBytes,
        string model,
        string responseFormat,
        AsrTranscriptionRequest request,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent(responseFormat), "response_format");

        if (responseFormat == "verbose_json")
            form.Add(new StringContent("segment"), "timestamp_granularities[]");

        string lang = ResolveLanguage(request.Language, request.Profile.Language);
        if (!string.IsNullOrEmpty(lang))
            form.Add(new StringContent(lang), "language");

        if (!string.IsNullOrWhiteSpace(request.Hotwords))
            form.Add(new StringContent(request.Hotwords.Trim()), "prompt");

        using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey.Trim());

        using HttpResponseMessage response = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    private static List<AsrTranscriptSegment> ParseResponse(
        string json,
        long offsetMs,
        long fallbackDurationMs,
        string trackName,
        GlossaryPostProcessor glossary,
        Func<string> nextId)
    {
        var results = new List<AsrTranscriptSegment>();
        OpenAiTranscriptionResponse? parsed = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.OpenAiTranscriptionResponse);
        if (parsed is null) return results;

        if (parsed.Segments is { Count: > 0 })
        {
            foreach (OpenAiSegmentDto seg in parsed.Segments)
            {
                string text = glossary.Process((seg.Text ?? "").Trim());
                if (string.IsNullOrWhiteSpace(text)) continue;
                long startMs = Math.Max(0, offsetMs + (long)Math.Round(seg.Start * 1000.0));
                long endMs = Math.Max(startMs + 1, offsetMs + (long)Math.Round(seg.End * 1000.0));
                string speaker = NormalizeSpeaker(seg.Speaker);
                results.Add(new AsrTranscriptSegment(nextId(), startMs, endMs, text, IsFinal: true, Speaker: speaker, Track: trackName));
            }
            if (results.Count > 0) return results;
        }

        string wholeText = glossary.Process((parsed.Text ?? "").Trim());
        if (!string.IsNullOrWhiteSpace(wholeText))
        {
            long durMs = parsed.Duration is > 0 ? (long)Math.Round(parsed.Duration.Value * 1000.0) : Math.Max(500, fallbackDurationMs);
            List<AsrWordTiming>? words = parsed.Words is { Count: > 0 }
                ? parsed.Words
                    .Where(w => !string.IsNullOrWhiteSpace(w.Word))
                    .Select(w => new AsrWordTiming(
                        w.Word!.Trim(),
                        Math.Max(0, offsetMs + (long)Math.Round(w.Start * 1000.0)),
                        Math.Max(0, offsetMs + (long)Math.Round(w.End * 1000.0))))
                    .ToList()
                : null;
            results.Add(new AsrTranscriptSegment(nextId(), offsetMs, offsetMs + durMs, wholeText, IsFinal: true, Track: trackName, Words: words));
        }

        return results;
    }

    private static string NormalizeSpeaker(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("SPEAKER_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(trimmed[8..], out int idx))
            return $"说话人 {idx + 1}";
        if (int.TryParse(trimmed, out int num))
            return $"说话人 {num + 1}";
        return trimmed;
    }

    private static string ResolveBaseUrl(string? endpoint)
    {
        string raw = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        return raw.TrimEnd('/');
    }

    private static string ResolveLanguage(string reqLang, string profileLang)
    {
        string chosen = !string.IsNullOrWhiteSpace(reqLang) && reqLang != "auto" ? reqLang : profileLang;
        return string.IsNullOrWhiteSpace(chosen) || chosen.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? ""
            : chosen.Trim();
    }

    private static void ValidateCredentials(AsrTranscriptionRequest request)
    {
        string baseUrl = ResolveBaseUrl(request.Profile.EndpointUrl);
        if (!AsrAudioEncodingHelpers.IsLoopbackEndpoint(baseUrl) && string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("云端 OpenAI 兼容识别通道需要配置 API Key。");
    }

    private static string Truncate(string value, int maxLen)
        => value.Length <= maxLen ? value : value[..maxLen] + "…";

    private sealed class OpenAiLiveVadSession : ILiveAsrChannelSession
    {
        private sealed record UtteranceJob(float[] Samples, long StartSample16k, long EndSample16k);

        private readonly AsrTranscriptionRequest _request;
        private readonly IProgress<AsrTranscriptSegment>? _progress;
        private readonly GlossaryPostProcessor _glossary;
        private readonly HttpClient _http;
        private readonly Channel<UtteranceJob> _jobs = Channel.CreateBounded<UtteranceJob>(new BoundedChannelOptions(24)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        private readonly CancellationTokenSource _cts = new();
        private readonly List<AsrTranscriptSegment> _segments = [];
        private readonly object _vadGate = new();
        private readonly Task<IReadOnlyList<AsrTranscriptSegment>> _completion;

        private readonly VoiceActivityDetector? _sherpaVad;
        private readonly VadSelection? _vadSelection;
        private readonly SpeechHistoryRing? _history;
        private readonly float[]? _vadWindow;
        private readonly EnergyVadSegmenter? _fallbackVad;
        private int _vadPending;
        private long _epochOrigin16k = -1;
        private long _epochFed16k;
        private int _nextId;
        private int _inputCompleted;
        private int _disposed;

        public OpenAiLiveVadSession(AsrTranscriptionRequest request, IProgress<AsrTranscriptSegment>? progress)
        {
            _request = request;
            _progress = progress;
            _glossary = new GlossaryPostProcessor(request.Glossary);
            _http = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromSeconds(60));

            try
            {
                _vadSelection = VadModelFactory.Create(request.LocalModelDirectory, request.VadProfile, request.PreferTenVad);
                _sherpaVad = VadModelFactory.CreateDetector(_vadSelection, 30f);
                _history = new SpeechHistoryRing();
                _vadWindow = new float[_vadSelection.WindowSize];
            }
            catch
            {
                _sherpaVad?.Dispose();
                _sherpaVad = null;
                _vadSelection = null;
                _history = null;
                _vadWindow = null;
                _fallbackVad = new EnergyVadSegmenter(request.VadProfile);
            }

            _completion = Task.Run(WorkerLoopAsync);
        }

        public AsrChannelKind Kind => AsrChannelKind.CloudOpenAiCompatible;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion;

        public ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty || Volatile.Read(ref _inputCompleted) != 0 || _cts.IsCancellationRequested)
                return ValueTask.CompletedTask;

            List<UtteranceJob> ready = [];
            lock (_vadGate)
            {
                if (_epochOrigin16k < 0) _epochOrigin16k = Math.Max(0, startSample16k);
                if (_sherpaVad is not null && _vadSelection is not null && _history is not null && _vadWindow is not null)
                    FeedSherpaLocked(mono16kSamples.Span, ready);
                else
                    _fallbackVad?.Feed(mono16kSamples.Span, (pcm, s, e) => ready.Add(new UtteranceJob(pcm, _epochOrigin16k + s, _epochOrigin16k + e)));
            }

            return EnqueueJobsAsync(ready, cancellationToken);
        }

        public async ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _inputCompleted, 1) != 0) return;
            List<UtteranceJob> tail = [];
            lock (_vadGate)
            {
                if (_sherpaVad is not null && _vadSelection is not null && _history is not null && _vadWindow is not null)
                {
                    if (_vadPending > 0)
                    {
                        Array.Clear(_vadWindow, _vadPending, _vadWindow.Length - _vadPending);
                        _sherpaVad.AcceptWaveform(_vadWindow);
                        _vadPending = 0;
                        DrainSherpaLocked(tail);
                    }
                    _sherpaVad.Flush();
                    DrainSherpaLocked(tail);
                }
                else
                {
                    _fallbackVad?.Flush((pcm, s, e) => tail.Add(new UtteranceJob(pcm, Math.Max(0, _epochOrigin16k) + s, Math.Max(0, _epochOrigin16k) + e)));
                }
            }

            if (tail.Count > 0)
                await EnqueueJobsAsync(tail, cancellationToken).ConfigureAwait(false);
            _jobs.Writer.TryComplete();
        }

        public void Cancel()
        {
            _cts.Cancel();
            _jobs.Writer.TryComplete();
        }

        private async ValueTask EnqueueJobsAsync(List<UtteranceJob> jobs, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            foreach (UtteranceJob job in jobs)
                await _jobs.Writer.WriteAsync(job, linked.Token).ConfigureAwait(false);
        }

        private void FeedSherpaLocked(ReadOnlySpan<float> samples, List<UtteranceJob> ready)
        {
            int winLen = _vadWindow!.Length;
            int offset = 0;
            while (offset < samples.Length)
            {
                int count = Math.Min(winLen - _vadPending, samples.Length - offset);
                ReadOnlySpan<float> slice = samples.Slice(offset, count);
                _history!.Push(slice);
                slice.CopyTo(_vadWindow.AsSpan(_vadPending));
                _vadPending += count;
                offset += count;
                _epochFed16k = checked(_epochFed16k + count);
                if (_vadPending == winLen)
                {
                    _sherpaVad!.AcceptWaveform(_vadWindow);
                    _vadPending = 0;
                    DrainSherpaLocked(ready);
                }
            }
        }

        private void DrainSherpaLocked(List<UtteranceJob> ready)
        {
            while (!_sherpaVad!.IsEmpty())
            {
                SpeechSegment seg = _sherpaVad.Front();
                int real = (int)Math.Min(seg.Samples.Length, Math.Max(0, _epochFed16k - seg.Start));
                if (real > 0)
                {
                    float[] padded = _history!.ExtractPaddedSegment(seg.Start, seg.Samples.AsSpan(0, real), out long ps, out long pe);
                    if (padded.Length > 0)
                        ready.Add(new UtteranceJob(padded, checked(_epochOrigin16k + ps), checked(_epochOrigin16k + pe)));
                }
                _sherpaVad.Pop();
            }
        }

        private async Task<IReadOnlyList<AsrTranscriptSegment>> WorkerLoopAsync()
        {
            try
            {
                await foreach (UtteranceJob job in _jobs.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        long startMs = job.StartSample16k * 1000 / AsrAudioEncodingHelpers.SampleRate16k;
                        long durMs = Math.Max(100, (job.EndSample16k - job.StartSample16k) * 1000 / AsrAudioEncodingHelpers.SampleRate16k);
                        byte[] wav = AsrAudioEncodingHelpers.EncodePcm16Wav(job.Samples);
                        List<AsrTranscriptSegment> list = await TranscribeWavChunkAsync(
                            _http, wav, startMs, durMs, _request, _glossary,
                            () => $"oai-{Interlocked.Increment(ref _nextId)}", _cts.Token).ConfigureAwait(false);
                        foreach (AsrTranscriptSegment seg in list)
                        {
                            _segments.Add(seg);
                            _progress?.Report(seg);
                        }
                    }
                    finally
                    {
                        Array.Clear(job.Samples);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            return _segments.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cancel();
            try { await _completion.ConfigureAwait(false); } catch { }
            lock (_vadGate)
            {
                _sherpaVad?.Dispose();
                _history?.Clear();
            }
            _http.Dispose();
            _cts.Dispose();
        }
    }
}
