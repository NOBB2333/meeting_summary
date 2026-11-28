use ffmpeg_next as ff;
use opencap_core::{AudioChunk, AudioKind, Codec, RecordingConfig, VideoFrame};
use opencap_media::{MediaWriter, merge_capture_fragments, recover_recording};
use std::path::PathBuf;

struct Fixture(PathBuf);
impl Fixture {
    fn new() -> Self {
        let path = std::env::temp_dir().join(format!(
            "opencap-mux-test-{}",
            opencap_core::new_stable_id()
        ));
        std::fs::create_dir(&path).unwrap();
        Self(path)
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        if self.0.parent() == Some(std::env::temp_dir().as_path())
            && self
                .0
                .file_name()
                .is_some_and(|s| s.to_string_lossy().starts_with("opencap-mux-test-"))
        {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
}

fn frame(pts_us: i64, value: u8) -> VideoFrame {
    let mut pixels = vec![value; 64 * 64 * 4];
    for alpha in pixels.iter_mut().skip(3).step_by(4) {
        *alpha = 255;
    }
    VideoFrame {
        width: 64,
        height: 64,
        stride: 64 * 4,
        pts_us,
        data: VideoFrame::copy_pixels(&pixels),
    }
}

#[test]
fn merged_fragments_keep_audio_and_black_video_intervals() {
    let fixture = Fixture::new();
    let base = fixture.0.join("synthetic");
    let video = base.with_extension("partial.mp4");
    let audio = base.with_extension("partial.m4a");
    let output = base.with_extension("mp4");
    let config = RecordingConfig {
        encoder: Some("libx264".into()),
        codec: Codec::H264,
        max_fps: 10,
        system_audio: false,
        microphone: false,
        reserve_audio_track: false,
        ..RecordingConfig::default()
    };
    let mut picture = MediaWriter::new(&video, 64, 64, &config).unwrap();
    for (second, value) in [(0, 0), (1, 255), (2, 0), (3, 255)] {
        picture.video(&frame(second * 1_000_000, value)).unwrap();
    }
    picture.finish(4_000_000).unwrap();
    let audio_config = RecordingConfig {
        audio_only: true,
        system_audio: true,
        ..config
    };
    let mut sound = MediaWriter::new_audio(&audio, &audio_config).unwrap();
    for chunk in 0..40 {
        let samples = (0..4800)
            .flat_map(|index| {
                let sample = (((chunk * 4800 + index) as f32 * 440.0 * std::f32::consts::TAU)
                    / 48_000.0)
                    .sin()
                    * 0.45;
                [sample, sample]
            })
            .collect();
        sound.audio(AudioChunk {
            kind: AudioKind::System,
            pts_us: chunk * 100_000,
            generation: 0,
            samples,
        });
        sound.audio_until((chunk + 1) * 100_000, false).unwrap();
    }
    sound.finish(4_000_000).unwrap();
    std::fs::write(
        base.with_extension("capture-split.json"),
        serde_json::json!({
            "version": 1,
            "video": video.file_name().unwrap().to_str().unwrap(),
            "audio": audio.file_name().unwrap().to_str().unwrap()
        })
        .to_string(),
    )
    .unwrap();
    assert_eq!(opencap_core::recoverable_recordings(&fixture.0).len(), 1);
    recover_recording(&video, &output).unwrap();
    assert!(
        merge_capture_fragments(&video, &audio, &output).is_err(),
        "never overwrite a finished recording"
    );
    let info = opencap_media::inspect_output(&output).unwrap();
    let streams = info["streams"].as_array().unwrap();
    let picture = streams
        .iter()
        .find(|stream| stream["codec"] == "h264")
        .unwrap();
    let sound = streams
        .iter()
        .find(|stream| stream["codec"] == "aac")
        .unwrap();
    assert!(
        (picture["duration_seconds"].as_f64().unwrap() - 4.0).abs() < 0.1,
        "{info}"
    );
    assert!(
        (sound["duration_seconds"].as_f64().unwrap() - 4.0).abs() < 0.1,
        "{info}"
    );

    let mut input = ff::format::input(&output).unwrap();
    let stream = input.streams().best(ff::media::Type::Video).unwrap();
    let index = stream.index();
    let mut decoder = ff::codec::context::Context::from_parameters(stream.parameters())
        .unwrap()
        .decoder()
        .video()
        .unwrap();
    let mut brightness = Vec::new();
    for (stream, packet) in input.packets() {
        if stream.index() != index {
            continue;
        }
        decoder.send_packet(&packet).unwrap();
        let mut decoded = ff::frame::Video::empty();
        while decoder.receive_frame(&mut decoded).is_ok() {
            brightness.push(decoded.data(0)[0]);
        }
    }
    decoder.send_eof().unwrap();
    let mut decoded = ff::frame::Video::empty();
    while decoder.receive_frame(&mut decoded).is_ok() {
        brightness.push(decoded.data(0)[0]);
    }
    assert_eq!(brightness.len(), 4, "{brightness:?}");
    assert!(
        brightness[0] < 30 && brightness[1] > 200 && brightness[2] < 30 && brightness[3] > 200,
        "{brightness:?}"
    );

    let mut input = ff::format::input(&output).unwrap();
    let stream = input.streams().best(ff::media::Type::Audio).unwrap();
    let index = stream.index();
    let mut decoder = ff::codec::context::Context::from_parameters(stream.parameters())
        .unwrap()
        .decoder()
        .audio()
        .unwrap();
    let mut decoded_samples = Vec::new();
    for (stream, packet) in input.packets() {
        if stream.index() != index {
            continue;
        }
        decoder.send_packet(&packet).unwrap();
        let mut decoded = ff::frame::Audio::empty();
        while decoder.receive_frame(&mut decoded).is_ok() {
            decoded_samples.extend_from_slice(decoded.plane::<f32>(0));
        }
    }
    assert!(decoded_samples.len() >= 3 * 48_000);
    for block in decoded_samples.chunks(24_000).take(7).skip(1) {
        let rms =
            (block.iter().map(|sample| sample * sample).sum::<f32>() / block.len() as f32).sqrt();
        assert!(rms > 0.2, "audio was silent at a switch boundary: {rms}");
    }
}
