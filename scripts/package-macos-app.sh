#!/usr/bin/env bash
set -euo pipefail

# Build a signed, self-contained native macOS Release OpenCap.app bundle (.NET 11 + AwAUI 0.3.25 + Swift ScreenCaptureKit bridge).
# Supports both native (osx-arm64) and cross-compiled (osx-x64) builds on Apple Silicon macOS.
#
# Usage:
#   scripts/package-macos-app.sh [--install] [--no-archive] [rid] [version] [flavor] [out_dir]
#
# Signing priority:
#   1. $APPLE_SIGN_IDENTITY (if explicitly set, e.g. "Developer ID Application: ..." or "OpenCap Local")
#   2. Ad-hoc fallback ("-") — works out of the box with zero secrets

INSTALL_APP=false
CREATE_ARCHIVE=true
POSITIONAL=()

for arg in "$@"; do
  case "$arg" in
    --install)
      INSTALL_APP=true
      ;;
    --no-archive)
      CREATE_ARCHIVE=false
      ;;
    -h|--help)
      sed -n '4,12p' "$0" | sed 's/^# \{0,1\}//'
      exit 0
      ;;
    *)
      POSITIONAL+=("$arg")
      ;;
  esac
done

ARCH="$(uname -m)"
DEFAULT_RID="osx-arm64"
[[ "$ARCH" == "x86_64" ]] && DEFAULT_RID="osx-x64"

RID="${POSITIONAL[0]:-$DEFAULT_RID}"
RAW_VERSION="${POSITIONAL[1]:-3.4.1}"
VERSION="${RAW_VERSION#v}"
BUNDLE_VERSION="${VERSION%%-*}"
FLAVOR="${POSITIONAL[2]:-Production}"
OUT_DIR="${POSITIONAL[3]:-dist}"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "package-macos-app.sh must run on macOS." >&2
  exit 1
fi

case "$RID" in
  osx-arm64)
    EXPECTED_ARCH="arm64"
    ;;
  osx-x64)
    EXPECTED_ARCH="x86_64"
    ;;
  *)
    echo "Unsupported macOS RID: '$RID'. Expected 'osx-arm64' or 'osx-x64'." >&2
    exit 1
    ;;
esac

if [[ "$FLAVOR" != "Production" && "$FLAVOR" != "Development" ]]; then
  echo "Unsupported flavor: '$FLAVOR'. Expected 'Production' or 'Development'." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd -P)"
[[ "$OUT_DIR" = /* ]] || OUT_DIR="$ROOT_DIR/$OUT_DIR"
LSREGISTER="/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister"

ENTITLEMENTS_FILE=""
cleanup_tmp() {
  if [[ -n "$ENTITLEMENTS_FILE" && -f "$ENTITLEMENTS_FILE" ]]; then
    rm -f "$ENTITLEMENTS_FILE"
  fi
}
trap cleanup_tmp EXIT

# Align DOTNET_ROOT with the active dotnet binary (prevents stale shell DOTNET_ROOT pointing to an older SDK).
DOTNET_BIN="$(command -v dotnet || true)"
if [[ -n "$DOTNET_BIN" ]]; then
  REAL_DOTNET="$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$DOTNET_BIN" 2>/dev/null || echo "$DOTNET_BIN")"
  DOTNET_DIR="$(dirname "$REAL_DOTNET")"
  export DOTNET_ROOT="$DOTNET_DIR"
  if [[ "$ARCH" == "arm64" ]]; then
    export DOTNET_ROOT_ARM64="$DOTNET_DIR"
  elif [[ "$ARCH" == "x86_64" ]]; then
    export DOTNET_ROOT_X64="$DOTNET_DIR"
  fi
fi

# Resolve signing identity:
#   - Use $APPLE_SIGN_IDENTITY when explicitly provided (e.g. "OpenCap Local" or "Developer ID Application: ...").
#   - Otherwise default to ad-hoc ("-") so local and CI packaging work without certificates.
SIGN_IDENTITY="${APPLE_SIGN_IDENTITY:--}"
SIGN_MODE="adhoc"
if [[ "$SIGN_IDENTITY" != "-" ]]; then
  if [[ "$SIGN_IDENTITY" == *"Developer ID"* || "$SIGN_IDENTITY" == *"Apple Development"* ]]; then
    SIGN_MODE="developer"
  else
    SIGN_MODE="local-cert"
  fi
fi

PUBLISH_DIR="$ROOT_DIR/artifacts/publish/$RID/publish"
APP_BUNDLE="$ROOT_DIR/artifacts/publish/$RID/OpenCap.app"
DMG_STAGE="$ROOT_DIR/artifacts/publish/$RID/dmg-stage"
rm -rf "$PUBLISH_DIR" "$APP_BUNDLE" "$DMG_STAGE"
mkdir -p "$PUBLISH_DIR"

# Ensure OpenCap.Platform recompiles and publishes libopencap_macos.dylib for the exact target arch.
for cached_bridge in \
  "$ROOT_DIR/src/OpenCap.Platform/obj/Release/net11.0/libopencap_macos.dylib" \
  "$ROOT_DIR/src/OpenCap.Platform/obj/Release/net11.0/$RID/libopencap_macos.dylib" \
  "$ROOT_DIR/src/OpenCap.Platform/obj/Release/net11.0/libopencap_macos.$EXPECTED_ARCH.dylib" \
  "$ROOT_DIR/src/OpenCap.Platform/bin/Release/net11.0/libopencap_macos.dylib" \
  "$ROOT_DIR/src/OpenCap.Platform/bin/Release/net11.0/$RID/libopencap_macos.dylib"; do
  if [[ -f "$cached_bridge" ]]; then
    cached_arch="$(lipo -archs "$cached_bridge" 2>/dev/null || true)"
    if [[ " $cached_arch " != *" $EXPECTED_ARCH "* ]]; then
      rm -f "$cached_bridge"
    fi
  fi
done
# Clear legacy copied output dylib so dotnet publish never picks up a previous RID's copy.
rm -f "$ROOT_DIR/src/OpenCap.App/bin/Release/net11.0/libopencap_macos.dylib" \
      "$ROOT_DIR/src/OpenCap.App/bin/Release/net11.0/$RID/libopencap_macos.dylib"

# Enable NativeAOT automatically for native-arch builds (0 managed DLLs, ~35% smaller ZIP).
# Cross-arch builds (e.g. osx-x64 on Apple Silicon) use PublishTrimmed=partial fallback to avoid cross-linker issues.
USE_AOT="${OPENCAP_AOT:-auto}"
if [[ "$USE_AOT" == "auto" ]]; then
  if [[ "$ARCH" == "$EXPECTED_ARCH" ]]; then
    USE_AOT="true"
  else
    USE_AOT="false"
  fi
fi

PUBLISH_FLAGS=(--self-contained true)
if [[ "$USE_AOT" == "true" ]]; then
  PUBLISH_MODE="NativeAOT"
  PUBLISH_FLAGS+=(
    -p:PublishAot=true
    -p:StripSymbols=true
    -p:IlcGenerateStackTraceData=false
    -p:IlcOptimizationPreference=Size
  )
else
  PUBLISH_MODE="self-contained+trimmed"
  PUBLISH_FLAGS+=(
    -p:PublishTrimmed=true
    -p:TrimMode=partial
  )
fi

echo "==> Publishing OpenCap Release ($RID [$EXPECTED_ARCH], v$VERSION, $FLAVOR, $PUBLISH_MODE, sign=$SIGN_MODE)..."
# Pass OpenCapFFmpegRid and _MacBridgeArch as global MSBuild properties so ProjectReferences
# (OpenCap.Media and OpenCap.Platform) build/pack the exact target architecture when cross-compiling.
dotnet publish "$ROOT_DIR/src/OpenCap.App/OpenCap.App.csproj" \
  -c Release \
  -r "$RID" \
  "${PUBLISH_FLAGS[@]}" \
  -p:OpenCapBuildFlavor="$FLAVOR" \
  -p:OpenCapTargetOS=macOS \
  -p:OpenCapFFmpegRid="$RID" \
  -p:_MacBridgeArch="$EXPECTED_ARCH" \
  -p:Version="$VERSION" \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  -o "$PUBLISH_DIR"

# Strip debug symbols so release bundles stay lean (NativeAOT emits a ~85MB .dSYM directory by default).
rm -rf "$PUBLISH_DIR"/*.dSYM "$PUBLISH_DIR"/*.pdb "$PUBLISH_DIR"/*.dbg "$PUBLISH_DIR"/*.xml 2>/dev/null || true

if [[ ! -x "$PUBLISH_DIR/OpenCap" ]]; then
  echo "Expected published executable at $PUBLISH_DIR/OpenCap" >&2
  exit 1
fi
if [[ ! -f "$PUBLISH_DIR/libopencap_macos.dylib" ]]; then
  echo "Expected Swift native bridge at $PUBLISH_DIR/libopencap_macos.dylib" >&2
  exit 1
fi

verify_arch() {
  local bin_path="$1"
  local actual_archs
  actual_archs="$(lipo -archs "$bin_path" 2>/dev/null || true)"
  if [[ " $actual_archs " != *" $EXPECTED_ARCH "* ]]; then
    echo "Architecture mismatch for $bin_path: expected '$EXPECTED_ARCH', got '${actual_archs:-unknown}'" >&2
    exit 1
  fi
}

verify_arch "$PUBLISH_DIR/OpenCap"
verify_arch "$PUBLISH_DIR/libopencap_macos.dylib"
FFMPEG_PROBE="$(find "$PUBLISH_DIR" -maxdepth 1 -type f -name 'libavutil*.dylib' | head -n 1 || true)"
if [[ -n "$FFMPEG_PROBE" ]]; then
  verify_arch "$FFMPEG_PROBE"
fi
echo "==> Verified target architecture ($EXPECTED_ARCH) for OpenCap, libopencap_macos.dylib, and FFmpeg."

echo "==> Assembling $APP_BUNDLE..."
mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"

ditto "$PUBLISH_DIR" "$APP_BUNDLE/Contents/MacOS"
chmod +x "$APP_BUNDLE/Contents/MacOS/OpenCap"

if [[ -f "$ROOT_DIR/src/OpenCap.App/Assets/OpenCap.icns" ]]; then
  cp "$ROOT_DIR/src/OpenCap.App/Assets/OpenCap.icns" "$APP_BUNDLE/Contents/Resources/OpenCap.icns"
fi
if [[ -f "$ROOT_DIR/src/OpenCap.App/Assets/OpenCap-recording.icns" ]]; then
  cp "$ROOT_DIR/src/OpenCap.App/Assets/OpenCap-recording.icns" "$APP_BUNDLE/Contents/Resources/OpenCap-recording.icns"
fi

cat > "$APP_BUNDLE/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleDevelopmentRegion</key>
	<string>zh_CN</string>
	<key>CFBundleDisplayName</key>
	<string>OpenCap</string>
	<key>CFBundleExecutable</key>
	<string>OpenCap</string>
	<key>CFBundleIconFile</key>
	<string>OpenCap.icns</string>
	<key>CFBundleIdentifier</key>
	<string>org.opencap.OpenCap</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
	<key>CFBundleName</key>
	<string>OpenCap</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleShortVersionString</key>
	<string>${VERSION}</string>
	<key>CFBundleVersion</key>
	<string>${BUNDLE_VERSION}</string>
	<key>LSApplicationCategoryType</key>
	<string>public.app-category.productivity</string>
	<key>LSMinimumSystemVersion</key>
	<string>13.0</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSSupportsAutomaticGraphicsSwitching</key>
	<true/>
	<key>NSMicrophoneUsageDescription</key>
	<string>OpenCap 使用麦克风录制会议、语音笔记和旁白，音频仅保存在你选择的本地目录。</string>
	<key>NSScreenCaptureUsageDescription</key>
	<string>OpenCap 使用屏幕与系统音频权限捕获你选择的显示器、窗口或区域。</string>
</dict>
</plist>
EOF

echo "==> Codesigning $APP_BUNDLE (mode=$SIGN_MODE, identity=$SIGN_IDENTITY)..."
if [[ "$SIGN_MODE" == "developer" ]]; then
  ENTITLEMENTS_FILE="$(mktemp "${TMPDIR:-/tmp}/opencap-entitlements.XXXXXX.plist")"
  cat > "$ENTITLEMENTS_FILE" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>com.apple.security.cs.allow-jit</key>
	<true/>
	<key>com.apple.security.cs.allow-unsigned-executable-memory</key>
	<true/>
	<key>com.apple.security.cs.disable-library-validation</key>
	<true/>
	<key>com.apple.security.device.audio-input</key>
	<true/>
</dict>
</plist>
EOF
  while IFS= read -r -d '' lib; do
    codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$lib"
  done < <(find "$APP_BUNDLE/Contents/MacOS" -type f \( -name '*.dylib' -o -name '*.so' \) -print0)
  codesign --force --deep --options runtime --timestamp --entitlements "$ENTITLEMENTS_FILE" \
    --identifier "org.opencap.OpenCap" --sign "$SIGN_IDENTITY" "$APP_BUNDLE"
else
  # Sign nested native libraries first, then seal the whole bundle with stable identifier.
  while IFS= read -r -d '' lib; do
    codesign --force --sign "$SIGN_IDENTITY" "$lib"
  done < <(find "$APP_BUNDLE/Contents/MacOS" -type f \( -name '*.dylib' -o -name '*.so' \) -print0)
  codesign --force --deep --identifier "org.opencap.OpenCap" --sign "$SIGN_IDENTITY" "$APP_BUNDLE"
fi

codesign --verify --deep --strict "$APP_BUNDLE"
echo "==> Codesign verified: $APP_BUNDLE"

if [[ "$CREATE_ARCHIVE" == "true" ]]; then
  mkdir -p "$OUT_DIR"
  ARCHIVE_ZIP="$OUT_DIR/OpenCap-${VERSION}-${RID}.zip"
  ARCHIVE_DMG="$OUT_DIR/OpenCap-${VERSION}-${RID}.dmg"
  rm -f "$ARCHIVE_ZIP" "$ARCHIVE_DMG"
  ditto -c -k --keepParent "$APP_BUNDLE" "$ARCHIVE_ZIP"

  mkdir -p "$DMG_STAGE"
  ditto "$APP_BUNDLE" "$DMG_STAGE/OpenCap.app"
  ln -s /Applications "$DMG_STAGE/Applications"

  dmg_created=false
  for attempt in 1 2 3; do
    rm -f "$ARCHIVE_DMG"
    if hdiutil create -volname "OpenCap ${VERSION}" -srcfolder "$DMG_STAGE" -ov -format UDZO "$ARCHIVE_DMG"; then
      dmg_created=true
      break
    fi
    echo "hdiutil create attempt $attempt failed; retrying in 3s..." >&2
    sleep 3
  done
  rm -rf "$DMG_STAGE"
  if [[ "$dmg_created" != "true" ]]; then
    echo "Failed to create DMG after 3 attempts: $ARCHIVE_DMG" >&2
    exit 1
  fi

  echo "Packaged: $ARCHIVE_ZIP"
  echo "Packaged: $ARCHIVE_DMG"
fi

if [[ "$INSTALL_APP" == "true" ]]; then
  echo "==> Installing single canonical app to /Applications/OpenCap.app..."
  pkill -f '/Applications/OpenCap.app/Contents/MacOS/' 2>/dev/null || true
  sleep 0.5
  rm -rf /Applications/OpenCap.app
  ditto "$APP_BUNDLE" /Applications/OpenCap.app
  xattr -dr com.apple.quarantine /Applications/OpenCap.app 2>/dev/null || true
  codesign --verify --deep --strict /Applications/OpenCap.app

  # Remove staging .app so macOS LaunchServices & TCC NEVER see a duplicate bundle under artifacts/.
  "$LSREGISTER" -u "$APP_BUNDLE" 2>/dev/null || true
  rm -rf "$APP_BUNDLE" "$PUBLISH_DIR"

  "$LSREGISTER" -f /Applications/OpenCap.app 2>/dev/null || true
  echo "==> Installed single Release app: /Applications/OpenCap.app"
fi
