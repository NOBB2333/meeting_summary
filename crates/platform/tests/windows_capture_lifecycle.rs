#![cfg(windows)]

use opencap_core::{
    CaptureBackend, CaptureMetrics, CaptureTarget, RecordingClock, RecordingConfig, Rect,
};
use std::{
    sync::{Arc, atomic::AtomicU64},
    time::Duration,
};

#[test]
#[ignore = "requires an interactive SDR display and Windows screen capture"]
fn capture_can_restart_after_winrt_initialization() {
    let config = RecordingConfig {
        target: CaptureTarget::Region {
            monitor: 0,
            rect: Rect {
                x: 0,
                y: 0,
                width: 64,
                height: 64,
            },
        },
        ..RecordingConfig::default()
    };

    for _ in 0..2 {
        let (video_tx, video_rx) = crossbeam_channel::bounded(2);
        let (error_tx, error_rx) = crossbeam_channel::bounded(2);
        let mut capture = opencap_platform::start_capture(
            &config,
            RecordingClock::new(),
            video_tx,
            video_rx.clone(),
            error_tx,
            Arc::new(AtomicU64::new(0)),
            Arc::new(CaptureMetrics::default()),
        )
        .expect("start screen capture");
        let frame = video_rx
            .recv_timeout(Duration::from_secs(5))
            .expect("receive a captured frame");
        assert_eq!((frame.width, frame.height), (64, 64));
        assert!(error_rx.try_recv().is_err());
        capture.stop().expect("stop screen capture");
    }
}
