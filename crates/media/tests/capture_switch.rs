#![cfg(windows)]

use opencap_core::{CaptureTarget, Codec, RecordingConfig, RecordingState, Rect};
use opencap_media::{RecordingCommand, RecordingSession, VideoSourceEvent};
use std::{
    path::PathBuf,
    time::{Duration, Instant},
};

fn wait_until(mut predicate: impl FnMut() -> bool, timeout: Duration) {
    let start = Instant::now();
    while !predicate() {
        assert!(
            start.elapsed() < timeout,
            "timed out waiting for recording state"
        );
        std::thread::sleep(Duration::from_millis(50));
    }
}

fn wait_switch(session: &RecordingSession, id: u64) -> VideoSourceEvent {
    let start = Instant::now();
    loop {
        if let Some(event) = session.take_video_source_event() {
            match &event {
                VideoSourceEvent::Applied {
                    request_id: Some(found),
                    ..
                } if *found == id => return event,
                VideoSourceEvent::Failed { request_id, .. } if *request_id == id => return event,
                _ => {}
            }
        }
        assert!(
            start.elapsed() < Duration::from_secs(25),
            "timed out waiting for source switch {id}"
        );
        std::thread::sleep(Duration::from_millis(50));
    }
}

fn target(offset: u32) -> CaptureTarget {
    CaptureTarget::Region {
        monitor: 0,
        rect: Rect {
            x: offset,
            y: offset,
            width: 64,
            height: 64,
        },
    }
}

struct Fixture {
    root: PathBuf,
}
impl Fixture {
    fn new() -> Self {
        let root = std::env::temp_dir().join(format!(
            "opencap-switch-test-{}",
            opencap_core::new_stable_id()
        ));
        std::fs::create_dir(&root).unwrap();
        Self { root }
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        // This uniquely created test directory contains only synthetic output
        // and a 64x64 screen fragment; remove it even if an assertion fails.
        if self.root.parent() == Some(std::env::temp_dir().as_path())
            && self
                .root
                .file_name()
                .is_some_and(|name| name.to_string_lossy().starts_with("opencap-switch-test-"))
        {
            let _ = std::fs::remove_dir_all(&self.root);
        }
    }
}

fn run_switches(audio_first: bool, separate_audio: bool) {
    let fixture = Fixture::new();
    let config = RecordingConfig {
        output_dir: fixture.root.clone(),
        target: target(0),
        audio_only: audio_first,
        system_audio: false,
        microphone: false,
        reserve_audio_track: true,
        separate_audio,
        realtime_transcription: false,
        max_fps: 10,
        encoder: Some("libx264".into()),
        codec: Codec::H264,
        ..RecordingConfig::default()
    };
    let mut session = RecordingSession::start(config).unwrap();
    wait_until(
        || {
            matches!(
                session.stats().state,
                RecordingState::Recording | RecordingState::Failed
            )
        },
        Duration::from_secs(30),
    );
    assert_eq!(
        session.stats().state,
        RecordingState::Recording,
        "{:?}",
        session.stats().error
    );
    std::thread::sleep(Duration::from_millis(500));
    if audio_first {
        session.set_video_source(1, Some(target(0))).unwrap();
        assert!(matches!(
            wait_switch(&session, 1),
            VideoSourceEvent::Applied {
                target: Some(_),
                ..
            }
        ));
    }
    session
        .set_video_source(2, Some(CaptureTarget::Monitor(9999)))
        .unwrap();
    assert!(matches!(
        wait_switch(&session, 2),
        VideoSourceEvent::Failed { .. }
    ));
    assert_eq!(session.stats().state, RecordingState::Recording);
    session.set_video_source(6, Some(target(16))).unwrap();
    assert!(matches!(
        wait_switch(&session, 6),
        VideoSourceEvent::Applied {
            target: Some(_),
            ..
        }
    ));
    // Immediately close the new source while the previous source may still be
    // stopping. The applied event must wait until both have actually stopped.
    session.set_video_source(3, None).unwrap();
    assert!(matches!(
        wait_switch(&session, 3),
        VideoSourceEvent::Applied { target: None, .. }
    ));
    std::thread::sleep(Duration::from_millis(500));
    session.set_video_source(4, Some(target(32))).unwrap();
    assert!(matches!(
        wait_switch(&session, 4),
        VideoSourceEvent::Applied {
            target: Some(_),
            ..
        }
    ));
    session.command(RecordingCommand::Pause);
    wait_until(
        || session.stats().state == RecordingState::Paused,
        Duration::from_secs(5),
    );
    session.set_video_source(5, None).unwrap();
    std::thread::sleep(Duration::from_millis(250));
    assert!(
        session.take_video_source_event().is_none(),
        "paused switch must wait for resume"
    );
    session.command(RecordingCommand::Resume);
    assert!(matches!(
        wait_switch(&session, 5),
        VideoSourceEvent::Applied { target: None, .. }
    ));
    std::thread::sleep(Duration::from_millis(250));
    session.command(RecordingCommand::Stop);
    wait_until(|| session.finished(), Duration::from_secs(30));
    session.join();
    let stats = session.stats();
    assert_eq!(stats.state, RecordingState::Finished, "{:?}", stats.error);
    let output = stats.output.unwrap();
    assert_eq!(output.extension().and_then(|s| s.to_str()), Some("mp4"));
    assert!(output.is_file());
    let inspected = opencap_media::inspect_output(&output).unwrap();
    let streams = inspected["streams"].as_array().unwrap();
    assert!(streams.iter().any(|s| s["codec"] == "h264"));
    assert!(streams.iter().any(|s| s["codec"] == "aac"));
    if separate_audio {
        assert!(output.with_extension("m4a").is_file());
        assert_eq!(
            stats.audio_output.as_ref(),
            Some(&output.with_extension("m4a"))
        );
    }
    assert!(!output.with_extension("partial.mp4").exists());
    assert!(!output.with_extension("partial.m4a").exists());
}

#[test]
#[ignore = "requires an interactive SDR display; records a 64x64 test region without audio devices"]
fn switching_keeps_one_playable_meeting() {
    run_switches(true, false);
    run_switches(true, true);
    run_switches(false, false);
    let fixture = Fixture::new();
    let config = RecordingConfig {
        output_dir: fixture.root.clone(),
        audio_only: true,
        system_audio: false,
        microphone: false,
        reserve_audio_track: true,
        separate_audio: false,
        realtime_transcription: false,
        ..RecordingConfig::default()
    };
    let mut session = RecordingSession::start(config).unwrap();
    wait_until(
        || {
            matches!(
                session.stats().state,
                RecordingState::Recording | RecordingState::Failed
            )
        },
        Duration::from_secs(30),
    );
    assert_eq!(session.stats().state, RecordingState::Recording);
    std::thread::sleep(Duration::from_millis(500));
    session.command(RecordingCommand::Stop);
    wait_until(|| session.finished(), Duration::from_secs(30));
    session.join();
    let stats = session.stats();
    assert_eq!(stats.state, RecordingState::Finished, "{:?}", stats.error);
    let output = stats.output.unwrap();
    assert_eq!(output.extension().and_then(|s| s.to_str()), Some("m4a"));
    let inspected = opencap_media::inspect_output(&output).unwrap();
    let streams = inspected["streams"].as_array().unwrap();
    assert!(streams.iter().any(|s| s["codec"] == "aac"));
    assert!(!streams.iter().any(|s| s["codec"] == "h264"));
}
