using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenCap.Core.Simple;

namespace OpenCap.Speech.Channels;

/// <summary>
/// Deepgram Nova-3 ASR provider supporting live WebSocket streaming
/// (<c>wss://api.deepgram.com/v1/listen?model=nova-3&amp;smart_format=true&amp;diarize=true</c>)
/// and batch REST (<c>POST /v1/listen</c>) with native speaker diarization and word timestamps.
/// </summary>
public sealed class DeepgramAsrProvider : IAsrChannelProvider
{
    public const string DefaultRestEndpoint = "https://api.deepgram.com/v1";
    public const string DefaultModel = "nova-3";

    public AsrChannelKind Kind => AsrChannelKind.CloudDeepgram;
    public string DisplayName => "Deepgram Nova-3 (实时流式 + 原生分人)";
    public AsrCapabilities Capabilities =>
        AsrCapabilities.LiveStreaming
        | AsrCapabilities.BatchFile
        | AsrCapabilities.NativeDiarization
        | AsrCapabilities.NativePunctuation
        | AsrCapabilities.NativeHotwords
        | AsrCapabilities.WordTimestamps
        | AsrCapabilities.RequiresNetwork;

    public async Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return new AsrChannelHealth(false, "未配置 Deepgram API Key");

        string baseUrl = ResolveHttpBaseUrl(request.Profile.EndpointUrl);
        var sw = Stopwatch.StartNew();
        try
        {
            using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromSeconds(8));
            using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/projects");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Token", request.ApiKey.Trim());
            using HttpResponseMessage resp = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            if (resp.IsSuccessStatusCode)
                return new AsrChannelHealth(true, $"Deepgram 连接正常 ({(int)resp.StatusCode})", sw.ElapsedMilliseconds);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return new AsrChannelHealth(false, "Deepgram 鉴权失败 (401)", sw.ElapsedMilliseconds);
            return new AsrChannelHealth(false, $"Deepgram 返回 HTTP {(int)resp.StatusCode}", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new AsrChannelHealth(false, "Deepgram 连接失败", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("Deepgram 识别通道需要配置 API Key。");

        var session = new DeepgramLiveSession(request, progress);
        await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
        return session;
    }

    public async Task<IReadOnlyList<AsrTranscriptSegment>> TranscribeFileAsync(
        string mediaPath,
        AsrTranscriptionRequest request,
        IProgress<AsrBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("Deepgram 识别通道需要配置 API Key。");

        progress?.Report(new AsrBatchProgress("decode", 10, 0, "正在准备音频并上传至 Deepgram…"));
        float[] samples = await AsrAudioEncodingHelpers.DecodeMono16kAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        byte[] wav;
        try
        {
            if (samples.Length == 0) return [];
            wav = AsrAudioEncodingHelpers.EncodePcm16Wav(samples);
        }
        finally
        {
            Array.Clear(samples);
        }

        string url = BuildBatchListenUrl(request);
        progress?.Report(new AsrBatchProgress("upload", 35, 0, "正在调用 Deepgram /v1/listen 转写与说话人分离…"));

        using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromMinutes(10));
        using var content = new ByteArrayContent(wav);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        msg.Headers.Authorization = new AuthenticationHeaderValue("Token", request.ApiKey.Trim());

        using HttpResponseMessage resp = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Deepgram 返回 HTTP {(int)resp.StatusCode}：{body}");

        var glossary = new GlossaryPostProcessor(request.Glossary);
        List<AsrTranscriptSegment> segments = ParseBatchResponse(body, request.TrackName, glossary);
        progress?.Report(new AsrBatchProgress("done", 100, segments.Count, $"Deepgram 转写完成，共 {segments.Count} 句。"));
        return segments;
    }

    internal static string BuildLiveWebSocketUrl(AsrTranscriptionRequest request)
    {
        string httpBase = ResolveHttpBaseUrl(request.Profile.EndpointUrl);
        string wsBase = httpBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + httpBase[8..]
            : httpBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + httpBase[7..]
                : httpBase;

        string listenBase = wsBase.EndsWith("/listen", StringComparison.OrdinalIgnoreCase)
            ? wsBase
            : $"{wsBase}/listen";

        string model = string.IsNullOrWhiteSpace(request.Profile.ModelId) ? DefaultModel : request.Profile.ModelId.Trim();
        bool diarize = request.EnableDiarization && request.Profile.EnableDiarization;

        var qs = new StringBuilder();
        qs.Append("model=").Append(Uri.EscapeDataString(model));
        qs.Append("&encoding=linear16&sample_rate=16000&channels=1");
        qs.Append("&smart_format=true&punctuate=true&interim_results=true&utterance_end_ms=1000");
        if (diarize) qs.Append("&diarize=true");

        AppendLanguageAndHotwords(qs, model, request, isLive: true);
        return $"{listenBase}?{qs}";
    }

    internal static string BuildBatchListenUrl(AsrTranscriptionRequest request)
    {
        string httpBase = ResolveHttpBaseUrl(request.Profile.EndpointUrl);
        string listenBase = httpBase.EndsWith("/listen", StringComparison.OrdinalIgnoreCase)
            ? httpBase
            : $"{httpBase}/listen";

        string model = string.IsNullOrWhiteSpace(request.Profile.ModelId) ? DefaultModel : request.Profile.ModelId.Trim();
        bool diarize = request.EnableDiarization && request.Profile.EnableDiarization;

        var qs = new StringBuilder();
        qs.Append("model=").Append(Uri.EscapeDataString(model));
        qs.Append("&smart_format=true&punctuate=true&utterances=true");
        if (diarize) qs.Append("&diarize=true");

        AppendLanguageAndHotwords(qs, model, request, isLive: false);
        return $"{listenBase}?{qs}";
    }

    private static void AppendLanguageAndHotwords(StringBuilder qs, string model, AsrTranscriptionRequest request, bool isLive)
    {
        string chosen = !string.IsNullOrWhiteSpace(request.Language) && request.Language != "auto"
            ? request.Language
            : request.Profile.Language;
        if (!string.IsNullOrWhiteSpace(chosen) && !chosen.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            qs.Append("&language=").Append(Uri.EscapeDataString(chosen.Trim()));
        }
        else if (!isLive)
        {
            qs.Append("&detect_language=true");
        }
        else
        {
            qs.Append("&language=multi");
        }

        string paramName = model.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase) ? "keyterm" : "keywords";
        foreach (string word in AsrAudioEncodingHelpers.ParseHotwords(request.Hotwords).Take(40))
            qs.Append('&').Append(paramName).Append('=').Append(Uri.EscapeDataString(word));
    }

    private static string ResolveHttpBaseUrl(string? endpointUrl)
    {
        string raw = string.IsNullOrWhiteSpace(endpointUrl) ? DefaultRestEndpoint : endpointUrl.Trim().TrimEnd('/');
        if (raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)) return "https://" + raw[6..];
        if (raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) return "http://" + raw[5..];
        return raw;
    }

    private static List<AsrTranscriptSegment> ParseBatchResponse(string json, string trackName, GlossaryPostProcessor glossary)
    {
        var list = new List<AsrTranscriptSegment>();
        DeepgramBatchResponse? parsed = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.DeepgramBatchResponse);
        if (parsed?.Results is null) return list;

        int seq = 1;
        if (parsed.Results.Utterances is { Count: > 0 })
        {
            foreach (DeepgramUtteranceDto u in parsed.Results.Utterances)
            {
                string text = glossary.Process((u.Transcript ?? "").Trim());
                if (string.IsNullOrWhiteSpace(text)) continue;

                long startMs = Math.Max(0, (long)Math.Round(u.Start * 1000.0));
                long endMs = Math.Max(startMs + 1, (long)Math.Round(u.End * 1000.0));
                string speaker = u.Speaker.HasValue ? $"说话人 {u.Speaker.Value + 1}" : "";
                List<AsrWordTiming>? words = ConvertWords(u.Words, offsetMs: 0);
                list.Add(new AsrTranscriptSegment(
                    string.IsNullOrWhiteSpace(u.Id) ? $"dg-{seq++}" : $"dg-{u.Id}",
                    startMs, endMs, text, IsFinal: true, Speaker: speaker, Track: trackName, Words: words, Confidence: u.Confidence));
            }
            if (list.Count > 0) return list;
        }

        DeepgramAlternativeDto? alt = parsed.Results.Channels?.FirstOrDefault()?.Alternatives?.FirstOrDefault();
        if (alt is null) return list;

        string transcript = glossary.Process((alt.Transcript ?? "").Trim());
        if (!string.IsNullOrWhiteSpace(transcript))
        {
            List<AsrWordTiming>? words = ConvertWords(alt.Words, offsetMs: 0);
            long startMs = words is { Count: > 0 } ? words[0].StartMs : 0;
            long endMs = words is { Count: > 0 } ? Math.Max(startMs + 1, words[^1].EndMs) : 1000;
            string speaker = DominantSpeaker(alt.Words);
            list.Add(new AsrTranscriptSegment($"dg-{seq++}", startMs, endMs, transcript, IsFinal: true, Speaker: speaker, Track: trackName, Words: words, Confidence: alt.Confidence));
        }
        return list;
    }

    private static List<AsrWordTiming>? ConvertWords(List<DeepgramWordDto>? rawWords, long offsetMs)
    {
        if (rawWords is null || rawWords.Count == 0) return null;
        var list = new List<AsrWordTiming>(rawWords.Count);
        foreach (DeepgramWordDto w in rawWords)
        {
            string token = w.PunctuatedWord ?? w.Word ?? "";
            if (token.Length == 0) continue;
            list.Add(new AsrWordTiming(
                token,
                offsetMs + Math.Max(0, (long)Math.Round(w.Start * 1000.0)),
                offsetMs + Math.Max(0, (long)Math.Round(w.End * 1000.0)),
                w.Confidence));
        }
        return list.Count > 0 ? list : null;
    }

    private static string DominantSpeaker(List<DeepgramWordDto>? words)
    {
        if (words is null || words.Count == 0) return "";
        var counts = new Dictionary<int, int>();
        foreach (DeepgramWordDto w in words)
        {
            if (w.Speaker is { } spk)
                counts[spk] = counts.GetValueOrDefault(spk) + 1;
        }
        return counts.Count > 0 ? $"说话人 {counts.MaxBy(kv => kv.Value).Key + 1}" : "";
    }

    private sealed class DeepgramLiveSession : ILiveAsrChannelSession
    {
        private readonly AsrTranscriptionRequest _request;
        private readonly IProgress<AsrTranscriptSegment>? _progress;
        private readonly GlossaryPostProcessor _glossary;
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<IReadOnlyList<AsrTranscriptSegment>> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<AsrTranscriptSegment> _finalSegments = [];
        private Task? _receiveLoop;
        private long _baseOffsetMs = -1;
        private int _seqId;
        private int _completedInput;
        private int _disposed;

        public DeepgramLiveSession(AsrTranscriptionRequest request, IProgress<AsrTranscriptSegment>? progress)
        {
            _request = request;
            _progress = progress;
            _glossary = new GlossaryPostProcessor(request.Glossary);
        }

        public AsrChannelKind Kind => AsrChannelKind.CloudDeepgram;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion.Task;

        public async Task ConnectAsync(CancellationToken cancellationToken)
        {
            string url = BuildLiveWebSocketUrl(_request);
            _ws.Options.SetRequestHeader("Authorization", $"Token {_request.ApiKey.Trim()}");
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            await _ws.ConnectAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            _receiveLoop = Task.Run(ReceiveLoopAsync);
        }

        public async ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty || Volatile.Read(ref _completedInput) != 0 || _cts.IsCancellationRequested)
                return;

            if (_baseOffsetMs < 0)
                _baseOffsetMs = Math.Max(0, startSample16k) * 1000 / AsrAudioEncodingHelpers.SampleRate16k;

            byte[] pcm = AsrAudioEncodingHelpers.FloatToPcm16Le(mono16kSamples.Span);
            await SendLockedAsync(pcm, WebSocketMessageType.Binary, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _completedInput, 1) != 0) return;
            if (_ws.State != WebSocketState.Open) return;

            byte[] closeMsg = JsonSerializer.SerializeToUtf8Bytes(
                new DeepgramCloseStreamMessage(), AsrChannelJsonContext.Default.DeepgramCloseStreamMessage);
            try { await SendLockedAsync(closeMsg, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false); }
            catch { }
        }

        public void Cancel() => _cts.Cancel();

        private async Task SendLockedAsync(byte[] payload, WebSocketMessageType type, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_ws.State != WebSocketState.Open) return;
                await _ws.SendAsync(payload, type, endOfMessage: true, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private async Task ReceiveLoopAsync()
        {
            byte[] buffer = new byte[16 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (!_cts.IsCancellationRequested && _ws.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;

                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    DeepgramLiveResponse? msg = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.DeepgramLiveResponse);
                    if (msg is null || !string.Equals(msg.Type, "Results", StringComparison.OrdinalIgnoreCase))
                        continue;

                    DeepgramAlternativeDto? alt = msg.Channel?.Alternatives?.FirstOrDefault();
                    if (alt is null) continue;

                    string text = _glossary.Process((alt.Transcript ?? "").Trim());
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    long offset = Math.Max(0, _baseOffsetMs);
                    long startMs = offset + Math.Max(0, (long)Math.Round(msg.Start * 1000.0));
                    long endMs = offset + Math.Max(startMs - offset + 1, (long)Math.Round((msg.Start + msg.Duration) * 1000.0));
                    bool isFinal = msg.IsFinal || msg.SpeechFinal;
                    string id = isFinal ? $"dg-{Interlocked.Increment(ref _seqId)}" : $"dg-interim-{_seqId + 1}";
                    string speaker = DominantSpeaker(alt.Words);
                    List<AsrWordTiming>? words = ConvertWords(alt.Words, offset);

                    var segment = new AsrTranscriptSegment(id, startMs, endMs, text, isFinal, speaker, _request.TrackName, words, alt.Confidence);
                    if (isFinal) _finalSegments.Add(segment);
                    _progress?.Report(segment);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
                return;
            }
            finally
            {
                _completion.TrySetResult(_finalSegments.ToArray());
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cancel();
            if (_receiveLoop is not null)
            {
                try { await _receiveLoop.ConfigureAwait(false); } catch { }
            }
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "dispose", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            _ws.Dispose();
            _sendGate.Dispose();
            _cts.Dispose();
        }
    }
}
