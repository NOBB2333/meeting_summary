//! The tray and window icons are authored as two JPEGs next to the source.
//!
//! Windows still needs an `.ico` resource to give the executable a file icon, so the
//! multi-size icon is generated here during the build instead of being checked in.
//! Replace `resources/opencap-idle.jpg` or `resources/opencap-recording.jpg` and rebuild;
//! there is no `.ico` to keep in sync.

#[cfg(windows)]
use std::path::{Path, PathBuf};

/// Size ladder handed to Windows. It covers the tray at 100-250% scaling plus the
/// window and taskbar icons, so the shell never has to scale a mismatched frame.
#[cfg(windows)]
const SIZES: [u32; 8] = [16, 20, 24, 32, 40, 48, 64, 128];
/// Frames at or above this size are stored as PNG to keep the resource small.
#[cfg(windows)]
const PNG_FROM: u32 = 128;

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    generate_bundle_icons();
    if let Ok(dir) = std::env::var("DEP_OPENCAP_NATIVE_LIB_DIR") {
        println!("cargo:rustc-link-arg=-Wl,-rpath,{dir}");
        println!("cargo:rustc-link-arg=-Wl,-rpath,@executable_path/../Frameworks");
        let plist = std::path::Path::new(&std::env::var("CARGO_MANIFEST_DIR").unwrap())
            .join("resources/Info.plist");
        println!("cargo:rerun-if-changed={}", plist.display());
        println!(
            "cargo:rustc-link-arg=-Wl,-sectcreate,__TEXT,__info_plist,{}",
            plist.display()
        );
    }
    #[cfg(windows)]
    {
        // The UI harness synchronously drives layout inside its async callback.
        // Debug GPUI layouts need more stack than the MSVC executable default.
        if std::env::var_os("CARGO_FEATURE_UI_SMOKE").is_some() {
            println!("cargo:rustc-link-arg=/STACK:16777216");
        }
        let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
        let out = PathBuf::from(std::env::var("OUT_DIR").unwrap());
        let sources = [
            (101u32, manifest.join("resources/opencap-idle.jpg")),
            (102u32, manifest.join("resources/opencap-recording.jpg")),
        ];
        let mut rc = String::new();
        for (id, source) in sources {
            println!("cargo:rerun-if-changed={}", source.display());
            let icon = out.join(format!(
                "{}.ico",
                source.file_stem().unwrap().to_string_lossy()
            ));
            let bytes = scaled_icon(&source)
                .unwrap_or_else(|e| panic!("generating an icon from {}: {e}", source.display()));
            std::fs::write(&icon, bytes).unwrap();
            // rc.exe treats backslashes inside a quoted path as escapes, so hand it
            // forward slashes.
            let icon = icon.display().to_string().replace('\\', "/");
            rc.push_str(&format!("{id} ICON \"{icon}\"\n"));
        }
        let rc_path = out.join("opencap.rc");
        std::fs::write(&rc_path, rc).unwrap();
        embed_resource::compile(&rc_path, embed_resource::NONE)
            .manifest_optional()
            .unwrap();
    }
}

/// Package assets are generated from the same authored images as Windows.
/// ICNS containers use PNG representations; no platform image tool is required.
fn generate_bundle_icons() {
    use image::ImageEncoder;
    use std::path::PathBuf;
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").unwrap());
    let out = PathBuf::from(std::env::var("OUT_DIR").unwrap());
    let assets = out.ancestors().nth(3).unwrap().join("opencap-assets");
    std::fs::create_dir_all(&assets).unwrap();
    for (source, name) in [
        ("opencap-idle.jpg", "OpenCap"),
        ("opencap-recording.jpg", "OpenCap-recording"),
    ] {
        let path = manifest.join("resources").join(source);
        println!("cargo:rerun-if-changed={}", path.display());
        let image = image::open(&path).unwrap();
        let mut entries = Vec::new();
        for (tag, size) in [
            (b"icp4", 16),
            (b"icp5", 32),
            (b"icp6", 64),
            (b"ic07", 128),
            (b"ic08", 256),
            (b"ic09", 512),
            (b"ic10", 1024),
        ] {
            let rgba = macos_rounded_icon(&image, size);
            let mut png = Vec::new();
            image::codecs::png::PngEncoder::new(&mut png)
                .write_image(rgba.as_raw(), size, size, image::ExtendedColorType::Rgba8)
                .unwrap();
            if size == 512 {
                std::fs::write(assets.join(format!("{name}.png")), &png).unwrap();
            }
            entries.extend_from_slice(tag);
            entries.extend_from_slice(&((png.len() + 8) as u32).to_be_bytes());
            entries.extend_from_slice(&png);
        }
        let mut icns = b"icns".to_vec();
        icns.extend_from_slice(&((entries.len() + 8) as u32).to_be_bytes());
        icns.extend_from_slice(&entries);
        std::fs::write(assets.join(format!("{name}.icns")), icns).unwrap();
    }
}

/// macOS app icons live on a rounded-square grid. The authored JPEG is
/// opaque and square, so a raw resize puts square corners in the Dock after
/// `NSApp.applicationIconImage` is replaced at launch. Keep the artwork inset
/// on a transparent canvas and clip it to a rounded square; Windows keeps the
/// original square ICO treatment.
fn macos_rounded_icon(source: &image::DynamicImage, size: u32) -> image::RgbaImage {
    const INSET: f32 = 0.098;
    const RADIUS: f32 = 0.225;
    let canvas = image::RgbaImage::from_pixel(size, size, image::Rgba([0, 0, 0, 0]));
    let inset = (size as f32 * INSET).round() as u32;
    let content = size.saturating_sub(inset.saturating_mul(2));
    if content == 0 {
        return canvas;
    }
    let art = source
        .resize_to_fill(content, content, image::imageops::FilterType::Lanczos3)
        .to_rgba8();
    let radius = (content as f32 * RADIUS).clamp(0.0, content as f32 / 2.0);
    let half = content as f32 / 2.0;
    let edge = 1.0f32;
    let mut out = canvas;
    for y in 0..content {
        for x in 0..content {
            let px = x as f32 + 0.5 - half;
            let py = y as f32 + 0.5 - half;
            let qx = px.abs() - (half - radius);
            let qy = py.abs() - (half - radius);
            let outside = qx.max(0.0).hypot(qy.max(0.0));
            let distance = outside + qx.max(qy).min(0.0) - radius;
            // One-pixel antialiased edge; transparent outside the squircle.
            let alpha = ((0.5 - distance / edge).clamp(0.0, 1.0) * 255.0) as u8;
            if alpha == 0 {
                continue;
            }
            let pixel = art.get_pixel(x, y);
            let a = (u16::from(pixel[3]) * u16::from(alpha) / 255) as u8;
            out.put_pixel(
                inset + x,
                inset + y,
                image::Rgba([pixel[0], pixel[1], pixel[2], a]),
            );
        }
    }
    out
}

#[cfg(windows)]
fn scaled_icon(source: &Path) -> Result<Vec<u8>, String> {
    let image = image::open(source).map_err(|e| e.to_string())?;
    let limit = image.width().min(image.height());
    let mut frames = Vec::new();
    for size in SIZES.into_iter().filter(|size| *size <= limit) {
        // resize_to_fill keeps the aspect ratio and centre-crops a non-square source
        // instead of stretching it.
        let scaled = image.resize_to_fill(size, size, image::imageops::FilterType::Lanczos3);
        let payload = if size >= PNG_FROM {
            use image::ImageEncoder;
            let mut png = Vec::new();
            image::codecs::png::PngEncoder::new_with_quality(
                &mut std::io::Cursor::new(&mut png),
                image::codecs::png::CompressionType::Best,
                image::codecs::png::FilterType::Adaptive,
            )
            .write_image(
                scaled.to_rgba8().as_raw(),
                size,
                size,
                image::ExtendedColorType::Rgba8,
            )
            .map_err(|e| e.to_string())?;
            png
        } else {
            encode_dib(&scaled.to_rgba8(), size)
        };
        frames.push((size, payload));
    }
    if frames.is_empty() {
        return Err(format!("source is smaller than {}px", SIZES[0]));
    }
    Ok(build_ico(frames))
}

/// Uncompressed 32bpp DIB with the AND mask that `rc.exe` expects for small frames.
#[cfg(windows)]
fn encode_dib(rgba: &image::RgbaImage, size: u32) -> Vec<u8> {
    let width = size as usize;
    let height = size as usize;
    let xor_stride = width * 4;
    let mask_stride = width.div_ceil(32) * 4;
    let mut out = Vec::with_capacity(40 + xor_stride * height + mask_stride * height);
    out.extend_from_slice(&40u32.to_le_bytes());
    out.extend_from_slice(&(width as i32).to_le_bytes());
    out.extend_from_slice(&((height * 2) as i32).to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&32u16.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&((xor_stride * height) as u32).to_le_bytes());
    out.extend_from_slice(&[0u8; 16]);
    for y in (0..height).rev() {
        for x in 0..width {
            let pixel = rgba.get_pixel(x as u32, y as u32).0;
            out.extend_from_slice(&[pixel[2], pixel[1], pixel[0], pixel[3]]);
        }
    }
    let mask_start = out.len();
    out.resize(mask_start + mask_stride * height, 0);
    for y in 0..height {
        for x in 0..width {
            if rgba.get_pixel(x as u32, (height - 1 - y) as u32).0[3] < 128 {
                out[mask_start + y * mask_stride + (x >> 3)] |= 0x80 >> (x & 7);
            }
        }
    }
    out
}

#[cfg(windows)]
fn build_ico(frames: Vec<(u32, Vec<u8>)>) -> Vec<u8> {
    let mut out = Vec::new();
    out.extend_from_slice(&0u16.to_le_bytes());
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&(frames.len() as u16).to_le_bytes());
    let mut offset = 6 + 16 * frames.len() as u32;
    for (size, payload) in &frames {
        let dimension = if *size >= 256 { 0 } else { *size as u8 };
        out.push(dimension);
        out.push(dimension);
        out.push(0);
        out.push(0);
        out.extend_from_slice(&1u16.to_le_bytes());
        out.extend_from_slice(&32u16.to_le_bytes());
        out.extend_from_slice(&(payload.len() as u32).to_le_bytes());
        out.extend_from_slice(&offset.to_le_bytes());
        offset += payload.len() as u32;
    }
    for (_, payload) in &frames {
        out.extend_from_slice(payload);
    }
    out
}
