use crate::MediaWriter;
use anyhow::{Context, Result};
use crossbeam_channel::{Receiver, Select, Sender, TryRecvError, bounded, unbounded};
use opencap_core::*;
use opencap_policy::FramePolicy;
use parking_lot::Mutex;
use std::{
    path::{Path, PathBuf},
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

#[derive(Clone)]
pub enum RecordingCommand {
    Pause,
    Resume,
    Stop,
    SetAudio(AudioRouting),
    SetMicDenoise(bool),
    SetSystemGain(f32),
    SetLevelMeter(bool),
    SetVideoSource {
        request_id: u64,
        target: Option<CaptureTarget>,
    },
}

#[derive(Debug, Clone)]
pub enum VideoSourceEvent {
    Applied {
        request_id: Option<u64>,
        target: Option<CaptureTarget>,
    },
    Failed {
        request_id: u64,
        error: String,
    },
}

pub struct RecordingSession {
    commands: Sender<RecordingCommand>,
    stats: Arc<Mutex<RecordingStats>>,
    worker: Option<JoinHandle<()>>,
    preview: Arc<crate::preview::PreviewSlot>,
    video_events: Receiver<VideoSourceEvent>,
}

/// A subscriber receives exactly one aligned source, with independent
/// backpressure and explicit source identity on every packet.
pub struct AudioSubscription {
    pub source: AudioSource,
    pub sender: Sender<PcmAudio>,
    /// Diagnostic role only; never used to infer a speaker identity.
    pub consumer: AudioConsumer,
}

#[derive(Clone, Copy)]
pub enum AudioConsumer {
    Asr,
    OnlineSpeaker,
    Other,
}
impl AudioConsumer {
    pub(crate) fn label(self) -> &'static str {
        match self {
            Self::Asr => "asr",
            Self::OnlineSpeaker => "online_speaker",
            Self::Other => "other",
        }
    }
}

impl RecordingSession {
    pub fn start(config: RecordingConfig) -> Result<Self> {
        Self::start_observed(config, None)
    }
    pub fn start_observed(
        config: RecordingConfig,
        audio_observer: Option<Sender<PcmAudio>>,
    ) -> Result<Self> {
        Self::start_observed_many(config, audio_observer.into_iter().collect())
    }
    /// Each consumer owns a bounded queue; one slow consumer cannot stall the
    /// recording or any other consumer.
    pub fn start_observed_many(
        config: RecordingConfig,
        audio_observers: Vec<Sender<PcmAudio>>,
    ) -> Result<Self> {
        Self::start_observed_inner(
            config,
            audio_observers
                .into_iter()
                .map(|sender| AudioSubscription {
                    source: AudioSource::MixedRecording,
                    sender,
                    consumer: AudioConsumer::Other,
                })
                .collect(),
        )
    }
    pub fn start_observed_sources(
        config: RecordingConfig,
        audio_observers: Vec<AudioSubscription>,
    ) -> Result<Self> {
        anyhow::ensure!(
            audio_observers
                .iter()
                .all(|observer| observer.source != AudioSource::ImportedMedia),
            "录制不能分发导入媒体来源"
        );
        anyhow::ensure!(
            audio_observers
                .iter()
                .all(|observer| observer.sender.capacity().is_some()),
            "音频订阅必须使用有界队列"
        );
        Self::start_observed_inner(config, audio_observers)
    }
    fn start_observed_inner(
        config: RecordingConfig,
        audio_observers: Vec<AudioSubscription>,
    ) -> Result<Self> {
        config.validate()?;
        anyhow::ensure!(
            !config.audio_only
                || config.system_audio
                || config.microphone
                || config.reserve_audio_track,
            "仅录音需要开启系统声音或麦克风"
        );
        std::fs::create_dir_all(&config.output_dir)?;
        let (commands, rx) = unbounded();
        let (video_events_tx, video_events) = unbounded();
        let stats = Arc::new(Mutex::new(RecordingStats {
            state: RecordingState::Starting,
            ..Default::default()
        }));
        let shared = stats.clone();
        let preview = Arc::new(crate::preview::PreviewSlot::default());
        let worker_preview = preview.clone();
        let worker = thread::Builder::new()
            .name("opencap-recording".into())
            .spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    run(
                        config,
                        rx,
                        shared.clone(),
                        worker_preview,
                        audio_observers,
                        video_events_tx,
                    )
                }));
                let error = match result {
                    Ok(Ok(())) => None,
                    Ok(Err(error)) => Some(format!("{error:#}")),
                    Err(_) => Some("录制线程异常退出，已写入的临时文件可尝试恢复".into()),
                };
                if let Some(error) = error {
                    let mut s = shared.lock();
                    s.state = RecordingState::Failed;
                    s.error = Some(error);
                }
            })?;
        Ok(Self {
            commands,
            stats,
            worker: Some(worker),
            preview,
            video_events,
        })
    }
    pub fn command(&self, command: RecordingCommand) {
        let _ = self.commands.try_send(command);
    }
    pub fn stats(&self) -> RecordingStats {
        self.stats.lock().clone()
    }
    pub fn audio_levels(&self) -> (AudioRouteLevels, AudioRouteLevels) {
        let stats = self.stats.lock();
        (
            AudioRouteLevels {
                input: AudioLevel {
                    rms: stats.system_input_rms,
                    peak: stats.system_input_peak,
                },
                processed: AudioLevel {
                    rms: stats.system_rms,
                    peak: stats.system_peak,
                },
            },
            AudioRouteLevels {
                input: AudioLevel {
                    rms: stats.microphone_input_rms,
                    peak: stats.microphone_input_peak,
                },
                processed: AudioLevel {
                    rms: stats.microphone_rms,
                    peak: stats.microphone_peak,
                },
            },
        )
    }
    pub fn enable_preview(&self, enabled: bool) {
        self.preview.enable(enabled);
    }
    pub fn take_preview(&self) -> Option<crate::RecordingPreview> {
        self.preview.take()
    }
    pub fn set_audio(&self, routing: AudioRouting) -> Result<()> {
        self.commands
            .try_send(RecordingCommand::SetAudio(routing))
            .context("音频设置尚未应用，请稍后重试")
    }
    pub fn set_video_source(&self, request_id: u64, target: Option<CaptureTarget>) -> Result<()> {
        self.commands
            .try_send(RecordingCommand::SetVideoSource { request_id, target })
            .context("画面切换请求未发送，请稍后重试")
    }
    pub fn take_video_source_event(&self) -> Option<VideoSourceEvent> {
        self.video_events.try_recv().ok()
    }
    pub fn finished(&self) -> bool {
        self.worker.as_ref().is_none_or(|w| w.is_finished())
    }
    pub fn join(&mut self) {
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
    }
}
impl Drop for RecordingSession {
    fn drop(&mut self) {
        self.command(RecordingCommand::Stop);
        self.join();
    }
}
fn unique_output(dir: &Path, audio_only: bool) -> Result<(PathBuf, PathBuf)> {
    let stamp = chrono::Local::now().format("%Y-%m-%d_%H-%M-%S");
    let base = create_meeting_base(dir, &stamp.to_string())?;
    let extension = if audio_only { "m4a" } else { "mp4" };
    let output = base.with_extension(extension);
    let partial = base.with_extension(format!("partial.{extension}"));
    std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&partial)?;
    register_meeting_asset(
        &base,
        if audio_only {
            "recording_audio"
        } else {
            "recording_video"
        },
        AssetOwnership::Managed,
        Path::new(output.file_name().context("录制文件名无效")?),
    )?;
    let report = base.with_extension("recording.json");
    register_meeting_asset(
        &base,
        "recording_report",
        AssetOwnership::Managed,
        Path::new(report.file_name().context("录制报告文件名无效")?),
    )?;
    Ok((output, partial))
}

/// Wait without consuming: the recording loop drains commands before media.
/// Senders are kept alive by `run`, so disconnected optional backends do not
/// continuously wake `Select` (notably audio-only sessions without video).
fn wait_for_work(
    commands: &Receiver<RecordingCommand>,
    video: &Receiver<VideoFrame>,
    audio: &Receiver<AudioChunk>,
    errors: &Receiver<String>,
    warnings: &Receiver<String>,
    listen_video: bool,
    timeout: Duration,
) {
    let mut select = Select::new();
    select.recv(commands);
    if listen_video {
        select.recv(video);
    }
    select.recv(audio);
    select.recv(errors);
    select.recv(warnings);
    let _ = select.ready_timeout(timeout);
}

fn until_media_deadline(now_us: i64, due_us: Option<i64>) -> Option<Duration> {
    due_us.map(|due| Duration::from_micros(due.saturating_sub(now_us).max(0) as u64))
}
/// Microphone conditioning runs on the capture side so the level meter and the
/// recorded track always see the same signal.
struct MicChain {
    enabled: bool,
    denoiser: MicDenoiser,
    last_end_us: Option<i64>,
    last_generation: u64,
}

fn condition_audio(mic: &mut MicChain, chunk: &mut AudioChunk, system_gain: f32) {
    mic.apply(chunk);
    if chunk.kind == AudioKind::System && system_gain > 1.0 {
        for sample in &mut chunk.samples {
            *sample = crate::mixer::soft_limit(*sample * system_gain);
        }
    }
}
impl MicChain {
    fn new(config: &RecordingConfig) -> Self {
        Self {
            enabled: config.mic_denoise,
            denoiser: MicDenoiser::new(48_000),
            last_end_us: None,
            last_generation: 0,
        }
    }
    fn apply(&mut self, chunk: &mut AudioChunk) {
        if self.enabled && chunk.kind == AudioKind::Microphone {
            self.last_end_us = Some(chunk.pts_us + chunk.samples.len() as i64 / 2 * 1000 / 48);
            self.last_generation = chunk.generation;
            self.denoiser.process(&mut chunk.samples);
            chunk.pts_us -= MicDenoiser::LATENCY_FRAMES as i64 * 1000 / 48;
        }
    }
    fn flush(&mut self) -> Option<AudioChunk> {
        let end = self.last_end_us.take()?;
        let mut samples = vec![0.0; MicDenoiser::LATENCY_FRAMES * 2];
        self.denoiser.process(&mut samples);
        Some(AudioChunk {
            generation: self.last_generation,
            kind: AudioKind::Microphone,
            pts_us: end - MicDenoiser::LATENCY_FRAMES as i64 * 1000 / 48,
            samples,
        })
    }
    fn reset(&mut self) {
        self.denoiser = MicDenoiser::new(48_000);
        self.last_end_us = None;
    }
}

#[cfg(windows)]
type NativeCapture = opencap_platform::WindowsCapture;
#[cfg(target_os = "macos")]
type NativeCapture = opencap_platform::MacCapture;
#[cfg(target_os = "linux")]
type NativeCapture = opencap_platform::LinuxCapture;

struct CaptureCandidate {
    target: CaptureTarget,
    capture: NativeCapture,
    frames: Receiver<VideoFrame>,
    errors: Receiver<String>,
    first: VideoFrame,
    video_writer: Option<crate::mux::PreparedVideoWriter>,
}

struct PendingVideoSwitch {
    request_id: u64,
    result: Receiver<Result<CaptureCandidate, String>>,
    cancel: Arc<std::sync::atomic::AtomicBool>,
    worker: JoinHandle<()>,
}

struct PendingAudioOnly {
    request_id: u64,
    result: Receiver<Result<(), String>>,
    stopped: Option<Result<(), String>>,
    worker: JoinHandle<()>,
}

fn stop_capture_for_audio_only(
    request_id: u64,
    capture: Option<NativeCapture>,
) -> Result<PendingAudioOnly> {
    let (tx, result) = bounded(1);
    let worker = thread::Builder::new()
        .name("opencap-stop-source".into())
        .spawn(move || {
            let mut capture = capture;
            let stopped = capture.as_mut().map_or(Ok(()), |capture| {
                capture.stop().map_err(|error| format!("{error:#}"))
            });
            drop(capture);
            let _ = tx.send(stopped);
        })?;
    Ok(PendingAudioOnly {
        request_id,
        result,
        stopped: None,
        worker,
    })
}

fn prepare_video_switch(
    request_id: u64,
    target: CaptureTarget,
    config: &RecordingConfig,
    clock: &RecordingClock,
    dropped: &Arc<AtomicU64>,
    metrics: &Arc<CaptureMetrics>,
    video_partial: Option<PathBuf>,
) -> Result<PendingVideoSwitch> {
    let mut candidate_config = config.clone();
    candidate_config.audio_only = false;
    candidate_config.target = target.clone();
    let clock = clock.clone();
    let dropped = dropped.clone();
    let metrics = metrics.clone();
    let cancel = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let cancelled = cancel.clone();
    let (tx, result) = bounded(1);
    let worker = thread::Builder::new()
        .name("opencap-switch-source".into())
        .spawn(move || {
            let prepared = (|| -> Result<CaptureCandidate> {
                let (frame_tx, frames) = bounded(2);
                let (error_tx, errors) = bounded(8);
                let capture = opencap_platform::start_capture(
                    &candidate_config,
                    clock,
                    frame_tx,
                    frames.clone(),
                    error_tx,
                    dropped,
                    metrics,
                )?;
                let deadline = Instant::now() + Duration::from_secs(10);
                let first = loop {
                    anyhow::ensure!(!cancelled.load(Ordering::Acquire), "画面切换已取消");
                    if let Ok(error) = errors.try_recv() {
                        anyhow::bail!("{error}");
                    }
                    if capture.is_finished() {
                        anyhow::bail!("新画面采集已结束");
                    }
                    match frames.recv_timeout(Duration::from_millis(100)) {
                        Ok(frame) => break frame,
                        Err(crossbeam_channel::RecvTimeoutError::Disconnected) => {
                            anyhow::bail!("新画面采集已断开")
                        }
                        Err(crossbeam_channel::RecvTimeoutError::Timeout)
                            if Instant::now() >= deadline =>
                        {
                            anyhow::bail!("新画面在 10 秒内没有返回图像")
                        }
                        Err(crossbeam_channel::RecvTimeoutError::Timeout) => {}
                    }
                };
                let video_writer = video_partial
                    .as_ref()
                    .map(|path| {
                        MediaWriter::prepare_video_only(
                            path,
                            first.width,
                            first.height,
                            &candidate_config,
                        )
                    })
                    .transpose()?;
                anyhow::ensure!(!cancelled.load(Ordering::Acquire), "画面切换已取消");
                Ok(CaptureCandidate {
                    target,
                    capture,
                    frames,
                    errors,
                    first,
                    video_writer,
                })
            })()
            .map_err(|error| format!("{error:#}"));
            let _ = tx.send(prepared);
        })?;
    Ok(PendingVideoSwitch {
        request_id,
        result,
        cancel,
        worker,
    })
}

fn black_frame(width: u32, height: u32, pts_us: i64) -> Result<VideoFrame> {
    let stride = (width as usize)
        .checked_mul(4)
        .context("占位画面尺寸过大")?;
    let len = stride
        .checked_mul(height as usize)
        .context("占位画面尺寸过大")?;
    let mut data = vec![0; len];
    data.resize(len.saturating_add(VideoFrame::PADDING), 0);
    Ok(VideoFrame {
        width,
        height,
        stride,
        pts_us,
        data: Arc::new(data),
    })
}

fn remove_owned_file(path: &Path, identity: &same_file::Handle) -> Result<()> {
    let metadata = std::fs::symlink_metadata(path)?;
    anyhow::ensure!(metadata.file_type().is_file(), "临时文件不再是普通文件");
    let current = same_file::Handle::from_file(opencap_core::open_regular_file_for_read(path)?)?;
    anyhow::ensure!(&current == identity, "临时文件已被替换，未删除");
    std::fs::remove_file(path)?;
    Ok(())
}

fn activate_split_writer(
    prepared: crate::mux::PreparedVideoWriter,
    video_partial: &Path,
    audio_partial: &Path,
    marker: &Path,
    meeting_id: &str,
    width: u32,
    height: u32,
) -> Result<MediaWriter> {
    let video_identity =
        same_file::Handle::from_file(opencap_core::open_regular_file_for_read(video_partial)?)?;
    let audio_name = audio_partial
        .file_name()
        .and_then(|name| name.to_str())
        .context("音频片段名称无效")?;
    let video_name = video_partial
        .file_name()
        .and_then(|name| name.to_str())
        .context("画面片段名称无效")?;
    let record = serde_json::json!({"version":1,
        "audio": audio_name,
        "video": video_name});
    opencap_core::atomic_create_bytes(marker, &serde_json::to_vec(&record)?)?;
    let marker_identity =
        same_file::Handle::from_file(opencap_core::open_regular_file_for_read(marker)?)?;
    let mut writer = prepared.activate();
    let result = black_frame(width, height, 0)
        .and_then(|frame| writer.video(&frame))
        .and_then(|_| promote_recording_audio_to_video(video_partial, meeting_id));
    if let Err(error) = result {
        drop(writer);
        let _ = remove_owned_file(video_partial, &video_identity);
        let _ = remove_owned_file(marker, &marker_identity);
        return Err(error);
    }
    Ok(writer)
}

fn run(
    config: RecordingConfig,
    commands: Receiver<RecordingCommand>,
    stats: Arc<Mutex<RecordingStats>>,
    preview: Arc<crate::preview::PreviewSlot>,
    audio_observers: Vec<AudioSubscription>,
    video_events: Sender<VideoSourceEvent>,
) -> Result<()> {
    let clock = RecordingClock::new();
    let (video_tx, mut video_rx) = bounded(2);
    let (audio_tx, audio_rx) = bounded(256);
    let (errors_tx, mut errors_rx) = bounded(8);
    let (warn_tx, warn_rx) = bounded(16);
    let _channel_keepalive = (
        video_tx.clone(),
        audio_tx.clone(),
        errors_tx.clone(),
        warn_tx.clone(),
    );
    let dropped = Arc::new(AtomicU64::new(0));
    let capture_metrics = Arc::new(CaptureMetrics::default());
    let mut capture = if config.audio_only {
        None
    } else {
        Some(opencap_platform::start_capture(
            &config,
            clock.clone(),
            video_tx,
            video_rx.clone(),
            errors_tx,
            dropped.clone(),
            capture_metrics.clone(),
        )?)
    };
    let mut capture_path = capture.as_ref().map_or(
        "native system audio / microphone only; no video capture",
        |capture| capture.capture_path(),
    );
    let first = if let Some(capture) = &capture {
        stats
            .lock()
            .warnings
            .extend(capture.warnings().iter().cloned());
        Some(
            video_rx
                .recv_timeout(Duration::from_secs(10))
                .context("No capture frames received within 10 seconds")?,
        )
    } else {
        None
    };
    let (mut output, partial) = unique_output(&config.output_dir, config.audio_only)?;
    // Keep the identity pinned until the recording, report and exports finish.
    let _meeting_activity = managed_meeting_activity(&output)?;
    let recording_meeting_id = meeting_manifest(&output)?
        .context("录制会议清单不可用")?
        .meeting_id;
    if !config.audio_only && config.separate_audio {
        let audio = output.with_extension("m4a");
        register_meeting_asset(
            &output,
            "recording_audio",
            AssetOwnership::Managed,
            Path::new(audio.file_name().context("录音文件名无效")?),
        )?;
    }
    stats.lock().output = Some(partial.clone());
    let mut writer = if let Some(first) = &first {
        MediaWriter::new(&partial, first.width, first.height, &config)?
    } else {
        MediaWriter::new_audio(&partial, &config)?
    };
    // Only sessions which began audio-only need a second, video-only fragment.
    // Sessions that began with video already have a video track in `writer`.
    let mut video_writer: Option<MediaWriter> = None;
    let video_partial = output.with_extension("partial.mp4");
    let split_marker = output.with_extension("capture-split.json");
    let mut active_source = (!config.audio_only).then(|| config.target.clone());
    let mut pending_video: Option<PendingVideoSwitch> = None;
    let mut pending_audio_only: Option<PendingAudioOnly> = None;
    let mut old_capture_workers: Vec<JoinHandle<()>> = Vec::new();
    let mut paused_video_request: Option<(u64, Option<CaptureTarget>)> = None;
    let mut video_changes = vec![serde_json::json!({"at_us": 0, "target": active_source})];
    for observer in audio_observers {
        writer.observe_audio_source_for(
            observer.sender,
            observer.source,
            observer.consumer.label(),
        )?;
    }
    // Encoder probing can take seconds; start the recording timeline only once ready.
    let video_epoch = clock.now_us();
    // Wall-clock observation at the media timeline origin, kept separate
    // from the monotonic clock used for synchronization and duration.
    let recording_started_unix_ms = chrono::Utc::now().timestamp_millis();
    let mut audio = opencap_platform::start_audio(&config, clock.clone(), audio_tx, warn_tx);
    let mut routing = config.audio_routing();
    let mut mic = MicChain::new(&config);
    let mut system_gain = config.system_audio_gain;
    let mut audio_changes = Vec::new();
    let mut boundary_discarded_audio_chunks = 0u64;
    let mut boundary_discarded_audio_frames = 0u64;
    let mut prior_route_states = Vec::<AudioRouteStatus>::new();
    let mut peaks = [0.0f32; 2];
    let mut meters = [AudioMeter::default(), AudioMeter::default()];
    let mut inputs = [AudioMeter::default(), AudioMeter::default()];
    let mut level_meter_enabled = config.monitor_levels;
    let mut meter_tick = Instant::now();
    let mut latest = first;
    let mut preview_tick = None;
    let mut policy = FramePolicy::default();
    if let Some(latest) = latest.as_mut() {
        latest.pts_us = 0;
        while let Ok(mut frame) = video_rx.try_recv() {
            frame.pts_us = 0;
            *latest = frame;
        }
        writer.video(latest)?;
        preview.publish(latest, &mut preview_tick);
        let _ = policy.accept(latest, &config);
    }
    dropped.store(0, Ordering::Relaxed);
    capture_metrics.reset_counters();
    {
        let mut s = stats.lock();
        s.state = RecordingState::Recording;
        s.encoder = writer
            .video
            .as_ref()
            .map(|v| v.name.clone())
            .unwrap_or_else(|| "aac".into());
        s.audio_routing = routing.clone();
    }
    let began = Instant::now();
    let mut loop_max_ms = 0.0f64;
    let mut loop_iterations = 0u64;
    let mut encode_max_ms = 0.0f64;
    let mut preview_max_ms = 0.0f64;
    let mut audio_write_max_ms = 0.0f64;
    let mut preview_timing = crate::timing::TimingHistogram::default();
    let mut audio_timing = crate::timing::TimingHistogram::default();
    // Bounded history in the existing report: no new telemetry files or services.
    let mut performance_samples = std::collections::VecDeque::new();
    let mut performance_samples_discarded = 0u64;
    let mut tick = Instant::now();
    let mut audio_retry_tick = Instant::now();
    let mut last_frames = 0;
    let mut capture_received = 0u64;
    let mut last_captured = 0u64;
    let mut last_bytes = 0;
    let mut meter = opencap_platform::ProcessMeter::default();
    let mut stop_reason = None;
    let mut last_capture = Instant::now();
    let mut idle_warned = false;
    let mut silent_audio_since = [Instant::now(); 2];
    let mut silent_audio_warned = [false; 2];
    loop {
        let loop_started = Instant::now();
        loop_iterations += 1;
        let mut stop = false;
        let mut requested_video = if clock.is_paused() {
            None
        } else {
            paused_video_request.take()
        };
        loop {
            let cmd = match commands.try_recv() {
                Ok(cmd) => cmd,
                Err(TryRecvError::Empty) => break,
                Err(TryRecvError::Disconnected) => {
                    stop = true;
                    break;
                }
            };
            match cmd {
                RecordingCommand::Pause => {
                    if clock.is_paused() {
                        continue;
                    }
                    clock.pause();
                    // Preserve the last captured syllable before resetting the
                    // delayed microphone filter on resume.
                    for mut chunk in audio_rx.try_iter() {
                        if chunk.generation != clock.snapshot().2 {
                            boundary_discarded_audio_chunks =
                                boundary_discarded_audio_chunks.saturating_add(1);
                            boundary_discarded_audio_frames = boundary_discarded_audio_frames
                                .saturating_add((chunk.samples.len() / 2) as u64);
                            continue;
                        }
                        condition_audio(&mut mic, &mut chunk, system_gain);
                        rebase_audio(&mut chunk, video_epoch);
                        writer.audio(chunk);
                    }
                    if let Some(mut tail) = mic.flush() {
                        rebase_audio(&mut tail, video_epoch);
                        writer.audio(tail);
                    }
                    mic.reset();
                    writer.audio_until((clock.now_us() - video_epoch).max(0), false)?;
                    writer.audio_boundary();
                    stats.lock().state = RecordingState::Paused;
                }
                RecordingCommand::Resume => {
                    if !clock.is_paused() {
                        continue;
                    }
                    // Callbacks that began just before pause can arrive after
                    // the pause drain. They belong to the closed audio epoch.
                    for chunk in audio_rx.try_iter() {
                        boundary_discarded_audio_chunks =
                            boundary_discarded_audio_chunks.saturating_add(1);
                        boundary_discarded_audio_frames = boundary_discarded_audio_frames
                            .saturating_add((chunk.samples.len() / 2) as u64);
                    }
                    // Discard queued frames from the pause boundary; the
                    // last displayed frame remains until a fresh capture.
                    for _ in video_rx.try_iter() {}
                    mic.reset();
                    audio.clear_sample_times();
                    clock.resume();
                    for route in &mut stats.lock().audio_routes {
                        route.last_sample_at_us = None;
                    }
                    last_capture = Instant::now();
                    idle_warned = false;
                    silent_audio_since = [Instant::now(); 2];
                    silent_audio_warned = [false; 2];
                    stats.lock().state = RecordingState::Recording;
                }
                RecordingCommand::Stop => {
                    stop = true;
                    break;
                }
                RecordingCommand::SetLevelMeter(enabled) => {
                    level_meter_enabled = enabled;
                    meter_tick = Instant::now();
                    for meter in meters.iter_mut().chain(inputs.iter_mut()) {
                        meter.reset();
                    }
                    if !enabled {
                        let mut s = stats.lock();
                        s.system_rms = 0.0;
                        s.system_peak = 0.0;
                        s.microphone_rms = 0.0;
                        s.microphone_peak = 0.0;
                        s.system_input_rms = 0.0;
                        s.system_input_peak = 0.0;
                        s.microphone_input_rms = 0.0;
                        s.microphone_input_peak = 0.0;
                    }
                }
                RecordingCommand::SetMicDenoise(enabled) => {
                    if mic.enabled == enabled {
                        continue;
                    }
                    if let Some(mut tail) = mic.flush() {
                        rebase_audio(&mut tail, video_epoch);
                        writer.audio(tail);
                    }
                    mic.enabled = enabled;
                    mic.reset();
                }
                RecordingCommand::SetSystemGain(gain) => {
                    if gain.is_finite() && (1.0..=3.0).contains(&gain) {
                        system_gain = gain;
                    }
                }
                RecordingCommand::SetVideoSource { request_id, target } => {
                    if pending_video.is_some()
                        || pending_audio_only.is_some()
                        || requested_video.is_some()
                        || paused_video_request.is_some()
                    {
                        let _ = video_events.send(VideoSourceEvent::Failed {
                            request_id,
                            error: "上一项画面切换尚未完成".into(),
                        });
                    } else if clock.is_paused() {
                        paused_video_request = Some((request_id, target));
                    } else {
                        requested_video = Some((request_id, target));
                    }
                }
                RecordingCommand::SetAudio(next) => {
                    if writer.audio_cursor_us().is_none() {
                        stats
                            .lock()
                            .warnings
                            .push("本次录制未预留音轨，请停止后重新录制以启用声音".into());
                        continue;
                    }
                    let changed: Vec<_> = [AudioKind::System, AudioKind::Microphone]
                        .into_iter()
                        .filter(|&kind| {
                            routing.enabled(kind) != next.enabled(kind)
                                || routing.device(kind) != next.device(kind)
                        })
                        .collect();
                    audio.reconfigure(&next);
                    // Changed workers have stopped. Discard their queued data and clear
                    // their unencoded samples without discarding the other audio route.
                    for mut chunk in audio_rx.try_iter() {
                        if !changed.contains(&chunk.kind)
                            && chunk.generation == clock.snapshot().2
                            && !clock.is_paused()
                        {
                            condition_audio(&mut mic, &mut chunk, system_gain);
                            rebase_audio(&mut chunk, video_epoch);
                            writer.audio(chunk);
                        }
                    }
                    for &kind in &changed {
                        writer.clear_audio_route(kind);
                        if kind == AudioKind::Microphone {
                            mic.reset();
                        }
                        let index = usize::from(kind == AudioKind::Microphone);
                        peaks[index] = 0.0;
                        meters[index].reset();
                        inputs[index].reset();
                        silent_audio_since[index] = Instant::now();
                        silent_audio_warned[index] = false;
                    }
                    routing = next;
                    let mut changed_status = audio.route_status();
                    changed_status.retain(|route| {
                        changed.contains(&route.kind) && routing.enabled(route.kind)
                    });
                    for kind in changed
                        .iter()
                        .copied()
                        .filter(|kind| routing.enabled(*kind))
                    {
                        if !changed_status.iter().any(|route| route.kind == kind) {
                            let requested = routing.device(kind).clone();
                            changed_status.push(AudioRouteStatus {
                                kind,
                                follow_default: requested.is_none(),
                                requested_device_id: requested,
                                resolved_device_id: None,
                                resolved_device_name: None,
                                health: AudioRouteHealth::Waiting,
                                last_sample_at_us: None,
                                reason: Some("采集线程未启动，正在重试".into()),
                            });
                        }
                    }
                    for route in &mut changed_status {
                        route.last_sample_at_us = route
                            .last_sample_at_us
                            .map(|time| (time - video_epoch).max(0));
                    }
                    let mut s = stats.lock();
                    s.audio_routing = routing.clone();
                    s.audio_routes
                        .retain(|route| !changed.contains(&route.kind));
                    s.audio_routes.extend(changed_status);
                    if changed.contains(&AudioKind::System) {
                        s.system_peak = 0.0;
                        s.system_rms = 0.0;
                        s.system_input_rms = 0.0;
                        s.system_input_peak = 0.0;
                    }
                    if changed.contains(&AudioKind::Microphone) {
                        s.microphone_peak = 0.0;
                        s.microphone_rms = 0.0;
                        s.microphone_input_rms = 0.0;
                        s.microphone_input_peak = 0.0;
                    }
                    audio_changes.push(serde_json::json!({"at_us": (clock.now_us() - video_epoch).max(0), "routing": routing}));
                }
            }
        }
        if stop {
            break;
        }
        if !clock.is_paused() && requested_video.is_none() {
            requested_video = paused_video_request.take();
        }
        if let Some((request_id, target)) = requested_video {
            if target == active_source
                && pending_video.is_none()
                && pending_audio_only.is_none()
                && (target.is_some() || old_capture_workers.is_empty())
            {
                let _ = video_events.send(VideoSourceEvent::Applied {
                    request_id: Some(request_id),
                    target,
                });
            } else if let Some(target) = target {
                let separate_path = (writer.video.is_none() && video_writer.is_none())
                    .then(|| video_partial.clone());
                match prepare_video_switch(
                    request_id,
                    target,
                    &config,
                    &clock,
                    &dropped,
                    &capture_metrics,
                    separate_path,
                ) {
                    Ok(pending) => pending_video = Some(pending),
                    Err(error) => {
                        let _ = video_events.send(VideoSourceEvent::Failed {
                            request_id,
                            error: format!("{error:#}"),
                        });
                    }
                }
            } else if let Some(old_capture) = capture.take() {
                let now = (clock.now_us() - video_epoch).max(0);
                let active_writer = video_writer.as_mut().unwrap_or(&mut writer);
                if let Some(encoder) = active_writer.video.as_ref() {
                    let frame = black_frame(encoder.inner.width(), encoder.inner.height(), now)?;
                    active_writer.video(&frame)?;
                    preview.publish(&frame, &mut preview_tick);
                    latest = Some(frame);
                    policy = FramePolicy::default();
                }
                active_source = None;
                video_changes.push(serde_json::json!({"at_us": now, "target": null}));
                match stop_capture_for_audio_only(request_id, Some(old_capture)) {
                    Ok(pending) => pending_audio_only = Some(pending),
                    Err(error) => {
                        for worker in old_capture_workers.drain(..) {
                            let _ = worker.join();
                        }
                        let _ = video_events.send(VideoSourceEvent::Applied {
                            request_id: None,
                            target: None,
                        });
                        let _ = video_events.send(VideoSourceEvent::Failed {
                            request_id,
                            error: format!("画面已转黑，但无法确认屏幕采集已停止：{error:#}"),
                        });
                        stats
                            .lock()
                            .warnings
                            .push(format!("画面已关闭，但无法等待采集线程：{error:#}"));
                    }
                }
            } else {
                active_source = None;
                if old_capture_workers.is_empty() {
                    let _ = video_events.send(VideoSourceEvent::Applied {
                        request_id: Some(request_id),
                        target: None,
                    });
                } else {
                    match stop_capture_for_audio_only(request_id, None) {
                        Ok(pending) => pending_audio_only = Some(pending),
                        Err(error) => {
                            for worker in old_capture_workers.drain(..) {
                                let _ = worker.join();
                            }
                            stats
                                .lock()
                                .warnings
                                .push(format!("画面已关闭，但无法启动等待线程：{error:#}"));
                            let _ = video_events.send(VideoSourceEvent::Applied {
                                request_id: Some(request_id),
                                target: None,
                            });
                        }
                    }
                }
            }
        }
        let mut old_index = 0;
        while old_index < old_capture_workers.len() {
            if old_capture_workers[old_index].is_finished() {
                let _ = old_capture_workers.swap_remove(old_index).join();
            } else {
                old_index += 1;
            }
        }
        if let Some(pending) = pending_audio_only.as_mut() {
            let result = match pending.result.try_recv() {
                Ok(result) => Some(result),
                Err(crossbeam_channel::TryRecvError::Disconnected) => {
                    Some(Err("采集关闭线程意外退出".into()))
                }
                Err(crossbeam_channel::TryRecvError::Empty) => None,
            };
            if result.is_some() && pending.stopped.is_none() {
                pending.stopped = result;
            }
            if pending.stopped.is_some() && old_capture_workers.is_empty() {
                let pending = pending_audio_only.take().unwrap();
                let _ = pending.worker.join();
                if let Some(Err(error)) = pending.stopped {
                    stats
                        .lock()
                        .warnings
                        .push(format!("关闭旧画面时发生错误：{error}"));
                    let _ = video_events.send(VideoSourceEvent::Applied {
                        request_id: None,
                        target: None,
                    });
                    let _ = video_events.send(VideoSourceEvent::Failed {
                        request_id: pending.request_id,
                        error: format!("画面已转黑，但无法确认屏幕采集已停止：{error}"),
                    });
                } else {
                    let _ = video_events.send(VideoSourceEvent::Applied {
                        request_id: Some(pending.request_id),
                        target: None,
                    });
                }
            }
        }
        if !clock.is_paused()
            && let Some(pending) = pending_video.as_ref()
        {
            let result = match pending.result.try_recv() {
                Ok(result) => Some(result),
                Err(crossbeam_channel::TryRecvError::Disconnected) => {
                    Some(Err("画面切换线程意外退出".into()))
                }
                Err(crossbeam_channel::TryRecvError::Empty) => None,
            };
            if let Some(result) = result {
                let pending = pending_video.take().unwrap();
                let _ = pending.worker.join();
                match result {
                    Ok(mut candidate) => {
                        let split_result = if let Some(prepared) = candidate.video_writer.take() {
                            activate_split_writer(
                                prepared,
                                &video_partial,
                                &partial,
                                &split_marker,
                                &recording_meeting_id,
                                candidate.first.width,
                                candidate.first.height,
                            )
                            .map(|next| {
                                video_writer = Some(next);
                                stats.lock().output = Some(video_partial.clone());
                            })
                        } else {
                            Ok(())
                        };
                        match split_result {
                            Ok(()) => {
                                capture_path = candidate.capture.capture_path();
                                if let Some(old) = capture.replace(candidate.capture) {
                                    match thread::Builder::new()
                                        .name("opencap-old-source".into())
                                        .spawn(move || drop(old))
                                    {
                                        Ok(worker) => old_capture_workers.push(worker),
                                        Err(error) => stats
                                            .lock()
                                            .warnings
                                            .push(format!("旧采集线程退出失败：{error}")),
                                    }
                                }
                                let first = candidate
                                    .frames
                                    .try_iter()
                                    .last()
                                    .unwrap_or(candidate.first);
                                video_rx = candidate.frames;
                                errors_rx = candidate.errors;
                                latest = Some(first);
                                active_source = Some(candidate.target.clone());
                                stats.lock().encoder = video_writer
                                    .as_ref()
                                    .unwrap_or(&writer)
                                    .video
                                    .as_ref()
                                    .map(|video| video.name.clone())
                                    .unwrap_or_else(|| "aac".into());
                                let now = (clock.now_us() - video_epoch).max(0);
                                video_changes.push(
                                    serde_json::json!({"at_us": now, "target": candidate.target}),
                                );
                                policy = FramePolicy::default();
                                last_capture = Instant::now();
                                idle_warned = false;
                                let _ = video_events.send(VideoSourceEvent::Applied {
                                    request_id: Some(pending.request_id),
                                    target: active_source.clone(),
                                });
                            }
                            Err(error) => {
                                let _ = video_events.send(VideoSourceEvent::Failed {
                                    request_id: pending.request_id,
                                    error: format!("{error:#}"),
                                });
                            }
                        }
                    }
                    Err(error) => {
                        let _ = video_events.send(VideoSourceEvent::Failed {
                            request_id: pending.request_id,
                            error,
                        });
                    }
                }
            }
        }
        if active_source.is_some() {
            let lost = errors_rx.try_recv().ok().or_else(|| {
                capture
                    .as_ref()
                    .is_some_and(|c| c.is_finished())
                    .then(|| "屏幕采集线程已结束".into())
            });
            if let Some(reason) = lost {
                if let Some(old) = capture.take() {
                    match thread::Builder::new()
                        .name("opencap-lost-source".into())
                        .spawn(move || drop(old))
                    {
                        Ok(worker) => old_capture_workers.push(worker),
                        Err(error) => stats
                            .lock()
                            .warnings
                            .push(format!("旧采集线程退出失败：{error}")),
                    }
                }
                let now = (clock.now_us() - video_epoch).max(0);
                let active_writer = video_writer.as_mut().unwrap_or(&mut writer);
                if let Some(encoder) = active_writer.video.as_ref() {
                    let frame = black_frame(encoder.inner.width(), encoder.inner.height(), now)?;
                    active_writer.video(&frame)?;
                    preview.publish(&frame, &mut preview_tick);
                    latest = Some(frame);
                    policy = FramePolicy::default();
                }
                active_source = None;
                video_changes
                    .push(serde_json::json!({"at_us": now, "target": null, "reason": reason}));
                stats.lock().warnings.push(format!(
                    "{reason}；当前画面为黑屏，请检查音频并重新选择画面"
                ));
                let _ = video_events.send(VideoSourceEvent::Applied {
                    request_id: None,
                    target: None,
                });
            }
        }
        for warning in warn_rx.try_iter() {
            stats.lock().warnings.push(warning);
        }
        let now = (clock.now_us() - video_epoch).max(0);
        while let Ok(mut chunk) = audio_rx.try_recv() {
            let (_, paused, generation) = clock.snapshot();
            if paused || chunk.generation != generation {
                boundary_discarded_audio_chunks = boundary_discarded_audio_chunks.saturating_add(1);
                boundary_discarded_audio_frames = boundary_discarded_audio_frames
                    .saturating_add((chunk.samples.len() / 2) as u64);
                continue;
            }
            let index = usize::from(chunk.kind == AudioKind::Microphone);
            if level_meter_enabled {
                inputs[index].update(&chunk.samples, Instant::now());
            }
            condition_audio(&mut mic, &mut chunk, system_gain);
            if level_meter_enabled {
                meters[index].update(&chunk.samples, Instant::now());
            }
            peaks[index] = chunk
                .samples
                .iter()
                .filter(|v| v.is_finite())
                .fold(peaks[index], |peak, value| peak.max(value.abs().min(1.0)));
            rebase_audio(&mut chunk, video_epoch);
            writer.audio(chunk);
        }
        if !clock.is_paused() {
            while let Ok(mut frame) = video_rx.try_recv() {
                capture_received += 1;
                frame.pts_us = (frame.pts_us - video_epoch).max(0);
                latest = Some(frame);
                last_capture = Instant::now();
                idle_warned = false;
            }
            if let Some(latest) = &latest {
                let mut frame = latest.clone();
                // Cached frames carry the current media time, including static end tails.
                frame.pts_us = now;
                if policy.accept(&frame, &config) {
                    let measured = Instant::now();
                    video_writer.as_mut().unwrap_or(&mut writer).video(&frame)?;
                    encode_max_ms = encode_max_ms.max(measured.elapsed().as_secs_f64() * 1000.);
                    let measured = Instant::now();
                    preview.publish(&frame, &mut preview_tick);
                    let elapsed = measured.elapsed();
                    preview_timing.record(elapsed);
                    preview_max_ms = preview_max_ms.max(elapsed.as_secs_f64() * 1000.);
                }
            }
            let measured = Instant::now();
            writer.audio_until((now - 150_000).max(0), false)?;
            let elapsed = measured.elapsed();
            audio_timing.record(elapsed);
            audio_write_max_ms = audio_write_max_ms.max(elapsed.as_secs_f64() * 1000.);
        }
        loop_max_ms = loop_max_ms.max(loop_started.elapsed().as_secs_f64() * 1000.);
        if level_meter_enabled && meter_tick.elapsed() >= Duration::from_millis(40) {
            let now = Instant::now();
            let mut s = stats.lock();
            let levels = if clock.is_paused() {
                for meter in &mut meters {
                    meter.reset();
                }
                for meter in &mut inputs {
                    meter.reset();
                }
                [AudioLevel::default(), AudioLevel::default()]
            } else {
                [meters[0].level(now), meters[1].level(now)]
            };
            s.system_rms = levels[0].rms;
            s.system_peak = levels[0].peak;
            s.microphone_rms = levels[1].rms;
            s.microphone_peak = levels[1].peak;
            let input_levels = [inputs[0].level(now), inputs[1].level(now)];
            s.system_input_rms = input_levels[0].rms;
            s.system_input_peak = input_levels[0].peak;
            s.microphone_input_rms = input_levels[1].rms;
            s.microphone_input_peak = input_levels[1].peak;
            meter_tick = now;
        }
        if tick.elapsed() >= Duration::from_secs(1) {
            if audio_retry_tick.elapsed() >= Duration::from_secs(5) {
                // Healthy routes are retained. Missing or unexpectedly ended
                // supervisors are restarted without waiting for a UI edit.
                audio.reconfigure(&routing);
                audio_retry_tick = Instant::now();
            }
            writer.flush_io()?;
            if let Some(video_writer) = &mut video_writer {
                video_writer.flush_io()?;
            }
            // PulseAudio-only Linux sessions do not require an X11/Wayland
            // connection. Absence of DISPLAY is not a lock-screen event.
            let requires_desktop = !(cfg!(target_os = "linux") && active_source.is_none());
            if requires_desktop && !opencap_platform::desktop_available() {
                stop_reason = Some("桌面已锁定或无法访问，录制已安全结束".into());
                break;
            }
            let bytes = std::fs::metadata(&partial)
                .map(|m| m.len())
                .unwrap_or(0)
                .saturating_add(if video_writer.is_some() {
                    std::fs::metadata(&video_partial)
                        .map(|m| m.len())
                        .unwrap_or(0)
                } else {
                    0
                });
            let elapsed = tick.elapsed().as_secs_f64();
            let (cpu, memory) = meter.sample();
            let mut route_states = audio.route_status();
            for kind in [AudioKind::System, AudioKind::Microphone] {
                if routing.enabled(kind) && !route_states.iter().any(|route| route.kind == kind) {
                    let requested = routing.device(kind).clone();
                    route_states.push(AudioRouteStatus {
                        kind,
                        follow_default: requested.is_none(),
                        requested_device_id: requested,
                        resolved_device_id: None,
                        resolved_device_name: None,
                        health: AudioRouteHealth::Waiting,
                        last_sample_at_us: None,
                        reason: Some("采集线程未启动，正在重试".into()),
                    });
                }
            }
            for route in &mut route_states {
                route.last_sample_at_us = route
                    .last_sample_at_us
                    .map(|time| (time - video_epoch).max(0));
            }
            let mut state_keys = route_states.clone();
            for route in &mut state_keys {
                route.last_sample_at_us = None;
            }
            if state_keys != prior_route_states {
                audio_changes
                    .push(serde_json::json!({"at_us": now, "resolved_routes": route_states}));
                prior_route_states = state_keys;
            }
            let mut s = stats.lock();
            s.audio_routes = route_states;
            s.duration_seconds = now as f64 / 1_000_000.0;
            let frame_count = video_writer
                .as_ref()
                .map_or(writer.frames, |video| video.frames);
            s.fps = frame_count.saturating_sub(last_frames) as f64 / elapsed;
            s.encoded_frames = frame_count;
            s.bitrate_kbps = bytes.saturating_sub(last_bytes) as f64 * 8.0 / 1000.0 / elapsed;
            s.bytes = bytes;
            s.dropped_frames = dropped.load(Ordering::Relaxed);
            // Every queue eviction was also a completed capture. The bounded
            // queue can shift up to two frames between adjacent samples.
            let captured = capture_received.saturating_add(s.dropped_frames);
            let capture_fps = if active_source.is_none() {
                None
            } else {
                Some(captured.saturating_sub(last_captured) as f64 / elapsed)
            };
            s.cpu_percent = cpu;
            s.peak_memory_bytes = memory;
            if performance_samples.len() == 1800 {
                performance_samples.pop_front();
                performance_samples_discarded = performance_samples_discarded.saturating_add(1);
            }
            performance_samples.push_back(serde_json::json!({
                "wall_seconds": began.elapsed().as_secs_f64(), "media_seconds": s.duration_seconds,
                "cpu_percent": cpu, "peak_memory_bytes": memory, "fps": s.fps,
                "capture_fps": capture_fps, "captured_frames": captured,
                "dropped_frames": s.dropped_frames, "video_queue": video_rx.len(), "audio_queue": audio_rx.len(),
                "boundary_discarded_audio_chunks": boundary_discarded_audio_chunks,
                "boundary_discarded_audio_frames": boundary_discarded_audio_frames,
                "capture_metrics": capture_metrics.snapshot(),
                "asr_pending_packets": writer.asr_pending_packets(),
                "audio_observer_dropped_packets": writer.audio_observer_drops(),
                "audio_observers": writer.audio_observer_status(), "loop_max_ms": loop_max_ms,
                "loop_iterations": loop_iterations,
                "encode_max_ms": encode_max_ms, "preview_max_ms": preview_max_ms,
                "audio_write_max_ms": audio_write_max_ms, "paused": clock.is_paused(),
                "video_stages": video_writer.as_mut().unwrap_or(&mut writer).take_video_stage_timings(),
                "preview_stage": preview_timing.take(), "audio_mix_encode_mux_stage": audio_timing.take()
            }));
            loop_max_ms = 0.;
            loop_iterations = 0;
            encode_max_ms = 0.;
            preview_max_ms = 0.;
            audio_write_max_ms = 0.;
            for (i, kind) in [AudioKind::System, AudioKind::Microphone]
                .into_iter()
                .enumerate()
            {
                if !routing.enabled(kind) || clock.is_paused() || peaks[i] > 0.0005 {
                    silent_audio_since[i] = Instant::now();
                    silent_audio_warned[i] = false;
                } else if !silent_audio_warned[i]
                    && silent_audio_since[i].elapsed() > Duration::from_secs(12)
                {
                    let what = if kind == AudioKind::System {
                        "系统声音"
                    } else {
                        "麦克风"
                    };
                    s.warnings.push(format!(
                        "{what}连续 12 秒没有检测到信号；请确认设备和权限，或打开电平检测"
                    ));
                    silent_audio_warned[i] = true;
                }
            }
            peaks = [0.0; 2];
            if active_source.is_some()
                && !idle_warned
                && !clock.is_paused()
                && matches!(active_source.as_ref(), Some(CaptureTarget::Window(_)))
                && last_capture.elapsed() > Duration::from_secs(5)
            {
                s.warnings
                    .push("窗口画面静止或不可见，当前保留最后画面".into());
                idle_warned = true;
            }
            last_frames = frame_count;
            last_captured = captured;
            last_bytes = bytes;
            tick = Instant::now();
        }
        let paused = clock.is_paused();
        let now_us = (clock.now_us() - video_epoch).max(0);
        let mut timeout = Duration::from_secs(1).saturating_sub(tick.elapsed());
        if level_meter_enabled {
            timeout = timeout.min(Duration::from_millis(40).saturating_sub(meter_tick.elapsed()));
        }
        if !paused {
            if latest.is_some()
                && let Some(next) = until_media_deadline(now_us, policy.next_due_us(&config))
            {
                timeout = timeout.min(next);
            }
            if let Some(next) = until_media_deadline(now_us, writer.next_audio_due_us()) {
                timeout = timeout.min(next);
            }
        }
        wait_for_work(
            &commands,
            &video_rx,
            &audio_rx,
            &errors_rx,
            &warn_rx,
            !paused && active_source.is_some(),
            timeout,
        );
    }
    stats.lock().state = RecordingState::Stopping;
    let (_, was_paused, stop_generation) = clock.snapshot();
    clock.pause();
    let stop_us = (clock.now_us() - video_epoch).max(1);
    if let Some(pending) = pending_video.take() {
        pending.cancel.store(true, Ordering::Release);
        let _ = pending.worker.join();
        let _ = video_events.send(VideoSourceEvent::Failed {
            request_id: pending.request_id,
            error: "录制已停止".into(),
        });
    }
    if let Some(pending) = pending_audio_only.take() {
        let _ = pending.worker.join();
    }
    for worker in old_capture_workers.drain(..) {
        let _ = worker.join();
    }
    if let Some((request_id, _)) = paused_video_request.take() {
        let _ = video_events.send(VideoSourceEvent::Failed {
            request_id,
            error: "录制已停止".into(),
        });
    }
    if let Some(capture) = capture.as_mut()
        && let Err(error) = capture.stop()
    {
        stats
            .lock()
            .warnings
            .push(format!("采集结束时发生错误：{error}"));
    }
    // An asynchronous backend may publish its final completed capture while
    // stopping. Keep it only when its media timestamp can follow the last frame.
    let mut tail = None;
    let last_video_us = video_writer
        .as_ref()
        .map_or(writer.last_video_us, |video| video.last_video_us);
    for mut frame in video_rx
        .try_iter()
        .filter(|_| !was_paused && active_source.is_some())
    {
        frame.pts_us = (frame.pts_us - video_epoch).clamp(0, stop_us.saturating_sub(1));
        if frame.pts_us * 90 / 1000 > last_video_us * 90 / 1000 {
            tail = Some(frame);
        }
    }
    if let Some(frame) = tail {
        video_writer.as_mut().unwrap_or(&mut writer).video(&frame)?;
    }
    if let Err(error) = audio.stop() {
        stats
            .lock()
            .warnings
            .push(format!("音频采集结束时发生错误：{error}"));
    }
    stats.lock().warnings.extend(warn_rx.try_iter());
    for mut chunk in audio_rx.try_iter() {
        if was_paused || chunk.generation != stop_generation {
            boundary_discarded_audio_chunks = boundary_discarded_audio_chunks.saturating_add(1);
            boundary_discarded_audio_frames =
                boundary_discarded_audio_frames.saturating_add((chunk.samples.len() / 2) as u64);
            continue;
        }
        condition_audio(&mut mic, &mut chunk, system_gain);
        rebase_audio(&mut chunk, video_epoch);
        writer.audio(chunk);
    }
    if let Some(mut tail) = mic.flush() {
        rebase_audio(&mut tail, video_epoch);
        writer.audio(tail);
    }
    let current_video_writer = video_writer.as_ref().unwrap_or(&writer);
    let encoder_options = current_video_writer
        .video
        .as_ref()
        .map(|v| v.options.clone())
        .unwrap_or_default();
    let encoder_details = current_video_writer.video.as_ref().map(|v| v.details());
    let frames = current_video_writer.frames;
    let had_video = current_video_writer.video.is_some();
    let has_audio = writer.audio_cursor_us().is_some();
    let final_audio_observers = writer.finish_with_observer_status(stop_us)?;
    let partial_identity =
        same_file::Handle::from_file(opencap_core::open_regular_file_for_read(&partial)?)?;
    if let Some(video) = video_writer.take() {
        video.finish(stop_us)?;
        let video_identity = same_file::Handle::from_file(
            opencap_core::open_regular_file_for_read(&video_partial)?,
        )?;
        let marker_identity =
            same_file::Handle::from_file(opencap_core::open_regular_file_for_read(&split_marker)?)?;
        output = output.with_extension("mp4");
        crate::merge_capture_fragments(&video_partial, &partial, &output)
            .context("音视频片段已保留，可稍后恢复合成")?;
        if config.separate_audio {
            let audio_output = output.with_extension("m4a");
            match crate::recover_file(&partial, &audio_output) {
                Ok(()) => {
                    if let Err(error) = register_meeting_asset_checked(
                        &output,
                        "recording_audio",
                        AssetOwnership::Managed,
                        Path::new(audio_output.file_name().context("音频文件名无效")?),
                        Some(&recording_meeting_id),
                    ) {
                        stats
                            .lock()
                            .warnings
                            .push(format!("独立音频已保存，但资产登记失败：{error:#}"));
                    }
                    stats.lock().audio_output = Some(audio_output);
                }
                Err(error) => stats
                    .lock()
                    .warnings
                    .push(format!("视频已保存，独立音频导出失败：{error:#}")),
            }
        }
        if let Err(error) = remove_owned_file(&video_partial, &video_identity) {
            stats
                .lock()
                .warnings
                .push(format!("视频已保存，画面临时文件无法清理：{error}"));
        }
        if let Err(error) = remove_owned_file(&split_marker, &marker_identity) {
            stats
                .lock()
                .warnings
                .push(format!("视频已保存，合成记录无法清理：{error}"));
        }
    } else {
        crate::recover_file(&partial, &output)
            .context("Recording saved as partial media; finalization/recovery failed")?;
    }
    if let Err(error) = remove_owned_file(&partial, &partial_identity) {
        stats.lock().warnings.push(format!(
            "录制已保存，但临时录制文件无法清理：{}：{error}",
            partial.display()
        ));
    }
    if !had_video {
        stats.lock().audio_output = Some(output.clone());
    } else if config.separate_audio && has_audio && !config.audio_only {
        let audio_output = output.with_extension("m4a");
        match crate::export_audio(&output, &audio_output) {
            Ok(()) => stats.lock().audio_output = Some(audio_output),
            Err(error) => stats
                .lock()
                .warnings
                .push(format!("视频已保存，独立音频导出失败：{error:#}")),
        }
    }
    let final_bytes = std::fs::metadata(&output)?.len();
    let output_media = match crate::inspect_output(&output) {
        Ok(value) => Some(value),
        Err(error) => {
            stats
                .lock()
                .warnings
                .push(format!("录制媒体已保存，但无法读取媒体详情：{error:#}"));
            None
        }
    };
    let snapshot = {
        let mut s = stats.lock();
        s.state = RecordingState::Finished;
        s.duration_seconds = stop_us as f64 / 1_000_000.0;
        s.encoded_frames = frames;
        s.dropped_frames = dropped.load(Ordering::Relaxed);
        s.fps = if s.duration_seconds > 0. {
            frames as f64 / s.duration_seconds
        } else {
            0.
        };
        s.bytes = final_bytes;
        s.bitrate_kbps = if s.duration_seconds > 0. {
            final_bytes as f64 * 8.0 / 1000.0 / s.duration_seconds
        } else {
            0.
        };
        s.av_offset_ms = if has_audio && had_video {
            container_av_offset(&output).ok()
        } else {
            None
        };
        s.output = Some(output.clone());
        if let Some(reason) = stop_reason {
            s.warnings.push(reason);
        }
        s.clone()
    };
    let report = serde_json::json!({ "version": env!("CARGO_PKG_VERSION"), "meeting_id": recording_meeting_id, "recording_started_unix_ms": recording_started_unix_ms, "recording_start_basis": "wall clock observed at media timeline origin", "frame_rate_valid": had_video && snapshot.duration_seconds > 0.0, "bitrate_valid": snapshot.duration_seconds > 0.0, "config": config, "stats": snapshot, "encoder_options": encoder_options, "encoder_details": encoder_details, "output_media":output_media,
        "pixel_format": if had_video { Some("8-bit 4:2:0 BT.709 SDR") } else { None }, "time_base": if had_video { "1/90000" } else { "1/48000" }, "rate_control": if !had_video { "AAC bitrate" } else if snapshot.encoder.ends_with("_qsv") { "ICQ (no hard VBV cap)" } else { "quality with encoder-specific rate control" },
        "audio_changes": audio_changes, "video_changes": video_changes, "capture_metrics": capture_metrics.snapshot(), "performance_samples": performance_samples,
        "boundary_discarded_audio_chunks": boundary_discarded_audio_chunks,
        "boundary_discarded_audio_frames": boundary_discarded_audio_frames,
        "boundary_discard_note": "recorder queue only; excludes capture-side drops and route reconfiguration discards; frames are stereo sample frames at 48 kHz",
        "performance_samples_discarded": performance_samples_discarded, "audio_observers_final": final_audio_observers,
        "performance_sample_note": "last 1800 one-second samples; capture and observer counters are cumulative; final observer snapshot includes final audio dispatch and queue occupancy at writer close, not proof of consumer completion; observer drops are not recorded-media drops; stage p95 is a histogram bucket upper bound; encoder submit does not measure hardware completion; copy_submit is CPU submission time, not GPU completion; loop_max_ms excludes waits; timings do not measure UI/cursor latency", "gpu_usage": "unavailable", "capture_path": capture_path, "av_offset_definition": "audio stream end minus video stream end; does not measure perceptual synchronization" });
    let report_path = output.with_extension("recording.json");
    let report_bytes = serde_json::to_vec_pretty(&report)?;
    if let Err(error) = atomic_create_bytes(&report_path, &report_bytes) {
        // A directory sync can fail after publication. Confirm the exact
        // file before attempting that sync again; never adopt another report.
        let identical = (|| -> Result<bool> {
            use std::io::Read;
            let before = std::fs::symlink_metadata(&report_path)?;
            anyhow::ensure!(
                before.is_file()
                    && !before.file_type().is_symlink()
                    && before.len() == report_bytes.len() as u64,
                "已有报告不是匹配的普通文件"
            );
            let mut file = open_regular_file_for_read(&report_path)?;
            let identity = same_file::Handle::from_file(file.try_clone()?)?;
            let opened = file.metadata()?;
            anyhow::ensure!(
                opened.len() == before.len() && opened.modified()? == before.modified()?,
                "报告打开前发生变化"
            );
            let mut existing = Vec::new();
            (&mut file)
                .take(report_bytes.len() as u64 + 1)
                .read_to_end(&mut existing)?;
            let read_after = file.metadata()?;
            let after = std::fs::symlink_metadata(&report_path)?;
            anyhow::ensure!(
                after.is_file()
                    && !after.file_type().is_symlink()
                    && before.len() == after.len()
                    && before.modified()? == after.modified()?
                    && opened.len() == read_after.len()
                    && opened.modified()? == read_after.modified()?
                    && identity
                        == same_file::Handle::from_file(open_regular_file_for_read(&report_path)?)?,
                "报告在核对期间发生变化"
            );
            Ok(existing == report_bytes)
        })()
        .unwrap_or(false);
        if !identical {
            return Err(error.context(
                "录制媒体已保存，但录制报告发布或持久化未确认；请检查会议目录，现有报告不会被覆盖",
            ));
        }
        sync_parent_directory(&report_path)
            .context("录制媒体和报告已写入，但报告目录同步未确认")?;
    }
    Ok(())
}
fn container_av_offset(path: &Path) -> Result<f64> {
    let context = ffmpeg_next::format::input(path)?;
    let end = |kind| -> Result<f64> {
        let s = context.streams().best(kind).context("Missing stream")?;
        Ok((s.start_time() + s.duration()) as f64 * f64::from(s.time_base()) * 1000.0)
    };
    Ok(end(ffmpeg_next::media::Type::Audio)? - end(ffmpeg_next::media::Type::Video)?)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn system_gain_changes_only_system_route_and_limits_peaks() {
        let config = RecordingConfig {
            mic_denoise: false,
            ..RecordingConfig::default()
        };
        let mut mic = MicChain::new(&config);
        let mut system = AudioChunk {
            kind: AudioKind::System,
            pts_us: 0,
            generation: 0,
            samples: vec![0.1, 0.1, 0.8, 0.8],
        };
        condition_audio(&mut mic, &mut system, 2.0);
        assert!((system.samples[0] - 0.2).abs() < 1e-6);
        assert!(system.samples[2] < 1.0 && system.samples[2] > 0.8);
        let mut microphone = AudioChunk {
            kind: AudioKind::Microphone,
            pts_us: 0,
            generation: 0,
            samples: vec![0.1, 0.1],
        };
        condition_audio(&mut mic, &mut microphone, 2.0);
        assert_eq!(microphone.samples, vec![0.1, 0.1]);
    }

    #[test]
    fn work_wait_wakes_for_control_without_consuming_it() {
        let (commands_tx, commands) = unbounded();
        let (_video_tx, video) = bounded(2);
        let (_audio_tx, audio) = bounded(2);
        let (_errors_tx, errors) = bounded(2);
        let (_warnings_tx, warnings) = bounded(2);
        commands_tx.send(RecordingCommand::Stop).unwrap();
        let start = Instant::now();
        wait_for_work(
            &commands,
            &video,
            &audio,
            &errors,
            &warnings,
            true,
            Duration::from_secs(1),
        );
        assert!(start.elapsed() < Duration::from_millis(500));
        assert!(matches!(commands.try_recv(), Ok(RecordingCommand::Stop)));
    }

    #[test]
    fn paused_work_wait_ignores_a_queued_video_frame() {
        let (_commands_tx, commands) = unbounded();
        let (video_tx, video) = bounded(2);
        let (_audio_tx, audio) = bounded(2);
        let (_errors_tx, errors) = bounded(2);
        let (_warnings_tx, warnings) = bounded(2);
        video_tx
            .send(VideoFrame {
                width: 2,
                height: 2,
                stride: 8,
                pts_us: 0,
                data: Arc::new(vec![0; 16]),
            })
            .unwrap();
        let start = Instant::now();
        wait_for_work(
            &commands,
            &video,
            &audio,
            &errors,
            &warnings,
            false,
            Duration::from_millis(30),
        );
        assert!(start.elapsed() >= Duration::from_millis(15));
        assert_eq!(video.len(), 1);
    }

    #[test]
    fn deadline_saturates_after_media_time_has_passed() {
        assert_eq!(
            until_media_deadline(100, Some(150)),
            Some(Duration::from_micros(50))
        );
        assert_eq!(until_media_deadline(200, Some(150)), Some(Duration::ZERO));
        assert_eq!(until_media_deadline(100, None), None);
    }
}
