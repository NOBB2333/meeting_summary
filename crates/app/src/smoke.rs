//! Opt-in developer UI regression harness. Exercises real views without touching saved settings.
use super::*;
use anyhow::Result;

pub fn output_dir() -> Option<PathBuf> {
    let mut args = std::env::args();
    args.find(|arg| arg == "--ui-smoke")?;
    args.next().map(PathBuf::from)
}
/// Manual visual review shares the same isolated configuration as the harness.
pub fn isolated_dir() -> Option<PathBuf> {
    let mut args = std::env::args();
    args.find(|arg| arg == "--ui-smoke" || arg == "--ui-preview")?;
    args.next().map(PathBuf::from)
}
pub fn preview_size() -> Option<Size<Pixels>> {
    let mut args = std::env::args();
    args.find(|arg| arg == "--ui-size")?;
    let value = args.next()?;
    let (width, height) = value.split_once('x')?;
    Some(size(
        px(width.parse::<f32>().ok()?.max(620.)),
        px(height.parse::<f32>().ok()?.max(480.)),
    ))
}
pub fn preview_source() -> Option<PathBuf> {
    isolated_dir()?;
    let mut args = std::env::args();
    args.find(|arg| arg == "--ui-open")?;
    args.next().map(PathBuf::from)
}

/// Exercise the real speaker controls in an isolated, synthetic workspace.
pub fn speaker_interaction_check(
    main: WindowHandle<gpui::base::Root>,
    entity: Entity<Recorder>,
    cx: &mut App,
) {
    let Some(path) = isolated_dir().filter(|_| std::env::args().any(|a| a == "--ui-speaker-check"))
    else {
        return;
    };
    cx.spawn(async move |cx| {
        let result: Result<()> = async {
            std::fs::create_dir_all(&path)?;
            for name in ["speaker-check.json", "speaker-check-error.txt"] {
                match std::fs::remove_file(path.join(name)) {
                    Ok(()) => {},
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => {},
                    Err(error) => return Err(error.into()),
                }
            }
            macro_rules! redraw {
                () => {{
                    cx.update_window(main.into(), |_, window, cx| window.draw(cx).clear(cx))?;
                    cx.update_window(main.into(), |_, window, cx| window.draw(cx).clear(cx))?;
                }};
            }
            for (width, height) in [(1400., 1000.), (620., 900.)] {
                cx.update_window(main.into(), |_, window, cx| {
                    window.resize(size(px(width), px(height)));
                    entity.update(cx, |r, cx| {
                        r.settings = false;
                        r.transcription_tab = true;
                        r.meeting_page = workspace::MeetingPage::Transcript;
                        r.transcript = opencap_asr::Transcript {
                            complete: true,
                            segments: vec![opencap_asr::Segment {
                                id: 1,
                                revision: 1,
                                start_ms: 0,
                                end_ms: 1000,
                                text: "合成会议文字".into(),
                                finalized: true,
                                correcting: false,
                                review: None,
                                extra: Default::default(),
                            }],
                            ..Default::default()
                        };
                        r.transcript_output = None;
                        r.transcript_dirty = true;
                        r.speaker_panel_open = false;
                        r.speaker_panel_bounds.set(None);
                        r.text_document = Some(cx.new(|cx| {
                            text_document::TextDocument::new(path.join("preview.txt"), window, cx)
                        }));
                        cx.notify();
                    });
                })?;
                redraw!();
                futures_timer::Delay::new(Duration::from_millis(150)).await;
                let toggle = entity
                    .read_with(cx, |r, _| r.speaker_toggle_bounds.get())
                    .ok_or_else(|| anyhow::anyhow!("speaker toggle not visible at width {width}"))?;
                anyhow::ensure!(
                    toggle.left() >= px(0.) && toggle.right() <= px(width),
                    "speaker toggle escaped window: {toggle:?}"
                );
                cx.update_window(main.into(), |_, window, cx| {
                    window.dispatch_event(PlatformInput::MouseDown(MouseDownEvent {
                        button: MouseButton::Left, position: toggle.center(), click_count: 1,
                        ..Default::default()
                    }), cx);
                    window.dispatch_event(PlatformInput::MouseUp(MouseUpEvent {
                        button: MouseButton::Left, position: toggle.center(), click_count: 1,
                        ..Default::default()
                    }), cx);
                })?;
                redraw!();
                futures_timer::Delay::new(Duration::from_millis(150)).await;
                anyhow::ensure!(entity.read_with(cx, |r, _| {
                    r.speaker_panel_open && r.speaker_panel_bounds.get().is_some()
                        && r.text_document.is_none()
                }), "speaker panel did not replace the text preview at width {width}");
                {
                    // At narrow widths the action can start below the fold.
                    // Exercise the panel's own wheel scrolling before clicking.
                    for _ in 0..10 {
                        if entity.read_with(cx, |r, _| r.speaker_analyze_bounds.get()
                            .is_some_and(|bounds| bounds.top() >= px(0.) && bounds.bottom() <= px(height))) {
                            break;
                        }
                        let panel = entity.read_with(cx, |r, _| r.speaker_panel_bounds.get())
                            .ok_or_else(|| anyhow::anyhow!("speaker panel was not painted"))?;
                        let position = point(panel.center().x, px(height - 80.));
                        cx.update_window(main.into(), |_, window, cx| {
                            window.dispatch_event(PlatformInput::ScrollWheel(ScrollWheelEvent {
                                position, delta: ScrollDelta::Pixels(point(px(0.), px(-180.))), ..Default::default()
                            }), cx);
                        })?;
                        redraw!();
                        futures_timer::Delay::new(Duration::from_millis(50)).await;
                    }
                    let analyze = entity.read_with(cx, |r, _| r.speaker_analyze_bounds.get())
                        .ok_or_else(|| anyhow::anyhow!("speaker analyze button was not painted"))?;
                    anyhow::ensure!(analyze.bottom() <= px(height), "speaker analyze button is outside viewport: {analyze:?}");
                    cx.update_window(main.into(), |_, window, cx| {
                        window.dispatch_event(PlatformInput::MouseDown(MouseDownEvent {
                            button: MouseButton::Left, position: analyze.center(), click_count: 1,
                            ..Default::default()
                        }), cx);
                        window.dispatch_event(PlatformInput::MouseUp(MouseUpEvent {
                            button: MouseButton::Left, position: analyze.center(), click_count: 1,
                            ..Default::default()
                        }), cx);
                    })?;
                    redraw!();
                    anyhow::ensure!(entity.read_with(cx, |r, _| {
                        r.speaker_task.is_none() && r.transcription_status.contains("已保存的会议逐字稿")
                    }), "blocked analysis did not explain what to do");
                }
                let toggle = entity.read_with(cx, |r, _| r.speaker_toggle_bounds.get())
                    .ok_or_else(|| anyhow::anyhow!("return button not painted"))?;
                entity.update(cx, |r, _| r.speaker_panel_bounds.set(None));
                cx.update_window(main.into(), |_, window, cx| {
                    window.dispatch_event(PlatformInput::MouseDown(MouseDownEvent {
                        button: MouseButton::Left, position: toggle.center(), click_count: 1,
                        ..Default::default()
                    }), cx);
                    window.dispatch_event(PlatformInput::MouseUp(MouseUpEvent {
                        button: MouseButton::Left, position: toggle.center(), click_count: 1,
                        ..Default::default()
                    }), cx);
                })?;
                redraw!();
                anyhow::ensure!(entity.read_with(cx, |r, _| {
                    !r.speaker_panel_open && r.speaker_panel_bounds.get().is_none()
                        && r.text_document.is_none()
                }), "returning from speakers did not show the current transcript at width {width}");
            }
            let source = path.join("synthetic-source.wav");
            std::fs::write(&source, b"synthetic placeholder")?;
            let base = path.join("partial-meeting");
            cx.update_window(main.into(), |_, window, cx| {
                window.resize(size(px(1400.), px(1000.)));
                entity.update(cx, |r, cx| {
                    r.transcript.complete = false;
                    r.transcript.source = Some(source.clone());
                    r.transcript.gaps = vec![(1100, 1200)];
                    r.transcript.segments[0].finalized = false;
                    r.transcript.segments[0].extra.insert("terminal_unconfirmed".into(), true.into());
                    r.transcript_output = Some(base.clone());
                    r.transcript_disk_baseline = Some((base.clone(), "synthetic-baseline".into()));
                    r.transcript_dirty = true;
                    r.speaker_panel_open = true;
                    r.partial_review_bounds.set(None);
                    r.partial_retranscribe_bounds.set(None);
                    cx.notify();
                });
            })?;
            redraw!();
            futures_timer::Delay::new(Duration::from_millis(150)).await;
            anyhow::ensure!(entity.read_with(cx, |r, _| r.speaker_block_reason().is_none()),
                "stopped partial transcript still blocks speaker analysis");
            let review = entity.read_with(cx, |r, _| r.partial_review_bounds.get())
                .ok_or_else(|| anyhow::anyhow!("partial sentence review action missing"))?;
            anyhow::ensure!(entity.read_with(cx, |r, _| r.partial_retranscribe_bounds.get().is_some()),
                "independent retranscription action missing");
            cx.update_window(main.into(), |_, window, cx| {
                window.dispatch_event(PlatformInput::MouseDown(MouseDownEvent {
                    button: MouseButton::Left, position: review.center(), click_count: 1,
                    ..Default::default()
                }), cx);
                window.dispatch_event(PlatformInput::MouseUp(MouseUpEvent {
                    button: MouseButton::Left, position: review.center(), click_count: 1,
                    ..Default::default()
                }), cx);
            })?;
            redraw!();
            anyhow::ensure!(entity.read_with(cx, |r, _| !r.speaker_panel_open),
                "review action did not return to the transcript");
            std::fs::write(path.join("speaker-check.json"), serde_json::to_vec_pretty(
                &serde_json::json!({"passed":true,"widths":[1400,620],"returns_to_current_transcript":true,"blocked_analysis_explained":true,"narrow_analysis_clickable":true,"partial_analysis_allowed":true,"review_action_clickable":true,"retranscribe_action_visible":true})
            )?)?;
            Ok(())
        }.await;
        if let Err(error) = result {
            let _ = std::fs::write(path.join("speaker-check-error.txt"), format!("{error:#}"));
            eprintln!("Speaker interaction check failed: {error:#}");
            std::process::exit(1);
        }
        cx.update(|cx| cx.quit());
    }).detach();
}

/// Exercise the real recorder actions and recycle job with isolated fixtures.
pub fn recording_changes_check(recorder: Entity<Recorder>, cx: &mut App) {
    let Some(path) = isolated_dir().filter(|_| std::env::args().any(|a| a == "--ui-changes-check"))
    else {
        return;
    };
    cx.spawn(async move |cx| {
        let result: Result<()> = async {
            std::fs::create_dir_all(path.join("recording"))?;
            let root = path.canonicalize()?;
            let external = root.join("synthetic-original.wav");
            std::fs::write(&external, b"external original")?;
            let base =
                opencap_core::create_meeting_base(&root.join("recording"), "synthetic recycle")?;
            opencap_core::register_meeting_asset(
                &base,
                "source_media",
                opencap_core::AssetOwnership::External,
                &external,
            )?;
            let source = CaptureTarget::Region {
                monitor: 0,
                rect: Rect {
                    x: 0,
                    y: 0,
                    width: 64,
                    height: 64,
                },
            };
            recorder.update(cx, |r, cx| {
                r.config.target = source.clone();
                r.config.audio_only = false;
                r.config.show_recording_preview = false;
                r.config.show_floating_controls = false;
                r.config.border_mode = BorderMode::Never;
                r.mode = 2;
                r.toggle_record(cx);
            });
            let start = std::time::Instant::now();
            loop {
                let (state, message) =
                    recorder.read_with(cx, |r, _| (r.stats.state, r.message.clone()));
                if state == RecordingState::Recording {
                    break;
                }
                anyhow::ensure!(
                    state != RecordingState::Failed && start.elapsed() < Duration::from_secs(25),
                    "录制启动失败：{message}"
                );
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| {
                r.confirm_recycle_meeting(base.clone(), cx);
                r.change_mode(3);
                cx.notify();
            });
            anyhow::ensure!(
                recorder.read_with(cx, |r, _| r.recycle_confirm.is_none()),
                "录制时允许了删除"
            );
            let start = std::time::Instant::now();
            while !recorder.read_with(cx, |r, _| r.mode == 3 && r.video_switch_pending.is_none()) {
                anyhow::ensure!(start.elapsed() < Duration::from_secs(20), "切换仅录音失败");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| {
                r.change_mode(0);
                cx.notify();
            });
            anyhow::ensure!(
                recorder.read_with(cx, |r, _| r.choosing_target && r.picker_mode == Some(0)),
                "录制时无法选择画面"
            );
            recorder.update(cx, |r, cx| {
                r.close_targets();
                r.request_video_source(Some(source));
                cx.notify();
            });
            let start = std::time::Instant::now();
            while !recorder.read_with(cx, |r, _| r.mode == 2 && r.video_switch_pending.is_none()) {
                anyhow::ensure!(
                    start.elapsed() < Duration::from_secs(20),
                    "切换区域画面失败"
                );
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| {
                r.toggle_pause();
                cx.notify();
            });
            let start = std::time::Instant::now();
            while recorder.read_with(cx, |r, _| r.stats.state != RecordingState::Paused) {
                anyhow::ensure!(start.elapsed() < Duration::from_secs(5), "暂停失败");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| {
                r.change_mode(3);
                cx.notify();
            });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            anyhow::ensure!(
                recorder.read_with(cx, |r, _| r.mode == 2 && r.video_switch_pending.is_some()),
                "暂停中的切换未等待恢复"
            );
            recorder.update(cx, |r, cx| {
                r.toggle_pause();
                cx.notify();
            });
            let start = std::time::Instant::now();
            while !recorder.read_with(cx, |r, _| r.mode == 3 && r.video_switch_pending.is_none()) {
                anyhow::ensure!(
                    start.elapsed() < Duration::from_secs(20),
                    "恢复后未切换画面"
                );
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| r.toggle_record(cx));
            let start = std::time::Instant::now();
            loop {
                let (state, active, scanning) = recorder.read_with(cx, |r, _| {
                    (r.stats.state, r.active(), r.meeting_scan.is_some())
                });
                if state == RecordingState::Finished && !active && !scanning {
                    break;
                }
                anyhow::ensure!(
                    state != RecordingState::Failed && start.elapsed() < Duration::from_secs(30),
                    "保存录制失败"
                );
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            recorder.update(cx, |r, cx| {
                r.confirm_recycle_meeting(base.clone(), cx);
                r.start_recycle_meeting(cx);
            });
            let start = std::time::Instant::now();
            while recorder.read_with(cx, |r, _| r.rename_job.is_some()) {
                anyhow::ensure!(start.elapsed() < Duration::from_secs(20), "回收任务未结束");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            anyhow::ensure!(
                !base.parent().unwrap().exists(),
                "会议目录没有移入回收站：{}",
                recorder.read_with(cx, |r, _| r.message.clone())
            );
            anyhow::ensure!(
                std::fs::read(&external)? == b"external original",
                "外部原件发生变化"
            );
            Ok(())
        }
        .await;
        let name = if result.is_ok() {
            "recording-changes-pass.txt"
        } else {
            "recording-changes-error.txt"
        };
        let text = result.map_or_else(|error| format!("{error:#}"), |_| "passed".into());
        let _ = std::fs::write(path.join(name), text);
        cx.update(|cx| cx.quit());
    })
    .detach();
}

/// Focused real-window check; unlike the full UI smoke test this does not
/// capture the desktop, open audio devices, or create a recording.
pub fn floating_lifecycle_check(recorder: Entity<Recorder>, cx: &mut App) {
    let Some(path) =
        isolated_dir().filter(|_| std::env::args().any(|a| a == "--ui-floating-check"))
    else {
        return;
    };
    cx.spawn(async move |cx| {
        let result: Result<()> = async {
            std::fs::create_dir_all(&path)?;
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            anyhow::ensure!(
                recorder.read_with(cx, |r, _| r.floating.is_none() && r.floating_hwnd == 0),
                "A floating window exists while controls are disabled"
            );
            for finish_recording in [false, true] {
                recorder.update(cx, |r, cx| {
                    r.config.show_floating_controls = true;
                    r.stats.state = RecordingState::Recording;
                    r.sync_floating_controls(cx);
                });
                let start = std::time::Instant::now();
                let hwnd = loop {
                    let hwnd = recorder.read_with(cx, |r, _| r.floating_hwnd);
                    if hwnd != 0 {
                        break hwnd;
                    }
                    anyhow::ensure!(
                        start.elapsed() < Duration::from_secs(5),
                        "Floating controls did not open"
                    );
                    futures_timer::Delay::new(Duration::from_millis(100)).await;
                };
                anyhow::ensure!(
                    opencap_platform::native_window_visible(hwnd),
                    "Floating controls are not visible"
                );
                let region = opencap_platform::window_region(hwnd)?;
                if let CaptureTarget::Region { rect, .. } = region {
                    anyhow::ensure!(
                        rect.width > rect.height * 5 && rect.height <= 250,
                        "Unexpected controls bounds: {rect:?}"
                    );
                }
                recorder.update(cx, |r, cx| {
                    if finish_recording {
                        r.stats.state = RecordingState::Finished;
                    } else {
                        r.config.show_floating_controls = false;
                    }
                    r.sync_floating_controls(cx);
                });
                futures_timer::Delay::new(Duration::from_millis(600)).await;
                anyhow::ensure!(
                    recorder.read_with(cx, |r, _| r.floating.is_none() && r.floating_hwnd == 0),
                    "Floating window handle was retained"
                );
                anyhow::ensure!(
                    !opencap_platform::native_window_visible(hwnd),
                    "Floating controls remain visible"
                );
                #[cfg(windows)]
                anyhow::ensure!(
                    opencap_platform::window_region(hwnd).is_err(),
                    "Native floating window was hidden instead of destroyed"
                );
            }
            Ok(())
        }
        .await;
        let name = if result.is_ok() {
            "floating-lifecycle-pass.txt"
        } else {
            "floating-lifecycle-error.txt"
        };
        let text = result.map_or_else(|error| format!("{error:#}"), |_| "passed".into());
        let _ = std::fs::write(path.join(name), text);
        cx.update(|cx| cx.quit());
    })
    .detach();
}

/// Exercise the actual GPUI list, and record how many different rows it asked
/// to lay out at each position. This is not an FPS or recording benchmark.
pub fn scroll_benchmark(
    main: WindowHandle<gpui::base::Root>,
    entity: Entity<Recorder>,
    cx: &mut App,
) {
    let Some(path) = isolated_dir().filter(|_| std::env::args().any(|a| a == "--ui-scroll-bench"))
    else {
        return;
    };
    cx.spawn(async move |cx| {
        let result = async {
            for _ in 0..20 {
                if entity.read_with(cx, |r, cx| r.transcript_view.read(cx).state.viewport_bounds().size.height > px(0.)) { break; }
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            let count = entity.read_with(cx, |r, _| r.transcript.segments.len());
            anyhow::ensure!(count > 0, "load a transcript with --ui-open first");
            let mut samples = Vec::new();
            for width in [1200., 620.] {
                main.update(cx, |_, window, _| window.resize(size(px(width), px(820.))))?;
                futures_timer::Delay::new(Duration::from_millis(100)).await;
                for index in [0, count / 4, count / 2, count.saturating_sub(1)] {
                    entity.update(cx, |r, cx| {
                        r.transcript_view.update(cx, |view, cx| {
                            view.measured_rows.borrow_mut().clear();
                            view.state.scroll_to(ListOffset { item_ix: index, offset_in_item: px(0.) });
                            cx.notify();
                        });
                    });
                    for _ in 0..10 {
                        futures_timer::Delay::new(Duration::from_millis(100)).await;
                        if entity.read_with(cx, |r, cx| !r.transcript_view.read(cx).measured_rows.borrow().is_empty()) { break; }
                    }
                    let measured = entity.read_with(cx, |r, cx| r.transcript_view.read(cx).measured_rows.borrow().len());
                    anyhow::ensure!(measured > 0 && measured < count.min(100), "list laid out {measured}/{count} rows");
                    samples.push(serde_json::json!({"width":width,"index":index,"distinct_rows_requested":measured}));
                }
            }
            let mut wheel_checks = Vec::new();
            main.update(cx, |_, window, _| window.resize(size(px(1100.), px(760.))))?;
            for transcript_page in [true, false] {
                entity.update(cx, |r, cx| {
                    r.settings = false;
                    r.transcription_tab = transcript_page;
                    r.meeting_page = workspace::MeetingPage::Transcript;
                    if transcript_page {
                        r.page_scroll.set_offset(point(px(0.), px(0.)));
                    } else {
                        r.page_scroll.set_offset(point(px(0.), -r.page_scroll.max_offset().y));
                    }
                    let view = if transcript_page { &r.transcript_view } else { &r.home_detail_transcript };
                    view.update(cx, |view, cx| {
                        view.state.scroll_to(ListOffset { item_ix: 10.min(count - 1), offset_in_item: px(0.) });
                        cx.notify();
                    });
                    cx.notify();
                });
                futures_timer::Delay::new(Duration::from_millis(200)).await;
                entity.update(cx, |r, cx| {
                    if !transcript_page {
                        r.page_scroll.set_offset(point(px(0.), -r.page_scroll.max_offset().y));
                    }
                    cx.notify();
                });
                futures_timer::Delay::new(Duration::from_millis(200)).await;
                let (position, parent_before, row_before) = entity.read_with(cx, |r, cx| {
                    let view = if transcript_page { &r.transcript_view } else { &r.home_detail_transcript };
                    let state = &view.read(cx).state;
                    let bounds = state.viewport_bounds();
                    let top = bounds.top().max(px(160.));
                    let bottom = bounds.bottom().min(px(650.));
                    (point(bounds.center().x, (top + bottom) / 2.), r.page_scroll.offset(), state.logical_scroll_top().item_ix)
                });
                for _ in 0..if transcript_page { 30 } else { 1 } {
                    main.update(cx, |_, window, cx| {
                        window.dispatch_event(PlatformInput::ScrollWheel(ScrollWheelEvent {
                            position, delta: ScrollDelta::Pixels(point(px(0.), if transcript_page { px(240.) } else { px(60.) })), ..Default::default()
                        }), cx);
                    })?;
                    futures_timer::Delay::new(Duration::from_millis(16)).await;
                }
                let (parent_after, row_after) = entity.read_with(cx, |r, cx| (r.page_scroll.offset(), (if transcript_page { &r.transcript_view } else { &r.home_detail_transcript }).read(cx).state.logical_scroll_top().item_ix));
                anyhow::ensure!(row_before > 0 && if transcript_page { row_after == 0 } else { row_after < row_before }, "wheel did not move the transcript: {row_before} -> {row_after}");
                anyhow::ensure!(parent_before == parent_after, "transcript wheel moved outer page: {parent_before:?} -> {parent_after:?}");
                main.update(cx, |_, window, cx| {
                    window.dispatch_event(PlatformInput::ScrollWheel(ScrollWheelEvent {
                        position, delta: ScrollDelta::Pixels(point(px(0.), px(-240.))), ..Default::default()
                    }), cx);
                })?;
                futures_timer::Delay::new(Duration::from_millis(100)).await;
                let down = entity.read_with(cx, |r, cx| (if transcript_page { &r.transcript_view } else { &r.home_detail_transcript }).read(cx).state.logical_scroll_top().item_ix);
                anyhow::ensure!(down > row_after && entity.read_with(cx, |r, _| r.page_scroll.offset()) == parent_before, "downward transcript wheel escaped its viewport");
                wheel_checks.push(serde_json::json!({"page": if transcript_page {"transcript"} else {"live_text"}, "row_before":row_before,"row_after_up":row_after,"row_after_down":down,"parent_unchanged":true}));
            }
            std::fs::write(path.join("scroll-benchmark.json"), serde_json::to_vec_pretty(&serde_json::json!({"passed":true,"source_rows":count,"samples":samples,"wheel_checks":wheel_checks,"definition":"actual wheel containment and distinct row layout requests; not FPS"}))?)?;
            Ok::<(), anyhow::Error>(())
        }.await;
        if let Err(error) = result { let _ = std::fs::write(path.join("scroll-benchmark-error.txt"), format!("{error:#}")); }
    }).detach();
}
struct Sample {
    index: usize,
}
impl Render for Sample {
    fn render(&mut self, _: &mut Window, _: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .p_5()
            .bg(rgb([0x133047, 0x363029, 0x253c30, 0x352741][self.index % 4]))
            .text_color(rgb(0xffffff))
            .font_family(UI_FONT)
            .flex()
            .flex_col()
            .gap_3()
            .child(
                div()
                    .text_2xl()
                    .child(format!("窗口预览样本 {}", self.index + 1)),
            )
            .child("这是真实窗口内容 · 中文 / Aa 0123456789")
            .children((0..6).map(|i| {
                div()
                    .h(px(20.))
                    .w(px(150. + i as f32 * 25.))
                    .bg(rgb(0x7097af))
            }))
    }
}
async fn shot(hwnd: isize, path: PathBuf) -> Result<()> {
    shot_target(
        CaptureTarget::Window(opencap_platform::capture_window_id(hwnd)),
        path,
    )
    .await
}
async fn shot_target(target: CaptureTarget, path: PathBuf) -> Result<()> {
    if std::env::args().any(|arg| arg == "--ui-skip-capture") {
        // Screen recording permission is bound to the signed binary; a rebuilt
        // dev binary may need a fresh system grant. Backend/UI assertions can
        // still run without producing snapshot videos.
        return Ok(());
    }
    let (tx, rx) = crossbeam_channel::bounded(1);
    std::thread::spawn(move || {
        let result = (|| -> Result<()> {
            let config = RecordingConfig {
                target,
                output_dir: path,
                encoder: Some("libx264".into()),
                codec: Codec::H264,
                system_audio: false,
                microphone: false,
                exclude_app: false,
                quality: 18,
                ..Default::default()
            };
            let mut session = RecordingSession::start(config)?;
            let deadline = std::time::Instant::now();
            while session.stats().state == RecordingState::Starting
                && deadline.elapsed() < Duration::from_secs(15)
            {
                std::thread::sleep(Duration::from_millis(100));
            }
            anyhow::ensure!(
                session.stats().state == RecordingState::Recording,
                "Snapshot capture failed: {:?}",
                session.stats().error
            );
            std::thread::sleep(Duration::from_millis(600));
            session.command(RecordingCommand::Stop);
            session.join();
            anyhow::ensure!(
                session.stats().state == RecordingState::Finished,
                "Snapshot failed"
            );
            Ok(())
        })();
        let _ = tx.send(result);
    });
    loop {
        match rx.try_recv() {
            Ok(result) => return result,
            Err(crossbeam_channel::TryRecvError::Disconnected) => {
                anyhow::bail!("Snapshot worker exited")
            }
            Err(_) => futures_timer::Delay::new(Duration::from_millis(100)).await,
        }
    }
}
pub fn run(
    main: WindowHandle<gpui::base::Root>,
    recorder: Entity<Recorder>,
    path: PathBuf,
    cx: &mut App,
) {
    #[cfg(any(windows, target_os = "linux"))]
    let exercise_microphone = true;
    #[cfg(target_os = "macos")]
    let exercise_microphone = opencap_platform::microphone_permission_granted();
    // Capture only our synthetic sample windows when validating recording
    // controls; an opt-in muted run never opens microphone/system input.
    let exercise_audio = !std::env::args().any(|arg| arg == "--ui-muted");
    let exercise_microphone = exercise_microphone && exercise_audio;
    let mut sources = Vec::new();
    let mut sample_windows = Vec::new();
    for index in 0..23 {
        let window = cx
            .open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(Bounds::new(
                        point(
                            px(40. + (index % 4) as f32 * 35.),
                            px(60. + (index % 4) as f32 * 35.),
                        ),
                        size(px(380.), px(270.)),
                    ))),
                    titlebar: Some(TitlebarOptions {
                        title: Some(format!("OpenCap UI sample {}", index + 1).into()),
                        ..Default::default()
                    }),
                    focus: false,
                    ..Default::default()
                },
                |_, cx| cx.new(|_| Sample { index }),
            )
            .unwrap();
        let hwnd = window.update(cx, |_, w, _| native_handle(w)).unwrap();
        sample_windows.push(window);
        sources.push(TargetInfo {
            target: CaptureTarget::Window(opencap_platform::capture_window_id(hwnd)),
            name: format!("预览样本 {}", index + 1),
            width: 380,
            height: 270,
        });
    }
    main.update(cx, |_, w, _| w.activate_window()).unwrap();
    cx.spawn(async move |cx| {
        let result: Result<()> = async {
            std::fs::create_dir_all(&path)?;
            futures_timer::Delay::new(Duration::from_secs(1)).await;
            let hwnd = recorder.read_with(cx,|r,_|r.hwnd);
            shot(hwnd,path.join("01-main")).await?;
            recorder.update(cx,|r,cx| {
                r.mode=1; r.targets=sources.clone(); r.choosing_target=true;
                r.config.target=sources[0].target.clone();
                for source in &sources { if let CaptureTarget::Window(id)=source.target {
                    r.previews.insert(id,Rc::new(opencap_platform::WindowPreview::new(hwnd,id).unwrap()));
                }}
                cx.notify();
            });
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            shot(hwnd,path.join("02-previews")).await?;
            main.update(cx, |_,w,_| { w.zoom_window(); })?;
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            let wide_columns = main.update(cx,|_,w,_| widgets::target_columns(ui::content_width(f32::from(w.viewport_size().width))-40.))?;
            anyhow::ensure!(wide_columns > 2,"Maximized picker is still limited to two columns");
            shot(hwnd,path.join("02b-maximized-23-targets")).await?;
            main.update(cx,|_,w,_| { w.zoom_window(); })?;
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            main.update(cx,|_,w,cx| { w.resize(size(px(620.),px(700.))); recorder.update(cx,|r,cx| { r.page_scroll.set_offset(point(px(0.),px(0.))); cx.notify(); }); })?;
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            shot(hwnd,path.join("02c-narrow-targets")).await?;
            recorder.update(cx,|r,cx| { r.page_scroll.scroll_to_bottom(); cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            shot(hwnd,path.join("02d-last-target")).await?;
            recorder.update(cx,|r,cx| { r.targets_expanded=false; r.page_scroll.set_offset(point(px(0.),px(0.))); r.target_scroll.set_offset(point(px(0.),px(-170.))); cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            shot(hwnd,path.join("03-scrolled-previews")).await?;
            main.update(cx,|_,w,cx| { w.resize(size(px(620.),px(480.))); recorder.update(cx,|r,cx| { r.close_targets(); r.settings=true; r.settings_page=settings::SettingsPage::Recording; cx.notify(); }); })?;
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            recorder.update(cx,|r,cx| { r.page_scroll.scroll_to_bottom(); cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            shot(hwnd,path.join("04-small-settings")).await?;
            main.update(cx,|_,w,cx| { w.resize(size(px(960.),px(850.))); recorder.update(cx,|r,cx| { r.settings=false; r.page_scroll.set_offset(point(px(0.),px(0.))); r.config.target=sources[0].target.clone(); r.config.border_mode=BorderMode::Always; r.toggle_record(cx); }); })?;
            let start=std::time::Instant::now();
            loop {
                let state=recorder.read_with(cx,|r,_|r.stats.state);
                if state==RecordingState::Recording {break;}
                anyhow::ensure!(state!=RecordingState::Failed && start.elapsed()<Duration::from_secs(20),"UI start failed");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.floating.is_none() && r.floating_hwnd==0),"Disabled floating controls created a window");
            recorder.update(cx,|r,cx| { r.config.show_floating_controls=true; r.sync_floating_controls(cx); });
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            let float_hwnd=recorder.read_with(cx,|r,_|r.floating_hwnd);
            anyhow::ensure!(float_hwnd!=0 && opencap_platform::native_window_visible(float_hwnd),"Enabled floating controls were not shown");
            let region = opencap_platform::window_region(float_hwnd)?;
            if let CaptureTarget::Region { rect, .. } = region { anyhow::ensure!(rect.width > rect.height * 5 && rect.height <= 250,"Toolbar has incorrect size: {rect:?}"); }
            recorder.update(cx,|r,cx| { r.config.show_floating_controls=false; r.sync_floating_controls(cx); });
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.floating.is_none() && r.floating_hwnd==0),"Disabled floating controls were not destroyed");
            anyhow::ensure!(!opencap_platform::native_window_visible(float_hwnd),"Floating controls remained visible after disabling");
            recorder.update(cx,|r,cx| {
                if exercise_audio { r.toggle_audio(AudioKind::System); }
                if exercise_microphone { r.toggle_audio(AudioKind::Microphone); }
                cx.notify();
            });
            futures_timer::Delay::new(Duration::from_secs(2)).await;
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.preview_image.is_some() && r.preview_pts>0),"Recording preview did not receive encoder frames");
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.indicator.as_ref().is_some_and(|i|i.visible())),"Always-on border did not appear");
            sample_windows[0].update(cx, |_,w,_|w.minimize_window())?;
            futures_timer::Delay::new(Duration::from_millis(600)).await;
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.indicator.as_ref().is_none_or(|i|!i.visible())),"Border remained after minimizing target");
            sample_windows[0].update(cx, |_,w,_|w.activate_window())?;
            main.update(cx,|_,w,_|w.activate_window())?;
            recorder.update(cx,|r,cx| { r.config.border_mode=BorderMode::OnStart; r.boundary_started=Some(std::time::Instant::now()-Duration::from_secs(4)); r.sync_indicator(); cx.notify(); });
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.indicator.is_none()),"Timed border remained after timeout");
            recorder.update(cx,|r,cx| { r.config.border_mode=BorderMode::Never; r.sync_indicator(); cx.notify(); });
            anyhow::ensure!(recorder.read_with(cx,|r,_|r.indicator.is_none()),"Disabled border remained");
            recorder.update(cx,|r,cx| { r.toggle_pause(); cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(500)).await;
            recorder.update(cx,|r,cx| { r.choose_device(AudioKind::System,r.devices.iter().find(|d|d.kind==AudioKind::System).map(|d|d.id.clone())); if exercise_microphone { r.toggle_audio(AudioKind::Microphone); } cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            recorder.update(cx,|r,cx| { r.toggle_pause(); cx.notify(); });
            futures_timer::Delay::new(Duration::from_secs(1)).await;
            // Do not run a second capture while recording. Capture the paused UI after stopping.
            recorder.update(cx,|r,cx| r.toggle_record(cx));
            let stop=std::time::Instant::now();
            loop {
                let state=recorder.read_with(cx,|r,_|r.stats.state);
                if state==RecordingState::Finished {break;}
                anyhow::ensure!(state!=RecordingState::Failed && stop.elapsed()<Duration::from_secs(15),"UI stop failed");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            // The post-stop scan is asynchronous. Wait for it instead of
            // snapshotting a momentarily empty meeting list.
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            let scan_wait=std::time::Instant::now();
            loop {
                let ready=recorder.read_with(cx,|r,_|r.meeting_scan.is_none() && !r.meetings.is_empty());
                if ready {break;}
                anyhow::ensure!(scan_wait.elapsed()<Duration::from_secs(5),"Meeting list did not list the finished recording");
                futures_timer::Delay::new(Duration::from_millis(100)).await;
            }
            shot(hwnd,path.join("05-finished")).await?;
            recorder.update(cx,|r,cx| { r.audio_picker=Some(AudioKind::System); r.page_scroll.set_offset(point(px(0.),px(-190.))); cx.notify(); });
            futures_timer::Delay::new(Duration::from_millis(300)).await;
            shot(hwnd,path.join("06-audio-picker")).await?;
            // Optional preloaded real meeting: exercise the library, transcript,
            // internal player seek and search against an actual recording.
            let real = recorder.read_with(cx,|r,_| r.meetings.iter()
                .find(|m| m.reviewable())
                .map(|m| m.base.clone()));
            if let Some(base)=real {
                // The two-pane review layout needs a wide window; the narrow
                // layout uses tabs and would hide the media pane.
                main.update(cx,|_,w,_| w.resize(size(px(1400.),px(900.))))?;
                futures_timer::Delay::new(Duration::from_millis(400)).await;
                recorder.update(cx,|r,cx| r.open_library_meeting_for_review(&base,cx));
                let open_start=std::time::Instant::now();
                loop {
                    let ready=recorder.read_with(cx,|r,_| r.transcript_output.as_ref()==Some(&base)
                        && r.player_snapshot.as_ref().is_some_and(|s| s.source_verified && s.duration_ms.is_some()));
                    if ready {break;}
                    if open_start.elapsed()>Duration::from_secs(25) {
                        let debug=recorder.read_with(cx,|r,_| serde_json::json!({
                            "transcript_output":r.transcript_output,
                            "source":r.transcript.source,
                            "message":r.message,
                            "status":r.transcription_status,
                            "player":r.player_snapshot.as_ref().map(|s| serde_json::json!({
                                "state":format!("{:?}",s.state), "verified":s.source_verified, "duration":s.duration_ms,
                                "error":s.error, "video_error":s.video_error
                            })),
                            "meetings":r.meetings.len(),
                        }));
                        let _=std::fs::write(path.join("ui-smoke-debug.json"),serde_json::to_vec_pretty(&debug)?);
                    }
                    anyhow::ensure!(open_start.elapsed()<Duration::from_secs(30),"Real meeting/player did not open");
                    futures_timer::Delay::new(Duration::from_millis(100)).await;
                }
                let duration=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().and_then(|s| s.duration_ms)).unwrap_or(0);
                anyhow::ensure!(duration>60_000,"Player duration not read from real media");
                // Waveform generation decodes the whole real media in the
                // background; wait for it instead of snapshotting a placeholder.
                let wave_start=std::time::Instant::now();
                loop {
                    if recorder.read_with(cx,|r,_| r.player_waveform.is_some()) {break;}
                    anyhow::ensure!(wave_start.elapsed()<Duration::from_secs(60),"Waveform did not finish for real media");
                    futures_timer::Delay::new(Duration::from_millis(200)).await;
                }
                recorder.update(cx,|r,_| { r.send_player(opencap_media::PlaybackCommand::SetVolume(0.0)); r.send_player(opencap_media::PlaybackCommand::Play); });
                futures_timer::Delay::new(Duration::from_millis(1500)).await;
                let position=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().map(|s| s.position_ms)).unwrap_or(0);
                anyhow::ensure!(position>300,"Player position did not advance: {position}");
                let target=duration.saturating_mul(2)/3;
                recorder.update(cx,|r,cx| r.seek_player_from_segment(target,cx));
                futures_timer::Delay::new(Duration::from_millis(1200)).await;
                let after=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().map(|s| s.position_ms)).unwrap_or(0);
                anyhow::ensure!(after.abs_diff(target)<5_000,"Seek did not reach target: target={target} actual={after}");
                // Rapid successive seeks exercise decoder/generation flushing on
                // real media; only the last target may remain.
                recorder.update(cx,|r,cx| {
                    r.seek_player_from_segment(120_000,cx);
                    r.seek_player_from_segment(30_000,cx);
                    r.seek_player_from_segment(target,cx);
                });
                futures_timer::Delay::new(Duration::from_millis(2000)).await;
                let rapid=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().map(|s| s.position_ms)).unwrap_or(0);
                anyhow::ensure!(rapid.abs_diff(target)<8_000,"Rapid seeks left a stale position: target={target} actual={rapid}");
                // A-B loop: after starting just before the range end, playback
                // must wrap to the start instead of advancing past the range.
                let start=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().and_then(|s| s.duration_ms)).unwrap_or(0)/5;
                let range=opencap_media::PlaybackRange::new(start,start+2_000,true).unwrap();
                recorder.update(cx,|r,_| {
                    r.send_player(opencap_media::PlaybackCommand::PlayRange(range));
                });
                futures_timer::Delay::new(Duration::from_millis(2500)).await;
                let looped=recorder.read_with(cx,|r,_| r.player_snapshot.as_ref().map(|s| s.position_ms)).unwrap_or(0);
                anyhow::ensure!((start..start+2_000).contains(&looped),
                    "A-B loop did not wrap: start={start} actual={looped}");
                recorder.update(cx,|r,_| r.send_player(opencap_media::PlaybackCommand::SetRange(None)));
                shot(hwnd,path.join("08-player-seek")).await?;
                recorder.update(cx,|r,_| { r.send_player(opencap_media::PlaybackCommand::Pause); });
                // Search the real transcript with a short Chinese word so the
                // instr fallback (not just trigram FTS) is exercised.
                recorder.update(cx,|r,_| r.start_meeting_search("对账".into()));
                let search_start=std::time::Instant::now();
                loop {
                    let ready=recorder.read_with(cx,|r,_| r.meeting_search_task.is_none() && r.meeting_search_result.is_some());
                    if ready {break;}
                    anyhow::ensure!(search_start.elapsed()<Duration::from_secs(20),"Real meeting search did not finish");
                    futures_timer::Delay::new(Duration::from_millis(100)).await;
                }
                let total=recorder.read_with(cx,|r,_| r.meeting_search_result.as_ref().map(|r| r.total)).unwrap_or(0);
                anyhow::ensure!(total>0,"Short Chinese search found no hits in real transcript");
                // Show the results in the library instead of leaving the
                // transcript page in front of them.
                recorder.update(cx,|r,cx| {
                    r.meeting_page=workspace::MeetingPage::Library;
                    r.transcription_tab=true;
                    r.settings=false;
                    cx.notify();
                });
                futures_timer::Delay::new(Duration::from_millis(400)).await;
                shot(hwnd,path.join("09-search")).await?;
            }
            if std::env::args().any(|arg| arg == "--ui-readme-shots") {
                recorder.update(cx,|r,cx| {
                    r.settings=true;
                    r.transcription_tab=false;
                    r.settings_page=settings::SettingsPage::Ai;
                    cx.notify();
                });
                futures_timer::Delay::new(Duration::from_millis(400)).await;
                shot(hwnd,path.join("10-settings-ai")).await?;
                for (page,name) in [
                    (settings::SettingsPage::Recognition,"11-settings-recognition"),
                    (settings::SettingsPage::Templates,"12-settings-template"),
                    (settings::SettingsPage::Recording,"13-settings-recording"),
                ] {
                    recorder.update(cx,|r,cx| { r.settings_page=page; cx.notify(); });
                    futures_timer::Delay::new(Duration::from_millis(300)).await;
                    shot(hwnd,path.join(name)).await?;
                }
                recorder.update(cx,|r,cx| {
                    r.settings=false;
                    r.transcription_tab=true;
                    r.meeting_page=workspace::MeetingPage::Library;
                    cx.notify();
                });
                futures_timer::Delay::new(Duration::from_millis(400)).await;
                shot(hwnd,path.join("14-library-grouped")).await?;
            }
            let stats=recorder.read_with(cx,|r,_|r.stats.clone());
            std::fs::write(path.join("ui-smoke.json"),serde_json::to_vec_pretty(&serde_json::json!({"passed":true,"stats":stats,"audio_exercised":exercise_audio,"microphone_exercised":exercise_microphone,"maximized_columns":wide_columns,"real_meeting_exercised":recorder.read_with(cx,|r,_|r.transcript_output.is_some()),"scenarios":["23 real native-window previews","responsive expanded grid and last target","compact scrolling","small-window settings","live encoder preview","minimized target hides border","timed and disabled borders","UI start/pause/resume/stop","live audio and device switch","real meeting open, player seek, short-word search"]}))?)?;
            Ok(())
        }.await;
        if let Err(e)=result { let _=std::fs::write(path.join("ui-smoke-error.txt"),format!("{e:#}")); }
        cx.update(|cx|cx.quit());
    }).detach();
}
