using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using OpenCap.Core.Meetings;
using OpenCap.Core.Recording;
using OpenCap.Storage.Meetings;
using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>The explicitly requested local review and its private PCM evidence destination.</summary>
public sealed record LiveReviewOptions(InstalledOfflineModel Model, string EvidencePath, string Language = "auto",
    bool PunctuationRequested = false, InstalledPunctuationModel? PunctuationModel = null,
    long EvidenceQuotaBytes = 2L * 1024 * 1024 * 1024, string? MediaDestination = null, string? SourceName = null,
    string? StreamingModelId = null, string? StreamingModelSha256 = null, string RequestedRecognitionMode = "online",
    SharedOfflineInferenceScheduler? SharedScheduler = null);

public sealed record LiveTranscriptionOptions(LiveReviewOptions? Review = null, bool PunctuationRequested = false,
    InstalledPunctuationModel? PunctuationModel = null, string Hotwords = "");

internal sealed record LiveReviewOutcome(long Id, long SourceRevision, string? Text, string? Error,
    long? OffsetBytes, int? Samples, string? PcmSha256, long QueueMilliseconds, long ProcessingMilliseconds,
    string? PcmFileName = null);
internal sealed record LiveReviewFinalization(bool Verified, RecordedLiveReviewFile[] PcmFiles, string? Error,
    RecordedLiveReviewFile? RecoveryJournal);

/// <summary>
/// The sole worker owns the model and private evidence file. The capture and streaming workers
/// never wait for queue capacity. A failed or full queue leaves the original sentence intact.
/// </summary>
internal sealed class LiveSentenceReviewWorker : IDisposable
{
    public const int MaximumPendingSentences = 8;
    public const int MaximumSentenceSamples = 30 * 16_000;
    public const long EvidenceChunkBytes = 128L * 1024 * 1024;
    public const long MaximumEvidenceBytes = 8L * 1024 * 1024 * 1024;
    private const long MaximumJournalBytes = 64L * 1024 * 1024;
    private sealed record Job(LiveTranscriptionUpdate Source, float[] Samples, long QueuedAt);

    private readonly BlockingCollection<Job> _jobs = new(MaximumPendingSentences);
    private readonly ConcurrentQueue<LiveReviewOutcome> _outcomes = new();
    private readonly CancellationTokenSource _cancellation = new();
    private FileStream _evidence;
    private readonly FileStream _journal;
    private readonly string _journalPath;
    private readonly OfflineReviewModel? _model;
    private readonly SharedOfflineInferenceScheduler? _sharedScheduler;
    private readonly Task<LiveReviewFinalization> _completion;
    private readonly long _quota;
    private string _currentPath;
    private int _closed;
    private long _submittedCount;
    private long _completedCount;
    private long _failedCount;
    private long _cancelledCount;
    private long _droppedCount;
    private long _totalQueueMs;
    private long _totalProcessingMs;

    public long SubmittedCount => Interlocked.Read(ref _submittedCount);
    public long CompletedCount => Interlocked.Read(ref _completedCount);
    public long FailedCount => Interlocked.Read(ref _failedCount);
    public long CancelledCount => Interlocked.Read(ref _cancelledCount);
    public long DroppedCount => Interlocked.Read(ref _droppedCount);
    public long TotalQueueMilliseconds => Interlocked.Read(ref _totalQueueMs);
    public long TotalProcessingMilliseconds => Interlocked.Read(ref _totalProcessingMs);

    private LiveSentenceReviewWorker(OfflineReviewModel? model, SharedOfflineInferenceScheduler? sharedScheduler,
        FileStream evidence, FileStream journal, string evidencePath, LiveReviewOptions options)
    {
        _model = model;
        _sharedScheduler = sharedScheduler;
        _evidence = evidence;
        _journal = journal;
        _journalPath = evidencePath + ".journal.jsonl";
        EvidencePath = evidencePath;
        _currentPath = ChunkPath(evidencePath, 0);
        _quota = options.EvidenceQuotaBytes;
        try
        {
            AppendJournal(json =>
            {
                json.WriteString("kind", "live_review_recovery_v1");
                json.WriteString("source", options.SourceName);
                json.WriteString("media_destination", options.MediaDestination);
                json.WriteString("session_id", Path.GetFileName(evidencePath));
                json.WriteString("streaming_model_id", options.StreamingModelId);
                json.WriteString("streaming_model_sha256", options.StreamingModelSha256);
                json.WriteString("requested_mode", options.RequestedRecognitionMode);
                json.WriteString("requested_language", options.Language);
                json.WriteBoolean("punctuation_requested", options.PunctuationRequested);
                json.WriteString("review_punctuation_effective", PunctuationEffective);
                json.WriteString("streaming_punctuation_effective", StreamingPunctuationEffective);
                json.WriteString("punctuation_model_sha256", PunctuationModelSha256);
                json.WriteString("model_id", Identity.ModelId);
                json.WriteString("model_sha256", Identity.Sha256);
                json.WriteString("tokens_sha256", Identity.TokensSha256);
                json.WriteNumber("pcm_sample_rate", 16_000);
                json.WriteNumber("quota_bytes", _quota);
            });
            _completion = Task.Factory.StartNew(Consume, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch { _jobs.Dispose(); _cancellation.Dispose(); throw; }
    }

    public string EvidencePath { get; }
    public OfflineModelIdentity Identity => _sharedScheduler is not null ? _sharedScheduler.Identity : _model!.Identity;
    public string PunctuationEffective => _sharedScheduler is not null ? _sharedScheduler.PunctuationEffective : _model!.PunctuationEffective;
    public string? PunctuationModelSha256 => _sharedScheduler is not null ? _sharedScheduler.PunctuationModelSha256 : _model!.PunctuationModelSha256;
    public string StreamingPunctuationEffective => _sharedScheduler is not null ? _sharedScheduler.StreamingPunctuationEffective : _model!.StreamingPunctuationEffective;
    public string PunctuateOnline(string text) => _sharedScheduler is not null
        ? _sharedScheduler.PunctuateText(text, _cancellation.Token)
        : _model!.PunctuateOnline(text, _cancellation.Token);
    public Task<LiveReviewFinalization> Completion => _completion;

    public static Task<LiveSentenceReviewWorker> CreateAsync(LiveReviewOptions options, CancellationToken token)
        => Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.Language is not ("auto" or "zh" or "en")) throw new ArgumentException("复核语言无效。", nameof(options));
            if (options.EvidenceQuotaBytes is < 64L * 1024 * 1024 or > MaximumEvidenceBytes)
                throw new ArgumentOutOfRangeException(nameof(options), "复核 PCM 配额须为 64 MiB 至 8 GiB。");
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("当前平台无法记录小端 PCM 复核证据。");
            string path = Path.GetFullPath(options.EvidencePath);
            OfflineReviewModel? model = null;
            FileStream? evidence = null;
            FileStream? journal = null;
            try
            {
                if (options.SharedScheduler is null)
                    model = new OfflineReviewModel(options, token);
                token.ThrowIfCancellationRequested();
                evidence = CreatePrivateFile(ChunkPath(path, 0));
                journal = CreatePrivateFile(path + ".journal.jsonl");
                var result = new LiveSentenceReviewWorker(model, options.SharedScheduler, evidence, journal, path, options);
                model = null; evidence = null; journal = null;
                return result;
            }
            finally { journal?.Dispose(); evidence?.Dispose(); model?.Dispose(); }
        }, token);

    private static string ChunkPath(string prefix, int index) => $"{prefix}.{index:D4}.pcm";

    private void AppendJournal(Action<Utf8JsonWriter> write)
    {
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject(); write(json); json.WriteEndObject(); json.Flush();
        }
        if (_journal.Length > MaximumJournalBytes - bytes.Length - 1) throw new IOException("复核恢复日志达到 64 MiB 上限。");
        _journal.Write(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
        _journal.WriteByte((byte)'\n');
        _journal.Flush(flushToDisk: true);
    }

    private void JournalInput(Job job, string file, long offset, string hash)
        => AppendJournal(json =>
        {
            json.WriteString("kind", "sentence_input");
            json.WriteNumber("segment_id", job.Source.Id);
            json.WriteNumber("source_revision", job.Source.Revision);
            json.WriteNumber("start_sample_48000", job.Source.StartSample);
            json.WriteNumber("end_sample_48000", job.Source.EndSample);
            json.WriteString("original_text", job.Source.Text);
            json.WriteString("pcm_file", file);
            json.WriteNumber("offset_bytes", offset);
            json.WriteNumber("pcm_samples", job.Samples.Length);
            json.WriteString("pcm_sha256", hash);
        });

    private void JournalResult(Job job, string? text, string? error)
        => AppendJournal(json =>
        {
            json.WriteString("kind", "sentence_result");
            json.WriteNumber("segment_id", job.Source.Id);
            json.WriteNumber("source_revision", job.Source.Revision);
            json.WriteString("candidate", text);
            json.WriteString("error", error);
            json.WriteString("state", "unverified_candidate");
        });
    private static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity user = WindowsIdentity.GetCurrent();
            SecurityIdentifier owner = user.User ?? throw new IOException("无法确定复核暂存的当前用户。");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(owner);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write,
                FileShare.Read, 64 * 1024, FileOptions.SequentialScan, security);
        }
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Read,
            BufferSize = 64 * 1024, Options = FileOptions.SequentialScan,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    public bool TrySubmit(LiveTranscriptionUpdate source, float[] samples)
    {
        if (samples.Length is < 1 or > MaximumSentenceSamples || Volatile.Read(ref _closed) != 0)
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }
        try
        {
            bool added = _jobs.TryAdd(new Job(source, samples, Stopwatch.GetTimestamp()));
            if (added) Interlocked.Increment(ref _submittedCount);
            else Interlocked.Increment(ref _droppedCount);
            return added;
        }
        catch (InvalidOperationException)
        {
            Interlocked.Increment(ref _droppedCount);
            return false;
        }
    }

    public bool TryTake(out LiveReviewOutcome? outcome) => _outcomes.TryDequeue(out outcome);
    public void Complete() { if (Interlocked.Exchange(ref _closed, 1) == 0) _jobs.CompleteAdding(); }
    public void Cancel()
    {
        try { _cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
        Complete();
    }

    private LiveReviewFinalization Consume()
    {
        string? failure = null;
        var files = new List<RecordedLiveReviewFile>();
        RecordedLiveReviewFile? journalEvidence = null;
        IncrementalHash expectedEvidence = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        int chunkIndex = 0;
        bool evidenceOpen = true;
        void CloseChunk()
        {
            if (!evidenceOpen) return;
            _evidence.Flush(flushToDisk: true);
            long length = _evidence.Length;
            if (length == 0)
            {
                _evidence.Dispose(); evidenceOpen = false;
                File.Delete(_currentPath);
                return;
            }
            using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(_currentPath);
            MediaFingerprint fingerprint = source.Fingerprint();
            string expectedHash = Convert.ToHexStringLower(expectedEvidence.GetHashAndReset());
            if (fingerprint.SizeBytes != length || length > EvidenceChunkBytes
                || !string.Equals(expectedHash, fingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("复核 PCM 证据与送入识别器的音频不一致。");
            files.Add(new RecordedLiveReviewFile(Path.GetFileName(_currentPath), fingerprint.Sha256, length));
            _evidence.Dispose(); evidenceOpen = false;
        }
        try
        {
            foreach (Job job in _jobs.GetConsumingEnumerable())
            {
                long started = Stopwatch.GetTimestamp();
                long queueMs = (long)Stopwatch.GetElapsedTime(job.QueuedAt, started).TotalMilliseconds;
                long? savedOffset = null;
                string? savedHash = null, savedFile = null;
                try
                {
                    _cancellation.Token.ThrowIfCancellationRequested();
                    if (job.Source.Text.Length > 20_000 || _journal.Length > MaximumJournalBytes - 512 * 1024)
                    {
                        Interlocked.Increment(ref _failedCount);
                        _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, null, "句段过长或复核恢复日志已满", null, null, null, queueMs, 0));
                        continue;
                    }
                    long size = checked((long)job.Samples.Length * sizeof(float));
                    if (totalBytes > _quota - size)
                    {
                        Interlocked.Increment(ref _failedCount);
                        _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, null, "复核 PCM 已达到所选磁盘配额", null, null, null, queueMs, 0));
                        continue;
                    }
                    if (_evidence.Position > EvidenceChunkBytes - size)
                    {
                        CloseChunk();
                        expectedEvidence.Dispose();
                        expectedEvidence = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        _currentPath = ChunkPath(EvidencePath, ++chunkIndex);
                        _evidence = CreatePrivateFile(_currentPath);
                        evidenceOpen = true;
                    }
                    if (job.Samples.Any(value => !float.IsFinite(value))) throw new InvalidDataException("复核音频包含非有限采样。");
                    ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(job.Samples.AsSpan());
                    string pcmHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    long offset = _evidence.Position;
                    _evidence.Write(bytes);
                    _evidence.Flush(flushToDisk: true);
                    expectedEvidence.AppendData(bytes);
                    totalBytes = checked(totalBytes + size);
                    savedOffset = offset; savedHash = pcmHash; savedFile = Path.GetFileName(_currentPath);
                    JournalInput(job, savedFile, offset, pcmHash);
                    string text;
                    if (_sharedScheduler is not null)
                    {
                        // Borrowed call awaits the worker completion unconditionally (never WaitAsync short-circuit),
                        // so job.Samples is untouched until this line returns and finally clears it safely.
                        text = _sharedScheduler.RecognizeBorrowedAsync(job.Samples, _cancellation.Token)
                            .GetAwaiter().GetResult();
                        if (string.IsNullOrWhiteSpace(text) || text.Length > 20_000)
                            throw new InvalidDataException("复核未返回有效文字。");
                    }
                    else
                    {
                        text = _model!.Recognize(job.Samples, _cancellation.Token);
                    }
                    _cancellation.Token.ThrowIfCancellationRequested();
                    long procMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    JournalResult(job, text, null);
                    Interlocked.Increment(ref _completedCount);
                    Interlocked.Add(ref _totalQueueMs, queueMs);
                    Interlocked.Add(ref _totalProcessingMs, procMs);
                    _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, text, null, offset, job.Samples.Length, pcmHash,
                        queueMs, procMs, Path.GetFileName(_currentPath)));
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _cancelledCount);
                    if (savedOffset is not null) { try { JournalResult(job, null, "cancelled"); } catch (IOException) { } }
                    _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, null, "复核已取消", savedOffset,
                        savedOffset is null ? null : job.Samples.Length, savedHash,
                        queueMs, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, savedFile));
                }
                catch (Exception error)
                {
                    Interlocked.Increment(ref _failedCount);
                    if (savedOffset is not null) { try { JournalResult(job, null, error.Message); } catch (IOException) { } }
                    _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, null, error.Message, savedOffset,
                        savedOffset is null ? null : job.Samples.Length, savedHash,
                        queueMs, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, savedFile));
                    if (error is IOException or UnauthorizedAccessException) { failure = error.Message; _cancellation.Cancel(); }
                }
                finally { Array.Clear(job.Samples); }
            }
            CloseChunk();
            if (!_cancellation.IsCancellationRequested && failure is null)
            {
                if (_sharedScheduler is not null)
                {
                    if (!_sharedScheduler.VerifyFilesAfterUse(_cancellation.Token))
                        throw new IOException("共享复核模型在使用期间发生变化或已释放。");
                }
                else
                {
                    _model?.VerifyAfterUse(_cancellation.Token);
                }
            }
            AppendJournal(json =>
            {
                json.WriteString("kind", "worker_finished");
                json.WriteBoolean("model_and_pcm_verified", failure is null && !_cancellation.IsCancellationRequested);
                json.WriteBoolean("recording_source_verified", false);
            });
            using (ReadOnlyMediaSession journal = ReadOnlyMediaFile.OpenSession(_journalPath))
            {
                MediaFingerprint hash = journal.Fingerprint();
                journalEvidence = new RecordedLiveReviewFile(Path.GetFileName(_journalPath), hash.Sha256, hash.SizeBytes);
            }
        }
        catch (Exception error) { failure ??= error.Message; }
        finally
        {
            while (_jobs.TryTake(out Job? job))
            {
                Array.Clear(job.Samples);
                Interlocked.Increment(ref _cancelledCount);
                _outcomes.Enqueue(new(job.Source.Id, job.Source.Revision, null, "复核工作未完成", null, null, null, 0, 0));
            }
            try { if (evidenceOpen) _evidence.Dispose(); } catch (Exception error) { failure ??= error.Message; }
            if (journalEvidence is null)
            {
                try
                {
                    _journal.Flush(flushToDisk: true);
                    using ReadOnlyMediaSession journal = ReadOnlyMediaFile.OpenSession(_journalPath);
                    MediaFingerprint hash = journal.Fingerprint();
                    journalEvidence = new RecordedLiveReviewFile(Path.GetFileName(_journalPath), hash.Sha256, hash.SizeBytes);
                }
                catch (Exception error) { failure ??= error.Message; }
            }
            try { _journal.Dispose(); } catch (Exception error) { failure ??= error.Message; }
            expectedEvidence.Dispose();
            try { _model?.Dispose(); } catch (Exception error) { failure ??= error.Message; }
        }
        return new LiveReviewFinalization(failure is null && !_cancellation.IsCancellationRequested,
            files.ToArray(), failure ?? (_cancellation.IsCancellationRequested ? "复核已取消，候选结果未核验。" : null), journalEvidence);
    }

    public void Dispose()
    {
        if (!_completion.IsCompleted) { Cancel(); return; }
        _jobs.Dispose(); _cancellation.Dispose();
    }
}

internal sealed class OfflineReviewModel : IDisposable
{
    private readonly string _directory;
    private readonly OfflineModelKind _kind;
    private readonly OfflineRecognizer _recognizer;
    private readonly ReadOnlyMediaSession _weights;
    private readonly ReadOnlyMediaSession? _tokens;
    private readonly VerifiedOfflinePunctuationSession? _punctuation;
    private readonly object _punctuationGate = new();
    private bool _disposed;
    public OfflineModelIdentity Identity { get; }
    public string PunctuationEffective { get; }
    public string StreamingPunctuationEffective { get; }
    public string? PunctuationModelSha256 => _punctuation is null ? null : OfflinePunctuation.ModelHash;

    public OfflineReviewModel(LiveReviewOptions options, CancellationToken token)
    {
        _directory = Path.GetFullPath(options.Model.Directory);
        _kind = OfflineModelValidation.Verify(_directory, includeVad: false, token);
        if (options.Model.Kind is { } expected && expected != _kind) throw new InvalidDataException("所选复核模型与实际文件不一致。");
        Identity = OfflineModelValidation.Inspect(_directory, _kind, token);
        ReadOnlyMediaSession? weights = null, tokens = null;
        OfflineRecognizer? recognizer = null;
        VerifiedOfflinePunctuationSession? punctuation = null;
        try
        {
            (weights, tokens) = OfflineModelRuntime.OpenTrackedFiles(_directory, _kind);
            OfflineRecognizerConfig config = OfflineModelRuntime.CreateConfig(_directory, _kind, options.Language,
                OfflineModelRuntime.ResolveThreads(_kind, null, strictSingleThread: false));
            recognizer = new OfflineRecognizer(config);
            bool nativePunct = OfflineModelRuntime.HasNativePunctuation(_kind);
            if (!nativePunct && options.PunctuationRequested && options.PunctuationModel is not null)
            {
                try { punctuation = new VerifiedOfflinePunctuationSession(options.PunctuationModel.Directory, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception) { punctuation = null; }
            }
            if (OfflineModelValidation.Verify(_directory, includeVad: false, token) != _kind)
                throw new IOException("复核模型在加载期间发生变化。");
            weights.VerifyUnchanged(); tokens?.VerifyUnchanged();
            _weights = weights; weights = null;
            _tokens = tokens; tokens = null;
            _recognizer = recognizer; recognizer = null;
            _punctuation = punctuation; punctuation = null;
            PunctuationEffective = nativePunct ? "model_native"
                : _punctuation is not null ? "ct_transformer"
                : options.PunctuationRequested ? "unavailable" : "disabled";
            StreamingPunctuationEffective = _punctuation is not null ? "ct_transformer"
                : options.PunctuationRequested ? "unavailable" : "disabled";
        }
        finally { punctuation?.Dispose(); recognizer?.Dispose(); tokens?.Dispose(); weights?.Dispose(); }
    }

    public string Recognize(float[] samples, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _weights.VerifyUnchanged(); _tokens?.VerifyUnchanged();
        using var stream = _recognizer.CreateStream();
        if (_kind == OfflineModelKind.FireRedAsr2Ctc)
        {
            const int pad = 3_200; // 200 ms @ 16 kHz
            float[] padded = new float[samples.Length + pad * 2];
            samples.CopyTo(padded, pad);
            stream.AcceptWaveform(16_000, padded);
            Array.Clear(padded);
        }
        else
        {
            stream.AcceptWaveform(16_000, samples);
        }
        _recognizer.Decode(stream);
        token.ThrowIfCancellationRequested();
        string text = SharedOfflineInferenceScheduler.StripControlTokens((stream.Result.Text ?? "").Trim());
        if (string.IsNullOrWhiteSpace(text) || text.Length > 20_000) throw new InvalidDataException("复核未返回有效文字。");
        if (_punctuation is not null && !OfflineModelRuntime.HasNativePunctuation(_kind))
            lock (_punctuationGate) text = SharedOfflineInferenceScheduler.StripControlTokens(_punctuation.Restore(text, token));
        _weights.VerifyUnchanged(); _tokens?.VerifyUnchanged();
        return text;
    }

    public string PunctuateOnline(string text, CancellationToken token)
    {
        if (_punctuation is null) return text;
        lock (_punctuationGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            string result = _punctuation.Restore(text, token);
            // A failed verification cannot modify the streaming original.
            _punctuation.VerifyUnchanged(token);
            return result;
        }
    }

    public void VerifyAfterUse(CancellationToken token)
    {
        _weights.VerifyUnchanged(); _tokens?.VerifyUnchanged();
        if (OfflineModelValidation.Verify(_directory, includeVad: false, token) != _kind)
            throw new IOException("复核模型在使用期间发生变化。");
        lock (_punctuationGate) _punctuation?.VerifyUnchanged(token);
    }

    public void Dispose()
    {
        // Cancellation can finish the review worker while the streaming thread is
        // still restoring punctuation. Never release the shared native handle there.
        lock (_punctuationGate)
        {
            if (_disposed) return;
            _disposed = true;
            _punctuation?.Dispose();
        }
        _recognizer.Dispose(); _tokens?.Dispose(); _weights.Dispose();
    }
}
