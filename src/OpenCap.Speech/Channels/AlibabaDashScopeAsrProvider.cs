using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenCap.Core.Simple;
using OpenCap.Media;

namespace OpenCap.Speech.Channels;

/// <summary>
/// Alibaba Cloud DashScope ASR provider:
/// - Real-time duplex WebSocket (<c>wss://dashscope.aliyuncs.com/api-ws/v1/inference</c>,
///   <c>paraformer-realtime-v2</c> / <c>fun-asr-realtime</c>).
/// - True async recorded-file REST API (<c>/api/v1/uploads?action=getPolicy</c> → temporary OSS upload →
///   <c>/api/v1/services/audio/asr/transcription</c> with <c>X-DashScope-Async: enable</c>,
///   <c>paraformer-v2</c> / <c>fun-asr</c>, native diarization and word timestamps).
/// </summary>
public sealed class AlibabaDashScopeAsrProvider : IAsrChannelProvider
{
    public const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";
    public const string DefaultHttpBase = "https://dashscope.aliyuncs.com";
    public const string DefaultModel = "paraformer-realtime-v2";
    public const string DefaultAsyncFileModel = "paraformer-v2";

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
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            throw new InvalidOperationException("阿里云 DashScope 识别通道需要配置 API Key。");

        string model = ResolveAsyncFileModel(request.Profile.ModelId);
        string httpBase = ResolveHttpBase(request.Profile.EndpointUrl);
        string apiKey = request.ApiKey.Trim();
        var glossary = new GlossaryPostProcessor(request.Glossary);

        // If caller passed a direct HTTP(S)/OSS URL, skip upload; otherwise extract compact audio & upload via temporary OSS policy.
        bool isRemoteUrl = mediaPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || mediaPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || mediaPath.StartsWith("oss://", StringComparison.OrdinalIgnoreCase);

        string fileUrl = mediaPath;
        string? tempUploadAudio = null;
        using HttpClient http = AsrAudioEncodingHelpers.CreateHttpClient(TimeSpan.FromMinutes(10));
        try
        {
            if (!isRemoteUrl)
            {
                if (!File.Exists(mediaPath))
                    throw new FileNotFoundException("找不到媒体文件。", mediaPath);

                bool requireMono = request.EnableDiarization && request.Profile.EnableDiarization;
                string uploadPath = await PrepareCompactUploadAudioAsync(mediaPath, requireMono, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(uploadPath, mediaPath, StringComparison.OrdinalIgnoreCase))
                    tempUploadAudio = uploadPath;

                progress?.Report(new AsrBatchProgress("upload", 15, 0, $"正在申请百炼临时上传凭证（{model}）…"));
                DashScopeUploadPolicyData policy = await GetUploadPolicyAsync(http, httpBase, apiKey, model, cancellationToken)
                    .ConfigureAwait(false);

                progress?.Report(new AsrBatchProgress("upload", 25, 0, "正在上传音频至阿里云百炼临时存储…"));
                fileUrl = await UploadToTempOssAsync(http, policy, uploadPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            progress?.Report(new AsrBatchProgress("submit", 40, 0, $"正在提交异步录音转写任务（{model}）…"));
            string taskId = await SubmitAsyncTranscriptionTaskAsync(
                http, httpBase, apiKey, model, fileUrl, request, usesTempOss: fileUrl.StartsWith("oss://", StringComparison.OrdinalIgnoreCase), cancellationToken)
                .ConfigureAwait(false);

            progress?.Report(new AsrBatchProgress("poll", 50, 0, "阿里云百炼云端转写与说话人分离处理中…"));
            DashScopeTaskResponse completed = await PollTaskUntilDoneAsync(http, httpBase, apiKey, taskId, progress, cancellationToken)
                .ConfigureAwait(false);

            string? transcriptionUrl = completed.Output?.Results?
                .FirstOrDefault(r => string.Equals(r.SubtaskStatus, "SUCCEEDED", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(r.TranscriptionUrl))
                ?.TranscriptionUrl;
            if (string.IsNullOrWhiteSpace(transcriptionUrl))
            {
                string err = completed.Output?.Results?.FirstOrDefault()?.Message ?? completed.Output?.Message ?? "未返回结果文件 URL";
                throw new InvalidOperationException($"DashScope 异步任务完成但未返回转写结果：{err}");
            }

            progress?.Report(new AsrBatchProgress("fetch", 92, 0, "正在下载结构化转写结果…"));
            string json = await http.GetStringAsync(transcriptionUrl, cancellationToken).ConfigureAwait(false);
            List<AsrTranscriptSegment> segments = ParseAsyncTranscriptionJson(json, request.TrackName, glossary);
            progress?.Report(new AsrBatchProgress("done", 100, segments.Count, $"百炼异步转写完成，共 {segments.Count} 句（{model}）。"));
            return segments;
        }
        finally
        {
            if (tempUploadAudio is not null)
            {
                try { if (File.Exists(tempUploadAudio)) File.Delete(tempUploadAudio); } catch { }
            }
        }
    }

    internal static string ResolveEndpoint(string? endpointUrl)
        => string.IsNullOrWhiteSpace(endpointUrl) ? DefaultEndpoint : endpointUrl.Trim();

    internal static string ResolveHttpBase(string? endpointUrl)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl)) return DefaultHttpBase;
        if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out Uri? uri)) return DefaultHttpBase;
        string scheme = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https"
            : uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) ? "http"
            : uri.Scheme;
        string port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return $"{scheme}://{uri.Host}{port}";
    }

    internal static string ResolveAsyncFileModel(string? configuredModel)
    {
        string m = (configuredModel ?? "").Trim();
        if (string.IsNullOrEmpty(m) || string.Equals(m, "paraformer-realtime-v2", StringComparison.OrdinalIgnoreCase))
            return DefaultAsyncFileModel;
        if (string.Equals(m, "fun-asr-realtime", StringComparison.OrdinalIgnoreCase))
            return "fun-asr";
        return m;
    }

    internal static List<AsrTranscriptSegment> ParseAsyncTranscriptionJson(
        string json,
        string trackName,
        GlossaryPostProcessor glossary)
    {
        DashScopeTranscriptionFile? parsed = JsonSerializer.Deserialize(json, AsrChannelJsonContext.Default.DashScopeTranscriptionFile);
        var result = new List<AsrTranscriptSegment>();
        if (parsed?.Transcripts is null) return result;

        int seq = 0;
        foreach (DashScopeTranscriptChannel ch in parsed.Transcripts)
        {
            if (ch.Sentences is not { Count: > 0 }) continue;
            foreach (DashScopeSentenceDto s in ch.Sentences)
            {
                string text = glossary.Process((s.Text ?? "").Trim());
                if (string.IsNullOrWhiteSpace(text)) continue;
                long startMs = Math.Max(0, s.BeginTime);
                long endMs = Math.Max(startMs + 1, s.EndTime ?? (startMs + 500));
                string id = s.SentenceId.HasValue ? $"dsf-{ch.ChannelId}-{s.SentenceId.Value}" : $"dsf-{++seq}";
                string speaker = s.SpeakerId is >= 0 ? $"说话人 {s.SpeakerId.Value + 1}" : "";
                List<AsrWordTiming>? words = s.Words is { Count: > 0 }
                    ? s.Words.Select(w => new AsrWordTiming(
                        (w.Text ?? "") + (w.Punctuation ?? ""),
                        Math.Max(0, w.BeginTime),
                        Math.Max(w.BeginTime, w.EndTime))).ToList()
                    : null;
                result.Add(new AsrTranscriptSegment(id, startMs, endMs, text, IsFinal: true, Speaker: speaker, Track: trackName, Words: words));
            }
        }
        return result.OrderBy(s => s.StartMs).ToList();
    }

    private static async Task<string> PrepareCompactUploadAudioAsync(
        string mediaPath,
        bool requireMono,
        IProgress<AsrBatchProgress>? progress,
        CancellationToken ct)
    {
        string ext = Path.GetExtension(mediaPath).ToLowerInvariant();
        long size = new FileInfo(mediaPath).Length;
        bool isAudioContainer = ext is ".m4a" or ".mp3" or ".wav" or ".flac" or ".ogg" or ".opus";

        // NEVER upload unverified video containers (e.g. MP4/MKV screen recordings) when FFmpeg is absent.
        // Also verify stream layout so diarization receives strict mono audio per Alibaba DashScope spec.
        if (FfmpegCli.IsAvailable)
        {
            MediaProbeInfo? probe = null;
            try { probe = await FfmpegCli.ProbeAsync(mediaPath, ct).ConfigureAwait(false); } catch { }
            if (probe is not null && !probe.HasVideo && probe.HasAudio && isAudioContainer
                && size <= 150L * 1024 * 1024 && (!requireMono || probe.Channels == 1))
            {
                return mediaPath;
            }
        }
        else
        {
            throw new InvalidOperationException("未找到 ffmpeg，无法验证或提取纯音频流；为保护屏幕隐私，已拒绝上传原始媒体文件。");
        }

        string ffmpeg = FfmpegCli.FindFfmpeg()
            ?? throw new InvalidOperationException("未找到 ffmpeg，无法提取纯音频流；为保护屏幕隐私，已拒绝上传原始媒体文件。");

        progress?.Report(new AsrBatchProgress("extract", 8, 0, "正在提取轻量 16 kHz 单声道纯音频用于上传…"));
        string tmp = Path.Combine(Path.GetTempPath(), $"opencap_ds_{Guid.NewGuid():N}.m4a");
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in new[] { "-y", "-v", "error", "-i", mediaPath, "-vn", "-ac", "1", "-ar", "16000", "-c:a", "aac", "-b:a", "48k", tmp })
            proc.StartInfo.ArgumentList.Add(a);

        try
        {
            proc.Start();
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string err = await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                throw new InvalidOperationException($"FFmpeg 提取上传音轨失败：{err}");
            return tmp;
        }
        catch
        {
            try { if (!proc.HasExited) { proc.Kill(entireProcessTree: true); await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } } catch { }
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static async Task<DashScopeUploadPolicyData> GetUploadPolicyAsync(
        HttpClient http,
        string httpBase,
        string apiKey,
        string model,
        CancellationToken ct)
    {
        string url = $"{httpBase}/api/v1/uploads?action=getPolicy&model={Uri.EscapeDataString(model)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"获取 DashScope 上传凭证失败 ({(int)resp.StatusCode})：{body}");
        DashScopeUploadPolicyResponse? parsed = JsonSerializer.Deserialize(body, AsrChannelJsonContext.Default.DashScopeUploadPolicyResponse);
        if (parsed?.Data is null || string.IsNullOrWhiteSpace(parsed.Data.UploadHost) || string.IsNullOrWhiteSpace(parsed.Data.UploadDir))
            throw new InvalidOperationException($"DashScope 返回的上传凭证不完整：{body}");
        return parsed.Data;
    }

    private static async Task<string> UploadToTempOssAsync(
        HttpClient http,
        DashScopeUploadPolicyData policy,
        string filePath,
        CancellationToken ct)
    {
        string fileName = $"{Guid.NewGuid():N}{Path.GetExtension(filePath)}";
        string objectKey = $"{policy.UploadDir!.TrimEnd('/')}/{fileName}";
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var form = new MultipartFormDataContent();
        if (!string.IsNullOrEmpty(policy.OssAccessKeyId)) form.Add(new StringContent(policy.OssAccessKeyId), "OSSAccessKeyId");
        if (!string.IsNullOrEmpty(policy.Signature)) form.Add(new StringContent(policy.Signature), "Signature");
        if (!string.IsNullOrEmpty(policy.Policy)) form.Add(new StringContent(policy.Policy), "policy");
        if (!string.IsNullOrEmpty(policy.ObjectAcl)) form.Add(new StringContent(policy.ObjectAcl), "x-oss-object-acl");
        if (!string.IsNullOrEmpty(policy.ForbidOverwrite)) form.Add(new StringContent(policy.ForbidOverwrite), "x-oss-forbid-overwrite");
        form.Add(new StringContent(objectKey), "key");
        form.Add(new StringContent("200"), "success_action_status");
        var fileContent = new StreamContent(fs);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(GuessAudioMimeType(filePath));
        form.Add(fileContent, "file", fileName);

        using HttpResponseMessage resp = await http.PostAsync(policy.UploadHost!, form, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"上传音频至百炼临时 OSS 失败 ({(int)resp.StatusCode})：{err}");
        }
        return $"oss://{objectKey}";
    }

    private static async Task<string> SubmitAsyncTranscriptionTaskAsync(
        HttpClient http,
        string httpBase,
        string apiKey,
        string model,
        string fileUrl,
        AsrTranscriptionRequest request,
        bool usesTempOss,
        CancellationToken ct)
    {
        string? lang = !string.IsNullOrWhiteSpace(request.Language) && request.Language != "auto"
            ? request.Language
            : !string.IsNullOrWhiteSpace(request.Profile.Language) && request.Profile.Language != "auto"
                ? request.Profile.Language
                : null;

        var payloadObj = new DashScopeAsyncSubmitRequest
        {
            Model = model,
            Input = new DashScopeAsyncInput { FileUrls = [fileUrl] },
            Parameters = new DashScopeAsyncParameters
            {
                DiarizationEnabled = request.EnableDiarization && request.Profile.EnableDiarization,
                LanguageHints = lang is null ? null : [lang]
            }
        };

        string url = $"{httpBase}/api/v1/services/audio/asr/transcription";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payloadObj, AsrChannelJsonContext.Default.DashScopeAsyncSubmitRequest),
                Encoding.UTF8,
                "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Add("X-DashScope-Async", "enable");
        if (usesTempOss)
            req.Headers.Add("X-DashScope-OssResourceResolve", "enable");

        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"提交 DashScope 异步转写任务失败 ({(int)resp.StatusCode})：{body}");

        DashScopeTaskResponse? parsed = JsonSerializer.Deserialize(body, AsrChannelJsonContext.Default.DashScopeTaskResponse);
        string? taskId = parsed?.Output?.TaskId;
        if (string.IsNullOrWhiteSpace(taskId))
            throw new InvalidOperationException($"DashScope 未返回 task_id：{body}");
        return taskId;
    }

    private static async Task<DashScopeTaskResponse> PollTaskUntilDoneAsync(
        HttpClient http,
        string httpBase,
        string apiKey,
        string taskId,
        IProgress<AsrBatchProgress>? progress,
        CancellationToken ct)
    {
        string url = $"{httpBase}/api/v1/tasks/{Uri.EscapeDataString(taskId)}";
        int attempt = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMinutes(30))
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"查询 DashScope 任务状态失败 ({(int)resp.StatusCode})：{body}");

            DashScopeTaskResponse? parsed = JsonSerializer.Deserialize(body, AsrChannelJsonContext.Default.DashScopeTaskResponse);
            string status = parsed?.Output?.TaskStatus ?? "";
            if (string.Equals(status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
                return parsed!;
            if (string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "CANCELED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"DashScope 异步任务失败 ({status})：{parsed?.Output?.Message ?? parsed?.Message ?? body}");

            attempt++;
            double pct = Math.Min(90, 50 + attempt * 2.5);
            progress?.Report(new AsrBatchProgress("poll", pct, 0, $"云端转写任务执行中（{status} · 已等待 {sw.Elapsed.TotalSeconds:0}s）…"));
            int delayMs = attempt <= 4 ? 1500 : 3000;
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("DashScope 异步转写任务轮询超时（30 分钟）。");
    }

    private static string GuessAudioMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".mp3" => "audio/mpeg",
        ".m4a" or ".mp4" => "audio/mp4",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        _ => "application/octet-stream"
    };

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
