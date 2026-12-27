using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenCap.Core.Simple;

namespace OpenCap.Speech.Channels;

/// <summary>
/// Volcengine / Doubao BigModel v3 ASR provider:
/// - Official v3 binary WebSocket protocol (<c>wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async</c>,
///   4-byte big-endian headers, gzip JSON config + gzip PCM frames, <c>enable_punc/itn/ddc</c>, <c>show_utterances</c>).
/// - Automatic local bridge passthrough when <c>EndpointUrl</c> points to <c>http(s)://127.0.0.1</c> or <c>ws://127.0.0.1</c>.
/// </summary>
public sealed class VolcengineDoubaoAsrProvider : IAsrChannelProvider
{
    public const string DefaultEndpoint = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async";
    public const string DefaultResourceId = "volc.bigasr.sauc.duration";

    public AsrChannelKind Kind => AsrChannelKind.CloudVolcengineDoubao;
    public string DisplayName => "火山引擎 / 豆包大模型 ASR (BigModel v3)";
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
        string endpoint = ResolveEndpoint(request.Profile.EndpointUrl);
        bool isLocalHttp = IsLocalHttpBridge(endpoint);
        bool isLocalWs = IsLocalWsBridge(endpoint);

        var sw = Stopwatch.StartNew();
        if (isLocalHttp)
        {
            try
            {
                using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromSeconds(6));
                using HttpResponseMessage resp = await client.GetAsync(endpoint, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                return new AsrChannelHealth(true, $"本地 HTTP 桥接可达 ({(int)resp.StatusCode})", sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                return new AsrChannelHealth(false, "本地 HTTP 桥接不可达", sw.ElapsedMilliseconds, ex.Message);
            }
        }

        if (!isLocalWs && (string.IsNullOrWhiteSpace(request.Profile.AppId) || string.IsNullOrWhiteSpace(request.ApiKey)))
            return new AsrChannelHealth(false, "未配置火山引擎 App ID 或 Access Token");

        using var ws = new ClientWebSocket();
        ApplyVolcHeaders(ws, request, isLocalWs);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await ws.ConnectAsync(new Uri(endpoint), timeout.Token).ConfigureAwait(false);
            sw.Stop();
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "health-check", CancellationToken.None).ConfigureAwait(false);
            return new AsrChannelHealth(true, isLocalWs ? "本地 WS 桥接握手正常" : "火山 BigModel v3 握手正常", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new AsrChannelHealth(false, "火山引擎连接失败", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string endpoint = ResolveEndpoint(request.Profile.EndpointUrl);
        if (IsLocalHttpBridge(endpoint))
            return new LocalHttpBridgeLiveSession(endpoint, request, progress);

        bool isLocalWs = IsLocalWsBridge(endpoint);
        if (!isLocalWs && (string.IsNullOrWhiteSpace(request.Profile.AppId) || string.IsNullOrWhiteSpace(request.ApiKey)))
            throw new InvalidOperationException("火山引擎豆包 ASR 需要配置 App ID 与 Access Key。");

        var session = new VolcV3WebSocketSession(endpoint, isLocalWs, request, progress);
        await session.ConnectAndStartAsync(cancellationToken).ConfigureAwait(false);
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

        string endpoint = ResolveEndpoint(request.Profile.EndpointUrl);
        progress?.Report(new AsrBatchProgress("decode", 5, 0, "正在解码音频为 16 kHz 单声道…"));
        float[] samples = await AsrAudioEncodingHelpers.DecodeMono16kAsync(mediaPath, cancellationToken).ConfigureAwait(false);

        try
        {
            if (samples.Length == 0) return [];

            if (IsLocalHttpBridge(endpoint))
            {
                var glossary = new GlossaryPostProcessor(request.Glossary);
                var all = new List<AsrTranscriptSegment>();
                List<(int StartSample, int Length)> chunks = AsrAudioEncodingHelpers.SplitOnSilence(samples);
                using HttpClient client = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromMinutes(5));
                int seq = 1;
                for (int i = 0; i < chunks.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (int start, int length) = chunks[i];
                    long offsetMs = (long)start * 1000 / AsrAudioEncodingHelpers.SampleRate16k;
                    long durMs = (long)length * 1000 / AsrAudioEncodingHelpers.SampleRate16k;
                    progress?.Report(new AsrBatchProgress("upload", 10.0 + 85.0 * i / chunks.Count, all.Count, $"正在通过本地 HTTP 桥接转写 ({i + 1}/{chunks.Count})…"));
                    byte[] wav = AsrAudioEncodingHelpers.EncodePcm16Wav(samples.AsSpan(start, length));
                    List<AsrTranscriptSegment> segs = await PostLocalBridgeWavAsync(
                        client, endpoint, wav, offsetMs, durMs, request, glossary, () => $"volc-{seq++}", cancellationToken).ConfigureAwait(false);
                    all.AddRange(segs);
                }
                progress?.Report(new AsrBatchProgress("done", 100, all.Count, $"转写完成，共 {all.Count} 句。"));
                return all;
            }

            int finalCount = 0;
            var segProgress = new Progress<AsrTranscriptSegment>(seg =>
            {
                if (seg.IsFinal) Interlocked.Increment(ref finalCount);
            });

            await using ILiveAsrChannelSession session = await StartLiveAsync(request, segProgress, cancellationToken).ConfigureAwait(false);
            const int chunkSamples = 3200; // 200 ms PCM packet
            for (int offset = 0; offset < samples.Length; offset += chunkSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int len = Math.Min(chunkSamples, samples.Length - offset);
                await session.PushPcm16kAsync(samples.AsMemory(offset, len), offset, cancellationToken).ConfigureAwait(false);
                if (offset % (chunkSamples * 25) == 0)
                {
                    double pct = 10.0 + 85.0 * offset / samples.Length;
                    progress?.Report(new AsrBatchProgress("stream", pct, Volatile.Read(ref finalCount), "正在流式发送至火山引擎 BigModel v3…"));
                }
            }

            await session.CompleteInputAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AsrTranscriptSegment> result = await session.Completion.ConfigureAwait(false);
            progress?.Report(new AsrBatchProgress("done", 100, result.Count, $"转写完成，共 {result.Count} 句。"));
            return result;
        }
        finally
        {
            Array.Clear(samples);
        }
    }

    internal static string ResolveEndpoint(string? endpointUrl)
        => string.IsNullOrWhiteSpace(endpointUrl) ? DefaultEndpoint : endpointUrl.Trim();

    internal static bool IsLocalHttpBridge(string endpoint)
        => (endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
           && AsrAudioEncodingHelpers.IsLoopbackEndpoint(endpoint);

    internal static bool IsLocalWsBridge(string endpoint)
        => (endpoint.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)
            || endpoint.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
           && AsrAudioEncodingHelpers.IsLoopbackEndpoint(endpoint);

    private static void ApplyVolcHeaders(ClientWebSocket ws, AsrTranscriptionRequest request, bool isLocalWs)
    {
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        if (!string.IsNullOrWhiteSpace(request.Profile.AppId))
            ws.Options.SetRequestHeader("X-Api-App-Key", request.Profile.AppId.Trim());
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
            ws.Options.SetRequestHeader("X-Api-Access-Key", request.ApiKey.Trim());
        string resourceId = string.IsNullOrWhiteSpace(request.Profile.ResourceId) ? DefaultResourceId : request.Profile.ResourceId.Trim();
        if (!isLocalWs || !string.IsNullOrWhiteSpace(request.Profile.ResourceId))
            ws.Options.SetRequestHeader("X-Api-Resource-Id", resourceId);
        ws.Options.SetRequestHeader("X-Api-Connect-Id", Guid.NewGuid().ToString("D"));
    }

    internal static byte[] BuildV3BinaryPacket(byte messageType, byte flags, byte serialization, byte compression, byte[] payload)
    {
        byte[] body = compression == 0x01 ? GzipCompress(payload) : payload;
        byte[] packet = new byte[8 + body.Length];
        packet[0] = 0x11; // Protocol v1, header size 1 (4 bytes)
        packet[1] = (byte)(((messageType & 0x0F) << 4) | (flags & 0x0F));
        packet[2] = (byte)(((serialization & 0x0F) << 4) | (compression & 0x0F));
        packet[3] = 0x00;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), (uint)body.Length);
        Buffer.BlockCopy(body, 0, packet, 8, body.Length);
        return packet;
    }

    internal static (bool IsError, bool IsFinalPacket, string PayloadText, int ErrorCode) ParseV3BinaryResponse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 8)
            return (false, false, "", 0);

        int headerBytes = Math.Max(4, (frame[0] & 0x0F) * 4);
        int msgType = (frame[1] >> 4) & 0x0F;
        int flags = frame[1] & 0x0F;
        int compression = frame[2] & 0x0F;

        if (msgType == 0x0F)
        {
            int errCode = frame.Length >= headerBytes + 4
                ? BinaryPrimitives.ReadInt32BigEndian(frame.Slice(headerBytes, 4))
                : -1;
            int msgOffset = headerBytes + 8;
            if (frame.Length < msgOffset)
                return (true, true, $"Volcengine error code {errCode}", errCode);
            uint msgSize = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(headerBytes + 4, 4));
            int avail = Math.Min((int)msgSize, frame.Length - msgOffset);
            byte[] errBytes = frame.Slice(msgOffset, avail).ToArray();
            if (compression == 0x01 && errBytes.Length > 0) errBytes = GzipDecompress(errBytes);
            return (true, true, Encoding.UTF8.GetString(errBytes), errCode);
        }

        if (msgType != 0x09)
            return (false, false, "", 0);

        int offset = headerBytes;
        bool hasSequence = (flags & 0x01) != 0;
        bool isLastPacket = (flags & 0x02) != 0;
        if (hasSequence)
        {
            if (frame.Length < offset + 4) return (false, isLastPacket, "", 0);
            int seq = BinaryPrimitives.ReadInt32BigEndian(frame.Slice(offset, 4));
            if (seq < 0) isLastPacket = true;
            offset += 4;
        }

        if (frame.Length < offset + 4)
            return (false, isLastPacket, "", 0);

        uint payloadSize = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        int actualLen = (int)Math.Min(payloadSize, (uint)Math.Max(0, frame.Length - offset));
        if (actualLen <= 0)
            return (false, isLastPacket, "", 0);

        byte[] data = frame.Slice(offset, actualLen).ToArray();
        if (compression == 0x01)
            data = GzipDecompress(data);

        return (false, isLastPacket, Encoding.UTF8.GetString(data), 0);
    }

    private static byte[] GzipCompress(byte[] input)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(input, 0, input.Length);
        return output.ToArray();
    }

    private static byte[] GzipDecompress(byte[] input)
    {
        using var src = new MemoryStream(input);
        using var gzip = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gzip.CopyTo(dst);
        return dst.ToArray();
    }

    private static async Task<List<AsrTranscriptSegment>> PostLocalBridgeWavAsync(
        HttpClient client,
        string endpoint,
        byte[] wavBytes,
        long offsetMs,
        long fallbackDurationMs,
        AsrTranscriptionRequest request,
        GlossaryPostProcessor glossary,
        Func<string> nextId,
        CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(wavBytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(content, "file", "audio.wav");
        if (!string.IsNullOrWhiteSpace(request.Profile.ModelId))
            form.Add(new StringContent(request.Profile.ModelId.Trim()), "model");
        if (!string.IsNullOrWhiteSpace(request.Hotwords))
            form.Add(new StringContent(request.Hotwords.Trim()), "hotwords");

        using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.ApiKey.Trim());

        using HttpResponseMessage resp = await client.SendAsync(msg, cancellationToken).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"本地桥接 ASR 返回 HTTP {(int)resp.StatusCode}：{body}");

        var parsed = JsonSerializer.Deserialize(body, AsrChannelJsonContext.Default.VolcengineServerResponse);
        var list = new List<AsrTranscriptSegment>();
        List<VolcengineUtteranceDto>? utts = parsed?.Result?.Utterances ?? parsed?.Utterances;
        if (utts is { Count: > 0 })
        {
            foreach (VolcengineUtteranceDto u in utts)
            {
                string txt = glossary.Process((u.Text ?? "").Trim());
                if (string.IsNullOrWhiteSpace(txt)) continue;
                string speaker = NormalizeVolcSpeaker(u.Additions?.Speaker ?? u.SpeakerId);
                list.Add(new AsrTranscriptSegment(
                    nextId(),
                    offsetMs + Math.Max(0, u.StartTime),
                    offsetMs + Math.Max(u.StartTime + 1, u.EndTime),
                    txt,
                    IsFinal: true,
                    Speaker: speaker,
                    Track: request.TrackName));
            }
            if (list.Count > 0) return list;
        }

        string whole = glossary.Process((parsed?.Result?.Text ?? parsed?.Text ?? "").Trim());
        if (!string.IsNullOrWhiteSpace(whole))
            list.Add(new AsrTranscriptSegment(nextId(), offsetMs, offsetMs + Math.Max(500, fallbackDurationMs), whole, IsFinal: true, Track: request.TrackName));
        return list;
    }

    private static string NormalizeVolcSpeaker(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        return int.TryParse(trimmed, out int num) ? $"说话人 {num + 1}" : trimmed;
    }

    private sealed class VolcV3WebSocketSession : ILiveAsrChannelSession
    {
        private readonly string _endpoint;
        private readonly bool _isLocalWs;
        private readonly AsrTranscriptionRequest _request;
        private readonly IProgress<AsrTranscriptSegment>? _progress;
        private readonly GlossaryPostProcessor _glossary;
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<IReadOnlyList<AsrTranscriptSegment>> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, AsrTranscriptSegment> _finalByKey = new(StringComparer.Ordinal);
        private readonly List<string> _finalOrder = [];
        private Task? _receiveLoop;
        private long _baseOffsetMs = -1;
        private int _completedInput;
        private int _disposed;

        public VolcV3WebSocketSession(string endpoint, bool isLocalWs, AsrTranscriptionRequest request, IProgress<AsrTranscriptSegment>? progress)
        {
            _endpoint = endpoint;
            _isLocalWs = isLocalWs;
            _request = request;
            _progress = progress;
            _glossary = new GlossaryPostProcessor(request.Glossary);
        }

        public AsrChannelKind Kind => AsrChannelKind.CloudVolcengineDoubao;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion.Task;

        public async Task ConnectAndStartAsync(CancellationToken cancellationToken)
        {
            ApplyVolcHeaders(_ws, _request, _isLocalWs);
            await _ws.ConnectAsync(new Uri(_endpoint), cancellationToken).ConfigureAwait(false);
            _receiveLoop = Task.Run(ReceiveLoopAsync);

            string[] hotwords = AsrAudioEncodingHelpers.ParseHotwords(_request.Hotwords);
            VolcengineCorpusDto? corpus = null;
            if (hotwords.Length > 0)
            {
                var ctx = new VolcengineHotwordContextDto
                {
                    Hotwords = hotwords.Select(w => new VolcengineHotwordItemDto { Word = w }).ToList()
                };
                corpus = new VolcengineCorpusDto
                {
                    Context = JsonSerializer.Serialize(ctx, AsrChannelJsonContext.Default.VolcengineHotwordContextDto)
                };
            }

            string? lang = !string.IsNullOrWhiteSpace(_request.Language) && _request.Language != "auto"
                ? _request.Language
                : !string.IsNullOrWhiteSpace(_request.Profile.Language) && _request.Profile.Language != "auto"
                    ? _request.Profile.Language
                    : null;

            var start = new VolcengineStartRequest
            {
                Audio = new VolcengineAudioDto
                {
                    Format = "pcm",
                    Rate = 16_000,
                    Bits = 16,
                    Channel = 1,
                    Language = lang
                },
                Request = new VolcengineRequestDto
                {
                    ModelName = "bigmodel",
                    EnableItn = true,
                    EnablePunc = true,
                    EnableDdc = true,
                    ShowUtterances = true,
                    EnableSpeakerInfo = _request.EnableDiarization && _request.Profile.EnableDiarization,
                    Corpus = corpus
                }
            };

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(start, AsrChannelJsonContext.Default.VolcengineStartRequest);
            byte[] packet = BuildV3BinaryPacket(messageType: 0x01, flags: 0x00, serialization: 0x01, compression: 0x01, jsonBytes);
            await SendLockedAsync(packet, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty || Volatile.Read(ref _completedInput) != 0 || _cts.IsCancellationRequested)
                return;

            if (_baseOffsetMs < 0)
                _baseOffsetMs = Math.Max(0, startSample16k) * 1000 / AsrAudioEncodingHelpers.SampleRate16k;

            byte[] pcm = AsrAudioEncodingHelpers.FloatToPcm16Le(mono16kSamples.Span);
            byte[] packet = BuildV3BinaryPacket(messageType: 0x02, flags: 0x00, serialization: 0x00, compression: 0x01, pcm);
            await SendLockedAsync(packet, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _completedInput, 1) != 0) return;
            if (_ws.State != WebSocketState.Open) return;

            byte[] finalPacket = BuildV3BinaryPacket(messageType: 0x02, flags: 0x02, serialization: 0x00, compression: 0x01, []);
            try { await SendLockedAsync(finalPacket, cancellationToken).ConfigureAwait(false); }
            catch { }
        }

        public void Cancel() => _cts.Cancel();

        private async Task SendLockedAsync(byte[] packet, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_ws.State != WebSocketState.Open) return;
                await _ws.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private async Task ReceiveLoopAsync()
        {
            byte[] buffer = new byte[32 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (!_cts.IsCancellationRequested && _ws.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await _ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buffer, 0, res.Count);
                    } while (!res.EndOfMessage);

                    if (ms.Length == 0) continue;

                    string json;
                    bool isLast = false;
                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    }
                    else
                    {
                        (bool isError, bool finalFlag, string text, int errCode) = ParseV3BinaryResponse(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                        if (isError)
                            throw new InvalidOperationException($"火山引擎 ASR 返回错误 ({errCode})：{text}");
                        json = text;
                        isLast = finalFlag;
                    }

                    if (!string.IsNullOrWhiteSpace(json))
                        HandleServerJson(json, forceFinal: isLast);

                    if (isLast) break;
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
                List<AsrTranscriptSegment> ordered = _finalOrder.Select(k => _finalByKey[k]).ToList();
                _completion.TrySetResult(ordered);
            }
        }

        private void HandleServerJson(string json, bool forceFinal)
        {
            VolcengineServerResponse? resp = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.VolcengineServerResponse);
            if (resp is null) return;
            if (!string.IsNullOrWhiteSpace(resp.Error))
                throw new InvalidOperationException("火山引擎 ASR 错误：" + resp.Error);

            long offset = Math.Max(0, _baseOffsetMs);
            List<VolcengineUtteranceDto>? utts = resp.Result?.Utterances ?? resp.Utterances;
            if (utts is { Count: > 0 })
            {
                for (int i = 0; i < utts.Count; i++)
                {
                    VolcengineUtteranceDto u = utts[i];
                    string text = _glossary.Process((u.Text ?? "").Trim());
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    long startMs = offset + Math.Max(0, u.StartTime);
                    long endMs = offset + Math.Max(u.StartTime + 1, u.EndTime);
                    bool isFinal = u.Definite || forceFinal;
                    string key = $"volc-{i + 1}-{u.StartTime}";
                    string speaker = NormalizeVolcSpeaker(u.Additions?.Speaker ?? u.SpeakerId);
                    List<AsrWordTiming>? words = u.Words is { Count: > 0 }
                        ? u.Words
                            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                            .Select(w => new AsrWordTiming(w.Text!, offset + w.StartTime, offset + w.EndTime))
                            .ToList()
                        : null;

                    var segment = new AsrTranscriptSegment(key, startMs, endMs, text, isFinal, speaker, _request.TrackName, words);
                    if (isFinal)
                    {
                        if (!_finalByKey.ContainsKey(key)) _finalOrder.Add(key);
                        _finalByKey[key] = segment;
                    }
                    _progress?.Report(segment);
                }
                return;
            }

            string whole = _glossary.Process((resp.Result?.Text ?? resp.Text ?? "").Trim());
            if (!string.IsNullOrWhiteSpace(whole))
            {
                var segment = new AsrTranscriptSegment("volc-0", offset, offset + 1000, whole, forceFinal, "", _request.TrackName);
                if (forceFinal)
                {
                    if (!_finalByKey.ContainsKey(segment.Id)) _finalOrder.Add(segment.Id);
                    _finalByKey[segment.Id] = segment;
                }
                _progress?.Report(segment);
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

    private sealed class LocalHttpBridgeLiveSession : ILiveAsrChannelSession
    {
        private sealed record ChunkJob(float[] Samples, long StartSample16k, long EndSample16k);

        private readonly string _endpoint;
        private readonly AsrTranscriptionRequest _request;
        private readonly IProgress<AsrTranscriptSegment>? _progress;
        private readonly GlossaryPostProcessor _glossary;
        private readonly HttpClient _http;
        private readonly EnergyVadSegmenter _vad;
        private readonly object _vadGate = new();
        private readonly Channel<ChunkJob> _jobs = Channel.CreateBounded<ChunkJob>(16);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<AsrTranscriptSegment> _segments = [];
        private readonly Task<IReadOnlyList<AsrTranscriptSegment>> _completion;
        private long _origin16k = -1;
        private int _seq;
        private int _completed;
        private int _disposed;

        public LocalHttpBridgeLiveSession(string endpoint, AsrTranscriptionRequest request, IProgress<AsrTranscriptSegment>? progress)
        {
            _endpoint = endpoint;
            _request = request;
            _progress = progress;
            _glossary = new GlossaryPostProcessor(request.Glossary);
            _http = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromSeconds(45));
            _vad = new EnergyVadSegmenter(request.VadProfile);
            _completion = Task.Run(WorkerAsync);
        }

        public AsrChannelKind Kind => AsrChannelKind.CloudVolcengineDoubao;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion;

        public async ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty || Volatile.Read(ref _completed) != 0 || _cts.IsCancellationRequested) return;
            var ready = new List<ChunkJob>();
            lock (_vadGate)
            {
                if (_origin16k < 0) _origin16k = Math.Max(0, startSample16k);
                _vad.Feed(mono16kSamples.Span, (pcm, s, e) => ready.Add(new ChunkJob(pcm, _origin16k + s, _origin16k + e)));
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            foreach (ChunkJob job in ready)
                await _jobs.Writer.WriteAsync(job, linked.Token).ConfigureAwait(false);
        }

        public async ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            var tail = new List<ChunkJob>();
            lock (_vadGate)
            {
                _vad.Flush((pcm, s, e) => tail.Add(new ChunkJob(pcm, Math.Max(0, _origin16k) + s, Math.Max(0, _origin16k) + e)));
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            foreach (ChunkJob job in tail)
                await _jobs.Writer.WriteAsync(job, linked.Token).ConfigureAwait(false);
            _jobs.Writer.TryComplete();
        }

        public void Cancel()
        {
            _cts.Cancel();
            _jobs.Writer.TryComplete();
        }

        private async Task<IReadOnlyList<AsrTranscriptSegment>> WorkerAsync()
        {
            try
            {
                await foreach (ChunkJob job in _jobs.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        long startMs = job.StartSample16k * 1000 / AsrAudioEncodingHelpers.SampleRate16k;
                        long durMs = Math.Max(100, (job.EndSample16k - job.StartSample16k) * 1000 / AsrAudioEncodingHelpers.SampleRate16k);
                        byte[] wav = AsrAudioEncodingHelpers.EncodePcm16Wav(job.Samples);
                        List<AsrTranscriptSegment> segs = await PostLocalBridgeWavAsync(
                            _http, _endpoint, wav, startMs, durMs, _request, _glossary,
                            () => $"volc-{Interlocked.Increment(ref _seq)}", _cts.Token).ConfigureAwait(false);
                        foreach (AsrTranscriptSegment seg in segs)
                        {
                            _segments.Add(seg);
                            _progress?.Report(seg);
                        }
                    }
                    finally { Array.Clear(job.Samples); }
                }
            }
            catch (OperationCanceledException) { }
            return _segments.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cancel();
            try { await _completion.ConfigureAwait(false); } catch { }
            _http.Dispose();
            _cts.Dispose();
        }
    }
}
