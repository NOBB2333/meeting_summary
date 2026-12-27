using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenCap.Core.Simple;

namespace OpenCap.Speech.Channels;

/// <summary>
/// Alibaba Cloud DashScope real-time WebSocket ASR provider
/// (<c>wss://dashscope.aliyuncs.com/api-ws/v1/inference</c>, supporting <c>paraformer-realtime-v2</c>
/// and <c>fun-asr-realtime</c>) with live duplex streaming and chunked batch file transcription.
/// </summary>
public sealed class AlibabaDashScopeAsrProvider : IAsrChannelProvider
{
    public const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";
    public const string DefaultModel = "paraformer-realtime-v2";

    public AsrChannelKind Kind => AsrChannelKind.CloudAlibabaDashScope;
    public string DisplayName => "阿里云百炼 DashScope (Paraformer / Fun-ASR)";
    public AsrCapabilities Capabilities =>
        AsrCapabilities.LiveStreaming
        | AsrCapabilities.BatchFile
        | AsrCapabilities.NativeDiarization
        | AsrCapabilities.NativePunctuation
        | AsrCapabilities.WordTimestamps
        | AsrCapabilities.RequiresNetwork;

    public async Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return new AsrChannelHealth(false, "未配置阿里云 DashScope API Key");

        string endpoint = ResolveEndpoint(request.Profile.EndpointUrl);
        var sw = Stopwatch.StartNew();
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {request.ApiKey.Trim()}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await ws.ConnectAsync(new Uri(endpoint), timeout.Token).ConfigureAwait(false);
            sw.Stop();
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "health-check", CancellationToken.None).ConfigureAwait(false);
            return new AsrChannelHealth(true, "DashScope WebSocket 握手正常", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return new AsrChannelHealth(false, "DashScope 连接失败", sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public async Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("阿里云 DashScope 识别通道需要配置 API Key。");

        var session = new DashScopeLiveSession(request, progress);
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

        progress?.Report(new AsrBatchProgress("decode", 5, 0, "正在解码音频为 16 kHz PCM…"));
        float[] samples = await AsrAudioEncodingHelpers.DecodeMono16kAsync(mediaPath, cancellationToken).ConfigureAwait(false);
        try
        {
            if (samples.Length == 0) return [];

            int finalCount = 0;
            var segProgress = new Progress<AsrTranscriptSegment>(seg =>
            {
                if (seg.IsFinal) Interlocked.Increment(ref finalCount);
            });

            await using ILiveAsrChannelSession session = await StartLiveAsync(request, segProgress, cancellationToken).ConfigureAwait(false);
            const int chunkSamples = 3200; // 200 ms chunks
            for (int offset = 0; offset < samples.Length; offset += chunkSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int len = Math.Min(chunkSamples, samples.Length - offset);
                await session.PushPcm16kAsync(samples.AsMemory(offset, len), offset, cancellationToken).ConfigureAwait(false);

                if (offset % (chunkSamples * 25) == 0)
                {
                    double pct = 10.0 + (85.0 * offset / samples.Length);
                    progress?.Report(new AsrBatchProgress("stream", pct, Volatile.Read(ref finalCount), "正在流式上传至阿里云百炼…"));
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

    private sealed class DashScopeLiveSession : ILiveAsrChannelSession
    {
        private readonly AsrTranscriptionRequest _request;
        private readonly IProgress<AsrTranscriptSegment>? _progress;
        private readonly GlossaryPostProcessor _glossary;
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource _taskStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IReadOnlyList<AsrTranscriptSegment>> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<AsrTranscriptSegment> _finalSegments = [];
        private readonly string _taskId = Guid.NewGuid().ToString("N");
        private Task? _receiveLoop;
        private long _baseOffsetMs = -1;
        private int _seqId;
        private int _completedInput;
        private int _disposed;

        public DashScopeLiveSession(AsrTranscriptionRequest request, IProgress<AsrTranscriptSegment>? progress)
        {
            _request = request;
            _progress = progress;
            _glossary = new GlossaryPostProcessor(request.Glossary);
        }

        public AsrChannelKind Kind => AsrChannelKind.CloudAlibabaDashScope;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion.Task;

        public async Task ConnectAndStartAsync(CancellationToken cancellationToken)
        {
            string endpoint = ResolveEndpoint(_request.Profile.EndpointUrl);
            string model = string.IsNullOrWhiteSpace(_request.Profile.ModelId) ? DefaultModel : _request.Profile.ModelId.Trim();
            _ws.Options.SetRequestHeader("Authorization", $"Bearer {_request.ApiKey.Trim()}");
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            await _ws.ConnectAsync(new Uri(endpoint), cancellationToken).ConfigureAwait(false);
            _receiveLoop = Task.Run(ReceiveLoopAsync);

            string? lang = !string.IsNullOrWhiteSpace(_request.Language) && _request.Language != "auto"
                ? _request.Language
                : !string.IsNullOrWhiteSpace(_request.Profile.Language) && _request.Profile.Language != "auto"
                    ? _request.Profile.Language
                    : null;

            var startCmd = new DashScopeCommandMessage
            {
                Header = new DashScopeCommandHeader
                {
                    Action = "run-task",
                    TaskId = _taskId,
                    Streaming = "duplex"
                },
                Payload = new DashScopeCommandPayload
                {
                    TaskGroup = "audio",
                    Task = "asr",
                    Function = "recognition",
                    Model = model,
                    Parameters = new DashScopeParameters
                    {
                        Format = "pcm",
                        SampleRate = 16_000,
                        PunctuationPredictionEnabled = true,
                        InverseTextNormalizationEnabled = true,
                        SemanticPunctuationEnabled = false,
                        DiarizationEnabled = _request.EnableDiarization && _request.Profile.EnableDiarization,
                        LanguageHints = lang is null ? null : [lang]
                    }
                }
            };

            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(startCmd, AsrChannelJsonContext.Default.DashScopeCommandMessage);
            await SendLockedAsync(payload, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);

            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startupTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _taskStarted.Task.WaitAsync(startupTimeout.Token).ConfigureAwait(false);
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

            var finishCmd = new DashScopeCommandMessage
            {
                Header = new DashScopeCommandHeader
                {
                    Action = "finish-task",
                    TaskId = _taskId,
                    Streaming = "duplex"
                },
                Payload = new DashScopeCommandPayload()
            };
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(finishCmd, AsrChannelJsonContext.Default.DashScopeCommandMessage);
            try { await SendLockedAsync(payload, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false); }
            catch { }
        }

        public void Cancel()
        {
            _cts.Cancel();
            _taskStarted.TrySetCanceled();
        }

        private async Task SendLockedAsync(byte[] data, WebSocketMessageType type, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_ws.State != WebSocketState.Open) return;
                await _ws.SendAsync(data, type, endOfMessage: true, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private async Task ReceiveLoopAsync()
        {
            byte[] buffer = new byte[16 * 1024];
            using var messageStream = new MemoryStream();
            try
            {
                while (!_cts.IsCancellationRequested && _ws.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    messageStream.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return;
                        messageStream.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType != WebSocketMessageType.Text || messageStream.Length == 0)
                        continue;

                    string json = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                    DashScopeEventMessage? evt = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.DashScopeEventMessage);
                    string? eventName = evt?.Header?.Event;

                    if (string.Equals(eventName, "task-started", StringComparison.OrdinalIgnoreCase))
                    {
                        _taskStarted.TrySetResult();
                    }
                    else if (string.Equals(eventName, "result-generated", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleSentence(evt?.Payload?.Output?.Sentence);
                    }
                    else if (string.Equals(eventName, "task-finished", StringComparison.OrdinalIgnoreCase))
                    {
                        _taskStarted.TrySetResult();
                        break;
                    }
                    else if (string.Equals(eventName, "task-failed", StringComparison.OrdinalIgnoreCase))
                    {
                        string msg = $"DashScope 识别失败 ({evt?.Header?.ErrorCode})：{evt?.Header?.ErrorMessage}";
                        var err = new InvalidOperationException(msg);
                        _taskStarted.TrySetException(err);
                        _completion.TrySetException(err);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _taskStarted.TrySetCanceled();
            }
            catch (Exception ex)
            {
                _taskStarted.TrySetException(ex);
                _completion.TrySetException(ex);
                return;
            }
            finally
            {
                _completion.TrySetResult(_finalSegments.ToArray());
            }
        }

        private void HandleSentence(DashScopeSentenceDto? sentence)
        {
            if (sentence is null) return;
            string text = _glossary.Process((sentence.Text ?? "").Trim());
            if (string.IsNullOrWhiteSpace(text)) return;

            long offset = Math.Max(0, _baseOffsetMs);
            long startMs = offset + Math.Max(0, sentence.BeginTime);
            long endMs = offset + Math.Max(sentence.BeginTime + 1, sentence.EndTime ?? (sentence.BeginTime + 500));
            string id = sentence.SentenceId.HasValue
                ? $"ds-{sentence.SentenceId.Value}"
                : $"ds-{Interlocked.Increment(ref _seqId)}";
            string speaker = sentence.SpeakerId is >= 0 ? $"说话人 {sentence.SpeakerId.Value + 1}" : "";

            List<AsrWordTiming>? words = sentence.Words is { Count: > 0 }
                ? sentence.Words.Select(w => new AsrWordTiming(
                    (w.Text ?? "") + (w.Punctuation ?? ""),
                    offset + w.BeginTime,
                    offset + w.EndTime)).ToList()
                : null;

            var segment = new AsrTranscriptSegment(
                id, startMs, endMs, text,
                IsFinal: sentence.SentenceEnd,
                Speaker: speaker,
                Track: _request.TrackName,
                Words: words);

            if (sentence.SentenceEnd)
                _finalSegments.Add(segment);
            _progress?.Report(segment);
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
