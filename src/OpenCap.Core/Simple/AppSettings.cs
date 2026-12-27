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
    public MicSpeakerMode MicSpeakerMode { get; set; } = MicSpeakerMode.SingleUserMe;
    public string LocalUserSpeakerName { get; set; } = "我";
    public string HotkeyRecord { get; set; } = "Ctrl+Alt+F9";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+F10";
    public string AsrMode { get; set; } = "balanced"; // off | balanced | sentence | fast | cloud | offline
    public bool EnableLivePunctuation { get; set; } = true;
    public bool EnableLiveSpeakerTag { get; set; } = true;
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

    public IReadOnlyList<(string Wrong, string Correct)> GetGlossaryPairs()
    {
        var list = new List<(string, string)>();
        foreach (GlossaryEntry entry in Glossary)
        {
            if (!string.IsNullOrWhiteSpace(entry.Wrong) && !string.IsNullOrWhiteSpace(entry.Correct))
                list.Add((entry.Wrong.Trim(), entry.Correct.Trim()));
        }
        return list;
    }

    public string FormatGlossaryText()
        => string.Join("\n", Glossary
            .Where(g => !string.IsNullOrWhiteSpace(g.Wrong) && !string.IsNullOrWhiteSpace(g.Correct))
            .Select(g => $"{g.Wrong} => {g.Correct}"));

    public void ParseGlossaryText(string raw)
    {
        var next = new List<GlossaryEntry>();
        foreach (string line in (raw ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            string[] parts = trimmed.Contains("=>", StringComparison.Ordinal)
                ? trimmed.Split("=>", 2)
                : trimmed.Split('=', 2);
            if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
            {
                next.Add(new GlossaryEntry { Wrong = parts[0].Trim(), Correct = parts[1].Trim() });
            }
        }
        Glossary = next;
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
                    loaded.AsrChannels ??= [];
                    loaded.EnsureActiveAiProfile();
                    loaded.EnsureActiveAsrChannel();
                    return loaded;
                }
            }
        }
        catch { /* fallback cleanly to defaults */ }
        var fresh = new AppSettings();
        fresh.EnsureActiveAiProfile();
        fresh.EnsureActiveAsrChannel();
        return fresh;
    }

    public void Save(string? path = null)
    {
        string target = path ?? SettingsPath;
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = target + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, SimpleJsonContext.Utf8.AppSettings));
        File.Move(tmp, target, overwrite: true);
    }
}
