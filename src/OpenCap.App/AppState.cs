using System.Diagnostics;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Platform;
using OpenCap.Speech;
using OpenCap.Speech.Channels;

namespace OpenCap.App.Shell;

public static class AppHost
{
    public static UIHost? Host { get; private set; }
    public static PlatformServices? Platform => Host?.Platform;
    public static ToastStore Toasts { get; } = new();
    public static event Action<UIHost>? HostAttached;

    public static void Attach(UIHost host)
    {
        Host = host;
        if (host.Root is { } root)
        {
            try { ArcTheme.Attach(root); } catch (InvalidOperationException) { }
        }
        HostAttached?.Invoke(host);
    }

    public static void Toast(string title, string? desc = null, ToastTone tone = ToastTone.Default)
    {
        UiDispatcher.Post(() =>
        {
            try { Toasts.Show(new ToastOptions { Title = title, Description = desc, Tone = tone }); }
            catch { }
        });
    }

    public static async Task<string?> PickOpenFileAsync(string title)
    {
        IReadOnlyList<string> files = await PickOpenFilesAsync(title, allowMultiple: false);
        return files.Count > 0 ? files[0] : null;
    }

    public static async Task<IReadOnlyList<string>> PickOpenFilesAsync(string title, bool allowMultiple = true)
    {
        if (Platform?.Files is not { IsSupported: true } files) return [];
        var res = await files.PickFilesAsync(new FilePickerOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            Owner = Host?.Window
        });
        if (!res.IsOk || res.Value is null || res.Value.Count == 0) return [];
        return res.Value.Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray()!;
    }

    public static async Task<string?> PickSaveFileAsync(string title, string suggestedName, string ext)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickSaveFileAsync(new FilePickerOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = ext,
            Owner = Host?.Window
        });
        return res.IsOk ? res.Value?.Path : null;
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        if (Platform?.Files is not { IsSupported: true } files) return null;
        var res = await files.PickFolderAsync(new FilePickerOptions { Title = title, Owner = Host?.Window });
        return res.IsOk ? res.Value?.Path : null;
    }

    public static async Task CopyTextAsync(string text)
    {
        if (Platform?.Clipboard is { IsSupported: true } cb)
            await cb.SetTextAsync(text);
    }

    /// <summary>Opens a file, folder, or URI via <c>AwAUI.Platform.Launcher</c> (cross-platform, zero raw Process.Start).</summary>
    public static async Task<bool> OpenPathAsync(string path, bool revealInFileManager = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Platform?.Launcher is not { IsSupported: true } launcher)
        {
            Toast("当前平台不支持打开外部路径", path, ToastTone.Warning);
            return false;
        }
        try
        {
            bool ok;
            if (revealInFileManager)
                ok = await launcher.RevealAsync(path);
            else if (Directory.Exists(path) && Platform?.Files is { IsSupported: true } filesForDir)
            {
                StorageFolder? folder = await filesForDir.TryGetFolderFromPathAsync(path);
                ok = folder is not null ? await launcher.LaunchFolderAsync(folder) : await launcher.RevealAsync(path);
            }
            else if (File.Exists(path) && Platform?.Files is { IsSupported: true } filesForFile)
            {
                StorageFile? file = await filesForFile.TryGetFileFromPathAsync(path);
                ok = file is not null ? await launcher.LaunchFileAsync(file) : await launcher.RevealAsync(path);
            }
            else if (Uri.TryCreate(path, UriKind.Absolute, out Uri? uri))
                ok = await launcher.LaunchUriAsync(uri);
            else
                ok = await launcher.RevealAsync(path);

            if (!ok) Toast("未能打开路径", path, ToastTone.Warning);
            return ok;
        }
        catch (Exception ex)
        {
            Toast("打开路径失败", ex.Message, ToastTone.Warning);
            return false;
        }
    }

    public static void ActivateMainWindow()
    {
        UiDispatcher.Post(() =>
        {
            try
            {
                Host?.Window?.Show();
                Host?.Window?.Activate();
            }
            catch { }
        });
    }
}

public enum StudioPage { Record, Library, Transcribe, Settings }

/// <summary>Single reactive source of truth for the entire OpenCap studio application (zero disk I/O in Build()).</summary>
public sealed class AppState : IDisposable
{
    public AppSettings Settings { get; }
    public MeetingStore Store { get; }
    public MeetingSearchIndex Search { get; }
    public ICapturePlatformServices Capture { get; }
    public AsrChannelRegistry AsrChannels { get; }
    public SecretVault Secrets { get; }
    public VoiceprintLibrary Voiceprints { get; }
    public AppUpdateService Updater { get; }
    public CrossPlatformTrayController Tray { get; }
    public RecordingEngine Recorder { get; }
    public SpeakerAnalysisCoordinator SpeakerAnalysis { get; }
    public BatchTranscribeCoordinator BatchTranscribe { get; }

    public State<StudioPage> ActivePage { get; } = new(StudioPage.Record);
    public State<bool> RailCollapsed { get; } = new(false);
    public State<int> MeetingsRev { get; } = new(0);
    public State<IReadOnlyList<MeetingMeta>> Meetings { get; } = new([]);
    public State<MeetingMeta?> SelectedMeeting { get; } = new((MeetingMeta?)null);
    public State<bool> IsDark { get; } = new(false);
    public State<IReadOnlyList<VoiceprintProfile>> VoiceprintProfiles { get; } = new([]);

    // Cached async model catalog state (NEVER scan filesystem inside Build()!)
    public State<ModelCatalogSnapshot> ModelCatalog { get; } = new(ModelCatalogSnapshot.Empty);
    public State<IReadOnlyList<InstalledOfflineModel>> OfflineModels { get; } = new([]);
    public State<IReadOnlyList<InstalledOnlineModel>> OnlineModels { get; } = new([]);
    public State<IReadOnlyList<InstalledSpeakerModels>> SpeakerModels { get; } = new([]);
    public State<NemotronDiarizationInstall?> NemotronInstall { get; } = new((NemotronDiarizationInstall?)null);
    public State<VoxLockInstall?> VoxLockInstall { get; } = new((VoxLockInstall?)null);
    public State<IReadOnlyList<InstalledPunctuationModel>> PunctuationModels { get; } = new([]);
    public State<IReadOnlyList<InstalledAuxiliaryModel>> AuxiliaryModels { get; } = new([]);

    public string PendingTranscribePath { get; set; } = "";
    public string PendingSettingsTab { get; set; } = "";
    private bool _platformAttached;
    private bool _disposed;

    public AppState()
    {
        Settings = AppSettings.Load();
        Environment.SetEnvironmentVariable("OPENCAP_MODEL_DIR", Settings.ModelDir);
        Directory.CreateDirectory(Settings.LibraryDir);

        Store = new MeetingStore(Settings.LibraryDir);
        Search = new MeetingSearchIndex(Path.Combine(AppSettings.SettingsDirectory, "search.sqlite3"));
        Capture = PlatformCaptureFactory.Create();
        AsrChannels = AsrChannelRegistry.CreateDefault();
        Secrets = new SecretVault();
        Voiceprints = new VoiceprintLibrary();
        VoiceprintProfiles.Value = Voiceprints.GetSnapshot();
        Updater = new AppUpdateService(Settings);

        Tray = new CrossPlatformTrayController(
            onToggleRecord: () =>
            {
                if (Recorder?.IsRecording.Value == true) _ = Recorder.StopAsync();
                else if (Recorder is not null) _ = Recorder.StartAsync();
            },
            onTogglePause: () => Recorder?.TogglePause(),
            onShowWindow: AppHost.ActivateMainWindow,
            onQuit: () =>
            {
                if (Recorder?.IsRecording.Value == true)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await Recorder.StopAsync(); } catch { }
                        UiDispatcher.Post(() => Environment.Exit(0));
                    });
                }
                else
                {
                    Environment.Exit(0);
                }
            });

        Recorder = new RecordingEngine(
            Settings,
            Store,
            Capture,
            AsrChannels,
            Secrets,
            Voiceprints,
            onMeetingSaved: RefreshLibrary,
            onRecordingVisualState: (rec, paused, timer) => Tray.UpdateState(rec, paused, timer));

        SpeakerAnalysis = new SpeakerAnalysisCoordinator(Store, RefreshLibrary);
        BatchTranscribe = new BatchTranscribeCoordinator(
            Settings,
            Store,
            AsrChannels,
            Secrets,
            Voiceprints,
            buildAsrRequest: (prof, apiKey, mode) => Recorder.BuildAsrRequest(prof, apiKey, mode),
            onLibraryChanged: RefreshLibrary);

        Tray.UpdateHotkeys(Settings.HotkeyRecord, Settings.HotkeyPause);
        IsDark.Value = AppThemeController.ParseAppearance(Settings.Theme) == ArcAppearance.Dark;
        AppThemeController.ThemeChanged += OnThemeChanged;
        AppHost.HostAttached += OnHostAttached;

        // Kick off lightweight disk catalog scan & crash recovery off the UI thread (zero Keychain popups, zero ONNX model preloading!).
        _ = Task.Run(async () =>
        {
            try { await Secrets.InitializeAndMigrateAsync(Settings); } catch { }
            try { await RecoverIncompleteMeetingsAsync(); } catch { }
            await RefreshModelCatalogAsync();
            RefreshLibrary();
            Updater.ScheduleStartupCheck();
        });
    }

    public void AttachPlatformIfReady()
    {
        if (_platformAttached || AppHost.Host is not { } host) return;
        _platformAttached = true;
        Tray.AttachPlatform(host);
    }

    private void OnHostAttached(UIHost host)
    {
        if (_platformAttached || _disposed) return;
        _platformAttached = true;
        Tray.AttachPlatform(host);
    }

    private void OnThemeChanged()
    {
        bool dark = AppThemeController.IsCurrentlyDark();
        UiDispatcher.Post(() => IsDark.Value = dark);
    }

    public Task RefreshModelCatalogAsync()
        => Task.Run(() =>
        {
            if (_disposed) return;
            Environment.SetEnvironmentVariable("OPENCAP_MODEL_DIR", Settings.ModelDir);
            ModelCatalogSnapshot snap = AuxiliaryModelCatalog.BuildCatalogSnapshot(Settings.ModelDir);
            IReadOnlyList<InstalledOfflineModel> offline = InstalledOfflineModelCatalog.FindKnownLocations(requireVad: false);
            IReadOnlyList<InstalledOnlineModel> online = InstalledOnlineModelCatalog.FindKnownLocations();
            IReadOnlyList<InstalledSpeakerModels> speakers = OfflineSpeakerAnalyzer.FindKnownLocations();
            NemotronDiarizationInstall? nemotron = NemotronDiarizationRunner.FindLocalInstall(Settings.ModelDir);
            VoxLockInstall? voxLock = VoxLockOverlapSeparator.FindLocalInstall(Settings.ModelDir);
            IReadOnlyList<InstalledPunctuationModel> punct = OfflinePunctuation.FindKnownLocations();
            IReadOnlyList<InstalledAuxiliaryModel> aux = AuxiliaryModelCatalog.FindKnownLocations(Settings.ModelDir);

            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                Reactive.Batch(() =>
                {
                    ModelCatalog.Value = snap;
                    OfflineModels.Value = offline;
                    OnlineModels.Value = online;
                    SpeakerModels.Value = speakers;
                    NemotronInstall.Value = nemotron;
                    VoxLockInstall.Value = voxLock;
                    PunctuationModels.Value = punct;
                    AuxiliaryModels.Value = aux;
                });
                Recorder.UpdateLiveStatusText();
            });
        });

    public void RefreshVoiceprints()
    {
        VoiceprintProfiles.Value = Voiceprints.GetSnapshot();
    }

    public void RefreshLibrary()
    {
        Store.LibraryDir = Settings.LibraryDir;
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            List<MeetingMeta> list = [];
            try
            {
                list = Store.ListMeetings();
                Search.Rebuild(Store);
            }
            catch { }
            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                Reactive.Batch(() =>
                {
                    Meetings.Value = list;
                    MeetingsRev.Value++;
                });
            });
        });
    }

    public void OpenMeeting(MeetingMeta meta)
    {
        SelectedMeeting.Value = meta;
        ActivePage.Value = StudioPage.Library;
    }

    public void SendToTranscribe(string mediaPath)
    {
        PendingTranscribePath = mediaPath;
        ActivePage.Value = StudioPage.Transcribe;
    }

    private async Task RecoverIncompleteMeetingsAsync()
    {
        if (_disposed) return;
        var callbacks = new MeetingRecoveryCallbacks(
            RecoverVideoFragment: static async (src, dst, ct) =>
            {
                try
                {
                    await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
                    var remuxer = new FfmpegRecordingFragmentRemuxer();
                    RecordingRemuxResult res = remuxer.Remux(input, output, ct);
                    return res.VideoPackets > 0;
                }
                catch
                {
                    return await TryFfmpegRescueCopyAsync(src, dst, videoOnly: true, ct).ConfigureAwait(false);
                }
            },
            RecoverAudioFragment: static async (src, dst, ct) =>
            {
                try
                {
                    await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    await using var output = new FileStream(dst, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                    var finalizer = new FfmpegAacM4aFinalizer();
                    return finalizer.Remux(input, output, ct) > 0;
                }
                catch
                {
                    return await TryFfmpegRescueCopyAsync(src, dst, videoOnly: false, ct).ConfigureAwait(false);
                }
            },
            ConcatMedia: static async (inputs, dst, ct) =>
            {
                if (!FfmpegCli.IsAvailable) return false;
                try { await FfmpegCli.ConcatMediaAsync(inputs.ToList(), dst, ct).ConfigureAwait(false); return true; }
                catch { return false; }
            },
            MixAudio: static async (sys, mic, dst, ct) =>
            {
                if (!FfmpegCli.IsAvailable) return false;
                try { await FfmpegCli.MixAudioAsync(sys, mic, dst, offsetMs: 0, ct: ct).ConfigureAwait(false); return true; }
                catch { return false; }
            },
            MuxVideoAudio: static async (vid, aud, dst, ct) =>
            {
                if (!FfmpegCli.IsAvailable) return false;
                try { await FfmpegCli.MuxVideoAudioAsync(vid, aud, dst, ct).ConfigureAwait(false); return true; }
                catch { return false; }
            },
            ProbeDuration: static async (media, ct) =>
            {
                if (!FfmpegCli.IsAvailable) return 0;
                return (await FfmpegCli.ProbeAsync(media, ct).ConfigureAwait(false)).DurationSeconds;
            },
            IsProcessAlive: IsOpenCapProcessAlive);

        List<RecoveredMeetingInfo> recovered = await Store.RecoverIncompleteRecordingsAsync(callbacks).ConfigureAwait(false);
        if (recovered.Count > 0)
        {
            string summary = recovered.Count == 1
                ? $"已自动恢复未完成录制「{recovered[0].Meta.Title}」（{recovered[0].SegmentCount} 句字幕）"
                : $"已自动恢复 {recovered.Count} 场未完成录制与增量字幕";
            AppHost.Toast("检测到未完成录制并已恢复", summary, ToastTone.Info);
        }
    }

    private static bool IsOpenCapProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && proc.ProcessName.Contains("OpenCap", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static async Task<bool> TryFfmpegRescueCopyAsync(string src, string dst, bool videoOnly, CancellationToken ct)
    {
        string? ffmpeg = FfmpegCli.FindFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpeg)) return false;
        try
        {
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
            string[] args = videoOnly
                ? ["-y", "-v", "error", "-fflags", "+discardcorrupt", "-i", src, "-an", "-c", "copy", "-movflags", "+faststart", dst]
                : ["-y", "-v", "error", "-fflags", "+discardcorrupt", "-i", src, "-vn", "-c", "copy", "-movflags", "+faststart", dst];
            foreach (string a in args) proc.StartInfo.ArgumentList.Add(a);
            proc.Start();
            Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await errTask.ConfigureAwait(false);
            return proc.ExitCode == 0 && File.Exists(dst) && new FileInfo(dst).Length > 0;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppThemeController.ThemeChanged -= OnThemeChanged;
        AppHost.HostAttached -= OnHostAttached;
        Updater.Dispose();
        Tray.Dispose();
        SpeakerAnalysis.Dispose();
        BatchTranscribe.Dispose();
        Recorder.Dispose();
        Capture.Dispose();
        Search.Dispose();
        AppSettings.FlushPendingSaves();
    }
}
