// Native Apple framework bridge for OpenCap (.NET 11 / NativeAOT).
// Compiled into libopencap_macos.dylib on macOS via swiftc -emit-library -O -parse-as-library.
// Exposes a clean @_cdecl C ABI for ScreenCaptureKit, CoreAudio, AVAudioEngine,
// SCScreenshotManager, NSWindow sharingType exclusion, and native region selection.

import Foundation
import AppKit
import ScreenCaptureKit
import AVFoundation
import AudioToolbox
import CoreAudio
import CoreMedia
import CoreVideo
import Darwin

public typealias OcVideoCallback = @convention(c) (
    UnsafeMutableRawPointer?, // user
    Int32,                    // kind: 0 = BGRA frame, -1 = error
    UnsafeRawPointer?,        // pixels or UTF-8 error bytes
    Int,                      // byteCount
    Int32,                    // width
    Int32,                    // height
    Int32,                    // stride
    Int64                     // hostTimestampUs (mach_absolute_time in microseconds)
) -> Void

public typealias OcAudioCallback = @convention(c) (
    UnsafeMutableRawPointer?, // user
    Int32,                    // kind: 1 = system audio, 2 = microphone, -1 = error
    UnsafeRawPointer?,        // interleaved 48 kHz stereo float32 samples or UTF-8 error bytes
    Int,                      // frameCount (stereo frames) or byteCount on error
    Int64                     // hostTimestampUs (mach_absolute_time in microseconds)
) -> Void

public typealias OcRegionCallback = @convention(c) (
    UnsafeMutableRawPointer?, // user
    Int32,                    // confirmed: 1 = confirmed, 0 = cancelled
    Int32,                    // x (physical pixels)
    Int32,                    // y (physical pixels)
    Int32,                    // width (even physical pixels)
    Int32                     // height (even physical pixels)
) -> Void

private struct NativeBridgeError: Error, CustomStringConvertible {
    let description: String
    init(_ text: String) { description = text }
}

private let machTimebase: mach_timebase_info_data_t = {
    var info = mach_timebase_info_data_t()
    mach_timebase_info(&info)
    return info
}()

@inline(__always)
private func machTicksToMicros(_ ticks: UInt64) -> Int64 {
    let num = UInt64(machTimebase.numer)
    let den = UInt64(max(1, machTimebase.denom))
    let (high, low) = ticks.multipliedFullWidth(by: num)
    let nanos: UInt64
    if high == 0 {
        nanos = low / den
    } else {
        nanos = den.dividingFullWidth((high, low)).quotient
    }
    return Int64(nanos / 1_000)
}

@inline(__always)
private func hostNowUs() -> Int64 {
    return machTicksToMicros(mach_absolute_time())
}

@inline(__always)
private func sampleBufferHostUs(_ sample: CMSampleBuffer) -> Int64 {
    let pts = CMSampleBufferGetPresentationTimeStamp(sample)
    if CMTIME_IS_NUMERIC(pts) {
        let scaled = CMTimeConvertScale(pts, timescale: 1_000_000, method: .roundHalfAwayFromZero)
        if scaled.value >= 0 {
            return scaled.value
        }
    }
    return hostNowUs()
}

private func jsonCString(_ value: Any) -> UnsafeMutablePointer<CChar>? {
    guard let data = try? JSONSerialization.data(withJSONObject: value),
          let text = String(data: data, encoding: .utf8) else {
        return nil
    }
    return strdup(text)
}

private func parseJsonArgs(_ input: UnsafePointer<CChar>?) -> [String: Any] {
    guard let input = input else { return [:] }
    let data = Data(String(cString: input).utf8)
    return (try? JSONSerialization.jsonObject(with: data) as? [String: Any]) ?? [:]
}

private func evenDimension(_ value: Int) -> Int {
    return max(2, value & ~1)
}

// MARK: - Memory & Shared Monotonic Clock

@_cdecl("oc_mac_free")
public func ocMacFree(_ pointer: UnsafeMutableRawPointer?) {
    free(pointer)
}

@_cdecl("oc_mac_host_now_us")
public func ocMacHostNowUs() -> Int64 {
    return hostNowUs()
}

// MARK: - Permissions

private let screenConsentLock = NSLock()
private var screenConsentPrompted = false

private func requestScreenConsentOnce() {
    guard !CGPreflightScreenCaptureAccess() else { return }
    screenConsentLock.lock()
    let shouldPrompt = !screenConsentPrompted
    screenConsentPrompted = true
    screenConsentLock.unlock()
    if shouldPrompt {
        DispatchQueue.global(qos: .userInitiated).async {
            _ = CGRequestScreenCaptureAccess()
        }
    }
}

@_cdecl("oc_mac_has_screen_permission")
public func ocMacHasScreenPermission() -> Bool {
    return CGPreflightScreenCaptureAccess()
}

@_cdecl("oc_mac_request_screen_permission")
public func ocMacRequestScreenPermission() -> Bool {
    return CGRequestScreenCaptureAccess()
}

@_cdecl("oc_mac_open_screen_permission_settings")
public func ocMacOpenScreenPermissionSettings() {
    // On macOS 14/15/26, SCShareableContent is what actually registers the .app in TCC's
    // "Screen & System Audio Recording" list (legacy CGRequestScreenCaptureAccess alone often does not).
    // Trigger BOTH first, then open System Settings after tccd commits the row (~450 ms)!
    _ = CGRequestScreenCaptureAccess()
    let openSettings = {
        let paneUrl = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"
        DispatchQueue.main.async {
            if let url = URL(string: paneUrl) {
                let cfg = NSWorkspace.OpenConfiguration()
                cfg.activates = true
                NSWorkspace.shared.open(url, configuration: cfg) { _, error in
                    if error != nil {
                        let proc = Process()
                        proc.executableURL = URL(fileURLWithPath: "/usr/bin/open")
                        proc.arguments = [paneUrl]
                        try? proc.run()
                    }
                }
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) {
                for app in NSRunningApplication.runningApplications(withBundleIdentifier: "com.apple.systempreferences") {
                    app.activate(options: [.activateAllWindows, .activateIgnoringOtherApps])
                }
            }
        }
    }

    SCShareableContent.getExcludingDesktopWindows(false, onScreenWindowsOnly: false) { _, _ in
        DispatchQueue.global(qos: .userInitiated).asyncAfter(deadline: .now() + 0.45) {
            openSettings()
        }
    }
}

@_cdecl("oc_mac_permission_host_hint")
public func ocMacPermissionHostHint() -> UnsafeMutablePointer<CChar>? {
    let bundlePath = Bundle.main.bundlePath
    if bundlePath.hasSuffix(".app") {
        let name = (Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String)
            ?? (Bundle.main.object(forInfoDictionaryKey: "CFBundleName") as? String)
            ?? "OpenCap"
        return strdup(name)
    }
    if let term = ProcessInfo.processInfo.environment["TERM_PROGRAM"], !term.isEmpty {
        let friendly: String
        switch term {
        case "Apple_Terminal": friendly = "终端 (Terminal)"
        case "iTerm.app": friendly = "iTerm2"
        case "vscode": friendly = "VS Code / Cursor"
        case "WarpTerminal": friendly = "Warp"
        case "ghostty": friendly = "Ghostty"
        default: friendly = term
        }
        return strdup("\(friendly)（或 OpenCap）")
    }
    return strdup("你用来启动命令的终端应用（如 Terminal / iTerm2 / Cursor）或 OpenCap")
}

@_cdecl("oc_mac_has_microphone_permission")
public func ocMacHasMicrophonePermission() -> Bool {
    return AVCaptureDevice.authorizationStatus(for: .audio) == .authorized
}

@_cdecl("oc_mac_request_microphone_permission")
public func ocMacRequestMicrophonePermission() -> Bool {
    let status = AVCaptureDevice.authorizationStatus(for: .audio)
    if status == .authorized { return true }
    if status != .notDetermined { return false }
    let done = DispatchSemaphore(value: 0)
    var granted = false
    AVCaptureDevice.requestAccess(for: .audio) { allowed in
        granted = allowed
        done.signal()
    }
    _ = done.wait(timeout: .now() + 30)
    return granted
}

// MARK: - ScreenCaptureKit Enumeration

private func fetchShareableContent(requestConsent: Bool = true) throws -> SCShareableContent {
    if requestConsent {
        requestScreenConsentOnce()
    }
    let done = DispatchSemaphore(value: 0)
    var content: SCShareableContent?
    var failure: Error?
    SCShareableContent.getExcludingDesktopWindows(true, onScreenWindowsOnly: true) { value, error in
        content = value
        failure = error
        done.signal()
    }
    guard done.wait(timeout: .now() + 10) == .success else {
        throw NativeBridgeError("获取 macOS 屏幕列表超时")
    }
    if let failure = failure {
        let nsError = failure as NSError
        if nsError.code == -3801 {
            throw NativeBridgeError("屏幕与系统音频权限未生效（ScreenCaptureKit -3801）。请在系统设置 → 隐私与安全性 → 录屏与系统录音中允许 OpenCap 并重新打开")
        }
        throw NativeBridgeError("ScreenCaptureKit 无法获取录制目标：\(failure.localizedDescription)（\(nsError.code)）")
    }
    guard let resolved = content else {
        throw NativeBridgeError("没有可用的 macOS 显示器")
    }
    return resolved
}

private func sortedDisplays(_ content: SCShareableContent) -> [SCDisplay] {
    let mainId = CGMainDisplayID()
    return content.displays.sorted { a, b in
        if a.displayID == b.displayID { return false }
        if a.displayID == mainId { return true }
        if b.displayID == mainId { return false }
        return a.displayID < b.displayID
    }
}

private func displayPixelSize(_ id: CGDirectDisplayID) -> (width: Int, height: Int) {
    if let mode = CGDisplayCopyDisplayMode(id) {
        return (evenDimension(mode.pixelWidth), evenDimension(mode.pixelHeight))
    }
    return (evenDimension(CGDisplayPixelsWide(id)), evenDimension(CGDisplayPixelsHigh(id)))
}

private func windowBackingScale(_ window: SCWindow, _ content: SCShareableContent) -> Double {
    if #available(macOS 14.0, *) {
        let scale = Double(SCContentFilter(desktopIndependentWindow: window).pointPixelScale)
        if scale > 0 { return scale }
    }
    let best = content.displays.max { a, b in
        let ia = CGDisplayBounds(a.displayID).intersection(window.frame)
        let ib = CGDisplayBounds(b.displayID).intersection(window.frame)
        let areaA = ia.isNull ? 0 : ia.width * ia.height
        let areaB = ib.isNull ? 0 : ib.width * ib.height
        return areaA < areaB
    }
    if let d = best {
        let bounds = CGDisplayBounds(d.displayID)
        if bounds.width > 0 {
            return Double(displayPixelSize(d.displayID).width) / bounds.width
        }
    }
    return 1.0
}

@_cdecl("oc_mac_list_sources")
public func ocMacListSources() -> UnsafeMutablePointer<CChar>? {
    do {
        let content = try fetchShareableContent(requestConsent: true)
        let myPid = getpid()

        let displays: [[String: Any]] = sortedDisplays(content).enumerated().map { index, d in
            let size = displayPixelSize(d.displayID)
            let isMain = d.displayID == CGMainDisplayID()
            let suffix = isMain ? "（主显示器）" : ""
            return [
                "id": "mac-display:\(d.displayID)",
                "display_id": UInt64(d.displayID),
                "label": "显示器 \(index + 1)\(suffix) · \(size.width) × \(size.height)",
                "width": size.width,
                "height": size.height
            ]
        }

        let windows: [[String: Any]] = content.windows.filter { w in
            w.windowLayer == 0
                && w.frame.width > 1
                && w.frame.height > 1
                && w.owningApplication?.processID != myPid
        }.map { w in
            let app = w.owningApplication?.applicationName ?? "窗口"
            let title = (w.title?.isEmpty == false) ? w.title! : "无标题"
            let scale = windowBackingScale(w, content)
            let width = evenDimension(Int((w.frame.width * scale).rounded()))
            let height = evenDimension(Int((w.frame.height * scale).rounded()))
            return [
                "id": "mac-window:\(w.windowID)",
                "window_id": UInt64(w.windowID),
                "label": "\(app) — \(title) · \(width) × \(height)",
                "width": width,
                "height": height
            ]
        }

        return jsonCString(["displays": displays, "windows": windows])
    } catch {
        return jsonCString(["error": String(describing: error)])
    }
}

// MARK: - CoreAudio Microphone Enumeration

private func coreAudioStringProperty(_ id: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String? {
    var address = AudioObjectPropertyAddress(
        mSelector: selector,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )
    var cfStr: Unmanaged<CFString>?
    var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
    let status = AudioObjectGetPropertyData(id, &address, 0, nil, &size, &cfStr)
    guard status == noErr, let value = cfStr?.takeRetainedValue() else { return nil }
    return value as String
}

private func audioDeviceInputChannels(_ id: AudioDeviceID) -> Int {
    var address = AudioObjectPropertyAddress(
        mSelector: kAudioDevicePropertyStreamConfiguration,
        mScope: kAudioDevicePropertyScopeInput,
        mElement: kAudioObjectPropertyElementMain
    )
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(id, &address, 0, nil, &size) == noErr, size > 0 else { return 0 }
    let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
    defer { raw.deallocate() }
    guard AudioObjectGetPropertyData(id, &address, 0, nil, &size, raw) == noErr else { return 0 }
    let listPtr = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
    var channels = 0
    for buf in listPtr {
        channels += Int(buf.mNumberChannels)
    }
    return channels
}

private func audioDeviceInfo(_ id: AudioDeviceID) -> [String: String]? {
    guard id != kAudioObjectUnknown else { return nil }
    guard let uid = coreAudioStringProperty(id, kAudioDevicePropertyDeviceUID), !uid.isEmpty else { return nil }
    let name = coreAudioStringProperty(id, kAudioObjectPropertyName) ?? uid
    return ["id": uid, "name": name]
}

@_cdecl("oc_mac_list_audio_devices")
public func ocMacListAudioDevices() -> UnsafeMutablePointer<CChar>? {
    var address = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDevices,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )
    var size: UInt32 = 0
    guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size) == noErr else {
        return jsonCString(["error": "无法枚举 CoreAudio 音频设备"])
    }
    let count = Int(size) / MemoryLayout<AudioDeviceID>.size
    var ids = [AudioDeviceID](repeating: 0, count: count)
    guard ids.withUnsafeMutableBytes({
        AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, $0.baseAddress!)
    }) == noErr else {
        return jsonCString(["error": "无法读取 CoreAudio 设备列表"])
    }

    var devices: [[String: String]] = []
    for id in ids {
        if audioDeviceInputChannels(id) > 0, let info = audioDeviceInfo(id) {
            devices.append(info)
        }
    }
    return jsonCString(["devices": devices])
}

@_cdecl("oc_mac_default_microphone")
public func ocMacDefaultMicrophone() -> UnsafeMutablePointer<CChar>? {
    var address = AudioObjectPropertyAddress(
        mSelector: kAudioHardwarePropertyDefaultInputDevice,
        mScope: kAudioObjectPropertyScopeGlobal,
        mElement: kAudioObjectPropertyElementMain
    )
    var deviceId = AudioDeviceID(kAudioObjectUnknown)
    var size = UInt32(MemoryLayout<AudioDeviceID>.size)
    guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, &deviceId) == noErr,
          let info = audioDeviceInfo(deviceId) else {
        return jsonCString(["error": "无法解析系统默认麦克风"])
    }
    return jsonCString(info)
}

// MARK: - Unified Stoppable Capture Handle

private class StoppableCapture: NSObject {
    func stopCapture() {}
}

// MARK: - ScreenCaptureKit Video & System Audio Streams

private final class MacVideoStreamCapture: StoppableCapture, SCStreamOutput, SCStreamDelegate {
    private let callback: OcVideoCallback
    private let user: UnsafeMutableRawPointer?
    private let queue = DispatchQueue(label: "org.opencap.macos.video", qos: .userInitiated)
    private let lock = NSLock()
    private var accepting = true
    private var deliveredFirstFrame = false
    private var stream: SCStream?

    init(_ callback: @escaping OcVideoCallback, _ user: UnsafeMutableRawPointer?) {
        self.callback = callback
        self.user = user
    }

    func start(_ args: [String: Any]) throws {
        let content = try fetchShareableContent(requestConsent: true)
        let config = SCStreamConfiguration()
        let filter: SCContentFilter

        if let windowIdNum = args["window_id"] as? NSNumber {
            let wid = CGWindowID(windowIdNum.uint32Value)
            guard let window = content.windows.first(where: { $0.windowID == wid }) else {
                throw NativeBridgeError("所选窗口已关闭，请刷新后重试")
            }
            filter = SCContentFilter(desktopIndependentWindow: window)
            let scale = windowBackingScale(window, content)
            config.width = evenDimension(Int((window.frame.width * scale).rounded()))
            config.height = evenDimension(Int((window.frame.height * scale).rounded()))
        } else {
            let displays = sortedDisplays(content)
            guard !displays.isEmpty else { throw NativeBridgeError("没有可用的显示器") }
            let display: SCDisplay
            if let displayIdNum = args["display_id"] as? NSNumber {
                let did = CGDirectDisplayID(displayIdNum.uint32Value)
                guard let matched = displays.first(where: { $0.displayID == did }) else {
                    throw NativeBridgeError("所选显示器已断开，请刷新后重试")
                }
                display = matched
            } else {
                display = displays[0]
            }

            let excludeApp = args["exclude_app"] as? Bool ?? true
            let excludedApps = excludeApp ? content.applications.filter { $0.processID == getpid() } : []
            filter = SCContentFilter(display: display, excludingApplications: excludedApps, exceptingWindows: [])

            let size = displayPixelSize(display.displayID)
            config.width = size.width
            config.height = size.height

            if let region = args["region"] as? [Int], region.count == 4 {
                let bounds = CGDisplayBounds(display.displayID)
                let sx = bounds.width / Double(size.width)
                let sy = bounds.height / Double(size.height)
                let rx = region[0], ry = region[1], rw = evenDimension(region[2]), rh = evenDimension(region[3])
                guard rx >= 0, ry >= 0, rx + rw <= size.width, ry + rh <= size.height else {
                    throw NativeBridgeError("录制区域超出显示器像素范围")
                }
                config.sourceRect = CGRect(
                    x: Double(rx) * sx,
                    y: Double(ry) * sy,
                    width: Double(rw) * sx,
                    height: Double(rh) * sy
                )
                config.width = rw
                config.height = rh
            }
        }

        if let outW = args["output_width"] as? Int, let outH = args["output_height"] as? Int, outW >= 2, outH >= 2 {
            config.width = evenDimension(outW)
            config.height = evenDimension(outH)
        }

        let fps = max(1, min(60, args["fps"] as? Int ?? 30))
        config.pixelFormat = kCVPixelFormatType_32BGRA
        config.colorSpaceName = CGColorSpace.sRGB
        config.queueDepth = 3
        config.showsCursor = args["cursor"] as? Bool ?? true
        config.minimumFrameInterval = CMTime(value: 1, timescale: Int32(fps))
        config.capturesAudio = false

        let stream = SCStream(filter: filter, configuration: config, delegate: self)
        try stream.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)

        let done = DispatchSemaphore(value: 0)
        var failure: Error?
        stream.startCapture { error in
            failure = error
            done.signal()
        }
        guard done.wait(timeout: .now() + 10) == .success else {
            throw NativeBridgeError("启动 macOS 屏幕采集超时")
        }
        if let failure = failure { throw failure }
        self.stream = stream

        // Deliver an immediate GPU-scaled bootstrap frame so static windows/displays NEVER stall on "等待画面首帧…".
        if #available(macOS 14.0, *) {
            let bootConfig = SCStreamConfiguration()
            bootConfig.width = config.width
            bootConfig.height = config.height
            bootConfig.showsCursor = config.showsCursor
            bootConfig.colorSpaceName = CGColorSpace.sRGB
            if !config.sourceRect.isEmpty {
                bootConfig.sourceRect = config.sourceRect
            }
            SCScreenshotManager.captureImage(contentFilter: filter, configuration: bootConfig) { [weak self] image, _ in
                guard let self = self, let image = image else { return }
                self.queue.async { [weak self] in
                    self?.deliverBootstrapImageIfNeeded(image, expectedWidth: config.width, expectedHeight: config.height)
                }
            }
        }
    }

    private func deliverBootstrapImageIfNeeded(_ image: CGImage, expectedWidth: Int, expectedHeight: Int) {
        lock.lock()
        defer { lock.unlock() }
        guard accepting, !deliveredFirstFrame else { return }

        let width = max(2, expectedWidth)
        let height = max(2, expectedHeight)
        let bytesPerRow = width * 4
        let byteCount = bytesPerRow * height
        guard let buffer = malloc(byteCount) else { return }
        defer { free(buffer) }
        memset(buffer, 0, byteCount)

        // Packed 32-bit BGRA (little-endian xRGB/ARGB with premultipliedFirst => B, G, R, A in memory).
        let bitmapInfo = CGBitmapInfo.byteOrder32Little.rawValue | CGImageAlphaInfo.premultipliedFirst.rawValue
        guard let ctx = CGContext(
            data: buffer,
            width: width,
            height: height,
            bitsPerComponent: 8,
            bytesPerRow: bytesPerRow,
            space: CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: bitmapInfo
        ) else { return }

        ctx.interpolationQuality = .medium
        ctx.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
        deliveredFirstFrame = true
        callback(user, 0, buffer, byteCount, Int32(width), Int32(height), Int32(bytesPerRow), hostNowUs())
    }

    override func stopCapture() {
        lock.lock()
        accepting = false
        let active = stream
        stream = nil
        lock.unlock()

        if let active = active {
            let done = DispatchSemaphore(value: 0)
            active.stopCapture { _ in done.signal() }
            _ = done.wait(timeout: .now() + 5)
            try? active.removeStreamOutput(self, type: .screen)
        }
        queue.sync {}
    }

    deinit { stopCapture() }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        lock.lock()
        defer { lock.unlock() }
        guard accepting else { return }
        let msg = String(describing: error)
        msg.withCString { callback(user, -1, $0, msg.utf8.count, 0, 0, 0, 0) }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .screen, sample.isValid else { return }
        lock.lock()
        defer { lock.unlock() }
        guard accepting else { return }

        if let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]],
           let status = attachments.first?[.status] as? Int,
           status != SCFrameStatus.complete.rawValue && status != SCFrameStatus.idle.rawValue {
            return
        }

        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sample) else { return }
        let hostUs = sampleBufferHostUs(sample)

        CVPixelBufferLockBaseAddress(pixelBuffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(pixelBuffer, .readOnly) }

        guard let base = CVPixelBufferGetBaseAddress(pixelBuffer) else { return }
        let width = Int32(CVPixelBufferGetWidth(pixelBuffer))
        let height = Int32(CVPixelBufferGetHeight(pixelBuffer))
        let stride = Int32(CVPixelBufferGetBytesPerRow(pixelBuffer))
        deliveredFirstFrame = true
        callback(user, 0, base, Int(stride) * Int(height), width, height, stride, hostUs)
    }
}

private final class MacSystemAudioStreamCapture: StoppableCapture, SCStreamOutput, SCStreamDelegate {
    private let callback: OcAudioCallback
    private let user: UnsafeMutableRawPointer?
    private let queue = DispatchQueue(label: "org.opencap.macos.sysaudio", qos: .userInitiated)
    private let lock = NSLock()
    private var accepting = true
    private var stream: SCStream?
    private var interleavedScratch = [Float]()

    init(_ callback: @escaping OcAudioCallback, _ user: UnsafeMutableRawPointer?) {
        self.callback = callback
        self.user = user
    }

    func start() throws {
        let content = try fetchShareableContent(requestConsent: true)
        guard let display = sortedDisplays(content).first else {
            throw NativeBridgeError("没有可用的显示器用于系统声音采集")
        }

        let filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: [])
        let config = SCStreamConfiguration()
        config.width = 2
        config.height = 2
        config.minimumFrameInterval = CMTime(seconds: 1, preferredTimescale: 600)
        config.capturesAudio = true
        config.sampleRate = 48_000
        config.channelCount = 2
        config.excludesCurrentProcessAudio = false

        let stream = SCStream(filter: filter, configuration: config, delegate: self)
        try stream.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue)

        let done = DispatchSemaphore(value: 0)
        var failure: Error?
        stream.startCapture { error in
            failure = error
            done.signal()
        }
        guard done.wait(timeout: .now() + 10) == .success else {
            throw NativeBridgeError("启动 macOS 系统音频采集超时")
        }
        if let failure = failure { throw failure }
        self.stream = stream
    }

    override func stopCapture() {
        lock.lock()
        accepting = false
        let active = stream
        stream = nil
        lock.unlock()

        if let active = active {
            let done = DispatchSemaphore(value: 0)
            active.stopCapture { _ in done.signal() }
            _ = done.wait(timeout: .now() + 5)
            try? active.removeStreamOutput(self, type: .audio)
        }
        queue.sync {}
    }

    deinit { stopCapture() }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        lock.lock()
        defer { lock.unlock() }
        guard accepting else { return }
        let msg = String(describing: error)
        msg.withCString { callback(user, -1, $0, msg.utf8.count, 0) }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sample: CMSampleBuffer, of type: SCStreamOutputType) {
        guard type == .audio, sample.isValid else { return }
        lock.lock()
        defer { lock.unlock() }
        guard accepting else { return }

        guard let description = sample.formatDescription else { return }
        let format = AVAudioFormat(cmAudioFormatDescription: description)
        let frameCount = CMSampleBufferGetNumSamples(sample)
        guard frameCount > 0,
              let pcm = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frameCount)) else {
            return
        }
        pcm.frameLength = AVAudioFrameCount(frameCount)
        let status = CMSampleBufferCopyPCMDataIntoAudioBufferList(
            sample,
            at: 0,
            frameCount: Int32(frameCount),
            into: pcm.mutableAudioBufferList
        )
        guard status == noErr, let channels = pcm.floatChannelData else { return }

        let totalFloats = frameCount * 2
        if interleavedScratch.count < totalFloats {
            interleavedScratch = [Float](repeating: 0, count: totalFloats)
        }
        let chCount = max(1, Int(format.channelCount))
        if format.isInterleaved {
            let src = channels[0]
            let rightOffset = min(1, chCount - 1)
            for i in 0..<frameCount {
                interleavedScratch[i * 2] = src[i * chCount]
                interleavedScratch[i * 2 + 1] = src[i * chCount + rightOffset]
            }
        } else {
            let left = channels[0]
            let right = channels[min(1, chCount - 1)]
            for i in 0..<frameCount {
                interleavedScratch[i * 2] = left[i]
                interleavedScratch[i * 2 + 1] = right[i]
            }
        }

        let hostUs = sampleBufferHostUs(sample)
        interleavedScratch.withUnsafeBufferPointer { ptr in
            callback(user, 1, ptr.baseAddress, frameCount, hostUs)
        }
    }
}

// MARK: - AVAudioEngine Microphone Capture

private final class MacMicrophoneCapture: StoppableCapture {
    private let engine = AVAudioEngine()
    private let callback: OcAudioCallback
    private let user: UnsafeMutableRawPointer?
    private let lock = NSLock()
    private var accepting = true
    private var tapInstalled = false
    private var interleavedScratch = [Float]()

    init(_ callback: @escaping OcAudioCallback, _ user: UnsafeMutableRawPointer?) {
        self.callback = callback
        self.user = user
    }

    func start(_ requestedDeviceUid: String?) throws {
        guard ocMacRequestMicrophonePermission() else {
            throw NativeBridgeError("请在系统设置 → 隐私与安全性 → 麦克风中允许 OpenCap")
        }

        let input = engine.inputNode
        if let uid = requestedDeviceUid, !uid.isEmpty {
            var address = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDevices,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            var size: UInt32 = 0
            guard AudioObjectGetPropertyDataSize(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size) == noErr else {
                throw NativeBridgeError("无法读取麦克风设备列表")
            }
            var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
            _ = ids.withUnsafeMutableBytes {
                AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &size, $0.baseAddress!)
            }
            var selected: AudioDeviceID?
            for id in ids {
                if let currentUid = coreAudioStringProperty(id, kAudioDevicePropertyDeviceUID), currentUid == uid {
                    selected = id
                    break
                }
            }
            guard var devId = selected, let unit = input.audioUnit else {
                throw NativeBridgeError("所选麦克风已断开")
            }
            let setStatus = AudioUnitSetProperty(
                unit,
                kAudioOutputUnitProperty_CurrentDevice,
                kAudioUnitScope_Global,
                0,
                &devId,
                UInt32(MemoryLayout<AudioDeviceID>.size)
            )
            guard setStatus == noErr else {
                throw NativeBridgeError("无法切换到所选麦克风（OSStatus \(setStatus)）")
            }
        }

        let inputFormat = input.outputFormat(forBus: 0)
        guard inputFormat.sampleRate > 0, inputFormat.channelCount > 0,
              let targetFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 48_000, channels: 2, interleaved: false),
              let converter = AVAudioConverter(from: inputFormat, to: targetFormat) else {
            throw NativeBridgeError("麦克风音频格式不可用")
        }

        input.installTap(onBus: 0, bufferSize: 480, format: inputFormat) { [weak self] buffer, time in
            guard let self = self else { return }
            self.lock.lock()
            defer { self.lock.unlock() }
            guard self.accepting else { return }

            let capacity = AVAudioFrameCount(ceil(Double(buffer.frameLength) * 48_000.0 / inputFormat.sampleRate)) + 32
            guard let outBuffer = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: capacity) else { return }
            var supplied = false
            var convertError: NSError?
            let status = converter.convert(to: outBuffer, error: &convertError) { _, outStatus in
                if supplied {
                    outStatus.pointee = .noDataNow
                    return nil
                }
                supplied = true
                outStatus.pointee = .haveData
                return buffer
            }
            guard status != .error, let channels = outBuffer.floatChannelData else { return }

            let frameCount = Int(outBuffer.frameLength)
            guard frameCount > 0 else { return }
            let totalFloats = frameCount * 2
            if self.interleavedScratch.count < totalFloats {
                self.interleavedScratch = [Float](repeating: 0, count: totalFloats)
            }
            let left = channels[0]
            let right = channels[1]
            for i in 0..<frameCount {
                self.interleavedScratch[i * 2] = left[i]
                self.interleavedScratch[i * 2 + 1] = right[i]
            }

            let hostUs: Int64
            if time.isHostTimeValid {
                hostUs = machTicksToMicros(time.hostTime)
            } else {
                let durUs = Int64((Double(buffer.frameLength) / inputFormat.sampleRate) * 1_000_000.0)
                hostUs = max(0, hostNowUs() - durUs)
            }

            self.interleavedScratch.withUnsafeBufferPointer { ptr in
                self.callback(self.user, 2, ptr.baseAddress, frameCount, hostUs)
            }
        }
        tapInstalled = true
        try engine.start()
    }

    var isRunning: Bool { engine.isRunning }

    func currentDeviceInfo() -> [String: String]? {
        guard let unit = engine.inputNode.audioUnit else { return nil }
        var devId = AudioDeviceID(kAudioObjectUnknown)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioUnitGetProperty(unit, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0, &devId, &size) == noErr else {
            return nil
        }
        return audioDeviceInfo(devId)
    }

    override func stopCapture() {
        lock.lock()
        accepting = false
        lock.unlock()

        engine.stop()
        if tapInstalled {
            engine.inputNode.removeTap(onBus: 0)
            tapInstalled = false
        }

        // Execution barrier: wait until any in-flight tap closure has exited.
        lock.lock()
        lock.unlock()
    }

    deinit { stopCapture() }
}

// MARK: - Capture Start / Stop Exports

@_cdecl("oc_mac_start_video_capture")
public func ocMacStartVideoCapture(
    _ inputJson: UnsafePointer<CChar>?,
    _ callback: @escaping OcVideoCallback,
    _ user: UnsafeMutableRawPointer?,
    _ errorOut: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> UnsafeMutableRawPointer? {
    do {
        let capture = MacVideoStreamCapture(callback, user)
        try capture.start(parseJsonArgs(inputJson))
        return Unmanaged.passRetained(capture as StoppableCapture).toOpaque()
    } catch {
        errorOut?.pointee = strdup(String(describing: error))
        return nil
    }
}

@_cdecl("oc_mac_start_system_audio")
public func ocMacStartSystemAudio(
    _ inputJson: UnsafePointer<CChar>?,
    _ callback: @escaping OcAudioCallback,
    _ user: UnsafeMutableRawPointer?,
    _ errorOut: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> UnsafeMutableRawPointer? {
    _ = inputJson
    do {
        let capture = MacSystemAudioStreamCapture(callback, user)
        try capture.start()
        return Unmanaged.passRetained(capture as StoppableCapture).toOpaque()
    } catch {
        errorOut?.pointee = strdup(String(describing: error))
        return nil
    }
}

@_cdecl("oc_mac_start_microphone")
public func ocMacStartMicrophone(
    _ inputJson: UnsafePointer<CChar>?,
    _ callback: @escaping OcAudioCallback,
    _ user: UnsafeMutableRawPointer?,
    _ errorOut: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>?
) -> UnsafeMutableRawPointer? {
    let args = parseJsonArgs(inputJson)
    do {
        let capture = MacMicrophoneCapture(callback, user)
        try capture.start(args["device_id"] as? String)
        return Unmanaged.passRetained(capture as StoppableCapture).toOpaque()
    } catch {
        errorOut?.pointee = strdup(String(describing: error))
        return nil
    }
}

@_cdecl("oc_mac_stop_capture")
public func ocMacStopCapture(_ handle: UnsafeMutableRawPointer?) {
    guard let handle = handle else { return }
    let capture = Unmanaged<StoppableCapture>.fromOpaque(handle).takeRetainedValue()
    capture.stopCapture()
}

@_cdecl("oc_mac_mic_running")
public func ocMacMicRunning(_ handle: UnsafeMutableRawPointer?) -> Bool {
    guard let handle = handle else { return false }
    guard let mic = Unmanaged<StoppableCapture>.fromOpaque(handle).takeUnretainedValue() as? MacMicrophoneCapture else {
        return false
    }
    return mic.isRunning
}

@_cdecl("oc_mac_mic_info")
public func ocMacMicInfo(_ handle: UnsafeMutableRawPointer?) -> UnsafeMutablePointer<CChar>? {
    guard let handle = handle,
          let mic = Unmanaged<StoppableCapture>.fromOpaque(handle).takeUnretainedValue() as? MacMicrophoneCapture,
          let info = mic.currentDeviceInfo() else {
        return jsonCString(["error": "无法确认实际麦克风设备"])
    }
    return jsonCString(info)
}

// MARK: - Static RGBA Thumbnail Capture (SCScreenshotManager on macOS 14+)

private func cgImageToRgbaBytes(_ image: CGImage) -> (UnsafeMutableRawPointer, Int32, Int32, Int32)? {
    let width = image.width
    let height = image.height
    guard width > 0, height > 0 else { return nil }
    let bytesPerRow = width * 4
    let byteCount = bytesPerRow * height
    guard let buffer = malloc(byteCount) else { return nil }
    memset(buffer, 0, byteCount)

    let bitmapInfo = CGBitmapInfo.byteOrder32Big.rawValue | CGImageAlphaInfo.premultipliedLast.rawValue
    guard let ctx = CGContext(
        data: buffer,
        width: width,
        height: height,
        bitsPerComponent: 8,
        bytesPerRow: bytesPerRow,
        space: CGColorSpaceCreateDeviceRGB(),
        bitmapInfo: bitmapInfo
    ) else {
        free(buffer)
        return nil
    }

    ctx.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
    return (buffer, Int32(width), Int32(height), Int32(byteCount))
}

@_cdecl("oc_mac_capture_thumbnail")
public func ocMacCaptureThumbnail(
    _ targetKind: Int32,
    _ targetId: UInt32,
    _ maxWidth: Int32,
    _ maxHeight: Int32,
    _ outWidth: UnsafeMutablePointer<Int32>?,
    _ outHeight: UnsafeMutablePointer<Int32>?,
    _ outLen: UnsafeMutablePointer<Int32>?
) -> UnsafeMutableRawPointer? {
    guard #available(macOS 14.0, *) else { return nil }
    guard let content = try? fetchShareableContent(requestConsent: false) else { return nil }

    let limitW = max(32, Int(maxWidth))
    let limitH = max(32, Int(maxHeight))
    let filter: SCContentFilter
    let srcW: Double
    let srcH: Double

    if targetKind == 1 {
        guard let window = content.windows.first(where: { $0.windowID == CGWindowID(targetId) }) else {
            return nil
        }
        filter = SCContentFilter(desktopIndependentWindow: window)
        srcW = max(2.0, Double(window.frame.width))
        srcH = max(2.0, Double(window.frame.height))
    } else {
        let displays = sortedDisplays(content)
        guard let display = displays.first(where: { $0.displayID == CGDirectDisplayID(targetId) }) ?? displays.first else {
            return nil
        }
        let excluded = content.applications.filter { $0.processID == getpid() }
        filter = SCContentFilter(display: display, excludingApplications: excluded, exceptingWindows: [])
        let size = displayPixelSize(display.displayID)
        srcW = Double(size.width)
        srcH = Double(size.height)
    }

    let scale = min(Double(limitW) / srcW, Double(limitH) / srcH)
    let config = SCStreamConfiguration()
    config.width = evenDimension(Int((srcW * scale).rounded()))
    config.height = evenDimension(Int((srcH * scale).rounded()))
    config.showsCursor = false

    let done = DispatchSemaphore(value: 0)
    var captured: CGImage?
    SCScreenshotManager.captureImage(contentFilter: filter, configuration: config) { image, _ in
        captured = image
        done.signal()
    }
    guard done.wait(timeout: .now() + 3) == .success, let cgImage = captured else { return nil }
    guard let (ptr, w, h, len) = cgImageToRgbaBytes(cgImage) else { return nil }
    outWidth?.pointee = w
    outHeight?.pointee = h
    outLen?.pointee = len
    return ptr
}

// MARK: - Window Capture Exclusion (NSWindow.sharingType)

@_cdecl("oc_mac_set_capture_exclusion")
public func ocMacSetCaptureExclusion(_ exclude: Bool) {
    let apply = {
        let mode: NSWindow.SharingType = exclude ? .none : .readOnly
        for window in NSApplication.shared.windows {
            window.sharingType = mode
        }
    }
    if Thread.isMainThread {
        apply()
    } else {
        DispatchQueue.main.async(execute: apply)
    }
}

// MARK: - Interactive Region Selector Window

private final class RegionOverlayWindow: NSWindow {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
}

private final class RegionOverlayView: NSView {
    private let scale: CGFloat
    private let maxWidth: Int32
    private let maxHeight: Int32
    private let onFinish: (Bool, Int32, Int32, Int32, Int32) -> Void
    private var selection: CGRect?
    private var dragOrigin = CGPoint.zero
    private var dragging = false

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }

    init(frame: CGRect, scale: CGFloat, maxWidth: Int32, maxHeight: Int32, onFinish: @escaping (Bool, Int32, Int32, Int32, Int32) -> Void) {
        self.scale = scale
        self.maxWidth = maxWidth
        self.maxHeight = maxHeight
        self.onFinish = onFinish
        super.init(frame: frame)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) is unsupported") }

    override func keyDown(with event: NSEvent) {
        if event.keyCode == 53 { // Escape
            finish(confirmed: false)
        } else if event.keyCode == 36, selection != nil { // Return
            finish(confirmed: true)
        }
    }

    override func rightMouseDown(with event: NSEvent) {
        finish(confirmed: false)
    }

    override func mouseDown(with event: NSEvent) {
        dragOrigin = convert(event.locationInWindow, from: nil)
        selection = nil
        dragging = true
        needsDisplay = true
    }

    override func mouseDragged(with event: NSEvent) {
        guard dragging else { return }
        var current = convert(event.locationInWindow, from: nil)
        current.x = min(max(0, current.x), bounds.width)
        current.y = min(max(0, current.y), bounds.height)
        let rect = CGRect(
            x: min(dragOrigin.x, current.x),
            y: min(dragOrigin.y, current.y),
            width: abs(current.x - dragOrigin.x),
            height: abs(current.y - dragOrigin.y)
        )
        selection = (rect.width * scale >= 64 && rect.height * scale >= 64) ? rect : nil
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        guard dragging else { return }
        dragging = false
        if selection != nil {
            finish(confirmed: true)
        } else {
            finish(confirmed: false)
        }
    }

    private func finish(confirmed: Bool) {
        if confirmed, let r = selection {
            let maxW = max(64, Int(maxWidth))
            let maxH = max(64, Int(maxHeight))
            let x = max(0, min(Int((r.minX * scale).rounded()), max(0, maxW - 64)))
            let y = max(0, min(Int((r.minY * scale).rounded()), max(0, maxH - 64)))
            let w = evenDimension(max(64, min(Int((r.width * scale).rounded()), maxW - x)))
            let h = evenDimension(max(64, min(Int((r.height * scale).rounded()), maxH - y)))
            onFinish(true, Int32(x), Int32(y), Int32(w), Int32(h))
        } else {
            onFinish(false, 0, 0, 0, 0)
        }
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.black.withAlphaComponent(0.32).setFill()
        bounds.fill()

        let hintAttrs: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 15, weight: .medium),
            .foregroundColor: NSColor.white
        ]
        let hint: String
        if let r = selection {
            hint = "松开鼠标确认区域  \(Int((r.width * scale).rounded())) × \(Int((r.height * scale).rounded()))   (Esc / 右键取消)"
        } else {
            hint = "按住鼠标左键拖动框选录制区域   (Esc / 右键取消)"
        }
        (hint as NSString).draw(at: NSPoint(x: 28, y: 24), withAttributes: hintAttrs)

        guard let r = selection else { return }
        NSColor.clear.setFill()
        r.fill(using: .copy)
        NSColor.systemBlue.setStroke()
        let border = NSBezierPath(rect: r)
        border.lineWidth = 2.5
        border.stroke()
    }
}

private final class RegionPickerSession {
    private let maxWidth: Int32
    private let maxHeight: Int32
    private let callback: OcRegionCallback
    private let user: UnsafeMutableRawPointer?
    private let lock = NSLock()
    private var completed = false
    private var window: NSWindow?

    init(maxWidth: Int32, maxHeight: Int32, callback: @escaping OcRegionCallback, user: UnsafeMutableRawPointer?) {
        self.maxWidth = maxWidth
        self.maxHeight = maxHeight
        self.callback = callback
        self.user = user
    }

    func present() {
        DispatchQueue.main.async { [weak self] in
            guard let self = self else { return }
            self.lock.lock()
            let alreadyDone = self.completed
            self.lock.unlock()
            guard !alreadyDone else { return }

            guard let screen = NSScreen.main ?? NSScreen.screens.first else {
                self.complete(confirmed: false, x: 0, y: 0, w: 0, h: 0)
                return
            }

            let w = RegionOverlayWindow(contentRect: screen.frame, styleMask: [.borderless], backing: .buffered, defer: false)
            w.isReleasedWhenClosed = false
            w.isOpaque = false
            w.backgroundColor = .clear
            w.level = .screenSaver
            w.sharingType = .none
            w.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]

            let view = RegionOverlayView(
                frame: CGRect(origin: .zero, size: screen.frame.size),
                scale: screen.backingScaleFactor,
                maxWidth: self.maxWidth,
                maxHeight: self.maxHeight
            ) { [weak self] confirmed, x, y, width, height in
                self?.complete(confirmed: confirmed, x: x, y: y, w: width, h: height)
            }
            w.contentView = view
            w.makeKeyAndOrderFront(nil)
            w.makeFirstResponder(view)
            NSApp.activate(ignoringOtherApps: true)
            self.window = w
        }
    }

    func cancel() {
        complete(confirmed: false, x: 0, y: 0, w: 0, h: 0)
    }

    private func complete(confirmed: Bool, x: Int32, y: Int32, w: Int32, h: Int32) {
        lock.lock()
        if completed {
            lock.unlock()
            return
        }
        completed = true
        lock.unlock()

        DispatchQueue.main.async { [weak self] in
            if let win = self?.window {
                win.orderOut(nil)
                win.contentView = nil
                win.close()
                self?.window = nil
            }
        }
        callback(user, confirmed ? 1 : 0, x, y, w, h)
    }
}

@_cdecl("oc_mac_pick_region")
public func ocMacPickRegion(
    _ maxWidth: Int32,
    _ maxHeight: Int32,
    _ callback: @escaping OcRegionCallback,
    _ user: UnsafeMutableRawPointer?
) -> UnsafeMutableRawPointer? {
    let session = RegionPickerSession(maxWidth: maxWidth, maxHeight: maxHeight, callback: callback, user: user)
    session.present()
    return Unmanaged.passRetained(session).toOpaque()
}

@_cdecl("oc_mac_pick_region_cancel")
public func ocMacPickRegionCancel(_ handle: UnsafeMutableRawPointer?) {
    guard let handle = handle else { return }
    let session = Unmanaged<RegionPickerSession>.fromOpaque(handle).takeRetainedValue()
    session.cancel()
}
