using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenCap.Core.Simple;

/// <summary>One persisted speaker voiceprint profile (L2-normalized CAM++ / ERes2Net embedding).</summary>
public sealed class VoiceprintProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "";
    public float[] Embedding { get; set; } = [];
    public int SampleCount { get; set; } = 1;
    public string ModelId { get; set; } = "";
    public string ModelSha256 { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// Local-first persistent Voiceprint Library (音色库) stored in <c>voiceprints.json</c>.
/// Once a speaker's voice is enrolled (via 5s mic sample, audio file, or 1-click from any meeting speaker),
/// future live recordings and batch file transcriptions automatically recognize them by name.
/// </summary>
public sealed class VoiceprintLibrary
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<VoiceprintProfile> _profiles = [];

    public VoiceprintLibrary(string? customPath = null)
    {
        _path = string.IsNullOrWhiteSpace(customPath) ? DefaultPath : Path.GetFullPath(customPath);
        Load();
    }

    public static string DefaultPath => Path.Combine(AppSettings.SettingsDirectory, "voiceprints.json");
    public string FilePath => _path;

    public IReadOnlyList<VoiceprintProfile> GetSnapshot()
    {
        lock (_gate)
        {
            return _profiles.Select(p => new VoiceprintProfile
            {
                Id = p.Id,
                Name = p.Name,
                Embedding = p.Embedding.ToArray(),
                SampleCount = p.SampleCount,
                ModelId = p.ModelId,
                ModelSha256 = p.ModelSha256,
                Note = p.Note,
                CreatedAt = p.CreatedAt,
                UpdatedAt = p.UpdatedAt
            }).ToArray();
        }
    }

    private static readonly ConcurrentDictionary<string, (long Size, DateTime WriteUtc, string Sha256)> ModelHashCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Computes and caches a model file's SHA-256 keyed by full path, size, and mtime UTC.</summary>
    public static string ComputeFileSha256Cached(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
        try
        {
            string full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            if (ModelHashCache.TryGetValue(full, out var cached)
                && cached.Size == info.Length && cached.WriteUtc == info.LastWriteTimeUtc)
                return cached.Sha256;
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] digest = SHA256.HashData(fs);
            string hex = Convert.ToHexStringLower(digest);
            ModelHashCache[full] = (info.Length, info.LastWriteTimeUtc, hex);
            return hex;
        }
        catch { return ""; }
    }

    public static bool IsModelCompatible(string? profileModelId, string? queryModelId)
    {
        bool pEmpty = string.IsNullOrWhiteSpace(profileModelId);
        bool qEmpty = string.IsNullOrWhiteSpace(queryModelId);
        // Never allow unknown-source profiles to silently blend or match against known models.
        if (pEmpty && qEmpty) return true;
        if (pEmpty || qEmpty) return false;
        return string.Equals(profileModelId!.Trim(), queryModelId!.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsModelIdentityCompatible(string? profileModelId, string? profileSha256, string? queryModelId, string? querySha256)
    {
        if (!string.IsNullOrWhiteSpace(querySha256))
        {
            if (string.IsNullOrWhiteSpace(profileSha256)) return false;
            return string.Equals(profileSha256.Trim(), querySha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        if (!string.IsNullOrWhiteSpace(profileSha256) && !string.IsNullOrWhiteSpace(queryModelId))
            return IsModelCompatible(profileModelId, queryModelId);
        return IsModelCompatible(profileModelId, queryModelId);
    }

    public VoiceprintProfile EnrollOrUpdate(string name, float[] rawEmbedding, string modelId = "", string note = "", string modelSha256 = "")
    {
        string cleanName = (name ?? "").Trim();
        if (string.IsNullOrEmpty(cleanName))
            throw new ArgumentException("说话人名称不能为空。", nameof(name));
        if (rawEmbedding is null || rawEmbedding.Length < 32)
            throw new ArgumentException("声纹特征向量无效或语音过短。", nameof(rawEmbedding));

        float[] vec = rawEmbedding.ToArray();
        if (!Normalize(vec))
            throw new InvalidDataException("音频能量不足，无法提取有效声纹。");

        lock (_gate)
        {
            VoiceprintProfile? existing = _profiles.FirstOrDefault(p =>
                string.Equals(p.Name, cleanName, StringComparison.OrdinalIgnoreCase));

            bool sameModel = existing is not null
                && existing.Embedding.Length == vec.Length
                && IsModelIdentityCompatible(
                    existing.ModelId,
                    existing.ModelSha256,
                    string.IsNullOrWhiteSpace(modelId) ? existing.ModelId : modelId,
                    modelSha256);

            if (existing is not null && sameModel)
            {
                // Running centroid average ONLY across compatible embeddings from the same model.
                float weight = Math.Clamp(1f / (existing.SampleCount + 1), 0.15f, 0.5f);
                for (int i = 0; i < existing.Embedding.Length; i++)
                    existing.Embedding[i] = existing.Embedding[i] * (1f - weight) + vec[i] * weight;
                Normalize(existing.Embedding);
                existing.SampleCount++;
                if (!string.IsNullOrWhiteSpace(modelId)) existing.ModelId = modelId;
                if (!string.IsNullOrWhiteSpace(modelSha256)) existing.ModelSha256 = modelSha256;
                if (!string.IsNullOrWhiteSpace(note)) existing.Note = note;
                existing.UpdatedAt = DateTimeOffset.Now;
                SaveLocked();
                return existing;
            }

            if (existing is not null)
            {
                // Model or embedding dimension changed: replace cleanly (never mix incompatible spaces).
                existing.Embedding = vec;
                existing.SampleCount = 1;
                existing.ModelId = modelId;
                existing.ModelSha256 = modelSha256;
                existing.Note = note;
                existing.UpdatedAt = DateTimeOffset.Now;
                SaveLocked();
                return existing;
            }

            var created = new VoiceprintProfile
            {
                Name = cleanName,
                Embedding = vec,
                SampleCount = 1,
                ModelId = modelId,
                ModelSha256 = modelSha256,
                Note = note,
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now
            };
            _profiles.Add(created);
            SaveLocked();
            return created;
        }
    }

    public bool Rename(string id, string newName)
    {
        string clean = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(clean)) return false;
        lock (_gate)
        {
            VoiceprintProfile? p = _profiles.FirstOrDefault(x => x.Id == id);
            if (p is null || string.Equals(p.Name, clean, StringComparison.Ordinal)) return false;
            p.Name = clean;
            p.UpdatedAt = DateTimeOffset.Now;
            SaveLocked();
            return true;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            int removed = _profiles.RemoveAll(x => x.Id == id);
            if (removed <= 0) return false;
            SaveLocked();
            return true;
        }
    }

    public (VoiceprintProfile? Profile, float Similarity) Match(ReadOnlySpan<float> normalizedEmbedding, float threshold = 0.58f, string? modelId = null)
    {
        lock (_gate)
        {
            return MatchAgainst(_profiles, normalizedEmbedding, threshold, modelId);
        }
    }

    public static (VoiceprintProfile? Profile, float Similarity) MatchAgainst(
        IReadOnlyList<VoiceprintProfile>? profiles,
        ReadOnlySpan<float> normalizedEmbedding,
        float threshold = 0.50f,
        string? modelId = null)
    {
        (VoiceprintProfile? profile, float bestSim, _) = MatchAgainstWithMargin(
            profiles, normalizedEmbedding, threshold, minMargin: 0f, modelId: modelId);
        return (profile, bestSim);
    }

    public static (VoiceprintProfile? Profile, float Similarity, float Margin) MatchAgainstWithMargin(
        IReadOnlyList<VoiceprintProfile>? profiles,
        ReadOnlySpan<float> normalizedEmbedding,
        float threshold = 0.58f,
        float minMargin = 0.08f,
        string? modelId = null,
        string? modelSha256 = null)
    {
        if (profiles is null || profiles.Count == 0 || normalizedEmbedding.Length == 0)
            return (null, 0f, 0f);

        VoiceprintProfile? best = null;
        float bestSim = -1f;
        float secondSim = -1f;
        foreach (VoiceprintProfile p in profiles)
        {
            if (p.Embedding is null || p.Embedding.Length != normalizedEmbedding.Length) continue;
            if (!IsModelIdentityCompatible(p.ModelId, p.ModelSha256, modelId, modelSha256)) continue;
            float sim = CosineNormalized(normalizedEmbedding, p.Embedding);
            if (sim > bestSim)
            {
                secondSim = bestSim;
                bestSim = sim;
                best = p;
            }
            else if (sim > secondSim)
            {
                secondSim = sim;
            }
        }
        float margin = secondSim > -0.5f ? bestSim - secondSim : bestSim;
        bool passMargin = minMargin <= 0f || secondSim <= -0.5f || (bestSim - secondSim) >= minMargin;
        return best is not null && bestSim >= threshold && passMargin
            ? (best, bestSim, Math.Max(0f, margin))
            : (null, Math.Max(0f, bestSim), Math.Max(0f, margin));
    }

    public static bool Normalize(float[] vector)
    {
        double sum = 0;
        for (int i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i])) return false;
            sum += (double)vector[i] * vector[i];
        }
        if (sum <= 1e-12) return false;
        float inv = (float)(1.0 / Math.Sqrt(sum));
        for (int i = 0; i < vector.Length; i++) vector[i] *= inv;
        return true;
    }

    public static float CosineNormalized(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int len = Math.Min(a.Length, b.Length);
        double dot = 0;
        for (int i = 0; i < len; i++) dot += (double)a[i] * b[i];
        return (float)dot;
    }

    /// <summary>Merges one or more speaker labels into <paramref name="targetName"/> and returns updated segment count.</summary>
    public static int MergeSpeakerLabels(IList<SimpleSegment> segments, IReadOnlyCollection<string> sourceNames, string targetName)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(sourceNames);
        string cleanTarget = (targetName ?? "").Trim();
        if (string.IsNullOrEmpty(cleanTarget) || sourceNames.Count == 0) return 0;

        var set = new HashSet<string>(sourceNames.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.Ordinal);
        if (set.Count == 0) return 0;

        int updated = 0;
        foreach (SimpleSegment seg in segments)
        {
            if (set.Contains(seg.Speaker) && !string.Equals(seg.Speaker, cleanTarget, StringComparison.Ordinal))
            {
                seg.Speaker = cleanTarget;
                updated++;
            }
        }
        return updated;
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) { _profiles = []; return; }
                string json = File.ReadAllText(_path);
                _profiles = JsonSerializer.Deserialize(json, SimpleJsonContext.Default.ListVoiceprintProfile) ?? [];
                foreach (VoiceprintProfile p in _profiles)
                {
                    if (p.Embedding is { Length: > 0 }) Normalize(p.Embedding);
                }
            }
            catch
            {
                _profiles = [];
            }
        }
    }

    private void SaveLocked()
    {
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_profiles, SimpleJsonContext.Utf8.ListVoiceprintProfile));
        File.Move(tmp, _path, overwrite: true);
    }
}
