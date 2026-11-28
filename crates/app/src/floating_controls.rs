//! Create recording controls only while they are needed, and destroy the native
//! window after use. Keeping a hidden, pre-created Windows window could leave a
//! translucent frame on the desktop even after its visible state was cleared.
use super::*;
use std::{cell::Cell, rc::Rc};

fn controls_needed(enabled: bool, state: RecordingState, quitting: bool) -> bool {
    enabled
        && !quitting
        && matches!(
            state,
            RecordingState::Recording | RecordingState::Paused | RecordingState::Stopping
        )
}

impl Recorder {
    pub(super) fn sync_floating_controls(&mut self, cx: &mut Context<Self>) {
        let weak = cx.entity().downgrade();
        // Opening a GPUI window draws its first frame synchronously. Defer until
        // Recorder is no longer borrowed, because Floating::render reads it.
        cx.defer(move |cx| {
            let Some(recorder) = weak.upgrade() else {
                return;
            };
            let (needed, existing, main_window, owner, exclude) = {
                let recorder = recorder.read(cx);
                (
                    controls_needed(
                        recorder.config.show_floating_controls,
                        recorder.stats.state,
                        recorder.quit_pending,
                    ),
                    recorder.floating,
                    recorder.main_window,
                    recorder.hwnd,
                    recorder.config.exclude_app,
                )
            };
            if !needed {
                if let Some(window) = existing {
                    recorder.update(cx, |recorder, _| {
                        recorder.floating = None;
                        recorder.floating_hwnd = 0;
                    });
                    if let Err(error) = window.update(cx, |_, window, _| window.remove_window()) {
                        log::debug!("Floating controls already closed: {error:#}");
                    }
                }
                return;
            }
            if existing.is_some() {
                return;
            }

            let display = main_window
                .update(cx, |_, window, cx| window.display(cx))
                .ok()
                .flatten()
                .or_else(|| cx.primary_display());
            let toolbar_size = size(px(660.), px(66.));
            let display_id = display.as_ref().map(|display| display.id());
            let bounds = if let Some(display) = display {
                let work = display.visible_bounds();
                let toolbar_size = toolbar_size.min(&work.size);
                let left = (work.size.width - toolbar_size.width) / 2.;
                let bottom = work.size.height - toolbar_size.height - px(20.);
                Bounds::new(
                    point(
                        work.origin.x + left,
                        work.origin.y + if bottom > px(0.) { bottom } else { px(0.) },
                    ),
                    toolbar_size,
                )
            } else {
                Bounds::centered(None, toolbar_size, cx)
            };

            let native = Rc::new(Cell::new(0));
            let native_out = native.clone();
            let close_recorder = weak.clone();
            let result = cx.open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(bounds)),
                    display_id,
                    titlebar: None,
                    // On Windows GPUI's popup is a topmost tool window. Its
                    // initial placement is applied by GPUI, without a separate
                    // cross-thread SetWindowPos on a hidden window.
                    kind: if cfg!(windows) {
                        WindowKind::PopUp
                    } else {
                        WindowKind::Floating
                    },
                    show: true,
                    focus: false,
                    is_resizable: false,
                    is_minimizable: false,
                    ..Default::default()
                },
                move |window, cx| {
                    let hwnd = native_handle(window);
                    native_out.set(hwnd);
                    if let Err(error) = opencap_platform::set_capture_exclusion(hwnd, exclude) {
                        log::warn!("Could not set floating controls capture exclusion: {error:#}");
                    }
                    window.on_window_should_close(cx, move |_, cx| {
                        if let Some(recorder) = close_recorder.upgrade() {
                            recorder.update(cx, |recorder, cx| {
                                recorder.floating = None;
                                recorder.floating_hwnd = 0;
                                recorder.config.show_floating_controls = false;
                                recorder.save();
                                cx.notify();
                            });
                        }
                        true
                    });
                    let floating = cx.new(|_| Floating { recorder: weak });
                    cx.new(|cx| gpui::base::Root::new(floating, window, cx))
                },
            );
            match result {
                Ok(window) => {
                    let hwnd = native.get();
                    #[cfg(not(windows))]
                    if let Err(error) = opencap_platform::configure_floating_controls(hwnd, owner) {
                        log::warn!("Could not configure floating controls: {error:#}");
                    }
                    #[cfg(windows)]
                    let _ = owner;
                    recorder.update(cx, |recorder, _| {
                        recorder.floating = Some(window);
                        recorder.floating_hwnd = hwnd;
                    });
                }
                Err(error) => recorder.update(cx, |recorder, cx| {
                    recorder.message = format!("无法打开悬浮控制条：{error:#}");
                    cx.notify();
                }),
            }
        });
    }
}

#[cfg(test)]
mod tests {
    use super::controls_needed;
    use opencap_core::RecordingState;

    #[test]
    fn floating_controls_exist_only_when_enabled_during_recording() {
        for state in [
            RecordingState::Recording,
            RecordingState::Paused,
            RecordingState::Stopping,
        ] {
            assert!(controls_needed(true, state, false));
            assert!(!controls_needed(false, state, false));
            assert!(!controls_needed(true, state, true));
        }
        for state in [
            RecordingState::Starting,
            RecordingState::Finished,
            RecordingState::Failed,
        ] {
            assert!(!controls_needed(true, state, false));
        }
    }
}
