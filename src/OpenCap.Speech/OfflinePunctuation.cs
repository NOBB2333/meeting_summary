using System.Security.Cryptography;
using System.Text;
using OpenCap.Core;
using OpenCap.Core.Meetings;
using OpenCap.Storage.Meetings;
using SherpaOfflinePunctuation = SherpaOnnx.OfflinePunctuation;
using SherpaOfflinePunctuationConfig = SherpaOnnx.OfflinePunctuationConfig;

namespace OpenCap.Speech;

public sealed record InstalledPunctuationModel(string DisplayName, string Directory);

/// <summary>Runs the known local CT-Transformer and only inserts punctuation into the original text.</summary>
public static class OfflinePunctuation
{
    private const string ModelName = "model.int8.onnx";
    private const long ModelSize = 75_519_198;
    public const string ModelHash = "65a3fb9f5ad7bfb96bf69e0dc4481df97f6ee60513c1d94ce981ba6effd524b1";
    private static readonly VerifiedModelFile[] Files =
    [new(ModelName, ModelSize, ModelHash, "https://huggingface.co/lorneluo/sherpa-onnx-punct-ct-transformer-zh-en-vocab272727-2024-04-12-int8/resolve/fc2be466e3c11927b306a31cdee23c9c38da44cc/model.int8.onnx")];

    public static IReadOnlyList<InstalledPunctuationModel> FindKnownLocations()
    {
        var roots = new List<(string Path, string Label)>();
        InstalledOnlineModelCatalog.AddCurrentAndDevelopmentRoots(roots);
        string? configured = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Add((configured, "自定义"));
        if (OperatingSystem.IsMacOS())
        {
            string support = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(support))
            {
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap-Dev", "models"), "旧版缓存"));
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap", "models"), "旧版"));
            }
        }
        var found = new List<InstalledPunctuationModel>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach ((string root, string label) in roots)
        {
            try
            {
                string directory = Path.GetFullPath(Path.Combine(root, "punctuation"));
                if (seen.Add(directory) && File.Exists(Path.Combine(directory, ModelName)))
                    found.Add(new InstalledPunctuationModel("本地中英标点 · " + label + "（使用时校验）", directory));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return found;
    }

    public static async Task<(InstalledPunctuationModel Model, string? Warning)> InstallAsync(string root,
        IProgress<ModelInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? warning = await VerifiedModelInstaller.InstallAsync(root, "punctuation", Files, VerifyDirectory, progress, cancellationToken).ConfigureAwait(false);
        return (new InstalledPunctuationModel("本地中英标点 · 本地", Path.Combine(Path.GetFullPath(root), "punctuation")), warning);
    }

    public static Task<IReadOnlyList<PunctuationSuggestion>> SuggestAsync(Transcript transcript, InstalledPunctuationModel model,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Suggest(transcript, model, progress, cancellationToken), cancellationToken);

    private static IReadOnlyList<PunctuationSuggestion> Suggest(Transcript transcript, InstalledPunctuationModel model,
        IProgress<string>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(model);
        if (transcript.Correction is not null) throw new InvalidDataException("逐字稿存在全文校正版本，请先处理该版本。");
        TranscriptSegment[] eligible = transcript.Segments.Where(segment => segment.IsConfirmed && !string.IsNullOrWhiteSpace(segment.Text)).ToArray();
        if (eligible.Length == 0) throw new InvalidDataException("没有可恢复标点的已确认句段。");
        if (eligible.Length > 100_000 || transcript.Segments.GroupBy(segment => segment.Id).Any(group => group.Count() != 1)
            || eligible.Any(segment => segment.Text.Length > 100_000)) throw new InvalidDataException("句段编号重复或数量、长度超过限制。");
        string path = Path.Combine(Path.GetFullPath(model.Directory), ModelName);
        progress?.Report("正在校验并加载本地标点模型…");
        using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(path);
        MediaFingerprint fingerprint = Verify(source, token);
        using var punctuator = new ManagedOfflinePunctuation(path);
        if (source.Fingerprint(token) != fingerprint) throw new IOException("标点模型在加载期间发生变化。");
        var suggestions = new List<PunctuationSuggestion>();
        for (int index = 0; index < eligible.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            TranscriptSegment segment = eligible[index];
            string result = PunctuationProjection.Restore(segment.Text, punctuator.Predict, token);
            if (!PunctuationInvariant.PreservesContent(segment.Text, result)) throw new InvalidDataException("标点模型结果改变了原有文字。");
            if (result != segment.Text)
                suggestions.Add(new PunctuationSuggestion(new TranscriptSegmentVersion(segment.Id, segment.Revision, segment.StartMs, segment.EndMs, segment.Text), result));
            if (index % 20 == 0 || index == eligible.Length - 1) progress?.Report($"本地恢复标点：{index + 1}/{eligible.Length} 句。");
        }
        if (source.Fingerprint(token) != fingerprint) throw new IOException("标点模型在处理期间发生变化。");
        return suggestions;
    }

    private static void VerifyDirectory(string directory, CancellationToken token)
    {
        using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(Path.Combine(directory, ModelName));
        _ = Verify(source, token);
    }

    internal static MediaFingerprint Verify(ReadOnlyMediaSession source, CancellationToken token)
    {
        MediaFingerprint fingerprint = source.Fingerprint(token);
        if (fingerprint.SizeBytes != ModelSize
            || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fingerprint.Sha256), Convert.FromHexString(ModelHash)))
            throw new InvalidDataException("本地标点模型大小或哈希不匹配。");
        return fingerprint;
    }
}

/// <summary>One checked CT model shared by all sentences of a file recognition run.</summary>
internal sealed class VerifiedOfflinePunctuationSession : IDisposable
{
    private readonly ReadOnlyMediaSession _source;
    private readonly ManagedOfflinePunctuation _punctuator;
    private readonly MediaFingerprint _fingerprint;

    public VerifiedOfflinePunctuationSession(string directory, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string path = Path.Combine(Path.GetFullPath(directory), "model.int8.onnx");
        _source = ReadOnlyMediaFile.OpenSession(path);
        ManagedOfflinePunctuation? punctuator = null;
        try
        {
            _fingerprint = OfflinePunctuation.Verify(_source, token);
            punctuator = new ManagedOfflinePunctuation(path);
            if (_source.Fingerprint(token) != _fingerprint)
                throw new IOException("标点模型在加载期间发生变化。");
            _punctuator = punctuator;
        }
        catch
        {
            punctuator?.Dispose();
            _source.Dispose();
            throw;
        }
    }

    public string Restore(string text, CancellationToken token)
        => PunctuationProjection.Restore(text, _punctuator.Predict, token);

    public void VerifyUnchanged(CancellationToken token)
    {
        if (_source.Fingerprint(token) != _fingerprint)
            throw new IOException("标点模型在识别期间发生变化。");
    }

    public void Dispose()
    {
        _punctuator.Dispose();
        _source.Dispose();
    }
}

/// <summary>Projects only model-predicted marks onto exactly the original text.</summary>
public static class PunctuationProjection
{
    public static string Restore(string text, Func<string, string> predict, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(predict);
        if (text.Contains('\0') || !PunctuationInvariant.PreservesContent(text, text))
            throw new InvalidDataException("原文字包含无效字符，不能恢复标点。");
        var output = new StringBuilder(text.Length);
        var span = new StringBuilder();
        int count = 0;
        void Flush(bool followedByMore)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string input = span.ToString();
            span.Clear();
            count = 0;
            if (string.IsNullOrWhiteSpace(input)) { output.Append(input); return; }
            string predicted = predict(input);
            string restored = Project(input, predicted) ?? input;
            if (followedByMore)
            {
                int end = restored.Length;
                while (end > 0 && char.IsWhiteSpace(restored[end - 1])) end--;
                int mark = end;
                while (mark > 0 && !char.IsSurrogate(restored[mark - 1])
                    && PunctuationInvariant.IsPunctuation(new Rune(restored[mark - 1]))) mark--;
                if (mark < end) restored = restored[..mark] + restored[end..];
            }
            output.Append(restored);
        }
        foreach (Rune rune in text.EnumerateRunes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PunctuationInvariant.IsPunctuation(rune))
            {
                Flush(followedByMore: true);
                output.Append(rune.ToString());
            }
            else
            {
                if (count >= 180) Flush(followedByMore: true);
                span.Append(rune.ToString());
                count++;
            }
        }
        Flush(followedByMore: false);
        string result = output.ToString();
        return PunctuationInvariant.PreservesContent(text, result) ? result : text;
    }

    private static string? Project(string input, string predicted)
    {
        Rune[] content = input.EnumerateRunes().Where(rune => !Rune.IsWhiteSpace(rune)).ToArray();
        var marks = new StringBuilder[content.Length + 1];
        int at = 0;
        foreach (Rune rune in predicted.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) continue;
            if (PunctuationInvariant.IsPunctuation(rune))
            {
                if (at == 0) return null;
                (marks[at] ??= new StringBuilder()).Append(rune.ToString());
            }
            else
            {
                if (at >= content.Length || content[at] != rune) return null;
                at++;
            }
        }
        if (at != content.Length) return null;
        var result = new StringBuilder(input.Length + predicted.Length);
        at = 0;
        foreach (Rune rune in input.EnumerateRunes())
        {
            result.Append(rune.ToString());
            if (!Rune.IsWhiteSpace(rune)) { at++; if (marks[at] is { } value) result.Append(value); }
        }
        return result.ToString();
    }
}

internal sealed class ManagedOfflinePunctuation : IDisposable
{
    private readonly SherpaOfflinePunctuation _punctuator;
    private bool _disposed;

    public ManagedOfflinePunctuation(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到本地标点模型文件。", path);
        var config = new SherpaOfflinePunctuationConfig();
        config.Model.CtTransformer = path;
        config.Model.NumThreads = 1;
        config.Model.Provider = "cpu";
        _punctuator = new SherpaOfflinePunctuation(config);
    }

    public string Predict(string input)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string result = _punctuator.AddPunct(input) ?? throw new InvalidDataException("本地标点模型未返回结果。");
        if (Encoding.UTF8.GetByteCount(result) > 8192) throw new InvalidDataException("本地标点结果过长。");
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _punctuator.Dispose();
    }
}
