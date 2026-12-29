using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

/// <summary>Named AI provider/model profile so users can switch between OpenAI, Anthropic/Claude, Ollama, or custom gateways.</summary>
public sealed class AiProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "默认 AI 配置";
    public string Protocol { get; set; } = "OpenAI"; // OpenAI | Anthropic
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>
    /// Legacy plaintext fallback field. Runtime credentials are stored in OS Secure Storage
    /// (Keychain / Credential Manager) and migrated automatically out of settings.json.
    /// </summary>
    public string ApiKey { get; set; } = "";
    public string CredentialKeyId { get; set; } = "";
    public List<string> CachedModels { get; set; } = [];
}

/// <summary>Single clean NativeAOT settings.json for OpenCap.</summary>
public sealed class AppSettings
{
    public string LibraryDir { get; set; } = DefaultLibraryDir;
    public string ModelDir { get; set; } = DefaultModelDir;
    public string Theme { get; set; } = "light"; // light | dark | system
    public string UiDensity { get; set; } = "comfortable"; // comfortable | compact
    public string MotionLevel { get; set; } = "full"; // full | reduced | off
    public int Fps { get; set; } = 15;
    public string QualityPreset { get; set; } = "balanced"; // compact | balanced | quality
    public string ResolutionPreset { get; set; } = "1080p"; // 720p | 1080p | 1440p | native
    public bool IncludeSystemAudio { get; set; } = true;
    public bool IncludeMicrophone { get; set; } = true;
    public string SystemAudioDeviceId { get; set; } = "";
    public string MicrophoneDeviceId { get; set; } = "";
    public bool ShowPreview { get; set; } = true;
    public bool ExcludeAppFromCapture { get; set; } = true;
    public bool IncludeCursor { get; set; } = true;
    public bool MicrophoneDenoise { get; set; } = true;
    public float SystemAudioGain { get; set; } = 1.0f;
    public string VideoEncoderPreference { get; set; } = "automatic"; // automatic | hardware | software
    public bool SaveSeparateAudio { get; set; } = true;
    /// <summary>
    /// Keeps internal dual-track stems (tracks/system.m4a, tracks/microphone.m4a, tracks/tracks.json)
    /// for offline speaker diarization and re-transcription even if SaveSeparateAudio export toggle is off.
    /// </summary>
    public bool RetainAnalysisTracks { get; set; } = true;
    public bool MoveDeletedToRecycleBin { get; set; } = true;
    public MicSpeakerMode MicSpeakerMode { get; set; } = MicSpeakerMode.SingleUserMe;
    public string LocalUserSpeakerName { get; set; } = "我";
    public string HotkeyRecord { get; set; } = "Ctrl+Alt+F9";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+F10";
    public string AsrMode { get; set; } = "balanced"; // off | balanced | sentence | fast | cloud | offline
    /// <summary>
    /// Preferred local ASR language ("zh" recommended for Chinese + mixed English code-switching; "auto" | "en").
    /// Empirically prevents SenseVoice low-SNR hallucinations while keeping genuine English intact.
    /// </summary>
    public string AsrLanguage { get; set; } = "zh";
    public string GetEffectiveAsrLanguage() => AsrLanguage is "auto" or "en" or "zh" ? AsrLanguage : "zh";
    public bool EnableLivePunctuation { get; set; } = true;
    public bool EnableLiveSpeakerTag { get; set; } = true;
    /// <summary>
    /// Live speaker diarization engine: "auto" (prefer local NVIDIA Nemotron-3-Diarization on system track if installed),
    /// "nemotron" (force Nemotron with Sherpa fallback if missing), or "sherpa" (CAM++/ERes2Net voiceprint tagger).
    /// </summary>
    public string LiveSpeakerEngine { get; set; } = "auto";
    public bool EnableAnlmdnDenoise { get; set; } = true;
    public bool AutoAiCorrectionAfterStop { get; set; } = false;
    public bool CloudAsrConsentGranted { get; set; } = false;
    public string OfflineModelDir { get; set; } = "";
    public string OnlineModelDir { get; set; } = "";
    public string ReviewModelDir { get; set; } = "";
    public string SpeakerModelDir { get; set; } = "";
    public DspOptions Dsp { get; set; } = new();
    public List<AsrChannelProfile> AsrChannels { get; set; } = [];
    public string ActiveAsrChannelId { get; set; } = "local-flagship";
    public List<GlossaryEntry> Glossary { get; set; } = [];
    public List<TermProfile> TermProfiles { get; set; } = [];
    public string ActiveTermProfileId { get; set; } = "";
    public string AiProtocol { get; set; } = "OpenAI"; // legacy fallback synced with active profile
    public string AiBaseUrl { get; set; } = "";
    public string AiModel { get; set; } = "";
    public string AiApiKey { get; set; } = "";
    public string AiTemplate { get; set; } = "";
    public List<AiProfile> AiProfiles { get; set; } = [];
    public string ActiveAiProfileId { get; set; } = "";
    public string Hotwords { get; set; } = "录屏,语音转录,会议纪要,实时字幕,菜单,快捷键,OpenCap,AwAUI";
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateChannel { get; set; } = "stable"; // stable | preview
    public string SkippedUpdateVersion { get; set; } = "";

    public (int? MaxWidth, int? MaxHeight) GetMaxCaptureResolution() => ResolutionPreset switch
    {
        "720p" => (1280, 720),
        "1080p" => (1920, 1080),
        "1440p" => (2560, 1440),
        "native" => (null, null),
        _ => (1920, 1080)
    };

    public AiProfile EnsureActiveAiProfile()
    {
        if (AiProfiles.Count == 0)
        {
            var initial = new AiProfile
            {
                Id = "default",
                Name = GuessProfileName(AiBaseUrl, AiModel),
                Protocol = string.IsNullOrWhiteSpace(AiProtocol) ? "OpenAI" : AiProtocol,
                BaseUrl = AiBaseUrl ?? "",
                Model = AiModel ?? "",
                ApiKey = AiApiKey ?? ""
            };
            AiProfiles.Add(initial);
            ActiveAiProfileId = initial.Id;
        }
        // Clean up untouched auto-generated default legacy placeholder profile when no key or fetched models exist.
        foreach (AiProfile p in AiProfiles)
        {
            if (string.Equals(p.Id, "default", StringComparison.Ordinal)
                && p.CachedModels.Count == 0
                && string.IsNullOrWhiteSpace(p.ApiKey)
                && string.Equals(p.Model, "deepseek-chat", StringComparison.OrdinalIgnoreCase)
                && p.BaseUrl.Contains("api.deepseek.com", StringComparison.OrdinalIgnoreCase))
            {
                p.Name = "默认 AI 配置";
                p.Protocol = "OpenAI";
                p.BaseUrl = "";
                p.Model = "";
            }
        }
        AiProfile active = AiProfiles.FirstOrDefault(p => p.Id == ActiveAiProfileId) ?? AiProfiles[0];
        ActiveAiProfileId = active.Id;
        SyncLegacyAiFields(active);
        return active;
    }

    public AsrChannelProfile EnsureActiveAsrChannel()
    {
        if (AsrChannels.Count == 0)
        {
            AsrChannels.AddRange(
            [
                new AsrChannelProfile
                {
                    Id = "local-flagship",
                    DisplayName = "本地旗舰（FireRedASR2 / SenseVoice + VAD）",
                    Kind = AsrChannelKind.LocalFlagshipOffline,
                    ModelId = "auto",
                    EnableDiarization = true,
                    EnableNeuralDenoise = true
                },
                new AsrChannelProfile
                {
                    Id = "local-streaming-review",
                    DisplayName = "本地流式 + 二遍精校（边说边出）",
                    Kind = AsrChannelKind.LocalStreamingWithReview,
                    ModelId = "auto",
                    EnableDiarization = true,
                    EnableNeuralDenoise = true
                },
                new AsrChannelProfile
                {
                    Id = "cloud-openai",
                    DisplayName = "云端 OpenAI / Groq 兼容通道",
                    Kind = AsrChannelKind.CloudOpenAiCompatible,
                    ModelId = "gpt-4o-transcribe",
                    EndpointUrl = "https://api.openai.com/v1",
                    CredentialKeyId = "asr:cloud-openai",
                    EnableDiarization = true
                },
                new AsrChannelProfile
                {
                    Id = "cloud-dashscope",
                    DisplayName = "云端阿里云百炼 DashScope (Fun-ASR / Paraformer)",
                    Kind = AsrChannelKind.CloudAlibabaDashScope,
                    ModelId = "paraformer-realtime-v2",
                    EndpointUrl = "wss://dashscope.aliyuncs.com/api-ws/v1/inference",
                    CredentialKeyId = "asr:cloud-dashscope",
                    EnableDiarization = true
                },
                new AsrChannelProfile
                {
                    Id = "cloud-volcengine",
                    DisplayName = "云端火山引擎 / 豆包大模型 ASR",
                    Kind = AsrChannelKind.CloudVolcengineDoubao,
                    ModelId = "bigmodel_async",
                    EndpointUrl = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async",
                    CredentialKeyId = "asr:cloud-volcengine",
                    ResourceId = "volc.bigasr.sauc.duration",
                    EnableDiarization = true
                },
                new AsrChannelProfile
                {
                    Id = "cloud-deepgram",
                    DisplayName = "云端 Deepgram Nova-3",
                    Kind = AsrChannelKind.CloudDeepgram,
                    ModelId = "nova-3",
                    EndpointUrl = "https://api.deepgram.com/v1",
                    CredentialKeyId = "asr:cloud-deepgram",
                    EnableDiarization = true
                }
            ]);
        }

        AsrChannelProfile active = AsrChannels.FirstOrDefault(c => c.Id == ActiveAsrChannelId) ?? AsrChannels[0];
        ActiveAsrChannelId = active.Id;
        return active;
    }

    public void SyncLegacyAiFields(AiProfile active)
    {
        ActiveAiProfileId = active.Id;
        AiProtocol = active.Protocol;
        AiBaseUrl = active.BaseUrl;
        AiModel = active.Model;
        AiApiKey = active.ApiKey;
    }

    public TermProfile EnsureActiveTermProfile()
    {
        if (TermProfiles.Count == 0)
        {
            TermProfiles.Add(new TermProfile
            {
                Id = "default",
                Name = "通用会议",
                Description = "默认热词与确定性术语纠错词表",
                Hotwords = Hotwords ?? "",
                Entries = Glossary.Select(g => new GlossaryEntry
                {
                    Wrong = g.Wrong,
                    Correct = g.Correct,
                    Mode = g.Mode,
                    Weight = g.Weight,
                    Aliases = g.Aliases.ToList()
                }).ToList()
            });
            ActiveTermProfileId = "default";
            // One-time migration: clear legacy global Glossary so editing one scene never leaks into another.
            Glossary = [];
        }
        TermProfile active = TermProfiles.FirstOrDefault(p => p.Id == ActiveTermProfileId) ?? TermProfiles[0];
        ActiveTermProfileId = active.Id;
        return active;
    }

    public string GetEffectiveHotwords()
    {
        TermProfile active = EnsureActiveTermProfile();
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string t = raw.Trim();
            if (t.Length > 0 && seen.Add(t)) tokens.Add(t);
        }
        foreach (string w in SplitGlossaryTerms(active.Hotwords))
            AddToken(w);
        foreach (string w in SplitGlossaryTerms(Hotwords))
            AddToken(w);
        foreach (GlossaryEntry e in active.Entries)
            AddToken(e.Correct);
        return string.Join(",", tokens);
    }

    private static IEnumerable<string> SplitGlossaryTerms(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        foreach (string chunk in raw.Split([',', '，', '、', ';', '；', '／', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!chunk.Contains('/'))
            {
                yield return chunk;
                continue;
            }
            string[] slashParts = chunk.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            // Preserve compact ASCII pairs like CI/CD, A/B, I/O, TCP/IP, 24/7 while splitting lists like 甲/乙/丙.
            bool keepSlashToken = slashParts.Length == 2
                && slashParts.All(static p => p.Length <= 3 && p.All(char.IsAscii));
            if (keepSlashToken)
            {
                yield return chunk;
            }
            else
            {
                foreach (string part in slashParts)
                    yield return part;
            }
        }
    }

    public IReadOnlyList<(string Wrong, string Correct)> GetGlossaryPairs()
    {
        TermProfile active = EnsureActiveTermProfile();
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GlossaryEntry entry in active.Entries)
        {
            if (entry.Mode != TermMode.Exact || string.IsNullOrWhiteSpace(entry.Correct)) continue;
            string correct = entry.Correct.Trim();
            if (!string.IsNullOrWhiteSpace(entry.Wrong))
            {
                string wrong = entry.Wrong.Trim();
                if (wrong.Length > 0 && !string.Equals(wrong, correct, StringComparison.Ordinal) && seen.Add(wrong))
                    list.Add((wrong, correct));
            }
            if (entry.Aliases is { Count: > 0 })
            {
                foreach (string alias in entry.Aliases)
                {
                    if (string.IsNullOrWhiteSpace(alias)) continue;
                    string a = alias.Trim();
                    if (a.Length > 0 && !string.Equals(a, correct, StringComparison.Ordinal) && seen.Add(a))
                        list.Add((a, correct));
                }
            }
        }
        return list;
    }

    public string FormatContextualHintsText()
    {
        TermProfile active = EnsureActiveTermProfile();
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GlossaryEntry e in active.Entries)
        {
            if (e.Mode != TermMode.Contextual || string.IsNullOrWhiteSpace(e.Correct)) continue;
            string canonical = e.Correct.Trim();
            string wrongPart = string.IsNullOrWhiteSpace(e.Wrong) ? "" : e.Wrong.Trim();
            string aliasesPart = e.Aliases is { Count: > 0 } ? string.Join(" / ", e.Aliases.Where(a => !string.IsNullOrWhiteSpace(a))) : "";
            string hint = !string.IsNullOrEmpty(wrongPart) || !string.IsNullOrEmpty(aliasesPart)
                ? $"疑似误写[{string.Join(" / ", new[] { wrongPart, aliasesPart }.Where(s => s.Length > 0))}] → 正词[{canonical}]（结合上下文判定）"
                : $"专有词[{canonical}]（结合上下文纠偏）";
            if (seen.Add(hint)) lines.Add(hint);
        }
        return string.Join("\n", lines);
    }

    public string FormatGlossaryText()
        => FormatGlossaryEntries(EnsureActiveTermProfile().Entries);

    public static string FormatGlossaryEntries(IEnumerable<GlossaryEntry> entries)
        => string.Join("\n", entries
            .Where(g => !string.IsNullOrWhiteSpace(g.Correct) && (g.Mode is TermMode.HintOnly or TermMode.Contextual || !string.IsNullOrWhiteSpace(g.Wrong) || g.Aliases.Count > 0))
            .Select(g =>
            {
                string prefix = g.Mode switch
                {
                    TermMode.HintOnly => "hint: ",
                    TermMode.Contextual => "ctx: ",
                    _ => ""
                };
                if (g.Mode is TermMode.HintOnly or TermMode.Contextual && string.IsNullOrWhiteSpace(g.Wrong))
                    return prefix + g.Correct.Trim();
                string aliasSuffix = g.Aliases is { Count: > 0 } ? "|" + string.Join("|", g.Aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim())) : "";
                return $"{prefix}{g.Wrong.Trim()}{aliasSuffix} => {g.Correct.Trim()}";
            }));

    public void ParseGlossaryText(string raw)
    {
        // Keep scene profiles strictly isolated: never write active-scene edits back into legacy global Glossary.
        TermProfile active = EnsureActiveTermProfile();
        active.Entries = ParseGlossaryEntries(raw);
    }

    public static List<GlossaryEntry> ParseGlossaryEntries(string raw)
    {
        var next = new List<GlossaryEntry>();
        var standaloneSeen = new HashSet<(TermMode Mode, string Token)>();
        foreach (string line in (raw ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            TermMode mode = TermMode.Exact;
            if (trimmed.StartsWith("hint:", StringComparison.OrdinalIgnoreCase))
            {
                mode = TermMode.HintOnly;
                trimmed = trimmed[5..].Trim();
            }
            else if (trimmed.StartsWith("ctx:", StringComparison.OrdinalIgnoreCase))
            {
                mode = TermMode.Contextual;
                trimmed = trimmed[4..].Trim();
            }
            string[] parts = trimmed.Contains("=>", StringComparison.Ordinal)
                ? trimmed.Split("=>", 2)
                : trimmed.Split('=', 2);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                string[] wrongs = parts[0].Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (wrongs.Length == 0) continue;
                next.Add(new GlossaryEntry
                {
                    Wrong = wrongs[0],
                    Aliases = wrongs.Length > 1 ? wrongs[1..].ToList() : [],
                    Correct = parts[1].Trim(),
                    Mode = mode
                });
            }
            else if (trimmed.Length > 0)
            {
                // Standalone words without "=>" become HintOnly (or Contextual if prefixed with "ctx:") so nothing is silently dropped.
                TermMode standaloneMode = mode == TermMode.Contextual ? TermMode.Contextual : TermMode.HintOnly;
                foreach (string token in SplitGlossaryTerms(trimmed))
                {
                    if (standaloneSeen.Add((standaloneMode, token.ToLowerInvariant())))
                        next.Add(new GlossaryEntry { Wrong = "", Correct = token, Mode = standaloneMode });
                }
            }
        }
        return next;
    }

    private static string GuessProfileName(string baseUrl, string model)
    {
        if (baseUrl.Contains("openai", StringComparison.OrdinalIgnoreCase)) return "OpenAI";
        if (baseUrl.Contains("anthropic", StringComparison.OrdinalIgnoreCase)) return "Claude";
        if (baseUrl.Contains("127.0.0.1") || baseUrl.Contains("localhost")) return "本地模型";
        return string.IsNullOrWhiteSpace(model) ? "默认 AI 配置" : model;
    }

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenCap");

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public static string DefaultLibraryDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "OpenCap Meetings");

    public static string DefaultModelDir
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return env;
            string local = Path.Combine(AppContext.BaseDirectory, "models");
            if (Directory.Exists(local)) return local;
            string probe = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            for (int i = 0; i < 10; i++)
            {
                string candidate = Path.Combine(probe, "release", "OpenCap", "models");
                if (Directory.Exists(candidate)) return candidate;
                string? parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || parent == probe) break;
                probe = parent;
            }
            return Path.Combine(SettingsDirectory, "models");
        }
    }

    public static AppSettings Load(string? path = null)
    {
        string target = path ?? SettingsPath;
        try
        {
            if (File.Exists(target))
            {
                string json = File.ReadAllText(target);
                AppSettings? loaded = JsonSerializer.Deserialize(json, SimpleJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    bool modelDirMissingOrEmpty = string.IsNullOrWhiteSpace(loaded.ModelDir)
                        || !Directory.Exists(loaded.ModelDir)
                        || !Directory.EnumerateFileSystemEntries(loaded.ModelDir).Any();
                    if (modelDirMissingOrEmpty && Directory.Exists(DefaultModelDir))
                        loaded.ModelDir = DefaultModelDir;
                    if (string.IsNullOrWhiteSpace(loaded.LibraryDir))
                        loaded.LibraryDir = DefaultLibraryDir;
                    loaded.Dsp ??= new DspOptions();
                    loaded.Glossary ??= [];
                    loaded.TermProfiles ??= [];
                    loaded.AsrChannels ??= [];
                    loaded.EnsureActiveAiProfile();
                    loaded.EnsureActiveAsrChannel();
                    loaded.EnsureActiveTermProfile();
                    return loaded;
                }
            }
        }
        catch { /* fallback cleanly to defaults */ }
        var fresh = new AppSettings();
        fresh.EnsureActiveAiProfile();
        fresh.EnsureActiveAsrChannel();
        fresh.EnsureActiveTermProfile();
        return fresh;
    }

    private static readonly object _saveQueueGate = new();
    private static Task _lastSaveTask = Task.CompletedTask;

    /// <summary>Synchronous atomic save (retained for unit tests and shutdown flushes).</summary>
    public void Save(string? path = null)
    {
        string target = path ?? SettingsPath;
        string json = JsonSerializer.Serialize(this, SimpleJsonContext.Utf8.AppSettings);
        WriteSettingsAtomic(target, json);
    }

    /// <summary>Serialized non-blocking background save that snapshots JSON immediately on the caller thread.</summary>
    public Task SaveAsync(string? path = null)
    {
        string target = path ?? SettingsPath;
        string json = JsonSerializer.Serialize(this, SimpleJsonContext.Utf8.AppSettings);
        lock (_saveQueueGate)
        {
            Task next = _lastSaveTask.ContinueWith(
                _ => WriteSettingsAtomic(target, json),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
            _lastSaveTask = next;
            return next;
        }
    }

    public static void FlushPendingSaves()
    {
        Task pending;
        lock (_saveQueueGate) pending = _lastSaveTask;
        try { pending.Wait(TimeSpan.FromSeconds(5)); } catch { }
    }

    private static void WriteSettingsAtomic(string target, string json)
    {
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = target + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, target, overwrite: true);
    }
}
