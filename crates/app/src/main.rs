#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
extern crate gpui_kit as gpui;
mod ai;
mod ai_chat;
#[cfg(feature = "ui-smoke")]
mod design_check;
mod floating_controls;
mod live_notes;
#[cfg(feature = "online-speaker")]
mod online_speakers;
#[cfg(feature = "internal-player")]
mod player;
mod recording;
mod recording_preview;
mod search;
mod semantic;
mod settings;
mod shell;
#[cfg(feature = "ui-smoke")]
mod smoke;
mod speakers;
mod task;
mod text_document;
mod transcript_view;
mod transcription;
mod ui;
mod widgets;
mod workspace;
use anyhow::Context as _;
use gpui::component::{
    Disableable, Selectable,
    button::{Button, ButtonVariants},
    input::InputState,
};
use gpui::{prelude::*, *};
use opencap_core::*;
use opencap_media::{AudioSubscription, RecordingCommand, RecordingSession, VideoSourceEvent};
use opencap_platform::{DesktopControls, ShellEvent};
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use std::{collections::HashMap, path::PathBuf, rc::Rc, time::Duration};

use ui::{ACCENT, BG, BORDER, MUTED, RED, SOFT, SURFACE, TEXT};

actions!(opencap, [QuitApp]);

struct RecorderHandle(Option<WeakEntity<Recorder>>);
impl Global for RecorderHandle {}

// A live worker calls prepare_cancellable itself, after it has been spawned.
// Give it a private install lock and hard-linked, complete model files. Verify
// directory and file identities so publication cannot mix model generations. A
// later directory replacement cannot change which files the worker opens.
// Never copy audio or meeting documents here.
struct LiveModelSnapshot {
    root: PathBuf,
    root_identity: Option<std::sync::Arc<same_file::Handle>>,
    plan: opencap_asr::LiveModelPlan,
    availability: opencap_asr::ModelAvailability,
    files: Vec<(PathBuf, same_file::Handle, bool)>,
    directories: Vec<(PathBuf, same_file::Handle)>,
    punctuation_may_download: bool,
    owner_events: Option<crossbeam_channel::Receiver<opencap_asr::AsrEvent>>,
    revision_pending: bool,
    punctuation_finished: bool,
    origin_media: Option<PathBuf>,
    origin_run_id: Option<String>,
    origin_meeting_id: Option<String>,
}

struct RetiredLiveSnapshot {
    snapshot: LiveModelSnapshot,
    // At most one content event is taken from the original channel at a time.
    other_events: Vec<std::sync::Arc<opencap_asr::AsrEvent>>,
    recovery: Option<crossbeam_channel::Receiver<Result<PathBuf, String>>>,
    recovery_error: Option<String>,
    retry_at: Option<std::time::Instant>,
    saved: Vec<PathBuf>,
}

impl RetiredLiveSnapshot {
    fn new(snapshot: LiveModelSnapshot) -> Self {
        Self {
            snapshot,
            other_events: Vec::new(),
            recovery: None,
            recovery_error: None,
            retry_at: None,
            saved: Vec::new(),
        }
    }

    fn try_cleanup(&mut self) -> bool {
        if let Some(rx) = &self.recovery {
            match rx.try_recv() {
                Ok(Ok(path)) => {
                    self.recovery = None;
                    self.recovery_error = None;
                    self.other_events.clear();
                    self.saved.push(path);
                }
                Ok(Err(error)) => {
                    self.recovery = None;
                    self.recovery_error = Some(error);
                    self.retry_at = Some(std::time::Instant::now() + Duration::from_secs(2));
                    return false;
                }
                Err(crossbeam_channel::TryRecvError::Empty) => return false,
                Err(crossbeam_channel::TryRecvError::Disconnected) => {
                    self.recovery = None;
                    self.recovery_error = Some("恢复线程意外退出".into());
                    self.retry_at = Some(std::time::Instant::now() + Duration::from_secs(2));
                    return false;
                }
            }
        }
        if let Some(event) = self.other_events.first() {
            if self
                .retry_at
                .is_some_and(|at| std::time::Instant::now() < at)
            {
                return false;
            }
            let Some(identity) = self.snapshot.root_identity.clone() else {
                self.recovery_error = Some("恢复目录身份不可用".into());
                return false;
            };
            let event = event.clone();
            let root = self.snapshot.root.clone();
            let media = self.snapshot.origin_media.clone();
            let run_id = self.snapshot.origin_run_id.clone();
            let meeting_id = self.snapshot.origin_meeting_id.clone();
            let (tx, rx) = crossbeam_channel::bounded(1);
            match std::thread::Builder::new()
                .name("opencap-late-asr-recovery".into())
                .spawn(move || {
                    let result = std::panic::catch_unwind(|| {
                        write_late_asr_recovery(
                            &root,
                            &identity,
                            media.as_deref(),
                            run_id.as_deref(),
                            meeting_id.as_deref(),
                            &event,
                        )
                    })
                    .map_err(|_| "恢复线程异常".to_owned())
                    .and_then(|result| result.map_err(|error| format!("{error:#}")));
                    let _ = tx.send(result);
                }) {
                Ok(_) => {
                    self.recovery = Some(rx);
                    self.recovery_error = None;
                }
                Err(error) => {
                    self.recovery_error = Some(format!("无法启动恢复线程：{error}"));
                    self.retry_at = Some(std::time::Instant::now() + Duration::from_secs(2));
                }
            }
            return false;
        }
        let Some(events) = &self.snapshot.owner_events else {
            return false;
        };
        loop {
            match events.try_recv() {
                Ok(
                    event @ (opencap_asr::AsrEvent::Segment(_)
                    | opencap_asr::AsrEvent::Finished(_)
                    | opencap_asr::AsrEvent::Started(_)),
                ) => {
                    self.other_events.push(std::sync::Arc::new(event));
                    return false;
                }
                Ok(event) => log::warn!("late ASR event (no transcript): {event:?}"),
                Err(crossbeam_channel::TryRecvError::Empty) => return false,
                Err(crossbeam_channel::TryRecvError::Disconnected) => break,
            }
        }
        self.snapshot
            .cleanup(self.snapshot.punctuation_may_download && !self.snapshot.punctuation_finished);
        true
    }
}

fn write_late_asr_recovery(
    root: &std::path::Path,
    identity: &same_file::Handle,
    media: Option<&std::path::Path>,
    run_id: Option<&str>,
    meeting_id: Option<&str>,
    event: &opencap_asr::AsrEvent,
) -> anyhow::Result<PathBuf> {
    use std::io::Write;
    let metadata = std::fs::symlink_metadata(root)?;
    anyhow::ensure!(
        metadata.is_dir() && !metadata.file_type().is_symlink(),
        "恢复目录不是普通目录"
    );
    anyhow::ensure!(
        same_file::Handle::from_path(root)? == *identity,
        "恢复目录身份已变化"
    );

    #[derive(serde::Serialize)]
    struct Record<'a, T: serde::Serialize> {
        format: &'static str,
        original_media: Option<&'a std::path::Path>,
        original_run_id: Option<&'a str>,
        original_meeting_id: Option<&'a str>,
        event_type: &'static str,
        event: &'a T,
    }
    fn encode<T: serde::Serialize>(
        output: &mut impl Write,
        media: Option<&std::path::Path>,
        run_id: Option<&str>,
        meeting_id: Option<&str>,
        kind: &'static str,
        event: &T,
    ) -> anyhow::Result<()> {
        serde_json::to_writer(
            output,
            &Record {
                format: "opencap_late_asr_recovery_v1",
                original_media: media,
                original_run_id: run_id,
                original_meeting_id: meeting_id,
                event_type: kind,
                event,
            },
        )?;
        Ok(())
    }
    let path = root.join(format!("opencap-late-asr-{}.json", new_stable_id()));
    let temporary = root.join(format!(".opencap-late-asr-{}.tmp", new_stable_id()));
    let file = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&temporary)?;
    let mut temporary_identity = Some(same_file::Handle::from_file(file.try_clone()?)?);
    let result = (|| -> anyhow::Result<()> {
        let mut output = std::io::BufWriter::with_capacity(128 * 1024, file);
        match event {
            opencap_asr::AsrEvent::Segment(value) => {
                encode(&mut output, media, run_id, meeting_id, "segment", value)?
            }
            opencap_asr::AsrEvent::Finished(value) => encode(
                &mut output,
                media,
                run_id,
                meeting_id,
                "finished",
                value.as_ref(),
            )?,
            opencap_asr::AsrEvent::Started(value) => {
                encode(&mut output, media, run_id, meeting_id, "started", value)?
            }
            _ => anyhow::bail!("不是需要恢复的转写事件"),
        }
        output.flush()?;
        output.get_ref().sync_all()?;
        drop(output);
        // Close the identity handle before rename, especially on Windows.
        drop(temporary_identity.take());
        opencap_core::rename_no_replace(&temporary, &path)?;
        opencap_core::sync_parent_directory(&path)?;
        Ok(())
    })();
    if result.is_err() {
        let still_owned = temporary_identity.as_ref().is_some_and(|expected| {
            same_file::Handle::from_path(&temporary).is_ok_and(|current| current == *expected)
        });
        drop(temporary_identity);
        if still_owned {
            let _ = std::fs::remove_file(&temporary);
        }
    }
    result?;
    anyhow::ensure!(
        same_file::Handle::from_path(root)? == *identity,
        "写入后恢复目录身份已变化"
    );
    Ok(path)
}

#[derive(Debug, PartialEq, Eq)]
enum RetiredAsrQuitState {
    Safe,
    Waiting,
    NeedsAttention,
}

fn retired_asr_quit_state(retired: &[RetiredLiveSnapshot]) -> RetiredAsrQuitState {
    if retired.iter().any(|item| !item.other_events.is_empty()) {
        RetiredAsrQuitState::NeedsAttention
    } else if retired.is_empty() {
        RetiredAsrQuitState::Safe
    } else {
        RetiredAsrQuitState::Waiting
    }
}

fn retired_asr_attention(retired: &[RetiredLiveSnapshot]) -> Option<String> {
    let item = retired.iter().find(|item| !item.other_events.is_empty())?;
    let source = item.snapshot.origin_media.as_ref().map_or_else(
        || "原会议身份尚未确定".to_owned(),
        |path| format!("原录制：{}", path.display()),
    );
    let state = item.recovery_error.as_ref().map_or_else(
        || "正在另存恢复副本，请稍候".to_owned(),
        |error| format!("另存失败：{error}；请检查恢复目录权限，程序会自动重试"),
    );
    Some(format!(
        "上一场转写收到迟到内容（{source}）；{state}。原内容仍在内存，请保持程序开启。"
    ))
}

impl LiveModelSnapshot {
    #[cfg(test)]
    fn new(root: &std::path::Path, config: &RecordingConfig) -> anyhow::Result<Self> {
        Self::with_cached_punctuation(root, config, None)
    }

    fn with_cached_punctuation(
        root: &std::path::Path,
        config: &RecordingConfig,
        cached_punctuation: Option<&std::path::Path>,
    ) -> anyhow::Result<Self> {
        use opencap_asr::{ModelAvailability, ModelKind};
        use std::fs;

        // Auto prefers the compact model. Do not interpret its temporary
        // absence during a replacement as permission to select another model.
        if config.live_asr_model == LiveAsrModel::Auto
            && model_install_journal_exists(root, ModelKind::Streaming.directory())?
        {
            anyhow::bail!("自动选择的实时模型正在替换");
        }
        let availability = ModelAvailability::inspect(root);
        let mut plan = availability
            .live_plan_for(
                config.live_asr_model,
                config.offline_asr_model,
                config.transcription_context_revision,
            )
            .context("所选实时模型尚未安装")?;
        anyhow::ensure!(
            !model_install_journal_exists(root, plan.kind.directory())?,
            "所选实时模型正在替换"
        );
        if plan.context_revision
            && !matches!(
                model_install_journal_exists(root, plan.revision_model.directory()),
                Ok(false)
            )
        {
            // Revision is optional; never load a model being replaced.
            plan.context_revision = false;
        }

        let snapshot_root = root.join(format!(".opencap-live-{}", new_stable_id()));
        let mut builder = fs::DirBuilder::new();
        #[cfg(unix)]
        {
            use std::os::unix::fs::DirBuilderExt;
            builder.mode(0o700);
        }
        builder
            .create(&snapshot_root)
            .context("无法建立实时模型快照")?;
        let root_identity = std::sync::Arc::new(same_file::Handle::from_path(&snapshot_root)?);
        let mut snapshot = Self {
            root: snapshot_root,
            root_identity: Some(root_identity),
            plan,
            availability,
            files: Vec::new(),
            directories: Vec::new(),
            punctuation_may_download: config.transcription_punctuation
                && plan.kind != ModelKind::Offline,
            owner_events: None,
            revision_pending: plan.context_revision,
            punctuation_finished: false,
            origin_media: None,
            origin_run_id: None,
            origin_meeting_id: None,
        };
        let result = (|| -> anyhow::Result<()> {
            let private_lock = snapshot.root.join(".opencap-model-install.lock");
            let file = fs::OpenOptions::new()
                .read(true)
                .write(true)
                .create_new(true)
                .open(&private_lock)?;
            snapshot
                .files
                .push((private_lock, same_file::Handle::from_file(file)?, true));
            snapshot.link_model(root, plan.kind)?;
            if plan.context_revision
                && plan.revision_model != plan.kind
                && (!snapshot.link_optional(
                    &plan.revision_model.path(root),
                    plan.revision_model.directory(),
                    plan.revision_model.files(),
                    false,
                )? || !matches!(
                    model_install_journal_exists(root, plan.revision_model.directory()),
                    Ok(false)
                ))
            {
                // A changing optional reviewer must not stop the main model.
                plan.context_revision = false;
            }
            // Reuse punctuation from the installed model or an earlier live
            // worker in this process. The ASR worker still verifies its hash.
            if snapshot.punctuation_may_download {
                for candidate in [Some(root), cached_punctuation].into_iter().flatten() {
                    if matches!(
                        model_install_journal_exists(candidate, "punctuation"),
                        Ok(false)
                    ) && opencap_asr::punctuation_ready(candidate)
                    {
                        let source = opencap_asr::punctuation_model_path(candidate);
                        if snapshot.link_optional(
                            source.parent().context("标点模型路径无效")?,
                            "punctuation",
                            &["model.int8.onnx"],
                            true,
                        )? {
                            break;
                        }
                    }
                }
            }
            anyhow::ensure!(
                !model_install_journal_exists(root, plan.kind.directory())?,
                "所选实时模型正在替换"
            );
            anyhow::ensure!(
                config.live_asr_model != LiveAsrModel::Auto
                    || !model_install_journal_exists(root, ModelKind::Streaming.directory())?,
                "自动选择的实时模型正在替换"
            );
            anyhow::ensure!(plan.kind.ready(&snapshot.root), "实时模型快照不完整");
            if plan.context_revision && !plan.revision_model.ready(&snapshot.root) {
                plan.context_revision = false;
            }
            snapshot.verify_for_start()?;
            snapshot.plan = plan;
            snapshot.revision_pending = plan.context_revision;
            Ok(())
        })();
        if let Err(error) = result {
            snapshot.cleanup(false);
            return Err(error);
        }
        Ok(snapshot)
    }

    fn link_model(
        &mut self,
        root: &std::path::Path,
        kind: opencap_asr::ModelKind,
    ) -> anyhow::Result<()> {
        self.link_files(&kind.path(root), kind.directory(), kind.files(), false)
    }

    // The root is private and no worker sees it before construction succeeds.
    // Create the final directory directly: Windows cannot rename a directory
    // while the pinned files inside it have open identity handles.
    fn link_optional(
        &mut self,
        source: &std::path::Path,
        name: &str,
        files: &[&str],
        runtime: bool,
    ) -> anyhow::Result<bool> {
        let first_file = self.files.len();
        let first_directory = self.directories.len();
        match self.link_files(source, name, files, runtime) {
            Ok(()) => Ok(true),
            Err(error) => {
                log::warn!("可选模型快照未就绪：{error:#}");
                let created_directory = self.directories.len() > first_directory;
                self.rollback_optional(first_file, first_directory)?;
                if !created_directory {
                    match std::fs::symlink_metadata(self.root.join(name)) {
                        Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
                        Ok(_) => anyhow::bail!("可选模型目标已存在，未覆盖或删除"),
                        Err(e) => return Err(e.into()),
                    }
                }
                Ok(false)
            }
        }
    }

    fn link_files(
        &mut self,
        source: &std::path::Path,
        name: &str,
        files: &[&str],
        runtime: bool,
    ) -> anyhow::Result<()> {
        use std::fs;
        self.verify_directories()?;
        let metadata = fs::symlink_metadata(source)?;
        anyhow::ensure!(
            metadata.is_dir() && !metadata_is_link_or_reparse(&metadata),
            "模型目录不是普通目录"
        );
        let source_identity = same_file::Handle::from_path(source)?;
        let destination = self.root.join(name);
        fs::create_dir(&destination)?;
        let destination_identity = same_file::Handle::from_path(&destination)?;
        self.directories
            .push((destination.clone(), destination_identity));
        let first_file = self.files.len();
        for name in files {
            self.verify_directories()?;
            let original = source.join(name);
            let metadata = fs::symlink_metadata(&original)?;
            anyhow::ensure!(
                metadata.is_file() && !metadata_is_link_or_reparse(&metadata),
                "模型文件不是普通文件"
            );
            let link = destination.join(name);
            let original_identity = same_file::Handle::from_path(&original)?;
            fs::hard_link(&original, &link).context("无法固定已安装的模型文件")?;
            // Record ownership immediately, including when a later validation
            // fails, so rollback never removes an unverified path.
            self.files.push((link.clone(), original_identity, runtime));
            let metadata = fs::symlink_metadata(&link)?;
            anyhow::ensure!(
                metadata.is_file() && !metadata_is_link_or_reparse(&metadata),
                "模型文件在读取期间发生变化"
            );
            let identity = same_file::Handle::from_path(&link)?;
            let entry = self.files.last_mut().expect("hard link was recorded");
            anyhow::ensure!(identity == entry.1, "模型文件在链接期间发生变化");
            entry.1 = identity;
        }
        verify_model_links(source, &source_identity, files, &self.files[first_file..])?;
        self.verify_directories()?;
        Ok(())
    }

    fn verify_directories(&self) -> anyhow::Result<()> {
        verify_snapshot_directories(
            &self.root,
            self.root_identity
                .as_deref()
                .context("快照根目录身份不可用")?,
            &self.directories,
        )
    }

    fn verify_for_start(&self) -> anyhow::Result<()> {
        self.verify_directories()?;
        let root_identity = self
            .root_identity
            .as_deref()
            .context("快照根目录身份不可用")?;
        for (path, identity, _) in &self.files {
            snapshot_parent_identity(&self.root, root_identity, &self.directories, path)?;
            anyhow::ensure!(
                snapshot_path_is_owned(path, identity, false)?,
                "快照文件已丢失：{}",
                path.display()
            );
        }
        Ok(())
    }

    fn rollback_optional(
        &mut self,
        first_file: usize,
        first_directory: usize,
    ) -> anyhow::Result<()> {
        self.verify_directories()?;
        let root_identity = self
            .root_identity
            .as_deref()
            .context("快照根目录身份不可用")?;
        let files = self.files.split_off(first_file);
        remove_snapshot_files(&self.root, root_identity, &self.directories, files)
            .context("无法安全回滚可选模型文件")?;
        let directories = self.directories.split_off(first_directory);
        remove_snapshot_directories(&self.root, root_identity, directories)
            .context("无法安全回滚可选模型目录")
    }

    // Only unlink files we created and whose identity still matches. A
    // detached punctuation download may still be writing; keep its lock and
    // directory until it is known to have finished, including on failure.
    fn cleanup(&mut self, keep_runtime: bool) {
        if let Err(error) = self.cleanup_checked(keep_runtime) {
            log::warn!("放弃不安全的实时模型快照清理：{error:#}");
        }
        self.files.clear();
        self.directories.clear();
        self.root_identity.take();
    }

    fn cleanup_checked(&mut self, keep_runtime: bool) -> anyhow::Result<()> {
        self.verify_directories()?;
        let root_identity = self
            .root_identity
            .as_deref()
            .context("快照根目录身份不可用")?;
        let files = std::mem::take(&mut self.files)
            .into_iter()
            .filter(|(_, _, runtime)| !keep_runtime || !runtime)
            .collect();
        remove_snapshot_files(&self.root, root_identity, &self.directories, files)?;
        remove_snapshot_directories(
            &self.root,
            root_identity,
            std::mem::take(&mut self.directories),
        )?;
        anyhow::ensure!(
            snapshot_path_is_owned(&self.root, root_identity, true)?,
            "快照根目录已丢失"
        );
        self.root_identity.take();
        match std::fs::remove_dir(&self.root) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(error) => Err(error.into()),
        }
    }

    fn owner_finished(
        &mut self,
        events: &crossbeam_channel::Receiver<opencap_asr::AsrEvent>,
        revision: Option<opencap_asr::RevisionRuntimeState>,
        punctuation_finished: bool,
        worker_finished: bool,
    ) -> bool {
        if !self
            .owner_events
            .as_ref()
            .is_some_and(|owner| owner.same_channel(events))
        {
            return false;
        }
        if matches!(
            revision,
            Some(
                opencap_asr::RevisionRuntimeState::Ready
                    | opencap_asr::RevisionRuntimeState::Failed
            )
        ) {
            self.revision_pending = false;
        }
        self.punctuation_finished |= punctuation_finished;
        worker_finished && !self.revision_pending
    }
}

fn metadata_is_link_or_reparse(metadata: &std::fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
        metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
            || metadata.file_type().is_symlink()
    }
    #[cfg(not(windows))]
    {
        metadata.file_type().is_symlink()
    }
}

fn snapshot_path_is_owned(
    path: &std::path::Path,
    expected: &same_file::Handle,
    directory: bool,
) -> anyhow::Result<bool> {
    let metadata = match std::fs::symlink_metadata(path) {
        Ok(metadata) => metadata,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(false),
        Err(error) => return Err(error.into()),
    };
    anyhow::ensure!(
        !metadata_is_link_or_reparse(&metadata)
            && if directory {
                metadata.is_dir()
            } else {
                metadata.is_file()
            },
        "快照路径类型已变化：{}",
        path.display()
    );
    anyhow::ensure!(
        same_file::Handle::from_path(path)? == *expected,
        "快照路径身份已变化：{}",
        path.display()
    );
    Ok(true)
}

fn verify_snapshot_directories(
    root: &std::path::Path,
    root_identity: &same_file::Handle,
    directories: &[(PathBuf, same_file::Handle)],
) -> anyhow::Result<()> {
    anyhow::ensure!(
        snapshot_path_is_owned(root, root_identity, true)?,
        "快照根目录已丢失"
    );
    for (path, identity) in directories {
        anyhow::ensure!(path.parent() == Some(root), "快照目录层级异常");
        anyhow::ensure!(
            snapshot_path_is_owned(path, identity, true)?,
            "快照目录已丢失：{}",
            path.display()
        );
    }
    Ok(())
}

fn snapshot_parent_identity<'a>(
    root: &std::path::Path,
    root_identity: &'a same_file::Handle,
    directories: &'a [(PathBuf, same_file::Handle)],
    path: &std::path::Path,
) -> anyhow::Result<&'a same_file::Handle> {
    let parent = path.parent().context("快照文件没有父目录")?;
    anyhow::ensure!(path.file_name().is_some(), "快照文件名无效");
    if parent == root {
        return Ok(root_identity);
    }
    directories
        .iter()
        .find(|(directory, _)| directory == parent)
        .map(|(_, identity)| identity)
        .context("快照文件的父目录没有固定身份")
}

#[cfg(unix)]
fn remove_snapshot_file(parent: &same_file::Handle, path: &std::path::Path) -> std::io::Result<()> {
    use std::os::{fd::AsRawFd, unix::ffi::OsStrExt};
    let name = path
        .file_name()
        .ok_or_else(|| std::io::Error::other("快照文件名无效"))?;
    let name = std::ffi::CString::new(name.as_bytes())
        .map_err(|_| std::io::Error::other("快照文件名无效"))?;
    unsafe extern "C" {
        fn unlinkat(
            dirfd: std::ffi::c_int,
            path: *const std::ffi::c_char,
            flags: std::ffi::c_int,
        ) -> std::ffi::c_int;
    }
    // The open directory handle anchors the unlink even if its path changes.
    let result = unsafe { unlinkat(parent.as_file().as_raw_fd(), name.as_ptr(), 0) };
    if result == 0 {
        Ok(())
    } else {
        Err(std::io::Error::last_os_error())
    }
}

#[cfg(not(unix))]
fn remove_snapshot_file(
    _parent: &same_file::Handle,
    path: &std::path::Path,
) -> std::io::Result<()> {
    std::fs::remove_file(path)
}

fn remove_snapshot_files(
    root: &std::path::Path,
    root_identity: &same_file::Handle,
    directories: &[(PathBuf, same_file::Handle)],
    files: Vec<(PathBuf, same_file::Handle, bool)>,
) -> anyhow::Result<()> {
    verify_snapshot_directories(root, root_identity, directories)?;
    let mut remove = Vec::new();
    for (path, identity, _) in files {
        snapshot_parent_identity(root, root_identity, directories, &path)?;
        anyhow::ensure!(
            snapshot_path_is_owned(&path, &identity, false)?,
            "快照文件已丢失：{}",
            path.display()
        );
        remove.push(path);
        // Close all file handles before deleting any link on Windows.
        drop(identity);
    }
    for path in remove {
        // Stop if any parent changed after the initial check. On Unix the
        // deletion is also relative to the pinned parent directory handle.
        verify_snapshot_directories(root, root_identity, directories)?;
        let parent = snapshot_parent_identity(root, root_identity, directories, &path)?;
        remove_snapshot_file(parent, &path)
            .with_context(|| format!("无法删除 {}", path.display()))?;
    }
    Ok(())
}

fn remove_snapshot_directories(
    root: &std::path::Path,
    root_identity: &same_file::Handle,
    mut directories: Vec<(PathBuf, same_file::Handle)>,
) -> anyhow::Result<()> {
    verify_snapshot_directories(root, root_identity, &directories)?;
    while let Some((path, identity)) = directories.pop() {
        verify_snapshot_directories(root, root_identity, &directories)?;
        anyhow::ensure!(path.parent() == Some(root), "快照目录层级异常");
        let owned = snapshot_path_is_owned(&path, &identity, true);
        drop(identity);
        match owned {
            Ok(true) => {
                std::fs::remove_dir(&path)
                    .with_context(|| format!("无法删除目录 {}", path.display()))?;
            }
            Ok(false) => anyhow::bail!("快照目录已丢失：{}", path.display()),
            Err(error) => return Err(error),
        }
    }
    Ok(())
}

fn verify_model_links(
    source: &std::path::Path,
    source_identity: &same_file::Handle,
    names: &[&str],
    files: &[(PathBuf, same_file::Handle, bool)],
) -> anyhow::Result<()> {
    anyhow::ensure!(names.len() == files.len(), "模型文件列表不完整");
    let metadata = std::fs::symlink_metadata(source)?;
    anyhow::ensure!(
        metadata.is_dir() && !metadata_is_link_or_reparse(&metadata),
        "模型目录在读取期间发生变化"
    );
    anyhow::ensure!(
        same_file::Handle::from_path(source)? == *source_identity,
        "模型目录在读取期间发生变化"
    );
    for (name, (target, identity, _)) in names.iter().zip(files) {
        let original = source.join(name);
        let metadata = std::fs::symlink_metadata(&original)?;
        anyhow::ensure!(
            metadata.is_file() && !metadata_is_link_or_reparse(&metadata),
            "模型文件在读取期间发生变化"
        );
        anyhow::ensure!(
            same_file::Handle::from_path(original)? == *identity,
            "模型文件在读取期间发生变化"
        );
        anyhow::ensure!(
            snapshot_path_is_owned(target, identity, false)?,
            "模型快照目标文件已丢失"
        );
    }
    Ok(())
}

fn model_install_journal_exists(root: &std::path::Path, name: &str) -> anyhow::Result<bool> {
    match std::fs::symlink_metadata(root.join(format!(".opencap-install-{name}.json"))) {
        Ok(_) => Ok(true),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(error) => Err(error.into()),
    }
}

#[derive(Debug, PartialEq, Eq)]
enum LiveStartMode {
    PreservePrevious,
    Normal,
    Snapshot,
}

fn live_start_mode(document_busy: bool, preparing: bool, enabled: bool) -> LiveStartMode {
    if document_busy {
        LiveStartMode::PreservePrevious
    } else if preparing && enabled {
        LiveStartMode::Snapshot
    } else {
        LiveStartMode::Normal
    }
}

// An interrupted replacement can temporarily leave the selected directory
// absent. Give that selection to the ordinary worker so it can acquire the
// installer lock and recover the journal. A missing model without a journal
// is not downloaded automatically from the recording preflight.
fn normal_live_plan(
    root: &std::path::Path,
    config: &RecordingConfig,
) -> anyhow::Result<(
    opencap_asr::ModelAvailability,
    Option<opencap_asr::LiveModelPlan>,
)> {
    use opencap_asr::{LiveModelPlan, ModelAvailability, ModelKind};
    let available = ModelAvailability::inspect(root);
    let compact = ModelKind::Streaming;
    let offline = ModelKind::from_offline(config.offline_asr_model);
    let selected = if config.live_asr_model == LiveAsrModel::Auto {
        if available.streaming {
            compact
        } else if available.ready(offline) {
            offline
        } else if model_install_journal_exists(root, compact.directory())? {
            compact
        } else {
            offline
        }
    } else {
        ModelKind::from_live(config.live_asr_model).unwrap_or(offline)
    };
    let ready_or_recoverable =
        available.ready(selected) || model_install_journal_exists(root, selected.directory())?;
    let plan = ready_or_recoverable.then_some(LiveModelPlan {
        kind: selected,
        context_revision: selected.is_streaming()
            && config.transcription_context_revision
            && available.ready(offline),
        revision_model: offline,
    });
    Ok((available, plan))
}

// Do not switch away from the previous document when thread creation fails.
fn spawn_before_document_switch<T, E>(
    spawn: impl FnOnce() -> Result<T, E>,
    switch_document: impl FnOnce(&mut T) -> Result<(), E>,
) -> Result<T, E> {
    let mut session = spawn()?;
    switch_document(&mut session)?;
    Ok(session)
}

fn start_pinned_or_normal<S, T>(
    state: &mut S,
    pinned: impl FnOnce(&mut S) -> anyhow::Result<T>,
    normal: impl FnOnce(&mut S) -> anyhow::Result<Option<T>>,
) -> (anyhow::Result<Option<T>>, bool) {
    match pinned(state) {
        Ok(session) => (Ok(Some(session)), false),
        Err(error) => {
            log::warn!("实时模型快照未启动，尝试常规 worker：{error:#}");
            (normal(state), true)
        }
    }
}

fn live_worker_stopped(active: bool, live: bool, finished: bool, events_pending: bool) -> bool {
    active && live && finished && !events_pending
}

#[cfg(any(feature = "ui-smoke", test))]
fn isolated_recording_preview_enabled(args: impl IntoIterator<Item = impl AsRef<str>>) -> bool {
    !args
        .into_iter()
        .any(|arg| matches!(arg.as_ref(), "--ui-no-targets" | "--ui-design-check"))
}

fn quit_app(_: &QuitApp, cx: &mut App) {
    if let Some(entity) = cx
        .try_global::<RecorderHandle>()
        .and_then(|handle| handle.0.as_ref())
        .and_then(WeakEntity::upgrade)
    {
        entity.update(cx, |this, cx| this.request_quit(cx));
        return;
    }
    cx.quit();
}

struct Recorder {
    config: RecordingConfig,
    targets: Vec<TargetInfo>,
    devices: Vec<AudioDevice>,
    session: Option<RecordingSession>,
    stats: RecordingStats,
    controls: Option<DesktopControls>,
    hotkey_focus: FocusHandle,
    hotkey_capture: Option<settings::HotkeyCapture>,
    hotkey_candidate: Option<String>,
    hotkey_main_released: bool,
    system_gain_slider: Entity<gpui::component::slider::SliderState>,
    hwnd: isize,
    main_window: AnyWindowHandle,
    window_icon_recording: bool,
    floating: Option<WindowHandle<gpui::base::Root>>,
    floating_hwnd: isize,
    mode: usize,
    picker_mode: Option<usize>,
    video_switch_pending: Option<(u64, Option<CaptureTarget>)>,
    video_switch_serial: u64,
    selecting: Option<opencap_platform::RegionSelection>,
    region_monitor: Option<usize>,
    region_start_pending: bool,
    message: String,
    message_expanded: bool,
    settings: bool,
    settings_page: settings::SettingsPage,
    choosing_target: bool,
    quit_pending: bool,
    recoverables: Vec<PathBuf>,
    recovering: Option<crossbeam_channel::Receiver<anyhow::Result<PathBuf>>>,
    #[allow(clippy::type_complexity)]
    audio_export_job: Option<(
        PathBuf,
        crossbeam_channel::Receiver<anyhow::Result<(PathBuf, bool)>>,
        std::sync::Arc<std::sync::atomic::AtomicBool>,
        std::sync::Arc<std::sync::atomic::AtomicU8>,
    )>,
    audio_export_stage_seen: u8,
    previews: HashMap<isize, Rc<opencap_platform::WindowPreview>>,
    indicator: Option<opencap_platform::CaptureIndicator>,
    indicator_failed: bool,
    region_preview: bool,
    page_scroll: ScrollHandle,
    recording_capture_scroll: ScrollHandle,
    recording_config_scroll: ScrollHandle,
    live_minutes_scroll: ScrollHandle,
    target_scroll: ScrollHandle,
    audio_picker: Option<AudioKind>,
    audio_scroll: ScrollHandle,
    targets_expanded: bool,
    boundary_started: Option<std::time::Instant>,
    preview_image: Option<std::sync::Arc<RenderImage>>,
    preview_pts: i64,
    idle_preview: Option<recording_preview::IdlePreview>,
    idle_preview_error: Option<String>,
    monitor: Option<opencap_platform::AudioMonitor>,
    monitor_maintenance_at: std::time::Instant,
    monitor_levels: (AudioRouteLevels, AudioRouteLevels),
    transcription_tab: bool,
    asr: Option<opencap_asr::AsrSession>,
    asr_live: bool,
    live_model_snapshot: Option<LiveModelSnapshot>,
    retired_live_snapshots: Vec<RetiredLiveSnapshot>,
    cached_live_punctuation: Option<PathBuf>,
    asr_recording_media: Option<PathBuf>,
    revision_runtime: Option<opencap_asr::RevisionRuntimeState>,
    revision_failure: Option<String>,
    recording_without_live_due_to_task: bool,
    asr_processed_ms: Option<u64>,
    asr_models: opencap_asr::ModelAvailability,
    transcript: opencap_asr::Transcript,
    transcript_output: Option<PathBuf>,
    transcript_disk_baseline: Option<(PathBuf, String)>,
    transcript_load_generation: u64,
    transcript_load_cancel: Option<std::sync::Arc<std::sync::atomic::AtomicBool>>,
    transcript_load_workers: std::sync::Arc<std::sync::atomic::AtomicUsize>,
    #[cfg(feature = "online-speaker")]
    word_timing_cancel: Option<std::sync::Arc<std::sync::atomic::AtomicBool>>,
    #[cfg(feature = "online-speaker")]
    word_timing_status: String,
    transcription_status: String,
    transcription_progress: f64,
    transcription_clock: task::TaskClock,
    speaker_clock: task::TaskClock,
    ai_clock: task::TaskClock,
    speaker_threads: usize,
    speaker_compare_version: Option<String>,
    speaker_compare_page: usize,
    transcript_view: Entity<transcript_view::TranscriptView>,
    readonly_view: Entity<transcript_view::TranscriptView>,
    home_detail_transcript: Entity<transcript_view::TranscriptView>,
    home_detail_dirty: bool,
    home_detail_new_document: bool,
    speakers_view: Entity<speakers::SpeakersView>,
    voice_busy: bool,
    transcript_dirty: bool,
    transcript_new_document: bool,
    task_display_second: u64,
    preparing_model: Option<crossbeam_channel::Receiver<transcription::PrepareEvent>>,
    enable_streaming_after_prepare: bool,
    prepare_cancelled: std::sync::Arc<std::sync::atomic::AtomicBool>,
    // Source, original meeting, run ID and exact visible transcript at scheduling.
    pending_backfill: Option<(PathBuf, PathBuf, String, Vec<u8>)>,
    backfill_checking: bool,
    summary_task: Option<crossbeam_channel::Receiver<anyhow::Result<opencap_asr::MinutesHistory>>>,
    summary_task_base: Option<PathBuf>,
    summary_text: String,
    live_notes: Option<live_notes::Controller>,
    live_notes_management_open: bool,
    recording_token_usage: live_notes::RecordingTokenUsage,
    live_notes_status: String,
    live_archive_preview: Option<(PathBuf, String)>,
    live_archive_loading: bool,
    live_notes_credentials_busy: bool,
    live_notes_preparing: bool,
    live_notes_prepare_cancel: std::sync::Arc<std::sync::atomic::AtomicBool>,
    #[cfg(feature = "online-speaker")]
    online_speakers: Option<online_speakers::Controller>,
    #[cfg(feature = "online-speaker")]
    online_speaker_status: String,
    #[cfg(feature = "online-speaker")]
    backfill_speaker_history: Option<Vec<opencap_asr::SpeakerAnalysisVersion>>,
    #[cfg(feature = "online-speaker")]
    pending_speaker_sync: bool,
    live_note_edit_input: Entity<InputState>,
    #[cfg(feature = "internal-player")]
    player: Option<opencap_media::PlaybackSession>,
    #[cfg(feature = "internal-player")]
    player_base: Option<PathBuf>,
    #[cfg(feature = "internal-player")]
    player_media: Option<PathBuf>,
    #[cfg(feature = "internal-player")]
    player_snapshot: Option<opencap_media::PlaybackSnapshot>,
    #[cfg(feature = "internal-player")]
    player_image: Option<std::sync::Arc<RenderImage>>,
    #[cfg(feature = "internal-player")]
    player_clear_image: bool,
    #[cfg(feature = "internal-player")]
    pending_player: Option<(PathBuf, PathBuf, player::PlayerRequest)>,
    #[cfg(feature = "internal-player")]
    player_start_pending: bool,
    #[cfg(feature = "internal-player")]
    player_selection_anchor: Option<u64>,
    #[cfg(feature = "internal-player")]
    player_selection: Option<(u64, u64)>,
    #[cfg(feature = "internal-player")]
    player_selection_snapshot: Vec<(u64, u64, u64, u64, String)>,
    #[cfg(feature = "internal-player")]
    player_selection_run: Option<Option<String>>,
    #[cfg(feature = "internal-player")]
    player_slider: Entity<gpui::component::slider::SliderState>,
    #[cfg(feature = "internal-player")]
    player_volume_slider: Entity<gpui::component::slider::SliderState>,
    #[cfg(feature = "internal-player")]
    player_drag_preview: Option<u64>,
    #[cfg(feature = "internal-player")]
    player_keyboard_focus: FocusHandle,
    #[cfg(feature = "internal-player")]
    player_waveform: Option<opencap_asr::Waveform>,
    #[cfg(feature = "internal-player")]
    player_waveform_jobs: Vec<player::WaveformJob>,
    #[cfg(feature = "internal-player")]
    player_waveform_status: String,
    ai: ai::AiWorkspace,
    hotwords_input: Entity<InputState>,
    recognition_details_open: bool,
    speaker_count: Entity<InputState>,
    speaker_threshold: Entity<InputState>,
    speaker_task: Option<crossbeam_channel::Receiver<anyhow::Result<opencap_asr::Transcript>>>,
    transcript_sync: Option<crossbeam_channel::Receiver<opencap_asr::Transcript>>,
    historical_checking: bool,
    historical_cancelled: std::sync::Arc<std::sync::atomic::AtomicBool>,
    text_document: Option<Entity<text_document::TextDocument>>,
    speaker_cancelled: std::sync::Arc<std::sync::atomic::AtomicBool>,
    meeting_page: workspace::MeetingPage,
    readonly_meeting: Option<workspace::ReadOnlyMeeting>,
    readonly_load_generation: u64,
    meetings: Vec<workspace::MeetingFile>,
    meeting_list_page: usize,
    meeting_collapsed_months: std::collections::BTreeSet<String>,
    meeting_selected_base: Option<PathBuf>,
    meeting_rows_scroll: ScrollHandle,
    meeting_list_focus: FocusHandle,
    meeting_detail_scroll: ScrollHandle,
    meeting_scan: Option<crossbeam_channel::Receiver<workspace::MeetingScan>>,
    meeting_scan_cancelled: std::sync::Arc<std::sync::atomic::AtomicBool>,
    meeting_scan_again: bool,
    meeting_scan_extra: std::collections::BTreeSet<PathBuf>,
    pending_legacy_imports: Vec<workspace::PendingImport>,
    pending_legacy_import_page: usize,
    meeting_search_input: Entity<InputState>,
    meeting_search_query: Option<String>,
    meeting_search_result: Option<search::SearchResult>,
    meeting_search_task: Option<crossbeam_channel::Receiver<anyhow::Result<search::SearchResult>>>,
    meeting_search_filters: search::SearchFilters,
    meeting_filter_open: bool,
    meeting_filter_recording_date: bool,
    meeting_filter_source: Option<String>,
    meeting_filter_status: Option<String>,
    meeting_filter_from: Entity<InputState>,
    meeting_filter_to: Entity<InputState>,
    meeting_filter_min: Entity<InputState>,
    meeting_filter_max: Entity<InputState>,
    meeting_filter_tag: Entity<InputState>,
    meeting_filter_speaker: Entity<InputState>,
    semantic_model_input: Entity<InputState>,
    semantic_enabled: bool,
    semantic_status: String,
    semantic_task: Option<crossbeam_channel::Receiver<semantic::SemanticEvent>>,
    semantic_cancel: std::sync::Arc<std::sync::atomic::AtomicBool>,
    semantic_search_cancel: std::sync::Arc<std::sync::atomic::AtomicBool>,
    semantic_task_model: Option<String>,
    meeting_tags_input: Entity<InputState>,
    meeting_tags_base: Option<PathBuf>,
    meeting_tags_baseline: Option<Vec<String>>,
    meeting_tags_identity: Option<Option<String>>,
    rename_base: Option<PathBuf>,
    rename_title_baseline: Option<Option<String>>,
    rename_identity: Option<Option<String>>,
    rename_files: bool,
    rename_migration: Option<bool>,
    rename_job: Option<workspace::EntityRename>,
    recycle_confirm: Option<(PathBuf, String)>,
    relink_busy: bool,
    relink_prompt_generation: u64,
    relink_cancelled: std::sync::Arc<std::sync::atomic::AtomicBool>,
    rename_input: Entity<InputState>,
    meeting_title: String,
    speaker_panel_open: bool,
    #[cfg(feature = "ui-smoke")]
    speaker_toggle_bounds: Rc<std::cell::Cell<Option<Bounds<Pixels>>>>,
    #[cfg(feature = "ui-smoke")]
    speaker_panel_bounds: Rc<std::cell::Cell<Option<Bounds<Pixels>>>>,
    #[cfg(feature = "ui-smoke")]
    speaker_analyze_bounds: Rc<std::cell::Cell<Option<Bounds<Pixels>>>>,
    #[cfg(feature = "ui-smoke")]
    partial_review_bounds: Rc<std::cell::Cell<Option<Bounds<Pixels>>>>,
    #[cfg(feature = "ui-smoke")]
    partial_retranscribe_bounds: Rc<std::cell::Cell<Option<Bounds<Pixels>>>>,
    transcript_media_tab: bool,
    transcript_tools_open: bool,
    transcript_history_page: usize,
    transcript_history_loaded_base: Option<PathBuf>,
    transcript_history_loading_base: Option<PathBuf>,
    transcript_history_files: Vec<PathBuf>,
    transcript_history_unavailable: std::collections::HashSet<PathBuf>,
    transcript_history_error: Option<String>,
    transcript_history_epoch: u64,
    notes: Entity<gpui::component::input::TextareaState>,
    notes_status: String,
    notes_base: Option<PathBuf>,
    notes_saved: String,
    notes_exists: bool,
    notes_load_failed: bool,
    notes_recovery: Option<String>,
    notes_recovery_busy: bool,
    notes_reload_busy: bool,
    notes_initial_load_pending: bool,
    notes_reload_result: Option<workspace::NotesReload>,
    notes_index_pending: Option<std::time::Instant>,
    recording_registered: bool,
}
#[cfg(target_os = "macos")]
const UI_FONT: &str = "PingFang SC";
#[cfg(windows)]
const UI_FONT: &str = "Microsoft YaHei UI";
#[cfg(target_os = "linux")]
const UI_FONT: &str = "Noto Sans CJK SC";
#[cfg(target_os = "macos")]
const MONO_FONT: &str = "Menlo";
#[cfg(windows)]
const MONO_FONT: &str = "Consolas";
#[cfg(target_os = "linux")]
const MONO_FONT: &str = "DejaVu Sans Mono";
fn native_handle(window: &Window) -> isize {
    match HasWindowHandle::window_handle(window).map(|w| w.as_raw()) {
        Ok(RawWindowHandle::Win32(h)) => h.hwnd.get(),
        #[cfg(target_os = "macos")]
        Ok(RawWindowHandle::AppKit(h)) => h.ns_view.as_ptr() as isize,
        #[cfg(target_os = "linux")]
        Ok(RawWindowHandle::Xlib(h)) => h.window as isize,
        #[cfg(target_os = "linux")]
        Ok(RawWindowHandle::Xcb(h)) => h.window.get() as isize,
        _ => 0,
    }
}
fn button(id: impl Into<ElementId>, label: impl Into<SharedString>, active: bool) -> Button {
    ui::button(id, label, active)
}
fn primary_button(id: impl Into<ElementId>, label: impl Into<SharedString>) -> Button {
    ui::primary_button(id, label)
}
fn label(text: impl Into<SharedString>) -> Div {
    ui::label(text)
}
/// Map a linear peak onto a bar width with a -60 dBFS floor, so a quiet
/// noise floor reads as empty instead of a permanently half-full bar.
fn level_bar(peak: f32) -> f32 {
    let peak = peak.clamp(1e-6, 1.0);
    ((20.0 * peak.log10() + 60.0) / 60.0).clamp(0.0, 1.0)
}
fn time_text(seconds: f64) -> String {
    let s = seconds as u64;
    format!("{:02}:{:02}:{:02}", s / 3600, s / 60 % 60, s % 60)
}
impl Recorder {
    fn new(window: &mut Window, cx: &mut Context<Self>) -> Self {
        let mut message = String::new();
        let mut config = if config_path().exists() {
            RecordingConfig::load(&config_path()).unwrap_or_else(|e| {
                message = format!("设置读取失败，使用默认值：{e}");
                RecordingConfig::default()
            })
        } else {
            RecordingConfig::default()
        };
        // An HWND can be recycled by Windows between launches. Require a fresh window choice.
        if matches!(config.target, CaptureTarget::Window(_)) {
            config.target = CaptureTarget::Window(0);
        }
        // Keep an explicitly selected region across launches. The record action
        // can use it directly; an invalid monitor/rectangle reports an error
        // instead of silently switching the shortcut to full-screen capture.
        #[cfg(feature = "ui-smoke")]
        if let Some(path) = smoke::isolated_dir() {
            config = RecordingConfig {
                output_dir: path.join("recording"),
                encoder: Some("libx264".into()),
                codec: Codec::H264,
                system_audio: false,
                microphone: false,
                exclude_app: false,
                realtime_transcription: false,
                // Rendering-only checks must not request screen capture.
                show_recording_preview: isolated_recording_preview_enabled(std::env::args()),
                ..Default::default()
            };
        }
        cx.set_reduce_motion(config.reduce_motion);
        let hwnd = native_handle(window);
        opencap_platform::set_app_icon(hwnd, false);
        if !std::env::args().any(|a| a == "--preview") {
            let _ = opencap_platform::set_capture_exclusion(hwnd, config.exclude_app);
        }
        let controls =
            opencap_platform::desktop_controls(&config.hotkey_record, &config.hotkey_pause)
                .map_err(|e| message = format!("托盘/快捷键不可用：{e}"))
                .ok();
        let tray_available = controls.as_ref().is_some_and(|c| c.has_tray());
        let close_entity = cx.entity().downgrade();
        window.on_window_should_close(cx, move |_, cx| {
            if tray_available {
                opencap_platform::show_native_window(hwnd, false);
            } else {
                let _ = close_entity.update(cx, |this, cx| this.request_quit(cx));
            }
            false
        });
        cx.spawn(async move |entity, cx| {
            log::info!("OpenCap foreground polling started");
            loop {
                futures_timer::Delay::new(Duration::from_millis(200)).await;
                if entity.update(cx, |this, cx| this.poll(cx)).is_err() {
                    break;
                }
            }
        })
        .detach();
        cx.spawn(async move |entity, cx| {
            loop {
                let Ok(delay) = entity.update(cx, |this, cx| {
                    this.poll_audio_levels(cx);
                    #[allow(unused_mut)]
                    let mut needs_fast = this.active() || this.monitor.is_some();
                    #[cfg(feature = "internal-player")]
                    {
                        if this.poll_player(cx) {
                            cx.notify();
                        }
                        needs_fast |= this.player.is_some();
                    }
                    if needs_fast { 50 } else { 250 }
                }) else {
                    break;
                };
                futures_timer::Delay::new(Duration::from_millis(delay)).await;
            }
        })
        .detach();
        // Reading/exporting saved meetings does not need screen capture access.
        // Enumerate targets only when choosing/starting video capture (or in the UI harness).
        let targets = if !config.audio_only
            && cfg!(feature = "ui-smoke")
            && !std::env::args().any(|a| a == "--ui-no-targets")
        {
            opencap_platform::targets().unwrap_or_else(|e| {
                message = format!("无法枚举录制目标：{e}");
                Vec::new()
            })
        } else {
            Vec::new()
        };
        let devices = opencap_platform::audio_devices().unwrap_or_else(|e| {
            message = format!("无法枚举音频设备：{e}");
            Vec::new()
        });
        let recoverables = find_recoverables(&config.output_dir);
        let mode = if config.audio_only {
            3
        } else {
            match config.target {
                CaptureTarget::Monitor(_) => 0,
                CaptureTarget::Window(_) => 1,
                CaptureTarget::Region { .. } => 2,
            }
        };
        let ai = ai::AiWorkspace::new(window, cx);
        let hotkey_focus = cx.focus_handle();
        cx.on_blur(&hotkey_focus, window, |this, _, cx| {
            if this.hotkey_capture.take().is_some() {
                this.hotkey_candidate = None;
                this.restore_hotkeys();
                cx.notify();
            }
        })
        .detach();
        let hotwords_input = cx.new(|cx| {
            InputState::new(window, cx)
                .placeholder("中文术语，用逗号分隔")
                .default_value(config.transcription_hotwords.clone())
        });
        let speaker_count = cx.new(|cx| {
            InputState::new(window, cx)
                .placeholder("人数：0 自动，或填写已知人数")
                .default_value("0")
        });
        let speaker_threshold = cx.new(|cx| {
            InputState::new(window, cx)
                .placeholder("阈值")
                .default_value("0.9")
        });
        let notes = cx.new(|cx| {
            gpui::component::input::TextareaState::new(window, cx)
                .placeholder("记录自己的备注、补充信息或会后想法，内容自动保存到本机。")
                .auto_grow(10, 20)
        });
        let semantic_model = config.semantic_embedding_model.clone().unwrap_or_default();
        let mut recorder = Self {
            system_gain_slider: {
                let slider = cx.new(|_| {
                    gpui::component::slider::SliderState::new()
                        .min(100.)
                        .max(300.)
                        .step(5.)
                        .default_value(config.system_audio_gain * 100.)
                });
                cx.subscribe(&slider, |this, _, event, cx| {
                    this.system_gain_event(event, cx)
                })
                .detach();
                slider
            },
            #[cfg(feature = "internal-player")]
            player_volume_slider: {
                let slider = cx.new(|_| {
                    gpui::component::slider::SliderState::new()
                        .step(1.)
                        .default_value(config.playback_volume * 100.)
                });
                cx.subscribe(&slider, |this, _, event, cx| {
                    this.player_volume_event(event, cx)
                })
                .detach();
                slider
            },
            config,
            targets,
            devices,
            session: None,
            stats: RecordingStats::default(),
            controls,
            hotkey_focus,
            hotkey_capture: None,
            hotkey_candidate: None,
            hotkey_main_released: false,
            hwnd,
            main_window: Window::window_handle(window),
            window_icon_recording: false,
            floating: None,
            floating_hwnd: 0,
            mode,
            picker_mode: None,
            video_switch_pending: None,
            video_switch_serial: 0,
            selecting: None,
            region_monitor: None,
            region_start_pending: false,
            message,
            message_expanded: false,
            settings: false,
            settings_page: settings::SettingsPage::Ai,
            choosing_target: false,
            quit_pending: false,
            recoverables,
            recovering: None,
            audio_export_job: None,
            audio_export_stage_seen: 0,
            previews: HashMap::new(),
            indicator: None,
            indicator_failed: false,
            region_preview: false,
            page_scroll: ScrollHandle::new(),
            recording_capture_scroll: ScrollHandle::new(),
            recording_config_scroll: ScrollHandle::new(),
            live_minutes_scroll: ScrollHandle::new(),
            target_scroll: ScrollHandle::new(),
            audio_picker: None,
            audio_scroll: ScrollHandle::new(),
            targets_expanded: true,
            boundary_started: None,
            preview_image: None,
            preview_pts: 0,
            idle_preview: None,
            idle_preview_error: None,
            monitor: None,
            monitor_maintenance_at: std::time::Instant::now()
                .checked_sub(Duration::from_secs(5))
                .unwrap_or_else(std::time::Instant::now),
            monitor_levels: (AudioRouteLevels::default(), AudioRouteLevels::default()),
            transcription_tab: false,
            asr: None,
            asr_live: false,
            live_model_snapshot: None,
            retired_live_snapshots: Vec::new(),
            cached_live_punctuation: None,
            asr_recording_media: None,
            revision_runtime: None,
            revision_failure: None,
            recording_without_live_due_to_task: false,
            asr_processed_ms: None,
            asr_models: opencap_asr::ModelAvailability::inspect(&opencap_asr::model_root()),
            transcript: opencap_asr::Transcript::default(),
            transcript_output: None,
            transcript_disk_baseline: None,
            transcript_load_generation: 0,
            transcript_load_cancel: None,
            transcript_load_workers: std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0)),
            #[cfg(feature = "online-speaker")]
            word_timing_cancel: None,
            #[cfg(feature = "online-speaker")]
            word_timing_status: String::new(),
            transcription_status: "等待录制或导入文件".into(),
            transcription_progress: 0.0,
            transcription_clock: task::TaskClock::default(),
            speaker_clock: task::TaskClock::default(),
            ai_clock: task::TaskClock::default(),
            speaker_threads: 2,
            speaker_compare_version: None,
            speaker_compare_page: 0,
            speakers_view: {
                let view = cx.new(speakers::SpeakersView::new);
                cx.subscribe(&view, |this, _, event, cx| this.edit_speaker(event, cx))
                    .detach();
                view
            },
            voice_busy: false,
            transcript_view: {
                let view = cx.new(|_| transcript_view::TranscriptView::new());
                cx.subscribe(&view, |this, _, event, cx| {
                    this.select_sentence_review(event, cx)
                })
                .detach();
                #[cfg(feature = "internal-player")]
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::PlaybackSeek, cx| {
                        this.seek_player_from_row(event, cx)
                    },
                )
                .detach();
                #[cfg(feature = "internal-player")]
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::PlaybackSelection, cx| {
                        this.select_player_segment_from_row(&event.segment, cx)
                    },
                )
                .detach();
                #[cfg(feature = "internal-player")]
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::PlaybackRangeSelection, cx| {
                        this.select_player_range_from_rows(event, cx)
                    },
                )
                .detach();
                #[cfg(feature = "internal-player")]
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::PlaybackTokenSeek, cx| {
                        this.seek_player_from_token(event, cx)
                    },
                )
                .detach();
                #[cfg(feature = "internal-player")]
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::PlaybackWordRange, cx| {
                        this.play_aligned_word(event, cx)
                    },
                )
                .detach();
                view
            },
            readonly_view: cx.new(|_| {
                let mut view = transcript_view::TranscriptView::new();
                view.set_read_only();
                view
            }),
            home_detail_transcript: {
                let view = cx.new(|_| transcript_view::TranscriptView::new());
                cx.subscribe(
                    &view,
                    |this, _, event: &transcript_view::ReviewSelection, cx| {
                        this.select_sentence_review(event, cx)
                    },
                )
                .detach();
                view
            },
            home_detail_dirty: true,
            home_detail_new_document: true,
            transcript_dirty: true,
            transcript_new_document: true,
            task_display_second: 0,
            preparing_model: None,
            enable_streaming_after_prepare: false,
            prepare_cancelled: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            pending_backfill: None,
            backfill_checking: false,
            summary_task: None,
            summary_task_base: None,
            summary_text: String::new(),
            live_notes: None,
            live_notes_management_open: false,
            recording_token_usage: live_notes::RecordingTokenUsage::default(),
            live_notes_status: String::new(),
            live_archive_preview: None,
            live_archive_loading: false,
            live_notes_credentials_busy: false,
            live_notes_preparing: false,
            live_notes_prepare_cancel: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(
                false,
            )),
            #[cfg(feature = "online-speaker")]
            online_speakers: None,
            #[cfg(feature = "online-speaker")]
            online_speaker_status: String::new(),
            #[cfg(feature = "online-speaker")]
            backfill_speaker_history: None,
            #[cfg(feature = "online-speaker")]
            pending_speaker_sync: false,
            live_note_edit_input: cx
                .new(|cx| InputState::new(window, cx).placeholder("修改纪要条目")),
            #[cfg(feature = "internal-player")]
            player: None,
            #[cfg(feature = "internal-player")]
            player_base: None,
            #[cfg(feature = "internal-player")]
            player_media: None,
            #[cfg(feature = "internal-player")]
            player_snapshot: None,
            #[cfg(feature = "internal-player")]
            player_image: None,
            #[cfg(feature = "internal-player")]
            player_clear_image: false,
            #[cfg(feature = "internal-player")]
            pending_player: None,
            #[cfg(feature = "internal-player")]
            player_start_pending: false,
            #[cfg(feature = "internal-player")]
            player_selection_anchor: None,
            #[cfg(feature = "internal-player")]
            player_selection: None,
            #[cfg(feature = "internal-player")]
            player_selection_snapshot: Vec::new(),
            #[cfg(feature = "internal-player")]
            player_selection_run: None,
            #[cfg(feature = "internal-player")]
            player_slider: {
                let slider = cx.new(|_| gpui::component::slider::SliderState::new().step(0.01));
                cx.subscribe(&slider, |this, _, event, cx| {
                    this.player_slider_event(event, cx)
                })
                .detach();
                slider
            },
            #[cfg(feature = "internal-player")]
            player_drag_preview: None,
            #[cfg(feature = "internal-player")]
            player_keyboard_focus: cx.focus_handle(),
            #[cfg(feature = "internal-player")]
            player_waveform: None,
            #[cfg(feature = "internal-player")]
            player_waveform_jobs: Vec::new(),
            #[cfg(feature = "internal-player")]
            player_waveform_status: String::new(),
            ai,
            hotwords_input,
            recognition_details_open: false,
            speaker_count,
            speaker_threshold,
            speaker_task: None,
            transcript_sync: None,
            historical_checking: false,
            historical_cancelled: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            text_document: None,
            speaker_cancelled: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            meeting_page: workspace::MeetingPage::Library,
            readonly_meeting: None,
            readonly_load_generation: 0,
            meetings: Vec::new(),
            meeting_list_page: 0,
            meeting_collapsed_months: std::collections::BTreeSet::new(),
            meeting_selected_base: None,
            meeting_rows_scroll: ScrollHandle::new(),
            meeting_list_focus: cx.focus_handle().tab_stop(true),
            meeting_detail_scroll: ScrollHandle::new(),
            meeting_scan: None,
            meeting_scan_cancelled: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            meeting_scan_again: false,
            meeting_scan_extra: Default::default(),
            pending_legacy_imports: Vec::new(),
            pending_legacy_import_page: 0,
            meeting_search_input: {
                let input = cx.new(|cx| {
                    InputState::new(window, cx).placeholder("搜索会议标题、逐字稿、纪要或笔记…")
                });
                cx.subscribe(&input, |this, input, event, cx| {
                    if matches!(event, gpui::component::input::InputEvent::PressEnter { .. }) {
                        let query = input.read(cx).value().to_string();
                        this.start_meeting_search(query);
                        cx.notify();
                    }
                })
                .detach();
                input
            },
            meeting_search_query: None,
            meeting_search_result: None,
            meeting_search_task: None,
            meeting_search_filters: Default::default(),
            meeting_filter_open: false,
            meeting_filter_recording_date: false,
            meeting_filter_source: None,
            meeting_filter_status: None,
            meeting_filter_from: cx
                .new(|cx| InputState::new(window, cx).placeholder("起始日期 YYYY-MM-DD")),
            meeting_filter_to: cx
                .new(|cx| InputState::new(window, cx).placeholder("结束日期 YYYY-MM-DD")),
            meeting_filter_min: cx
                .new(|cx| InputState::new(window, cx).placeholder("最短时长（分钟）")),
            meeting_filter_max: cx
                .new(|cx| InputState::new(window, cx).placeholder("最长时长（分钟）")),
            meeting_filter_tag: cx
                .new(|cx| InputState::new(window, cx).placeholder("标签（完整匹配）")),
            meeting_filter_speaker: cx
                .new(|cx| InputState::new(window, cx).placeholder("说话人姓名")),
            semantic_model_input: cx.new(|cx| {
                InputState::new(window, cx)
                    .placeholder("已安装的本地嵌入模型名称")
                    .default_value(semantic_model)
            }),
            semantic_enabled: false,
            semantic_status: String::new(),
            semantic_task: None,
            semantic_cancel: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            semantic_search_cancel: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            semantic_task_model: None,
            meeting_tags_input: cx
                .new(|cx| InputState::new(window, cx).placeholder("用逗号分隔标签")),
            meeting_tags_base: None,
            meeting_tags_baseline: None,
            meeting_tags_identity: None,
            rename_base: None,
            rename_title_baseline: None,
            rename_identity: None,
            rename_files: false,
            rename_migration: None,
            rename_job: None,
            recycle_confirm: None,
            relink_busy: false,
            relink_prompt_generation: 0,
            relink_cancelled: std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false)),
            rename_input: cx.new(|cx| InputState::new(window, cx).placeholder("会议名称")),
            meeting_title: String::new(),
            speaker_panel_open: false,
            #[cfg(feature = "ui-smoke")]
            speaker_toggle_bounds: Rc::new(std::cell::Cell::new(None)),
            #[cfg(feature = "ui-smoke")]
            speaker_panel_bounds: Rc::new(std::cell::Cell::new(None)),
            #[cfg(feature = "ui-smoke")]
            speaker_analyze_bounds: Rc::new(std::cell::Cell::new(None)),
            #[cfg(feature = "ui-smoke")]
            partial_review_bounds: Rc::new(std::cell::Cell::new(None)),
            #[cfg(feature = "ui-smoke")]
            partial_retranscribe_bounds: Rc::new(std::cell::Cell::new(None)),
            transcript_media_tab: false,
            transcript_tools_open: false,
            transcript_history_page: 0,
            transcript_history_loaded_base: None,
            transcript_history_loading_base: None,
            transcript_history_files: Vec::new(),
            transcript_history_unavailable: std::collections::HashSet::new(),
            transcript_history_error: None,
            transcript_history_epoch: 0,
            notes,
            notes_status: String::new(),
            notes_base: None,
            notes_saved: String::new(),
            notes_exists: false,
            notes_load_failed: false,
            notes_recovery: None,
            notes_recovery_busy: false,
            notes_reload_busy: false,
            notes_initial_load_pending: false,
            notes_reload_result: None,
            notes_index_pending: None,
            recording_registered: false,
        };
        recorder.refresh_meetings();
        recorder
    }
    fn active(&self) -> bool {
        self.session.as_ref().is_some_and(|s| !s.finished())
    }
    fn can_change_capture(&self) -> bool {
        !self.active()
            || (matches!(
                self.stats.state,
                RecordingState::Recording | RecordingState::Paused
            ) && self.video_switch_pending.is_none())
    }

    fn request_video_source(&mut self, target: Option<CaptureTarget>) {
        if !self.active() || !self.can_change_capture() {
            self.message = "录制正在启动、停止或切换画面，请稍后重试。".into();
            return;
        }
        self.video_switch_serial = self.video_switch_serial.wrapping_add(1);
        let id = self.video_switch_serial;
        let Some(session) = &self.session else {
            return;
        };
        match session.set_video_source(id, target.clone()) {
            Ok(()) => {
                self.video_switch_pending = Some((id, target));
                self.message = if self.stats.state == RecordingState::Paused {
                    "已选择新画面，恢复录制后切换。"
                } else {
                    "正在切换录制画面。"
                }
                .into();
            }
            Err(error) => self.message = format!("无法请求画面切换：{error:#}"),
        }
    }

    fn poll_video_source_events(&mut self) -> bool {
        let events: Vec<_> = self
            .session
            .as_ref()
            .map(|session| std::iter::from_fn(|| session.take_video_source_event()).collect())
            .unwrap_or_default();
        if events.is_empty() {
            return false;
        }
        for event in events {
            match event {
                VideoSourceEvent::Applied { request_id, target } => {
                    if let Some(id) = request_id {
                        if self
                            .video_switch_pending
                            .as_ref()
                            .is_none_or(|(pending, _)| *pending != id)
                        {
                            continue;
                        }
                        self.video_switch_pending = None;
                    }
                    self.config.audio_only = target.is_none();
                    self.mode = match &target {
                        Some(CaptureTarget::Monitor(_)) => 0,
                        Some(CaptureTarget::Window(_)) => 1,
                        Some(CaptureTarget::Region { .. }) => 2,
                        None => 3,
                    };
                    if let Some(target) = target {
                        self.config.target = target;
                    }
                    self.region_preview = self.mode == 2;
                    self.message = if request_id.is_none() {
                        "画面已断开，当前为黑屏；请检查音频并选择新画面。".into()
                    } else if self.config.audio_only {
                        "已切换为仅录音，屏幕采集已停止。".into()
                    } else {
                        "录制画面已切换。".into()
                    };
                    self.save();
                }
                VideoSourceEvent::Failed { request_id, error } => {
                    if self
                        .video_switch_pending
                        .as_ref()
                        .is_some_and(|(id, _)| *id == request_id)
                    {
                        self.video_switch_pending = None;
                        self.message = format!("画面切换未完成：{error}");
                    }
                }
            }
        }
        true
    }
    fn request_recording_stop(&mut self) {
        if self.active() && self.stats.state != RecordingState::Stopping {
            if let Some(session) = &self.session {
                session.command(RecordingCommand::Stop);
            }
            self.stats.state = RecordingState::Stopping;
        }
    }
    /// Single graceful quit entry used by the sidebar, tray, native menu and
    /// Command+Q. The existing poll loop drains tasks before `cx.quit()`.
    fn request_quit(&mut self, cx: &mut Context<Self>) {
        if self.quit_pending {
            return;
        }
        self.persist_minutes_draft(cx);
        self.persist_notes(cx);
        self.quit_pending = true;
        self.request_recording_stop();
        self.sync_floating_controls(cx);
        opencap_platform::show_native_window(self.hwnd, true);
        cx.notify();
    }
    fn save(&mut self) {
        #[cfg(feature = "ui-smoke")]
        if smoke::isolated_dir().is_some() {
            return;
        }
        if let Err(e) = self.config.save(&config_path()) {
            self.message = format!("无法保存设置：{e}");
        }
    }
    fn start_live_asr_pinned(&mut self) -> anyhow::Result<crossbeam_channel::Sender<PcmAudio>> {
        self.cleanup_finished_live_snapshot();
        let snapshot = LiveModelSnapshot::with_cached_punctuation(
            &opencap_asr::model_root(),
            &self.config,
            self.cached_live_punctuation.as_deref(),
        )?;
        let plan = snapshot.plan;
        self.start_live_asr_with_plan(
            snapshot.root.clone(),
            snapshot.availability,
            plan,
            Some(snapshot),
        )
    }

    fn live_asr_document_conflict(&self) -> bool {
        self.asr_live
            || self.transcript_write_busy()
            || self.transcript.primary_save_pending
            || retired_asr_attention(&self.retired_live_snapshots).is_some()
    }

    fn start_live_asr_normal(
        &mut self,
    ) -> anyhow::Result<Option<crossbeam_channel::Sender<PcmAudio>>> {
        self.cleanup_finished_live_snapshot();
        anyhow::ensure!(
            !self.live_asr_document_conflict(),
            "上一场逐字稿或任务仍需保留"
        );
        let root = opencap_asr::model_root();
        let (available, plan) = normal_live_plan(&root, &self.config)?;
        let Some(plan) = plan else {
            self.transcription_status =
                "所选实时模型未安装；录制文件会正常保存，可在会后补转。".into();
            return Ok(None);
        };
        self.start_live_asr_with_plan(root, available, plan, None)
            .map(Some)
    }

    fn start_live_asr_with_plan(
        &mut self,
        root: PathBuf,
        available: opencap_asr::ModelAvailability,
        plan: opencap_asr::LiveModelPlan,
        mut snapshot: Option<LiveModelSnapshot>,
    ) -> anyhow::Result<crossbeam_channel::Sender<PcmAudio>> {
        self.cleanup_finished_live_snapshot();
        if self.live_asr_document_conflict() {
            if let Some(snapshot) = &mut snapshot {
                snapshot.cleanup(false);
            }
            anyhow::bail!("上一场逐字稿或任务仍需保留");
        }
        if let Some(snapshot) = &mut snapshot
            && let Err(error) = snapshot.verify_for_start()
        {
            snapshot.cleanup(false);
            return Err(error.context("实时模型快照在启动前发生变化"));
        }
        let config = self.config.clone();
        let asr = spawn_before_document_switch(
            move || {
                opencap_asr::AsrSession::live_with_plan_request(
                    root,
                    config.transcription_hotwords,
                    plan,
                    config.transcription_language,
                    config.transcription_punctuation,
                    config.transcription_context_revision,
                )
            },
            |asr| {
                // A previous worker can enqueue an event while the new thread
                // is being created. Retain both sessions if that happens.
                if self.live_asr_document_conflict() {
                    asr.cancel();
                    if let Some(mut snapshot) = snapshot.take() {
                        snapshot.owner_events = Some(asr.events.clone());
                        self.retired_live_snapshots
                            .push(RetiredLiveSnapshot::new(snapshot));
                    }
                    anyhow::bail!("上一场逐字稿或任务仍需保留");
                }
                if let Some(previous) = self.live_model_snapshot.take() {
                    self.retired_live_snapshots
                        .push(RetiredLiveSnapshot::new(previous));
                }
                // Reuse the normal document-switch preparation, but do not
                // spawn another worker or reset the document a second time.
                self.config.realtime_transcription = false;
                let observer = self.start_live_asr();
                self.config.realtime_transcription = true;
                debug_assert!(observer.is_none());
                Ok(())
            },
        );
        let asr = match asr {
            Ok(asr) => asr,
            Err(error) => {
                if let Some(snapshot) = &mut snapshot {
                    snapshot.cleanup(false);
                }
                return Err(error);
            }
        };
        let sender = asr.audio_sender();
        if let Some(snapshot) = &mut snapshot {
            snapshot.owner_events = Some(asr.events.clone());
        }
        self.transcription_clock.start();
        self.asr_models = available;
        self.asr = Some(asr);
        self.asr_live = true;
        self.transcription_status = format!("正在启动：{}", plan.description());
        self.live_model_snapshot = snapshot;
        Ok(sender)
    }

    fn cleanup_finished_live_snapshot(&mut self) {
        let current_events = self.asr.as_ref().map(|asr| asr.events.clone());
        let current_drained = self
            .asr
            .as_ref()
            .is_some_and(|asr| asr.finished() && asr.events.is_empty());
        let mut recovered = Vec::new();
        self.retired_live_snapshots.retain_mut(|retired| {
            let still_current = current_events.as_ref().is_some_and(|current| {
                retired
                    .snapshot
                    .owner_events
                    .as_ref()
                    .is_some_and(|owner| owner.same_channel(current))
            });
            let keep = (still_current && !current_drained) || !retired.try_cleanup();
            recovered.append(&mut retired.saved);
            keep
        });
        if !recovered.is_empty() {
            self.quit_pending = false;
            self.message = format!(
                "迟到转写已另存为恢复副本（未覆盖原稿），请打开核对：{}",
                recovered
                    .iter()
                    .map(|path| path.display().to_string())
                    .collect::<Vec<_>>()
                    .join("；")
            );
            opencap_platform::show_native_window(self.hwnd, true);
        }
        if self.live_model_snapshot.as_ref().is_some_and(|snapshot| {
            self.asr.as_ref().is_none_or(|asr| {
                snapshot
                    .owner_events
                    .as_ref()
                    .is_none_or(|owner| !owner.same_channel(&asr.events))
            })
        }) && let Some(snapshot) = self.live_model_snapshot.take()
        {
            self.retired_live_snapshots
                .push(RetiredLiveSnapshot::new(snapshot));
        }
        let (Some(snapshot), Some(asr)) = (&mut self.live_model_snapshot, &self.asr) else {
            return;
        };
        // Revision and punctuation state belongs only to the worker whose
        // event channel was captured with this snapshot. A later task must
        // never cause an older worker's files to be removed.
        let punctuation_finished = self.transcript.run.as_ref().is_some_and(|run| {
            matches!(
                run.punctuation_effective.as_str(),
                "ct_transformer" | "ct_transformer_partial"
            )
        });
        if self.asr_live
            && snapshot
                .owner_events
                .as_ref()
                .is_some_and(|owner| owner.same_channel(&asr.events))
            && let Some(run) = &self.transcript.run
            && run.input_kind == "recording"
        {
            snapshot
                .origin_run_id
                .get_or_insert_with(|| run.run_id.clone());
            if let Some(id) = &run.meeting_id {
                snapshot.origin_meeting_id.get_or_insert_with(|| id.clone());
            }
        }
        if snapshot
            .owner_events
            .as_ref()
            .is_some_and(|owner| owner.same_channel(&asr.events))
            && self
                .transcript
                .run
                .as_ref()
                .is_some_and(|run| run.punctuation_effective == "ct_transformer_partial")
            && opencap_asr::punctuation_ready(&snapshot.root)
        {
            self.cached_live_punctuation = Some(snapshot.root.clone());
        }
        let worker_drained = !self.asr_live && asr.finished() && asr.events.is_empty();
        snapshot.owner_finished(
            &asr.events,
            self.revision_runtime,
            punctuation_finished,
            worker_drained,
        );
        if !worker_drained {
            return;
        }
        // Keep the exact event receiver until every sender has disconnected.
        // A late unexpected event must remain with this original session.
        if let Some(snapshot) = self.live_model_snapshot.take() {
            self.retired_live_snapshots
                .push(RetiredLiveSnapshot::new(snapshot));
        }
    }

    fn toggle_record(&mut self, cx: &mut Context<Self>) {
        if self.recovering.is_some() {
            return;
        }
        if self.quit_pending {
            self.message = "正在退出，请等待当前任务收尾。".into();
            cx.notify();
            return;
        }
        if self.active() {
            if matches!(
                self.stats.state,
                RecordingState::Starting | RecordingState::Stopping
            ) {
                self.message = if self.stats.state == RecordingState::Starting {
                    "录制正在启动，请稍候。"
                } else {
                    "录制正在保存，请稍候。"
                }
                .into();
                cx.notify();
                return;
            }
            self.request_recording_stop();
        } else {
            // A second record action confirms an existing region editor rather
            // than opening another overlay or silently returning.
            if self.selecting.is_some() {
                if matches!(self.config.target, CaptureTarget::Region { .. }) {
                    self.selecting = None;
                    self.region_start_pending = false;
                } else {
                    self.message = "请先拖出录制区域；Esc 取消。".into();
                    cx.notify();
                    return;
                }
            }
            #[cfg(feature = "internal-player")]
            if self.player_blocks_recording() {
                self.message = "请先暂停或关闭内置播放，再开始录制，以免回放声音被录入。".into();
                cx.notify();
                return;
            }
            #[cfg(feature = "internal-player")]
            self.cancel_waveform_jobs();
            if self.asr.as_ref().is_some_and(|asr| asr.finished()) {
                self.poll_transcription(cx, false);
                #[cfg(feature = "online-speaker")]
                self.poll_online_speakers();
                self.poll_live_notes();
            }
            if !self.config.audio_only && self.targets.is_empty() {
                self.refresh_targets();
                if self.targets.is_empty() {
                    // Do not clear the last successful transcript or launch ASR
                    // when recording is known to be unavailable (e.g. TCC).
                    cx.notify();
                    return;
                }
            }
            if !self.config.audio_only
                && matches!(
                    self.config.target,
                    CaptureTarget::Monitor(_) | CaptureTarget::Region { .. }
                )
            {
                // A display index saved before a monitor was disconnected may
                // no longer exist. Refresh before recording instead of silently
                // capturing another display or starting work that must fail.
                match opencap_platform::targets() {
                    Ok(targets) => self.targets = targets,
                    Err(error) => {
                        self.message = format!("无法刷新录制画面：{error:#}");
                        cx.notify();
                        return;
                    }
                }
                if !selected_monitor_available(&self.config.target, &self.targets) {
                    self.close_targets();
                    self.choosing_target = true;
                    self.message = "之前选择的显示器已不可用，请重新选择当前显示器。".into();
                    cx.notify();
                    return;
                }
            }
            if !self.config.audio_only
                && self.mode == 2
                && !matches!(self.config.target, CaptureTarget::Region { .. })
            {
                self.pick_region();
                self.region_start_pending = self.selecting.is_some();
                self.message = "拖出区域后自动开始录制；Esc 取消。".into();
                cx.notify();
                return;
            }
            if self.mode == 1
                && !matches!(self.config.target, CaptureTarget::Window(hwnd) if hwnd != 0)
            {
                self.message = "请先选择一个窗口".into();
                self.refresh_targets();
                cx.notify();
                return;
            }
            if self.config.audio_only && !self.config.system_audio && !self.config.microphone {
                self.message = "仅录音需要先开启系统声音或麦克风".into();
                cx.notify();
                return;
            }
            #[cfg(feature = "online-speaker")]
            if let Some(cancelled) = &self.word_timing_cancel {
                cancelled.store(true, std::sync::atomic::Ordering::Relaxed);
                self.word_timing_status = "开始录制，正在停止词时间任务；录制不会等待。".into();
            }
            self.selecting = None;
            self.region_start_pending = false;
            self.region_monitor = None;
            self.video_switch_pending = None;
            self.close_targets();
            self.audio_picker = None;
            self.save();
            self.message.clear();
            self.indicator_failed = false;
            self.region_preview = false;
            self.boundary_started = None;
            self.idle_preview.take();
            self.idle_preview_error = None;
            if let Some(image) = self.preview_image.take() {
                cx.drop_image(image, None);
            }
            let mut recording = self.config.clone();
            recording.reserve_audio_track = true;
            if self.semantic_task.is_some() {
                self.semantic_cancel
                    .store(true, std::sync::atomic::Ordering::Relaxed);
                self.semantic_status =
                    "录制优先：已请求停止语义索引，当前本地模型请求返回后结束。".into();
            }
            self.semantic_search_cancel
                .store(true, std::sync::atomic::Ordering::Relaxed);
            if self.semantic_enabled {
                self.semantic_enabled = false;
                self.semantic_status =
                    "录制期间已切换为关键词搜索；结束后可重新启用混合搜索。".into();
                if let Some(query) = self.meeting_search_query.clone() {
                    self.start_meeting_search(query);
                }
            }
            let unsaved_transcript = self.transcript.primary_save_pending;
            let unsaved_minutes_draft = self.persist_minutes_draft(cx);
            self.persist_notes(cx);
            let unsaved_notes = self.notes_have_unsaved_work(cx);
            let unsaved_live_notes = self
                .live_notes
                .as_ref()
                .is_some_and(|notes| notes.has_unsaved_work());
            let unsaved_tags = self.meeting_tags_base.is_some();
            let unsaved_rename = self.rename_base.is_some();
            let unsaved_speaker_drafts = self.speakers_view.read(cx).has_unsaved_drafts(cx);
            // reset_minutes clears the in-flight stream and its receiver. Keep
            // an unfinished previous result attached to its original meeting.
            let unfinished_minutes = self.summary_task.is_some() || !self.ai.stream.is_empty();
            let late_asr_event = retired_asr_attention(&self.retired_live_snapshots);
            // A writer or unfinished document must retain the shared workspace.
            // Model preparation and unrelated scans never delay recording.
            let busy = self.transcript_write_busy()
                || unsaved_transcript
                || unsaved_minutes_draft
                || unsaved_notes
                || unsaved_live_notes
                || unsaved_tags
                || unsaved_rename
                || unsaved_speaker_drafts
                || unfinished_minutes
                || late_asr_event.is_some();
            self.recording_without_live_due_to_task = busy;
            let start_mode = live_start_mode(
                busy,
                self.model_prepare_busy(),
                self.config.realtime_transcription,
            );
            let observer = if start_mode == LiveStartMode::PreservePrevious {
                // Preserve the other meeting's in-flight state; recording has
                // priority, but this version cannot share a single ASR slot.
                if self.asr_live {
                    if let Some(asr) = &mut self.asr {
                        asr.finish_at((self.stats.duration_seconds * 1000.0) as u64);
                    }
                    self.asr_live = false;
                }
                self.message = if let Some(message) = late_asr_event {
                    message
                } else {
                    (if unsaved_transcript {
                    "上一场逐字稿尚未保存；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_minutes_draft {
                    "上一场纪要草稿尚未保存；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_notes {
                    "上一场笔记尚未保存；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_live_notes {
                    "上一场增量纪要尚未保存；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_tags {
                    "上一场标签编辑尚未结束；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_rename {
                    "上一场名称编辑尚未结束；本次录制继续保存，实时转录暂不可用。"
                } else if unsaved_speaker_drafts {
                    "上一场说话人名称草稿尚未保存；本次录制继续保存，实时转录暂不可用。"
                } else if unfinished_minutes {
                    "上一场纪要结果尚未结束或处理；本次录制继续保存，实时转录暂不可用。"
                } else {
                    "识别或另一项逐字稿写入仍在运行；本次录制继续保存，实时转录暂不可用，可在结束后补转。"
                }).into()
                };
                None
            } else if start_mode == LiveStartMode::Snapshot {
                let (result, fallback) = start_pinned_or_normal(
                    self,
                    |this| this.start_live_asr_pinned(),
                    |this| this.start_live_asr_normal(),
                );
                match result {
                    Ok(Some(observer)) => {
                        if fallback {
                            self.message = "实时模型快照不可用；正在通过常规方式准备模型，识别状态请查看转录任务。".into();
                        }
                        Some(observer)
                    }
                    Ok(None) => {
                        self.recording_without_live_due_to_task = true;
                        self.message = format!("实时转录未启动；{}", self.transcription_status);
                        None
                    }
                    Err(error) => {
                        self.recording_without_live_due_to_task = true;
                        self.transcription_status = format!("实时转录未启动：{error:#}");
                        self.message = format!(
                            "{}；录制继续保存，结束后可补转。",
                            self.transcription_status
                        );
                        None
                    }
                }
            } else if self.config.realtime_transcription {
                match self.start_live_asr_normal() {
                    Ok(Some(observer)) => Some(observer),
                    Ok(None) => {
                        self.recording_without_live_due_to_task = true;
                        self.message = self.transcription_status.clone();
                        None
                    }
                    Err(error) => {
                        self.recording_without_live_due_to_task = true;
                        self.transcription_status = format!("实时转录未启动：{error:#}");
                        self.message = format!(
                            "{}；录制继续保存，结束后可补转。",
                            self.transcription_status
                        );
                        None
                    }
                }
            } else {
                self.start_live_asr()
            };
            let asr_started = observer.is_some();
            self.recording_token_usage = live_notes::RecordingTokenUsage::default();
            self.live_notes_management_open = false;
            if observer.is_some() {
                self.recording_token_usage.run_id =
                    self.transcript.run.as_ref().map(|run| run.run_id.clone());
            }
            #[cfg(feature = "online-speaker")]
            let (observers, speaker_started) = {
                let mut observers: Vec<_> = observer
                    .into_iter()
                    .map(|sender| AudioSubscription {
                        source: AudioSource::MixedRecording,
                        sender,
                        consumer: opencap_media::AudioConsumer::Asr,
                    })
                    .collect();
                let mut speaker_started = false;
                if !observers.is_empty()
                    && let Some(sender) = self.start_online_speakers()
                {
                    observers.push(AudioSubscription {
                        source: AudioSource::MixedRecording,
                        sender,
                        consumer: opencap_media::AudioConsumer::OnlineSpeaker,
                    });
                    speaker_started = true;
                } else if self.config.online_speakers && observers.is_empty() {
                    self.online_speaker_status = "本场没有实时转录，暂不启动在线说话人。".into();
                }
                (observers, speaker_started)
            };
            #[cfg(not(feature = "online-speaker"))]
            let observers: Vec<_> = observer
                .into_iter()
                .map(|sender| AudioSubscription {
                    source: AudioSource::MixedRecording,
                    sender,
                    consumer: opencap_media::AudioConsumer::Asr,
                })
                .collect();
            match RecordingSession::start_observed_sources(recording, observers) {
                Ok(session) => {
                    session.enable_preview(
                        !self.config.audio_only && self.config.show_recording_preview,
                    );
                    self.stats = session.stats();
                    self.session = Some(session);
                    self.recording_registered = false;
                }
                Err(e) => {
                    self.message = format!("无法开始录制：{e:#}");
                    #[cfg(feature = "online-speaker")]
                    if speaker_started && let Some(controller) = &mut self.online_speakers {
                        controller.cancel("录制未开始，在线说话人已停止。");
                    }
                    if asr_started && let Some(asr) = &mut self.asr {
                        asr.cancel();
                    }
                    if asr_started {
                        self.asr_live = false;
                    }
                }
            }
        }
        cx.notify();
    }
    fn toggle_pause(&mut self) {
        if self.stats.state == RecordingState::Stopping {
            return;
        }
        if let Some(s) = &self.session {
            match s.stats().state {
                RecordingState::Recording => s.command(RecordingCommand::Pause),
                RecordingState::Paused => s.command(RecordingCommand::Resume),
                _ => (),
            }
        }
    }
    fn poll(&mut self, cx: &mut Context<Self>) {
        let mut needs_render = false;
        let mut floating_state_changed = false;
        #[cfg(windows)]
        if self.hotkey_capture.is_some()
            && self
                .hotkey_candidate
                .as_ref()
                .is_some_and(|key| opencap_platform::hotkey_released(key))
        {
            self.finish_hotkey_capture(cx);
            needs_render = true;
        }
        needs_render |= self.poll_idle_preview(cx);
        needs_render |= self.poll_video_source_events();
        needs_render |= self.poll_ai_models(cx);
        let task_second = if self.summary_task.is_some() || self.ai.correction_task.is_some() {
            self.ai_clock.elapsed().as_secs()
        } else if self.speaker_task.is_some() {
            self.speaker_clock.elapsed().as_secs()
        } else {
            self.transcription_clock.elapsed().as_secs()
        };
        if self.transcription_busy() && task_second != self.task_display_second {
            self.task_display_second = task_second;
            needs_render = true;
        }
        self.persist_notes(cx);
        if self
            .notes_index_pending
            .is_some_and(|time| time.elapsed() >= Duration::from_secs(1))
        {
            self.notes_index_pending = None;
            self.refresh_meetings();
        }
        needs_render |= self.persist_minutes_draft(cx);
        needs_render |= self.poll_transcription(cx, true);
        if self.asr.as_ref().is_some_and(|asr| {
            live_worker_stopped(
                self.active(),
                self.asr_live,
                asr.finished(),
                !asr.events.is_empty(),
            )
        }) {
            self.asr_live = false;
            self.recording_without_live_due_to_task = true;
            self.message =
                "实时转录已停止，录制继续保存；请查看转录任务状态，结束后可补转。".into();
            needs_render = true;
        }
        let previous_message = self.message.clone();
        self.cleanup_finished_live_snapshot();
        needs_render |= self.message != previous_message;
        if let Some(message) = retired_asr_attention(&self.retired_live_snapshots)
            && self.message != message
        {
            self.message = message;
            needs_render = true;
        }
        #[cfg(feature = "online-speaker")]
        {
            needs_render |= self.poll_online_speakers();
        }
        needs_render |= self.poll_minutes_document();
        needs_render |= self.poll_live_notes();
        #[cfg(feature = "internal-player")]
        {
            needs_render |= self.poll_player(cx);
        }
        needs_render |= self.poll_entity_rename(cx);
        needs_render |= self.poll_meeting_scan();
        needs_render |= self.poll_meeting_search();
        needs_render |= self.poll_semantic_index();
        let events: Vec<_> = self
            .controls
            .as_ref()
            .map(|c| c.events.try_iter().collect())
            .unwrap_or_default();
        for event in events {
            needs_render = true;
            match event {
                ShellEvent::Show => opencap_platform::show_native_window(self.hwnd, true),
                ShellEvent::Record => self.toggle_record(cx),
                ShellEvent::Pause => self.toggle_pause(),
                ShellEvent::OpenFolder => {
                    let _ = opencap_platform::open_path(&self.config.output_dir);
                }
                ShellEvent::Quit => {
                    self.request_quit(cx);
                }
                ShellEvent::Locked => {
                    if self.active() {
                        self.request_recording_stop();
                        self.message = "桌面已锁定，正在结束录制".into();
                    }
                }
                ShellEvent::Warning(w) => self.message = w,
            }
        }
        if let Some(session) = &self.session {
            session.enable_preview(
                !self.config.audio_only
                    && self.config.show_recording_preview
                    && !self.settings
                    && !self.transcription_tab
                    && opencap_platform::native_window_visible(self.hwnd),
            );
            if let Some(preview) = session.take_preview() {
                self.preview_pts = preview.pts_us;
                if let Some(buffer) =
                    image::RgbaImage::from_raw(preview.width, preview.height, preview.bgra)
                {
                    let next =
                        std::sync::Arc::new(RenderImage::new(vec![image::Frame::new(buffer)]));
                    if let Some(old) = self.preview_image.replace(next) {
                        cx.drop_image(old, None);
                    }
                    needs_render = true;
                }
            }
            let previous = self.stats.state;
            let mut next_stats = session.stats();
            if self.stats.state == RecordingState::Stopping
                && !session.finished()
                && matches!(
                    next_stats.state,
                    RecordingState::Starting | RecordingState::Recording | RecordingState::Paused
                )
            {
                next_stats.state = RecordingState::Stopping;
            }
            let stats_changed = next_stats.state != self.stats.state
                || (next_stats.duration_seconds - self.stats.duration_seconds).abs() >= 0.2
                || next_stats.bytes != self.stats.bytes
                || next_stats.error != self.stats.error
                || next_stats.audio_routing != self.stats.audio_routing
                || next_stats.audio_routes != self.stats.audio_routes
                || next_stats.system_peak != self.stats.system_peak
                || next_stats.microphone_peak != self.stats.microphone_peak
                || next_stats.system_rms != self.stats.system_rms
                || next_stats.microphone_rms != self.stats.microphone_rms
                || next_stats.system_input_rms != self.stats.system_input_rms
                || next_stats.microphone_input_rms != self.stats.microphone_input_rms
                || next_stats.warnings.len() != self.stats.warnings.len();
            self.stats = next_stats;
            if self.asr_live
                && let Some(asr) = &mut self.asr
            {
                if let Some(path) = &self.stats.output {
                    let media = transcription::final_recording_path(path);
                    let base = meeting_base(&media);
                    if self.transcript_output.as_ref() != Some(&base)
                        || self.asr_recording_media.as_ref() != Some(&media)
                    {
                        match asr.set_output(media.clone()) {
                            Ok(()) => {
                                if let Some(snapshot) = &mut self.live_model_snapshot
                                    && snapshot
                                        .owner_events
                                        .as_ref()
                                        .is_some_and(|owner| owner.same_channel(&asr.events))
                                {
                                    snapshot.origin_media = Some(media.clone());
                                }
                                #[cfg(feature = "online-speaker")]
                                if let Some(controller) = &mut self.online_speakers
                                    && controller.base.is_none()
                                {
                                    controller.base = Some(base.clone());
                                }
                                self.transcript_output = Some(base);
                                self.asr_recording_media = Some(media);
                            }
                            Err(error) => {
                                asr.cancel();
                                self.asr_live = false;
                                self.transcription_status =
                                    format!("无法锁定转录保存位置，录制继续：{error:#}");
                            }
                        }
                    }
                }
                if session.finished() {
                    asr.finish_at((self.stats.duration_seconds * 1000.0) as u64);
                    self.asr_live = false;
                }
            }
            needs_render |= stats_changed;
            if previous != self.stats.state {
                floating_state_changed = true;
                if self.stats.state == RecordingState::Recording
                    && previous == RecordingState::Starting
                {
                    self.boundary_started = Some(std::time::Instant::now());
                }
                if matches!(
                    self.stats.state,
                    RecordingState::Finished | RecordingState::Failed
                ) {
                    opencap_platform::show_native_window(self.hwnd, true);
                    self.recoverables = find_recoverables(&self.config.output_dir);
                    self.refresh_meetings();
                    if self.stats.state == RecordingState::Finished {
                        self.transcription_tab = true;
                        self.meeting_page = workspace::MeetingPage::Library;
                        self.page_scroll.set_offset(point(px(0.), px(0.)));
                    }
                }
            }
        }
        if floating_state_changed {
            self.sync_floating_controls(cx);
        }
        if !self.recording_registered
            && self.stats.state == RecordingState::Finished
            && self.session.as_ref().is_some_and(|s| s.finished())
        {
            self.recording_registered = true;
            self.refresh_meetings();
            needs_render = true;
        }
        let region_events: Vec<_> = self
            .selecting
            .as_ref()
            .map(|s| s.events.try_iter().collect())
            .unwrap_or_default();
        for event in region_events {
            needs_render = true;
            match event {
                opencap_platform::RegionEvent::Changed(rect) => {
                    if self.active() {
                        continue;
                    }
                    self.config.target = CaptureTarget::Region {
                        monitor: self.monitor_index(),
                        rect,
                    };
                    self.region_preview = true;
                    self.save();
                    if self.region_start_pending {
                        self.region_start_pending = false;
                        self.selecting = None;
                        self.toggle_record(cx);
                    }
                }
                opencap_platform::RegionEvent::Start(rect) => {
                    if self.active() {
                        let monitor = self
                            .region_monitor
                            .take()
                            .unwrap_or_else(|| self.monitor_index());
                        self.selecting = None;
                        self.request_video_source(Some(CaptureTarget::Region { monitor, rect }));
                        opencap_platform::show_native_window(self.hwnd, true);
                        continue;
                    }
                    self.region_start_pending = false;
                    self.config.target = CaptureTarget::Region {
                        monitor: self.monitor_index(),
                        rect,
                    };
                    self.region_preview = true;
                    self.save();
                    // Keep the editor above the desktop until its explicit start action.
                    // Restoring the GPUI window here would cover the handles and toolbar.
                    self.selecting = None;
                    self.region_monitor = None;
                    self.toggle_record(cx);
                }
                opencap_platform::RegionEvent::Closed => {
                    // Dropping an editor after Changed/Start can leave a final
                    // Closed event in this drained batch; it must not undo start.
                    if self.selecting.is_none() {
                        continue;
                    }
                    self.region_start_pending = false;
                    self.selecting = None;
                    self.region_monitor = None;
                    self.region_preview = false;
                    opencap_platform::show_native_window(self.hwnd, true);
                }
            }
        }
        // The taskbar's window icons and notification-area icon share one state.
        // Starting/paused/finalizing still belong to an active recording session.
        let recording = matches!(
            self.stats.state,
            RecordingState::Starting
                | RecordingState::Recording
                | RecordingState::Paused
                | RecordingState::Stopping
        );
        if recording != self.window_icon_recording {
            opencap_platform::set_app_icon(self.hwnd, recording);
            self.window_icon_recording = recording;
        }
        if let Some(controls) = &self.controls {
            controls.set_recording_state(recording);
        }
        let wants_monitor = self.config.monitor_levels
            && !self.settings
            && !self.transcription_tab
            && !self.active()
            && !self.meeting_task_busy()
            && (self.config.system_audio || self.config.microphone);
        if !wants_monitor {
            if self.monitor.take().is_some() {
                self.monitor_levels = (AudioRouteLevels::default(), AudioRouteLevels::default());
                needs_render = true;
            }
        } else {
            if self.monitor.is_some()
                && self.monitor_maintenance_at.elapsed() >= Duration::from_secs(5)
            {
                self.monitor_maintenance_at = std::time::Instant::now();
                let routing = self.config.audio_routing();
                let denoise = self.config.mic_denoise;
                if self
                    .monitor
                    .as_mut()
                    .is_some_and(|monitor| !monitor.maintain(&routing, denoise))
                {
                    self.monitor = None;
                    self.monitor_levels =
                        (AudioRouteLevels::default(), AudioRouteLevels::default());
                    self.message = "电平监测线程已退出，将自动重试。".into();
                    needs_render = true;
                }
            }
            if self.monitor.is_none()
                && self.monitor_maintenance_at.elapsed() >= Duration::from_secs(5)
            {
                self.monitor_maintenance_at = std::time::Instant::now();
                match opencap_platform::start_audio_monitor(
                    &self.config.audio_routing(),
                    self.config.mic_denoise,
                ) {
                    Ok(monitor) => {
                        self.monitor_maintenance_at = std::time::Instant::now();
                        self.monitor = Some(monitor);
                    }
                    Err(e) => {
                        self.message = format!("实时电平检测暂不可用，将自动重试：{e}");
                        needs_render = true;
                    }
                }
            }
            if let Some(monitor) = &self.monitor
                && let Some(warning) = monitor.take_warning()
            {
                self.message = warning;
                needs_render = true;
            }
        }
        let recovery_result = self.recovering.as_ref().and_then(|r| match r.try_recv() {
            Ok(result) => Some(result),
            Err(crossbeam_channel::TryRecvError::Empty) => None,
            Err(crossbeam_channel::TryRecvError::Disconnected) => {
                Some(Err(anyhow::anyhow!("恢复任务异常结束")))
            }
        });
        if let Some(result) = recovery_result {
            needs_render = true;
            self.recovering = None;
            if result.is_err() && self.quit_pending {
                self.quit_pending = false;
                opencap_platform::show_native_window(self.hwnd, true);
            }
            self.message = match result {
                Ok(p) => format!("已恢复到 {}；原临时文件已保留", p.display()),
                Err(e) => format!("恢复失败，原文件已保留：{e:#}"),
            };
        }
        if let Some((_, _, _, stage)) = &self.audio_export_job {
            let current = stage.load(std::sync::atomic::Ordering::Acquire);
            if current != self.audio_export_stage_seen {
                self.audio_export_stage_seen = current;
                needs_render = true;
            }
        }
        let audio_export_result =
            self.audio_export_job
                .as_ref()
                .and_then(|(base, rx, _, _)| match rx.try_recv() {
                    Ok(result) => Some(result),
                    Err(crossbeam_channel::TryRecvError::Empty) => None,
                    Err(crossbeam_channel::TryRecvError::Disconnected) => {
                        Some(Err(anyhow::anyhow!(
                            "音频导出线程异常结束；请检查目标 {} 及会议文件夹中的暂存文件",
                            base.with_extension("m4a").display()
                        )))
                    }
                });
        if let Some(result) = audio_export_result {
            if result.is_err() && self.quit_pending {
                self.quit_pending = false;
                opencap_platform::show_native_window(self.hwnd, true);
            }
            if let Some((base, _, _, _)) = self.audio_export_job.take() {
                self.meeting_scan_extra.insert(base);
                self.refresh_meetings();
            }
            self.message = match result {
                Ok((path, verified)) => format!(
                    "独立音频已导出：{}{}",
                    path.display(),
                    if verified {
                        ""
                    } else {
                        "；原录屏缺少历史指纹，内容身份无法核实。"
                    }
                ),
                Err(error) => format!("独立音频导出未完成：{error:#}"),
            };
            needs_render = true;
        }
        if self.quit_pending && !self.active() {
            if let Some((_, _, cancel, _)) = &self.audio_export_job {
                cancel.store(true, std::sync::atomic::Ordering::Release);
            }
            self.cancel_migration_for_quit();
            if self.live_notes_preparing {
                self.live_notes_prepare_cancel
                    .store(true, std::sync::atomic::Ordering::Release);
            }
            if self.meeting_scan.is_some() {
                self.meeting_scan_cancelled
                    .store(true, std::sync::atomic::Ordering::Relaxed);
                self.meeting_scan_again = false;
            }
            if self.semantic_task.is_some() {
                self.semantic_cancel
                    .store(true, std::sync::atomic::Ordering::Relaxed);
            }
            self.semantic_search_cancel
                .store(true, std::sync::atomic::Ordering::Relaxed);
            if self.relink_busy {
                self.relink_cancelled
                    .store(true, std::sync::atomic::Ordering::Relaxed);
            }
            if self.preparing_model.is_some() {
                self.prepare_cancelled
                    .store(true, std::sync::atomic::Ordering::Relaxed);
            }
            if let Some(cancel) = self.transcript_load_cancel.take() {
                cancel.store(true, std::sync::atomic::Ordering::Relaxed);
                self.transcript_load_generation = self.transcript_load_generation.wrapping_add(1);
            }
            let unsaved_notes = self
                .live_notes
                .as_ref()
                .is_some_and(|notes| notes.has_unsaved_work());
            let notes_settling = self
                .live_notes
                .as_ref()
                .is_some_and(|notes| notes.settlement_pending());
            let notes_need_attention = self
                .live_notes
                .as_ref()
                .is_some_and(|notes| notes.settlement_needs_attention());
            self.persist_notes(cx);
            let unsaved_regular_notes =
                self.notes_have_unsaved_work(cx) && !self.notes_recovery_busy;
            let unsaved_minutes_draft = self.persist_minutes_draft(cx);
            // A worker can enqueue its terminal event after this frame's
            // poll and exit before this check. Drain that event next frame
            // before deciding whether any result still needs saving.
            let finishing_tasks = self
                .asr
                .as_ref()
                .is_some_and(|asr| !asr.finished() || !asr.events.is_empty())
                || self.preparing_model.is_some()
                || self.summary_task.is_some()
                || self.ai.document_task.is_some()
                || self.ai.correction_task.is_some()
                || self.speaker_task.is_some()
                || self.voice_busy
                || self.transcript_sync.is_some()
                || self.historical_checking
                || self.live_archive_loading
                || self.live_notes_preparing
                || self.relink_busy
                || self.rename_job.is_some()
                || self.backfill_checking
                || self.ai.draft_recovery_busy
                || self.notes_recovery_busy;
            let finishing_tasks = finishing_tasks
                || self.semantic_task.is_some()
                || self.meeting_scan.is_some()
                || self.recovering.is_some()
                || self.audio_export_job.is_some()
                || retired_asr_quit_state(&self.retired_live_snapshots)
                    == RetiredAsrQuitState::Waiting;
            let unsaved_transcript = self.transcript.primary_save_pending && !finishing_tasks;
            let unsaved_tags = self.meeting_tags_base.is_some();
            let unsaved_rename = self.rename_base.is_some();
            let unsaved_speaker_drafts =
                !finishing_tasks && self.speakers_view.read(cx).has_unsaved_drafts(cx);
            #[cfg(feature = "online-speaker")]
            let unsaved_speakers = self
                .online_speakers
                .as_ref()
                .is_some_and(|speaker| speaker.has_unsaved_work());
            #[cfg(feature = "online-speaker")]
            let speaker_awaiting_identity = self
                .online_speakers
                .as_ref()
                .is_some_and(|speaker| speaker.awaiting_identity());
            #[cfg(feature = "online-speaker")]
            let speaker_needs_attention = self
                .online_speakers
                .as_ref()
                .is_some_and(|speaker| speaker.settlement_needs_attention());
            #[cfg(not(feature = "online-speaker"))]
            let unsaved_speakers = false;
            #[cfg(not(feature = "online-speaker"))]
            let speaker_awaiting_identity = false;
            #[cfg(not(feature = "online-speaker"))]
            let speaker_needs_attention = false;
            if let Some(message) = retired_asr_attention(&self.retired_live_snapshots) {
                self.quit_pending = false;
                self.message = message;
                opencap_platform::show_native_window(self.hwnd, true);
                needs_render = true;
            } else if unsaved_notes
                || speaker_needs_attention
                || unsaved_regular_notes
                || unsaved_minutes_draft
                || notes_need_attention
                || unsaved_transcript
                || unsaved_speaker_drafts
                || unsaved_tags
                || unsaved_rename
            {
                self.quit_pending = false;
                self.message = if speaker_needs_attention && speaker_awaiting_identity {
                    "未绑定身份的说话人结果尚未保存到恢复目录；请检查状态并等待重试。"
                } else if speaker_needs_attention {
                    "在线说话人结果尚未保存；请检查状态并等待自动重试后再退出。"
                } else if unsaved_regular_notes || unsaved_minutes_draft {
                    "笔记或纪要草稿尚未保存；请检查会议目录并重试。"
                } else if unsaved_tags {
                    "标签编辑尚未结束；请返回对应会议保存或取消后再退出。"
                } else if unsaved_rename {
                    "会议名称编辑尚未结束；请返回对应会议保存或取消后再退出。"
                } else if unsaved_transcript {
                    "逐字稿主文件尚未保存；请在逐字稿页面重试同步后退出。"
                } else if unsaved_speaker_drafts {
                    self.settings = false;
                    self.transcription_tab = true;
                    self.meeting_page = workspace::MeetingPage::Transcript;
                    self.transcript_media_tab = false;
                    self.speaker_panel_open = true;
                    self.text_document = None;
                    "说话人面板有仅存在内存的姓名草稿；请保存、复制并移除后再退出。"
                } else if notes_need_attention {
                    "增量纪要收尾需要处理；请检查状态、重试或停止更新后再退出。"
                } else {
                    "增量纪要有未保存的编辑或结果；请先保存、重试或取消编辑。"
                }
                .into();
                opencap_platform::show_native_window(self.hwnd, true);
                needs_render = true;
            } else if finishing_tasks || notes_settling || unsaved_speakers {
                let message = if speaker_awaiting_identity {
                    "正在等待说话人收尾；未绑定的结果将保存到恢复目录后退出。"
                } else if self.preparing_model.is_some() {
                    "正在取消模型下载，等待当前网络读取和临时文件清理后退出。"
                } else if self.rename_job.is_some() {
                    "正在等待会议文件操作结束；如有迁移，已请求取消。"
                } else if self.semantic_task.is_some() {
                    "正在停止语义索引；等待当前本地模型请求结束后退出。"
                } else if self.meeting_scan.is_some() {
                    "正在停止会议扫描，等待当前文件读取或索引事务结束后退出。"
                } else if self.recovering.is_some() {
                    "正在等待录制文件恢复完成后退出。"
                } else if self.audio_export_job.is_some() {
                    "正在等待独立音频导出完成后退出。"
                } else if !self.retired_live_snapshots.is_empty() {
                    "正在等待上一场转写的后台复核线程结束后退出。"
                } else {
                    "正在等待转写、说话人和纪要任务收尾；完成后将退出。可在任务页面取消不需要的工作。"
                };
                if self.message != message {
                    self.message = message.into();
                    opencap_platform::show_native_window(self.hwnd, true);
                    needs_render = true;
                }
            } else {
                cx.quit();
            }
        }
        self.sync_indicator();
        if needs_render
            && self.config.show_floating_controls
            && matches!(
                self.stats.state,
                RecordingState::Recording | RecordingState::Paused | RecordingState::Stopping
            )
            && let Some(window) = self.floating
        {
            let _ = window.update(cx, |_, _, cx| cx.notify());
        }
        if needs_render {
            cx.notify();
        }
    }
    fn poll_audio_levels(&mut self, cx: &mut Context<Self>) {
        if !self.config.monitor_levels {
            return;
        }
        let next = if self.active() {
            self.session.as_ref().map(RecordingSession::audio_levels)
        } else {
            self.monitor.as_ref().map(|monitor| monitor.levels())
        };
        let Some(next) = next else { return };
        let previous = if self.active() {
            (
                AudioRouteLevels {
                    input: AudioLevel {
                        rms: self.stats.system_input_rms,
                        peak: self.stats.system_input_peak,
                    },
                    processed: AudioLevel {
                        rms: self.stats.system_rms,
                        peak: self.stats.system_peak,
                    },
                },
                AudioRouteLevels {
                    input: AudioLevel {
                        rms: self.stats.microphone_input_rms,
                        peak: self.stats.microphone_input_peak,
                    },
                    processed: AudioLevel {
                        rms: self.stats.microphone_rms,
                        peak: self.stats.microphone_peak,
                    },
                },
            )
        } else {
            self.monitor_levels
        };
        if self.active() {
            self.stats.system_rms = next.0.processed.rms;
            self.stats.system_peak = next.0.processed.peak;
            self.stats.system_input_rms = next.0.input.rms;
            self.stats.system_input_peak = next.0.input.peak;
            self.stats.microphone_rms = next.1.processed.rms;
            self.stats.microphone_peak = next.1.processed.peak;
            self.stats.microphone_input_rms = next.1.input.rms;
            self.stats.microphone_input_peak = next.1.input.peak;
        } else {
            self.monitor_levels = next;
        }
        let changed = |a: AudioLevel, b: AudioLevel| {
            (level_bar(a.rms) - level_bar(b.rms)).abs() > 0.002
                || (level_bar(a.peak) - level_bar(b.peak)).abs() > 0.002
                || (level_bar(a.rms) == 0. && level_bar(b.rms) != 0.)
                || (level_bar(a.peak) == 0. && level_bar(b.peak) != 0.)
        };
        if changed(previous.0.input, next.0.input)
            || changed(previous.0.processed, next.0.processed)
            || changed(previous.1.input, next.1.input)
            || changed(previous.1.processed, next.1.processed)
        {
            cx.notify();
        }
    }
    fn monitor_index(&self) -> usize {
        match self.config.target {
            CaptureTarget::Monitor(i) | CaptureTarget::Region { monitor: i, .. } => i,
            _ => 0,
        }
    }
    fn change_mode(&mut self, mode: usize) {
        if self.active() {
            if !self.can_change_capture() {
                self.message = "录制正在启动、停止或切换画面，请稍后重试。".into();
                return;
            }
            if mode == 3 {
                self.close_targets();
                self.request_video_source(None);
            } else {
                self.refresh_targets_for(mode);
                self.picker_mode = Some(mode);
                self.choosing_target = true;
            }
            return;
        }
        self.selecting = None;
        self.region_start_pending = false;
        self.close_targets();
        self.mode = mode;
        self.config.audio_only = mode == 3;
        if self.config.audio_only {
            self.message.clear();
            self.region_preview = false;
            self.save();
            return;
        }
        self.region_preview = false;
        if self.targets.is_empty() {
            self.refresh_targets();
            self.close_targets();
        }
        let target = self.targets.iter().find(|t| {
            if mode == 1 {
                matches!(t.target, CaptureTarget::Window(_))
            } else {
                matches!(t.target, CaptureTarget::Monitor(_))
            }
        });
        if let Some(t) = target {
            self.config.target = t.target.clone();
        }
        self.save();
        if mode == 1 {
            self.choose_target();
        }
    }
    fn close_targets(&mut self) {
        for preview in self.previews.values() {
            preview.hide();
        }
        self.previews.clear();
        self.choosing_target = false;
        self.picker_mode = None;
    }
    fn choose_target(&mut self) {
        if !self.can_change_capture() {
            return;
        }
        if self.choosing_target {
            self.close_targets();
            return;
        }
        self.refresh_targets();
        if self.active() {
            self.picker_mode = Some(self.mode);
        }
        self.choosing_target = true;
    }
    fn refresh_targets(&mut self) {
        self.refresh_targets_for(self.mode);
    }
    fn refresh_targets_for(&mut self, mode: usize) {
        self.close_targets();
        match opencap_platform::targets() {
            Ok(targets) => {
                self.targets = targets;
                self.message.clear();
            }
            Err(e) => self.message = format!("无法刷新窗口：{e}"),
        }
        if mode == 1 {
            for target in &self.targets {
                if let CaptureTarget::Window(hwnd) = target.target
                    && let Ok(preview) = opencap_platform::WindowPreview::new(self.hwnd, hwnd)
                {
                    self.previews.insert(hwnd, Rc::new(preview));
                }
            }
        }
        self.target_scroll.set_offset(point(px(0.), px(0.)));
        self.choosing_target = true;
    }
    fn pick_region(&mut self) {
        if !self.can_change_capture() || self.selecting.is_some() {
            return;
        }
        let monitor = self.monitor_index();
        let initial = if let CaptureTarget::Region { rect, .. } = self.config.target {
            Some(rect)
        } else {
            None
        };
        self.pick_region_on(monitor, initial);
    }

    fn pick_region_on(&mut self, monitor: usize, initial: Option<Rect>) {
        if !self.can_change_capture() || self.selecting.is_some() {
            return;
        }
        self.indicator = None;
        self.close_targets();
        if initial.is_none() {
            opencap_platform::show_native_window(self.hwnd, false);
        }
        match opencap_platform::edit_region(monitor, initial, self.active()) {
            Ok(editor) => {
                self.region_monitor = Some(monitor);
                self.selecting = Some(editor);
            }
            Err(error) => {
                self.region_monitor = None;
                self.message = format!("无法选择区域：{error:#}");
                opencap_platform::show_native_window(self.hwnd, true);
            }
        }
    }
    fn choose_device(&mut self, kind: AudioKind, id: Option<String>) {
        let previous = self.config.clone();
        let slot = if kind == AudioKind::System {
            &mut self.config.system_device
        } else {
            &mut self.config.microphone_device
        };
        *slot = id;
        self.apply_audio(previous);
        self.audio_picker = None;
    }
    fn toggle_audio(&mut self, kind: AudioKind) {
        let previous = self.config.clone();
        if kind == AudioKind::System {
            self.config.system_audio = !self.config.system_audio;
        } else {
            self.config.microphone = !self.config.microphone;
        }
        self.apply_audio(previous);
    }
    fn apply_audio(&mut self, previous: RecordingConfig) {
        if self.stats.state == RecordingState::Stopping && self.active() {
            self.monitor = None;
            self.message = "录制正在停止，音频设置将用于下一次录制。".into();
            self.save();
            return;
        }
        if self.active()
            && let Some(session) = &self.session
            && let Err(e) = session.set_audio(self.config.audio_routing())
        {
            self.config = previous;
            self.message = e.to_string();
            return;
        }
        // The idle meter watches specific devices, so reopen them on any routing change.
        self.monitor = None;
        self.save();
    }
    fn sync_indicator(&mut self) {
        let recording = matches!(
            self.stats.state,
            RecordingState::Recording | RecordingState::Paused
        );
        let selected_region = self.region_preview
            && !self.active()
            && matches!(self.config.target, CaptureTarget::Region { .. });
        if self.config.audio_only
            || self.selecting.is_some()
            || !self.config.effective_border_mode().visible(
                self.boundary_started
                    .map(|v| v.elapsed())
                    .unwrap_or(Duration::MAX),
            )
            || (!recording && !selected_region)
        {
            self.indicator = None;
            return;
        }
        if self.indicator_failed {
            return;
        }
        if self.indicator.is_none() {
            match opencap_platform::CaptureIndicator::new() {
                Ok(indicator) => self.indicator = Some(indicator),
                Err(e) => {
                    self.message = format!("无法显示范围提示：{e}");
                    self.indicator_failed = true;
                    return;
                }
            }
        }
        if let Some(indicator) = &mut self.indicator
            && let Err(e) = indicator.update(
                &self.config.target,
                self.stats.state == RecordingState::Paused || !recording,
            )
        {
            indicator.hide();
            self.message = format!("范围提示不可用：{e}");
            self.indicator_failed = true;
        }
    }
    fn device_name(&self, kind: AudioKind) -> String {
        let id = if kind == AudioKind::System {
            &self.config.system_device
        } else {
            &self.config.microphone_device
        };
        match id {
            None => "系统默认设备（实际设备未确认）".into(),
            Some(id) => self
                .devices
                .iter()
                .find(|d| d.kind == kind && &d.id == id)
                .map(|d| d.name.clone())
                .unwrap_or_else(|| format!("已选设备不可用：{id}")),
        }
    }
    fn recover(&mut self) {
        if self.active() || self.quit_pending || self.recovering.is_some() {
            return;
        }
        let Some(input) = self.recoverables.first().cloned() else {
            return;
        };
        let (tx, rx) = crossbeam_channel::bounded(1);
        self.recovering = Some(rx);
        self.message = "正在恢复录制…".into();
        if let Err(error) = std::thread::Builder::new()
            .name("opencap-recording-recovery".into())
            .spawn(move || {
                let stamp = std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_millis();
                let extension = input.extension().and_then(|s| s.to_str()).unwrap_or("mp4");
                let output = input.with_file_name(format!("Recovered-{stamp}.{extension}"));
                let result = opencap_media::recover_recording(&input, &output).map(|_| output);
                let _ = tx.send(result);
            })
        {
            self.recovering = None;
            self.message = format!("无法启动恢复任务，原临时文件保留，可重试：{error}");
        }
    }
    fn choose_folder(&mut self, cx: &mut Context<Self>) {
        if self.active() {
            return;
        }
        let prompt = cx.prompt_for_paths(PathPromptOptions {
            files: false,
            directories: true,
            multiple: false,
            prompt: Some("选择会议保存根目录".into()),
        });
        cx.spawn(async move |entity, cx| {
            if let Ok(Ok(Some(paths))) = prompt.await
                && let Some(path) = paths.first()
            {
                let path = path.clone();
                let _ = entity.update(cx, |this, cx| {
                    this.refresh_meetings();
                    this.config.output_dir = path;
                    this.save();
                    this.refresh_meetings();
                    cx.notify();
                });
            }
        })
        .detach();
    }
}
fn same_target(a: &CaptureTarget, b: &CaptureTarget) -> bool {
    match (a, b) {
        (CaptureTarget::Window(a), CaptureTarget::Window(b)) => a == b,
        (CaptureTarget::Monitor(a), CaptureTarget::Monitor(b)) => a == b,
        (CaptureTarget::Monitor(a), CaptureTarget::Region { monitor: b, .. }) => a == b,
        _ => false,
    }
}
fn selected_monitor_available(target: &CaptureTarget, targets: &[TargetInfo]) -> bool {
    match target {
        CaptureTarget::Monitor(index) | CaptureTarget::Region { monitor: index, .. } => {
            targets.iter().any(
                |target| matches!(target.target, CaptureTarget::Monitor(found) if found == *index),
            )
        }
        CaptureTarget::Window(_) => true,
    }
}

#[cfg(test)]
mod live_model_start_tests {
    use super::{
        LiveModelSnapshot, LiveStartMode, RetiredAsrQuitState, RetiredLiveSnapshot,
        isolated_recording_preview_enabled, live_start_mode, live_worker_stopped, normal_live_plan,
        retired_asr_attention, retired_asr_quit_state, spawn_before_document_switch,
        start_pinned_or_normal, verify_model_links,
    };
    use opencap_asr::{AsrEvent, ModelKind, RevisionRuntimeState, Segment};
    use opencap_core::{LiveAsrModel, RecordingConfig, new_stable_id};
    use std::{fs, path::PathBuf, time::Duration};

    struct Fixture(PathBuf);
    impl Fixture {
        fn new() -> Self {
            let root =
                std::env::temp_dir().join(format!("opencap-live-start-test-{}", new_stable_id()));
            fs::create_dir(&root).unwrap();
            Self(root)
        }
        fn install(&self, kind: ModelKind, content: &[u8]) {
            let directory = kind.path(&self.0);
            fs::create_dir(&directory).unwrap();
            for file in kind.files() {
                fs::write(directory.join(file), content).unwrap();
            }
            assert!(kind.ready(&self.0));
        }
        fn config(&self) -> RecordingConfig {
            RecordingConfig {
                live_asr_model: LiveAsrModel::Compact,
                transcription_context_revision: false,
                transcription_punctuation: false,
                ..RecordingConfig::default()
            }
        }
        fn journal(&self, kind: ModelKind) -> PathBuf {
            self.0
                .join(format!(".opencap-install-{}.json", kind.directory()))
        }
    }
    impl Drop for Fixture {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn recording_start_preserves_documents_but_does_not_block_on_downloads() {
        assert_eq!(live_start_mode(false, true, true), LiveStartMode::Snapshot);
        assert_eq!(live_start_mode(false, true, false), LiveStartMode::Normal);
        assert_eq!(live_start_mode(false, false, true), LiveStartMode::Normal);
        for preparing in [false, true] {
            for enabled in [false, true] {
                assert_eq!(
                    live_start_mode(true, preparing, enabled),
                    LiveStartMode::PreservePrevious
                );
            }
        }
    }

    #[test]
    fn missing_selection_without_journal_never_requests_worker_download() {
        let fixture = Fixture::new();
        assert!(
            normal_live_plan(&fixture.0, &fixture.config())
                .unwrap()
                .1
                .is_none()
        );
        assert!(fs::read_dir(&fixture.0).unwrap().next().is_none());
    }

    #[test]
    fn failed_spawn_and_busy_recheck_never_reset_previous_document() {
        use std::cell::{Cell, RefCell};
        let fixture = Fixture::new();
        let original = fixture.0.join("previous-draft.txt");
        fs::write(&original, "previous draft").unwrap();
        let visible = RefCell::new("previous draft".to_owned());
        let switches = Cell::new(0);
        for _ in 0..2 {
            let result: Result<(), &str> = spawn_before_document_switch(
                || Err("worker spawn failed"),
                |_| {
                    switches.set(switches.get() + 1);
                    visible.borrow_mut().clear();
                    Ok(())
                },
            );
            assert!(result.is_err());
        }
        let cancelled = Cell::new(false);
        let result = spawn_before_document_switch(
            || Ok::<_, &str>(()),
            |_| {
                cancelled.set(true);
                Err("previous task became busy")
            },
        );
        assert!(result.is_err());
        assert!(cancelled.get());
        assert_eq!(switches.get(), 0);
        assert_eq!(*visible.borrow(), "previous draft");
        assert_eq!(fs::read_to_string(&original).unwrap(), "previous draft");

        spawn_before_document_switch(
            || Ok::<_, &str>(()),
            |_| {
                switches.set(switches.get() + 1);
                visible.borrow_mut().clear();
                Ok(())
            },
        )
        .unwrap();
        assert_eq!(switches.get(), 1);
        assert_eq!(fs::read_to_string(original).unwrap(), "previous draft");
    }

    #[cfg(unix)]
    #[test]
    fn failed_snapshot_uses_normal_plan_and_switches_only_after_worker_spawn() {
        use std::os::unix::fs::symlink;
        struct State {
            root: PathBuf,
            document: String,
            live: bool,
            switches: usize,
        }
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let file = ModelKind::Streaming
            .path(&fixture.0)
            .join(ModelKind::Streaming.files()[0]);
        let target = fixture.0.join("model-source");
        fs::rename(&file, &target).unwrap();
        symlink(&target, &file).unwrap();
        let prior = fixture.0.join("previous-draft.txt");
        fs::write(&prior, b"previous draft").unwrap();
        let mut state = State {
            root: fixture.0.clone(),
            document: "previous draft".into(),
            live: false,
            switches: 0,
        };
        let config = fixture.config();
        let (result, fallback) = start_pinned_or_normal(
            &mut state,
            |state| {
                LiveModelSnapshot::new(&state.root, &config)?;
                Ok("pinned")
            },
            |state| {
                assert_eq!(
                    normal_live_plan(&state.root, &config)?.1.unwrap().kind,
                    ModelKind::Streaming
                );
                let session = spawn_before_document_switch(
                    || Ok::<_, anyhow::Error>("normal"),
                    |_| {
                        state.document.clear();
                        state.switches += 1;
                        Ok(())
                    },
                )?;
                state.live = true;
                Ok(Some(session))
            },
        );
        assert!(fallback);
        assert_eq!(result.unwrap(), Some("normal"));
        assert!(state.live);
        assert_eq!(state.switches, 1);
        assert_eq!(fs::read(prior).unwrap(), b"previous draft");
    }

    #[test]
    fn finished_live_worker_is_not_presented_as_running() {
        assert!(live_worker_stopped(true, true, true, false));
        assert!(!live_worker_stopped(true, true, true, true));
        assert!(!live_worker_stopped(true, true, false, false));
        assert!(!live_worker_stopped(true, false, true, false));
        assert!(!live_worker_stopped(false, true, true, false));
    }

    #[test]
    fn isolated_preview_flags_do_not_change_the_default() {
        assert!(isolated_recording_preview_enabled(["--ui-preview"]));
        assert!(isolated_recording_preview_enabled([
            "--ui-smoke",
            "--other"
        ]));
        assert!(!isolated_recording_preview_enabled([
            "--ui-preview",
            "--ui-no-targets"
        ]));
        assert!(!isolated_recording_preview_enabled([
            "--ui-smoke",
            "--ui-design-check"
        ]));
        assert!(!isolated_recording_preview_enabled([
            "--ui-no-targets",
            "--ui-design-check"
        ]));
    }

    #[test]
    fn unrelated_publication_lock_and_staging_do_not_block_installed_models() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed compact model");
        fixture.install(ModelKind::Offline, b"installed revision model");
        let unrelated = fixture.0.join(".download-unrelated");
        fs::create_dir(&unrelated).unwrap();
        fs::write(unrelated.join("partial"), b"download still in progress").unwrap();
        let lock = fs::OpenOptions::new()
            .create_new(true)
            .read(true)
            .write(true)
            .open(fixture.0.join(".opencap-model-install.lock"))
            .unwrap();
        lock.try_lock().unwrap();

        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert_eq!(snapshot.plan.kind, ModelKind::Streaming);
        assert!(snapshot.plan.context_revision);
        assert!(ModelKind::Streaming.ready(&snapshot.root));
        assert!(ModelKind::Offline.ready(&snapshot.root));
        assert_ne!(
            same_file::Handle::from_path(fixture.0.join(".opencap-model-install.lock")).unwrap(),
            same_file::Handle::from_path(snapshot.root.join(".opencap-model-install.lock"))
                .unwrap(),
        );
        snapshot.cleanup(false);
        assert!(!snapshot.root.exists());
        assert_eq!(
            fs::read(unrelated.join("partial")).unwrap(),
            b"download still in progress"
        );
        assert!(ModelKind::Streaming.ready(&fixture.0));
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[test]
    fn optional_publication_links_directly_without_renaming_open_directory() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert!(snapshot.plan.context_revision);
        let stages: Vec<_> = fs::read_dir(&snapshot.root)
            .unwrap()
            .map(|entry| entry.unwrap().path())
            .filter(|path| {
                path.file_name()
                    .unwrap()
                    .to_string_lossy()
                    .starts_with(".optional-")
            })
            .collect();
        assert!(stages.is_empty());
        for name in ModelKind::Offline.files() {
            let published =
                same_file::Handle::from_path(ModelKind::Offline.path(&snapshot.root).join(name))
                    .unwrap();
            let original =
                same_file::Handle::from_path(ModelKind::Offline.path(&fixture.0).join(name))
                    .unwrap();
            assert_eq!(published, original);
        }
        snapshot.cleanup(false);
        assert!(!snapshot.root.exists());
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[test]
    fn optional_destination_collision_preserves_unowned_files() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let destination = ModelKind::Offline.path(&snapshot.root);
        fs::create_dir(&destination).unwrap();
        let unowned = destination.join("do-not-touch");
        fs::write(&unowned, b"preserve").unwrap();
        assert!(
            snapshot
                .link_optional(
                    &ModelKind::Offline.path(&fixture.0),
                    ModelKind::Offline.directory(),
                    ModelKind::Offline.files(),
                    false,
                )
                .is_err()
        );
        snapshot.cleanup(false);
        assert_eq!(fs::read(unowned).unwrap(), b"preserve");
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[test]
    fn partial_optional_failure_rolls_back_runtime_links_before_worker_start() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let source = ModelKind::Offline.path(&fixture.0);
        fs::remove_file(source.join("silero_vad.onnx")).unwrap();
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let files_before = snapshot.files.len();
        let directories_before = snapshot.directories.len();
        assert!(
            !snapshot
                .link_optional(&source, "punctuation", ModelKind::Offline.files(), true)
                .unwrap()
        );
        assert!(!snapshot.root.join("punctuation").exists());
        assert_eq!(snapshot.files.len(), files_before);
        assert_eq!(snapshot.directories.len(), directories_before);
        assert_eq!(
            fs::read(source.join("model.int8.onnx")).unwrap(),
            b"revision"
        );
        snapshot.cleanup(true);
        assert!(!snapshot.root.join("punctuation").exists());
        assert!(snapshot.root.join(".opencap-model-install.lock").exists());
    }

    #[test]
    fn optional_rollback_refuses_to_delete_a_replaced_file() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let first_file = snapshot.files.len();
        let first_directory = snapshot.directories.len();
        snapshot
            .link_files(
                &ModelKind::Offline.path(&fixture.0),
                "optional-test",
                ModelKind::Offline.files(),
                true,
            )
            .unwrap();
        let replaced = snapshot.root.join("optional-test/model.int8.onnx");
        fs::remove_file(&replaced).unwrap();
        fs::write(&replaced, b"other person's file").unwrap();
        assert!(
            snapshot
                .rollback_optional(first_file, first_directory)
                .is_err()
        );
        snapshot.cleanup(false);
        assert_eq!(fs::read(replaced).unwrap(), b"other person's file");
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[cfg(unix)]
    #[test]
    fn cleanup_refuses_snapshot_directory_symlink_to_installed_model() {
        use std::os::unix::fs::symlink;
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let directory = ModelKind::Streaming.path(&snapshot.root);
        let displaced = snapshot.root.join("displaced-model");
        fs::rename(&directory, &displaced).unwrap();
        symlink(ModelKind::Streaming.path(&fixture.0), &directory).unwrap();

        snapshot.cleanup(false);
        for name in ModelKind::Streaming.files() {
            assert_eq!(
                fs::read(ModelKind::Streaming.path(&fixture.0).join(name)).unwrap(),
                b"installed"
            );
            assert_eq!(fs::read(displaced.join(name)).unwrap(), b"installed");
        }
        assert!(snapshot.root.join(".opencap-model-install.lock").exists());
        assert!(
            fs::symlink_metadata(directory)
                .unwrap()
                .file_type()
                .is_symlink()
        );
    }

    #[cfg(unix)]
    #[test]
    fn cleanup_refuses_replaced_snapshot_root() {
        use std::os::unix::fs::symlink;
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let displaced = fixture.0.join("displaced-snapshot");
        fs::rename(&snapshot.root, &displaced).unwrap();
        symlink(&fixture.0, &snapshot.root).unwrap();

        snapshot.cleanup(false);
        assert!(ModelKind::Streaming.ready(&fixture.0));
        assert!(displaced.join(".opencap-model-install.lock").exists());
        assert!(ModelKind::Streaming.ready(&displaced));
    }

    #[cfg(windows)]
    #[test]
    fn snapshot_identity_check_rejects_directory_junction() {
        use std::os::windows::fs::MetadataExt;
        let fixture = Fixture::new();
        let target = fixture.0.join("junction-target");
        let junction = fixture.0.join("junction");
        fs::create_dir(&target).unwrap();
        let output = std::process::Command::new("cmd.exe")
            .args(["/C", "mklink", "/J"])
            .arg(&junction)
            .arg(&target)
            .output()
            .unwrap();
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let metadata = fs::symlink_metadata(&junction).unwrap();
        assert_ne!(metadata.file_attributes() & 0x400, 0);
        let identity = same_file::Handle::from_path(&target).unwrap();
        assert!(super::snapshot_path_is_owned(&junction, &identity, true).is_err());
        fs::remove_dir(&junction).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn optional_rollback_refuses_replaced_parent_directory() {
        use std::os::unix::fs::symlink;
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let first_file = snapshot.files.len();
        let first_directory = snapshot.directories.len();
        snapshot
            .link_files(
                &ModelKind::Offline.path(&fixture.0),
                "optional-test",
                ModelKind::Offline.files(),
                true,
            )
            .unwrap();
        let directory = snapshot.root.join("optional-test");
        let displaced = snapshot.root.join("displaced-optional");
        fs::rename(&directory, &displaced).unwrap();
        symlink(ModelKind::Offline.path(&fixture.0), &directory).unwrap();

        assert!(
            snapshot
                .rollback_optional(first_file, first_directory)
                .is_err()
        );
        snapshot.cleanup(false);
        for name in ModelKind::Offline.files() {
            assert_eq!(
                fs::read(ModelKind::Offline.path(&fixture.0).join(name)).unwrap(),
                b"revision"
            );
            assert_eq!(fs::read(displaced.join(name)).unwrap(), b"revision");
        }
        assert!(snapshot.root.join(".opencap-model-install.lock").exists());
    }

    #[cfg(unix)]
    #[test]
    fn unix_file_removal_stays_anchored_when_parent_is_replaced_after_check() {
        use std::os::unix::fs::symlink;
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        snapshot.verify_directories().unwrap();
        let directory = ModelKind::Streaming.path(&snapshot.root);
        let displaced = snapshot.root.join("displaced-model");
        fs::rename(&directory, &displaced).unwrap();
        symlink(ModelKind::Streaming.path(&fixture.0), &directory).unwrap();
        let file = ModelKind::Streaming.files()[0];
        let identity = &snapshot
            .directories
            .iter()
            .find(|(path, _)| path == &directory)
            .unwrap()
            .1;

        super::remove_snapshot_file(identity, &directory.join(file)).unwrap();
        assert!(!displaced.join(file).exists());
        assert_eq!(
            fs::read(ModelKind::Streaming.path(&fixture.0).join(file)).unwrap(),
            b"installed"
        );
        snapshot.cleanup(false);
        assert!(ModelKind::Streaming.ready(&fixture.0));
    }

    #[test]
    fn target_replacement_is_rejected_before_start() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let source = ModelKind::Streaming.path(&fixture.0);
        let source_identity = same_file::Handle::from_path(&source).unwrap();
        let target = ModelKind::Streaming
            .path(&snapshot.root)
            .join(ModelKind::Streaming.files()[0]);
        let original = fixture.0.join("preserved-snapshot-link");
        fs::rename(&target, &original).unwrap();
        fs::write(&target, b"replacement").unwrap();

        assert!(
            verify_model_links(
                &source,
                &source_identity,
                ModelKind::Streaming.files(),
                &snapshot.files[1..]
            )
            .is_err()
        );
        assert!(snapshot.verify_for_start().is_err());
        snapshot.cleanup(false);
        assert_eq!(fs::read(&target).unwrap(), b"replacement");
        assert_eq!(fs::read(&original).unwrap(), b"installed");
        assert!(ModelKind::Streaming.ready(&fixture.0));
    }

    #[cfg(unix)]
    #[test]
    fn target_symlink_to_same_model_is_rejected_before_start() {
        use std::os::unix::fs::symlink;
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let source = ModelKind::Streaming.path(&fixture.0);
        let source_identity = same_file::Handle::from_path(&source).unwrap();
        let name = ModelKind::Streaming.files()[0];
        let target = ModelKind::Streaming.path(&snapshot.root).join(name);
        fs::remove_file(&target).unwrap();
        symlink(source.join(name), &target).unwrap();
        assert_eq!(
            same_file::Handle::from_path(&target).unwrap(),
            snapshot.files[1].1
        );
        assert!(
            verify_model_links(
                &source,
                &source_identity,
                ModelKind::Streaming.files(),
                &snapshot.files[1..]
            )
            .is_err()
        );
        assert!(snapshot.verify_for_start().is_err());
        snapshot.cleanup(false);
        assert!(ModelKind::Streaming.ready(&fixture.0));
    }

    #[test]
    fn child_holds_installer_lock() {
        let Some(root) = std::env::var_os("OPENCAP_TEST_MODEL_LOCK_ROOT") else {
            return;
        };
        let root = PathBuf::from(root);
        let lock = fs::OpenOptions::new()
            .create(true)
            .truncate(false)
            .read(true)
            .write(true)
            .open(root.join(".opencap-model-install.lock"))
            .unwrap();
        lock.try_lock().unwrap();
        fs::write(root.join("lock-ready"), b"ready").unwrap();
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(10);
        while !root.join("lock-release").exists() {
            assert!(
                std::time::Instant::now() < deadline,
                "parent did not release test lock"
            );
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }

    #[test]
    fn another_process_holding_the_install_lock_does_not_block_a_pinned_start() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut child = std::process::Command::new(std::env::current_exe().unwrap())
            .arg("--exact")
            .arg("live_model_start_tests::child_holds_installer_lock")
            .env("OPENCAP_TEST_MODEL_LOCK_ROOT", &fixture.0)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .unwrap();
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(10);
        while !fixture.0.join("lock-ready").exists() {
            if std::time::Instant::now() >= deadline || child.try_wait().unwrap().is_some() {
                let _ = child.kill();
                let _ = child.wait();
                panic!("child did not acquire the installer lock");
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        let result = LiveModelSnapshot::new(&fixture.0, &fixture.config());
        fs::write(fixture.0.join("lock-release"), b"release").unwrap();
        assert!(child.wait().unwrap().success());
        let mut snapshot = result.unwrap();
        assert!(ModelKind::Streaming.ready(&snapshot.root));
        assert_eq!(live_start_mode(false, false, true), LiveStartMode::Normal);
        snapshot.cleanup(false);
    }

    #[test]
    fn replacement_after_snapshot_cannot_change_the_running_models() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"old stable weights");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let old = fixture.0.join("preserved-old-model");
        fs::rename(ModelKind::Streaming.path(&fixture.0), &old).unwrap();
        fixture.install(ModelKind::Streaming, b"new installed weights");
        for file in ModelKind::Streaming.files() {
            assert_eq!(
                fs::read(
                    snapshot
                        .root
                        .join(ModelKind::Streaming.directory())
                        .join(file)
                )
                .unwrap(),
                b"old stable weights"
            );
            assert_eq!(fs::read(old.join(file)).unwrap(), b"old stable weights");
            assert_eq!(
                fs::read(ModelKind::Streaming.path(&fixture.0).join(file)).unwrap(),
                b"new installed weights"
            );
        }
        snapshot.cleanup(false);
        assert!(!snapshot.root.exists());
        assert!(old.exists());
        assert!(ModelKind::Streaming.ready(&fixture.0));
    }

    #[test]
    fn identity_validation_rejects_replacement_during_snapshot() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"original");
        let source = ModelKind::Streaming.path(&fixture.0);
        let directory_identity = same_file::Handle::from_path(&source).unwrap();
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let files = &snapshot.files[1..];
        assert!(
            verify_model_links(
                &source,
                &directory_identity,
                ModelKind::Streaming.files(),
                files
            )
            .is_ok()
        );

        let changed = source.join(ModelKind::Streaming.files()[0]);
        let original = fixture.0.join("preserved-file");
        fs::rename(&changed, &original).unwrap();
        fs::write(&changed, b"replacement").unwrap();
        assert!(
            verify_model_links(
                &source,
                &directory_identity,
                ModelKind::Streaming.files(),
                files
            )
            .is_err()
        );
        fs::remove_file(&changed).unwrap();
        fs::rename(&original, &changed).unwrap();

        fs::rename(&source, fixture.0.join("preserved-directory")).unwrap();
        fixture.install(ModelKind::Streaming, b"new model");
        assert!(
            verify_model_links(
                &source,
                &directory_identity,
                ModelKind::Streaming.files(),
                files
            )
            .is_err()
        );
        snapshot.cleanup(false);
    }

    #[test]
    fn missing_and_replacing_selected_models_are_not_started() {
        let fixture = Fixture::new();
        let config = fixture.config();
        assert!(LiveModelSnapshot::new(&fixture.0, &config).is_err());
        fixture.install(ModelKind::Streaming, b"installed");
        fs::write(
            fixture.journal(ModelKind::Streaming),
            b"replacement pending",
        )
        .unwrap();
        assert!(LiveModelSnapshot::new(&fixture.0, &config).is_err());
        let mut auto = config.clone();
        auto.live_asr_model = LiveAsrModel::Auto;
        fixture.install(ModelKind::Offline, b"offline installed");
        fs::remove_file(ModelKind::Streaming.path(&fixture.0).join("tokens.txt")).unwrap();
        assert!(LiveModelSnapshot::new(&fixture.0, &auto).is_err());
        assert_eq!(
            fs::read(fixture.journal(ModelKind::Streaming)).unwrap(),
            b"replacement pending"
        );
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[test]
    fn unrelated_replacement_journal_does_not_block_the_selected_model() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fs::write(fixture.journal(ModelKind::Offline), b"other replacement").unwrap();
        assert_eq!(
            normal_live_plan(&fixture.0, &fixture.config())
                .unwrap()
                .1
                .unwrap()
                .kind,
            ModelKind::Streaming
        );
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        assert_eq!(snapshot.plan.kind, ModelKind::Streaming);
        assert_eq!(
            fs::read(fixture.journal(ModelKind::Offline)).unwrap(),
            b"other replacement"
        );
        snapshot.cleanup(false);
    }

    #[test]
    fn selected_journal_routes_to_ordinary_worker_for_recovery() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let config = fixture.config();
        assert_eq!(
            normal_live_plan(&fixture.0, &config)
                .unwrap()
                .1
                .unwrap()
                .kind,
            ModelKind::Streaming
        );
        assert_eq!(live_start_mode(false, false, true), LiveStartMode::Normal);
        let backup_name = format!(".incomplete-{}-123", ModelKind::Streaming.directory());
        fs::rename(
            ModelKind::Streaming.path(&fixture.0),
            fixture.0.join(&backup_name),
        )
        .unwrap();
        fs::write(
            fixture.journal(ModelKind::Streaming),
            serde_json::to_vec(&serde_json::json!({
                "destination": ModelKind::Streaming.directory(), "backup": backup_name,
            }))
            .unwrap(),
        )
        .unwrap();
        assert!(!ModelKind::Streaming.ready(&fixture.0));
        assert_eq!(
            normal_live_plan(&fixture.0, &config)
                .unwrap()
                .1
                .unwrap()
                .kind,
            ModelKind::Streaming
        );
        let mut auto = config.clone();
        auto.live_asr_model = LiveAsrModel::Auto;
        assert_eq!(
            normal_live_plan(&fixture.0, &auto).unwrap().1.unwrap().kind,
            ModelKind::Streaming
        );
        fixture.install(ModelKind::Offline, b"other installed model");
        assert_eq!(
            normal_live_plan(&fixture.0, &auto).unwrap().1.unwrap().kind,
            ModelKind::Offline
        );
        assert!(fixture.journal(ModelKind::Streaming).exists());
        assert_eq!(
            fs::read(fixture.0.join(&backup_name).join("tokens.txt")).unwrap(),
            b"installed"
        );
        assert!(LiveModelSnapshot::new(&fixture.0, &config).is_err());
        let cancelled = std::sync::atomic::AtomicBool::new(false);
        opencap_asr::prepare_cancellable(ModelKind::Streaming, &fixture.0, &cancelled, |_, _| {})
            .unwrap();
        assert!(ModelKind::Streaming.ready(&fixture.0));
        assert_eq!(
            fs::read(ModelKind::Streaming.path(&fixture.0).join("tokens.txt")).unwrap(),
            b"installed"
        );
        assert!(!fixture.journal(ModelKind::Streaming).exists());
    }

    #[cfg(unix)]
    #[test]
    fn symlinked_model_files_are_not_pinned_as_regular_files() {
        use std::os::unix::fs::symlink;

        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let file = ModelKind::Streaming
            .path(&fixture.0)
            .join(ModelKind::Streaming.files()[0]);
        let target = fixture.0.join("external-model-file");
        fs::rename(&file, &target).unwrap();
        symlink(&target, &file).unwrap();
        assert!(ModelKind::Streaming.ready(&fixture.0));
        // This installed model cannot be snapshotted, but ordinary recording
        // still uses the original startup path when no install is active.
        assert!(LiveModelSnapshot::new(&fixture.0, &fixture.config()).is_err());
        assert_eq!(
            normal_live_plan(&fixture.0, &fixture.config())
                .unwrap()
                .1
                .unwrap()
                .kind,
            ModelKind::Streaming
        );
        assert_eq!(live_start_mode(false, false, true), LiveStartMode::Normal);
        assert_eq!(fs::read(target).unwrap(), b"installed");
    }

    #[test]
    fn replacing_optional_revision_is_omitted_without_switching_the_main_model() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        fs::write(fixture.journal(ModelKind::Offline), b"replacement pending").unwrap();
        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert_eq!(snapshot.plan.kind, ModelKind::Streaming);
        assert!(!snapshot.plan.context_revision);
        assert!(!ModelKind::Offline.path(&snapshot.root).exists());
        snapshot.cleanup(false);
        assert!(ModelKind::Offline.ready(&fixture.0));
    }

    #[cfg(unix)]
    #[test]
    fn optional_revision_link_failure_keeps_the_main_recognizer_available() {
        use std::os::unix::fs::symlink;

        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let revision_file = ModelKind::Offline.path(&fixture.0).join("silero_vad.onnx");
        let target = fixture.0.join("revision-vad");
        fs::rename(&revision_file, &target).unwrap();
        symlink(&target, &revision_file).unwrap();
        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert_eq!(snapshot.plan.kind, ModelKind::Streaming);
        assert!(!snapshot.plan.context_revision);
        assert!(ModelKind::Streaming.ready(&snapshot.root));
        assert!(!ModelKind::Offline.path(&snapshot.root).exists());
        snapshot.cleanup(false);
        assert_eq!(fs::read(target).unwrap(), b"revision");
    }

    #[test]
    fn snapshot_cleanup_is_bound_to_its_own_asr_and_waits_for_revision() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fixture.install(ModelKind::Offline, b"revision");
        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        let (_first_tx, first) = crossbeam_channel::unbounded::<AsrEvent>();
        let (_second_tx, second) = crossbeam_channel::unbounded::<AsrEvent>();
        snapshot.owner_events = Some(first.clone());
        assert!(!snapshot.owner_finished(&second, Some(RevisionRuntimeState::Ready), true, true));
        assert!(snapshot.revision_pending);
        assert!(!snapshot.punctuation_finished);
        assert!(!snapshot.owner_finished(&first, None, false, true));
        assert!(!snapshot.owner_finished(&first, Some(RevisionRuntimeState::Ready), false, false));
        assert!(snapshot.owner_finished(&first, None, false, true));
        snapshot.cleanup(false);
    }

    #[test]
    fn retired_snapshot_waits_for_its_own_late_sender_and_keeps_other_events() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let (tx, rx) = crossbeam_channel::unbounded::<AsrEvent>();
        snapshot.owner_events = Some(rx);
        let root = snapshot.root.clone();
        let mut retired = RetiredLiveSnapshot::new(snapshot);
        tx.send(AsrEvent::RevisionStatus(RevisionRuntimeState::Ready, None))
            .unwrap();
        assert!(!retired.try_cleanup());
        assert!(root.exists());
        drop(tx);
        assert!(retired.try_cleanup());
        assert!(!root.exists());

        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let (tx, rx) = crossbeam_channel::unbounded::<AsrEvent>();
        snapshot.owner_events = Some(rx);
        let root = snapshot.root.clone();
        let mut retired = RetiredLiveSnapshot::new(snapshot);
        tx.send(AsrEvent::Status("late information".into()))
            .unwrap();
        drop(tx);
        assert!(retired.try_cleanup());
        assert!(!root.exists());
        assert!(retired.other_events.is_empty());
    }

    #[test]
    fn late_transcript_blocks_exit_and_stays_with_its_original_recording() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let recording = fixture.0.join("original-meeting.m4a");
        fs::write(&recording, b"original audio").unwrap();
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        snapshot.origin_media = Some(recording.clone());
        let (tx, rx) = crossbeam_channel::unbounded::<AsrEvent>();
        snapshot.owner_events = Some(rx.clone());
        let mut retired = vec![RetiredLiveSnapshot::new(snapshot)];
        assert_eq!(
            retired_asr_quit_state(&retired),
            RetiredAsrQuitState::Waiting
        );
        tx.send(AsrEvent::Segment(Segment {
            extra: Default::default(),
            id: 7,
            revision: 2,
            start_ms: 10,
            end_ms: 20,
            text: "previous meeting words".into(),
            finalized: true,
            correcting: false,
            review: None,
        }))
        .unwrap();
        tx.send(AsrEvent::Finished(Box::default())).unwrap();
        drop(tx);
        assert!(!retired[0].try_cleanup());
        assert_eq!(
            retired_asr_quit_state(&retired),
            RetiredAsrQuitState::NeedsAttention
        );
        assert_eq!(retired[0].other_events.len(), 1);
        assert_eq!(rx.len(), 1, "later events stay in the original channel");
        assert!(
            matches!(retired[0].other_events[0].as_ref(), AsrEvent::Segment(s) if s.text == "previous meeting words")
        );
        assert!(
            retired_asr_attention(&retired)
                .unwrap()
                .contains(&recording.display().to_string())
        );
        assert_eq!(fs::read(&recording).unwrap(), b"original audio");
        let deadline = std::time::Instant::now() + Duration::from_secs(5);
        let mut saved = Vec::new();
        loop {
            let done = retired[0].try_cleanup();
            saved.append(&mut retired[0].saved);
            if done {
                break;
            }
            assert!(
                std::time::Instant::now() < deadline,
                "recovery did not complete"
            );
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(saved.len(), 2);
        let records: Vec<serde_json::Value> = saved
            .iter()
            .map(|path| serde_json::from_slice(&fs::read(path).unwrap()).unwrap())
            .collect();
        let segment = records
            .iter()
            .find(|record| record["event_type"] == "segment")
            .unwrap();
        assert_eq!(segment["event"]["text"], "previous meeting words");
        assert_eq!(
            segment["original_media"],
            recording.to_string_lossy().as_ref()
        );
        assert!(
            records
                .iter()
                .any(|record| record["event_type"] == "finished")
        );
        assert_eq!(fs::read(&recording).unwrap(), b"original audio");
    }

    #[test]
    fn failed_late_recovery_retains_event_and_retries_after_directory_returns() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let valid_root = snapshot.root.clone();
        snapshot.root = fixture.0.join("temporarily-unavailable");
        let (tx, rx) = crossbeam_channel::unbounded::<AsrEvent>();
        snapshot.owner_events = Some(rx);
        let mut retired = RetiredLiveSnapshot::new(snapshot);
        tx.send(AsrEvent::Segment(Segment {
            extra: Default::default(),
            id: 1,
            revision: 1,
            start_ms: 0,
            end_ms: 10,
            text: "must survive failure".into(),
            finalized: true,
            correcting: false,
            review: None,
        }))
        .unwrap();
        drop(tx);
        let deadline = std::time::Instant::now() + Duration::from_secs(5);
        while retired.recovery_error.is_none() {
            assert!(!retired.try_cleanup());
            assert!(std::time::Instant::now() < deadline);
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(retired.other_events.len(), 1);
        assert!(
            retired_asr_attention(std::slice::from_ref(&retired))
                .unwrap()
                .contains("自动重试")
        );
        retired.snapshot.root = valid_root;
        retired.retry_at = None;
        let mut saved = Vec::new();
        loop {
            let done = retired.try_cleanup();
            saved.append(&mut retired.saved);
            if done {
                break;
            }
            assert!(std::time::Instant::now() < deadline);
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(saved.len(), 1);
        let value: serde_json::Value =
            serde_json::from_slice(&fs::read(&saved[0]).unwrap()).unwrap();
        assert_eq!(value["event"]["text"], "must survive failure");
    }

    #[test]
    fn punctuation_replacement_is_not_linked_and_pending_download_is_retained() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let punctuation = fixture.0.join("punctuation");
        fs::create_dir(&punctuation).unwrap();
        fs::File::create(punctuation.join("model.int8.onnx"))
            .unwrap()
            .set_len(75_519_198)
            .unwrap();
        let journal = fixture.0.join(".opencap-install-punctuation.json");
        fs::write(&journal, b"replacement pending").unwrap();
        let mut config = fixture.config();
        config.transcription_punctuation = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert!(!snapshot.root.join("punctuation").exists());
        let pending = snapshot.root.join(".punctuation-download-test");
        fs::create_dir(&pending).unwrap();
        fs::write(pending.join("partial"), b"do not remove").unwrap();
        snapshot.cleanup(true);
        assert_eq!(fs::read(pending.join("partial")).unwrap(), b"do not remove");
        assert!(snapshot.root.join(".opencap-model-install.lock").exists());
        assert!(!ModelKind::Streaming.path(&snapshot.root).exists());
        assert!(punctuation.join("model.int8.onnx").exists());
        assert_eq!(fs::read(journal).unwrap(), b"replacement pending");
    }

    #[test]
    fn completed_private_punctuation_is_reused_without_another_model_copy() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let cached = fixture.0.join("earlier-live-session");
        fs::create_dir_all(cached.join("punctuation")).unwrap();
        let model = cached.join("punctuation/model.int8.onnx");
        fs::File::create(&model)
            .unwrap()
            .set_len(75_519_198)
            .unwrap();
        let mut config = fixture.config();
        config.transcription_punctuation = true;
        let mut snapshot =
            LiveModelSnapshot::with_cached_punctuation(&fixture.0, &config, Some(&cached)).unwrap();
        let linked = snapshot.root.join("punctuation/model.int8.onnx");
        assert_eq!(
            same_file::Handle::from_path(&model).unwrap(),
            same_file::Handle::from_path(&linked).unwrap()
        );
        snapshot.cleanup(false);
        assert!(!snapshot.root.exists());
        assert!(model.exists());
    }

    #[cfg(unix)]
    #[test]
    fn optional_punctuation_link_failure_keeps_main_recognition_available() {
        use std::os::unix::fs::symlink;

        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        fs::create_dir(fixture.0.join("punctuation")).unwrap();
        let target = fixture.0.join("original-punctuation");
        fs::File::create(&target)
            .unwrap()
            .set_len(75_519_198)
            .unwrap();
        symlink(&target, fixture.0.join("punctuation/model.int8.onnx")).unwrap();
        let mut config = fixture.config();
        config.transcription_punctuation = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert!(ModelKind::Streaming.ready(&snapshot.root));
        assert!(!snapshot.root.join("punctuation").exists());
        snapshot.cleanup(false);
        assert!(target.exists());
    }

    #[test]
    fn cleanup_never_removes_files_replaced_or_added_by_someone_else() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"installed");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &fixture.config()).unwrap();
        let path = ModelKind::Streaming
            .path(&snapshot.root)
            .join(ModelKind::Streaming.files()[0]);
        fs::remove_file(&path).unwrap();
        fs::write(&path, b"other data").unwrap();
        let other = snapshot.root.join("unrelated");
        fs::write(&other, b"keep me").unwrap();
        snapshot.cleanup(false);
        assert_eq!(fs::read(path).unwrap(), b"other data");
        assert_eq!(fs::read(other).unwrap(), b"keep me");
        assert!(ModelKind::Streaming.ready(&fixture.0));
    }

    #[test]
    fn missing_revision_and_sentence_selection_keep_the_existing_plan_semantics() {
        let fixture = Fixture::new();
        fixture.install(ModelKind::Streaming, b"streaming");
        let mut config = fixture.config();
        config.transcription_context_revision = true;
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert!(!snapshot.plan.context_revision);
        snapshot.cleanup(false);
        config.live_asr_model = LiveAsrModel::Sentence;
        assert!(LiveModelSnapshot::new(&fixture.0, &config).is_err());
        fixture.install(ModelKind::Offline, b"offline");
        let mut snapshot = LiveModelSnapshot::new(&fixture.0, &config).unwrap();
        assert_eq!(snapshot.plan.kind, ModelKind::Offline);
        assert!(!snapshot.plan.context_revision);
        snapshot.cleanup(false);
    }
}

#[cfg(test)]
mod monitor_selection_tests {
    use super::{CaptureTarget, Rect, TargetInfo, selected_monitor_available};

    #[test]
    fn disconnected_monitor_is_not_silently_replaced() {
        let available = [TargetInfo {
            target: CaptureTarget::Monitor(0),
            name: "current".into(),
            width: 1920,
            height: 1080,
        }];
        assert!(selected_monitor_available(
            &CaptureTarget::Monitor(0),
            &available
        ));
        assert!(!selected_monitor_available(
            &CaptureTarget::Monitor(1),
            &available
        ));
        assert!(!selected_monitor_available(
            &CaptureTarget::Region {
                monitor: 1,
                rect: Rect {
                    x: 0,
                    y: 0,
                    width: 100,
                    height: 100
                },
            },
            &available,
        ));
        assert!(selected_monitor_available(
            &CaptureTarget::Window(42),
            &available
        ));
    }
}
fn find_recoverables(dir: &std::path::Path) -> Vec<PathBuf> {
    opencap_core::recoverable_recordings(dir)
}

struct Floating {
    recorder: WeakEntity<Recorder>,
}
impl Render for Floating {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let stats = self
            .recorder
            .upgrade()
            .map(|r| r.read(cx).stats.clone())
            .unwrap_or_default();
        let pause = self.recorder.clone();
        let stop = self.recorder.clone();
        let microphone = self.recorder.clone();
        let system = self.recorder.clone();
        let main = self.recorder.clone();
        let routing = self
            .recorder
            .upgrade()
            .map(|r| r.read(cx).config.audio_routing())
            .unwrap_or_default();
        div()
            .w(px(660.))
            .h(px(66.))
            .p_3()
            .bg(rgb(BG))
            .text_color(rgb(TEXT))
            .font_family(UI_FONT)
            .flex()
            .gap_2()
            .items_center()
            .child(div().text_color(rgb(RED)).child("●"))
            .child(
                div()
                    .id("move-controls")
                    .cursor_pointer()
                    .on_mouse_down(MouseButton::Left, |_, window, _| window.start_window_move())
                    .font_family(MONO_FONT)
                    .child(time_text(stats.duration_seconds)),
            )
            .child(
                button(
                    "float-pause",
                    if stats.state == RecordingState::Paused {
                        "继续"
                    } else {
                        "暂停"
                    },
                    false,
                )
                .on_click(move |_, _, cx| {
                    let _ = pause.update(cx, |r, _| r.toggle_pause());
                }),
            )
            .child(
                primary_button("float-stop", "停止")
                    .danger()
                    .on_click(move |_, _, cx| {
                        let _ = stop.update(cx, |r, _| {
                            r.request_recording_stop();
                        });
                    }),
            )
            .child(
                button(
                    "float-mic",
                    if routing.microphone {
                        "麦克风 开"
                    } else {
                        "麦克风 关"
                    },
                    routing.microphone,
                )
                .on_click(move |_, _, cx| {
                    let _ = microphone.update(cx, |r, cx| {
                        r.toggle_audio(AudioKind::Microphone);
                        cx.notify();
                    });
                }),
            )
            .child(
                button(
                    "float-system",
                    if routing.system_audio {
                        "系统声 开"
                    } else {
                        "系统声 关"
                    },
                    routing.system_audio,
                )
                .on_click(move |_, _, cx| {
                    let _ = system.update(cx, |r, cx| {
                        r.toggle_audio(AudioKind::System);
                        cx.notify();
                    });
                }),
            )
            .child(
                button("float-main", "主窗口", false).on_click(move |_, _, cx| {
                    let _ = main.update(cx, |r, _| {
                        opencap_platform::show_native_window(r.hwnd, true)
                    });
                }),
            )
    }
}
fn main() {
    if std::env::args_os().nth(1).as_deref() == Some(std::ffi::OsStr::new("--is-production-build"))
    {
        std::process::exit(if is_dev_profile() { 43 } else { 42 });
    }
    if std::env::args_os().nth(1).as_deref() == Some(std::ffi::OsStr::new("--build-identity")) {
        println!("{}", app_name());
        return;
    }
    #[cfg(windows)]
    {
        let mut args = std::env::args_os().skip(1);
        if args.next().as_deref() == Some(std::ffi::OsStr::new("--open-path-helper")) {
            let result = args
                .next()
                .ok_or_else(|| anyhow::anyhow!("Missing document path"))
                .and_then(|path| {
                    opencap_platform::open_path_in_helper(std::path::Path::new(&path))
                });
            if let Err(error) = &result {
                eprintln!("OpenCap file handler: {error:#}");
            }
            std::process::exit(if result.is_ok() { 0 } else { 1 });
        }
    }
    #[cfg(windows)]
    if is_dev_profile() {
        let result = opencap_platform::set_developer_app_identity();
        if let Err(error) = result {
            eprintln!("无法设置开发版 Windows 身份：{error}");
        }
    }
    struct StderrLogger;
    impl log::Log for StderrLogger {
        fn enabled(&self, metadata: &log::Metadata<'_>) -> bool {
            metadata.level() <= log::max_level()
        }
        fn log(&self, record: &log::Record<'_>) {
            if self.enabled(record.metadata()) {
                eprintln!("{}: {}", record.level(), record.args());
            }
        }
        fn flush(&self) {}
    }
    static LOGGER: StderrLogger = StderrLogger;
    let _ = log::set_logger(&LOGGER);
    let level = match std::env::var("OPENCAP_LOG").as_deref() {
        Ok("info") => log::LevelFilter::Info,
        Ok("debug") => log::LevelFilter::Debug,
        _ => log::LevelFilter::Warn,
    };
    log::set_max_level(level);
    let application = gpui::application().with_assets(gpui::assets::AllAssets);
    #[cfg(target_os = "macos")]
    let reopen_view = Rc::new(std::cell::Cell::new(0isize));
    #[cfg(target_os = "macos")]
    {
        let view = reopen_view.clone();
        application.on_reopen(move |_| {
            opencap_platform::show_native_window(view.get(), true);
        });
    }
    application.run(move |cx: &mut App| {
        gpui::init(cx);
        ui::init_theme(cx);
        cx.on_action(quit_app);
        #[cfg(target_os = "macos")]
        {
            cx.bind_keys([KeyBinding::new("cmd-q", QuitApp, None)]);
            cx.set_menus(
                [Menu::new(app_name()).items([MenuItem::action("退出 OpenCap", QuitApp)])],
            );
        }
        let initial_size = size(px(1200.), px(820.));
        #[cfg(feature = "ui-smoke")]
        let initial_size = smoke::preview_size().unwrap_or(initial_size);
        let bounds = Bounds::centered(None, initial_size, cx);
        let mut main_entity = None;
        let main_window = cx
            .open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(bounds)),
                    titlebar: Some(TitlebarOptions {
                        title: Some(app_name().into()),
                        ..Default::default()
                    }),
                    is_resizable: true,
                    window_min_size: Some(size(px(620.), px(480.))),
                    ..Default::default()
                },
                |window, cx| {
                    let entity = cx.new(|cx| Recorder::new(window, cx));
                    main_entity = Some(entity.clone());
                    cx.new(|cx| gpui::base::Root::new(entity, window, cx))
                },
            )
            .expect("Create recorder window");
        let entity = main_entity.expect("recorder entity");
        cx.set_global(RecorderHandle(Some(entity.downgrade())));
        #[cfg(target_os = "macos")]
        reopen_view.set(entity.read(cx).hwnd);
        entity.update(cx, |r, _| {
            opencap_platform::show_native_window(r.hwnd, true)
        });
        cx.activate(true);
        if log::log_enabled!(log::Level::Info) {
            let _ = main_window.update(cx, |_, window, _| {
                log::info!(
                    "OpenCap window initialized: viewport={:?}, visibility={:?}",
                    window.viewport_size(),
                    window.visibility()
                );
            });
        }
        #[cfg(feature = "ui-smoke")]
        if let Some(source) = smoke::preview_source() {
            entity.update(cx, |r, cx| {
                r.start_file_transcription(source, false, false);
                let mut args = std::env::args();
                if args.any(|arg| arg == "--ui-page") {
                    r.meeting_page = match args.next().as_deref() {
                        Some("minutes") => workspace::MeetingPage::Minutes,
                        Some("notes") => workspace::MeetingPage::Notes,
                        Some("library") => workspace::MeetingPage::Library,
                        _ => workspace::MeetingPage::Transcript,
                    };
                }
                let mut args = std::env::args();
                if args.any(|arg| arg == "--ui-search")
                    && let Some(query) = args.next()
                {
                    r.transcript_view
                        .update(cx, |view, _| view.set_query(query));
                }
                cx.notify();
            });
        }
        #[cfg(feature = "ui-smoke")]
        smoke::scroll_benchmark(main_window, entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        smoke::floating_lifecycle_check(entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        smoke::recording_changes_check(entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        smoke::speaker_interaction_check(main_window, entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        design_check::run(main_window, entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        ai::chat_benchmark(main_window, entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        ai::correction_benchmark(main_window, entity.clone(), cx);
        #[cfg(feature = "ui-smoke")]
        if let Some(path) = smoke::output_dir() {
            smoke::run(main_window, entity, path, cx);
        }
        #[cfg(not(feature = "ui-smoke"))]
        let _ = main_window;
    });
}
