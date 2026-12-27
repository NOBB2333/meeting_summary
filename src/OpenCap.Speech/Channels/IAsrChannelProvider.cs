using OpenCap.Core.Simple;

namespace OpenCap.Speech.Channels;

public sealed record AsrWordTiming(string Text, long StartMs, long EndMs, float Confidence = 1f);

public sealed record AsrTranscriptSegment(
    string Id,
    long StartMs,
    long EndMs,
    string Text,
    bool IsFinal,
    string Speaker = "",
    string Track = "",
    IReadOnlyList<AsrWordTiming>? Words = null,
    float Confidence = 1f)
{
    public SimpleSegment ToSimpleSegment() => new()
    {
        Id = Id,
        StartMs = Math.Max(0, StartMs),
        EndMs = Math.Max(StartMs, EndMs),
        Speaker = Speaker,
        Text = Text
    };
}

public sealed record AsrBatchProgress(string Stage, double Percent, int SegmentCount, string Message = "");

public sealed record AsrChannelHealth(bool IsHealthy, string StatusMessage, long LatencyMs = 0, string? ErrorDetail = null);

public sealed record AsrTranscriptionRequest(
    AsrChannelProfile Profile,
    string ApiKey = "",
    string Language = "auto",
    string Hotwords = "",
    IReadOnlyList<(string Wrong, string Correct)>? Glossary = null,
    bool EnableDiarization = true,
    VadProfile VadProfile = VadProfile.MeetingRobust,
    bool PreferTenVad = true,
    string? LocalModelDirectory = null,
    string? PunctuationModelDirectory = null,
    string TrackName = "");

public interface ILiveAsrChannelSession : IAsyncDisposable
{
    AsrChannelKind Kind { get; }
    Task<IReadOnlyList<AsrTranscriptSegment>> Completion { get; }
    ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default);
    ValueTask CompleteInputAsync(CancellationToken cancellationToken = default);
    void Cancel();
}

public interface IAsrChannelProvider
{
    AsrChannelKind Kind { get; }
    string DisplayName { get; }
    AsrCapabilities Capabilities { get; }

    Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default);

    Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AsrTranscriptSegment>> TranscribeFileAsync(
        string mediaPath,
        AsrTranscriptionRequest request,
        IProgress<AsrBatchProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed class AsrChannelRegistry
{
    private readonly Dictionary<AsrChannelKind, IAsrChannelProvider> _providers = [];

    public IReadOnlyCollection<IAsrChannelProvider> All => _providers.Values;

    public AsrChannelRegistry Register(IAsrChannelProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providers[provider.Kind] = provider;
        return this;
    }

    public IAsrChannelProvider Get(AsrChannelKind kind)
        => _providers.TryGetValue(kind, out IAsrChannelProvider? provider)
            ? provider
            : throw new NotSupportedException($"未注册语音识别通道：{kind}");

    public bool TryGet(AsrChannelKind kind, out IAsrChannelProvider? provider)
        => _providers.TryGetValue(kind, out provider);

    public static AsrChannelRegistry CreateDefault()
        => new AsrChannelRegistry()
            .Register(new LocalFlagshipAsrChannelProvider())
            .Register(new LocalStreamingAsrChannelProvider())
            .Register(new OpenAiCompatibleAsrProvider())
            .Register(new AlibabaDashScopeAsrProvider())
            .Register(new VolcengineDoubaoAsrProvider())
            .Register(new DeepgramAsrProvider());
}
