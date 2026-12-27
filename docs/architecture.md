# OpenCap 系统架构与模块边界

> 技术栈：`.NET 11` / `C# 15` · `AwAUI 0.3.25`（纯 C# 自绘 GPU RHI，零 Skia / 零 WebView）· `AwA.Arc 0.3.10` · `AwAUI.Media 0.3.25` · `Sherpa-ONNX 2.0.4` · `WebRTC APM 1.4.2` · `FFmpeg 9.0.2`

```mermaid
flowchart LR
    UI["OpenCap.App<br/>.awaui + Tailwind v4 + AwA.Arc 0.3.10<br/>AwAUI.Media 0.3.25"] --> PLAT["OpenCap.Platform<br/>Common + Windows (WGC/WASAPI)<br/>+ MacOS (Swift SCK/CoreAudio)"]
    UI --> MEDIA["OpenCap.Media<br/>FFmpeg 9 libavfilter AutoDSP<br/>WebRTC AEC3 + NLMS + 剪辑拼接"]
    UI --> SPEECH["OpenCap.Speech<br/>Sherpa-ONNX 2.0.4 共享双轨<br/>VAD / 声纹 / 6 大 ASR 渠道"]
    UI --> AI["OpenCap.AI<br/>流式纪要 / 校对 / 翻译 / 问答"]
    UI --> CORE["OpenCap.Core<br/>NativeAOT 存储 / SQLite 索引<br/>商业契约 / 插件槽位 / 设置"]
    PLAT --> CORE
    PLAT --> MEDIA
    MEDIA --> CORE
    SPEECH --> CORE
    SPEECH --> MEDIA
    AI --> CORE
```

---

## 1. 工程职责划分（6 个源码工程 + 1 个测试工程）

| 工程 | 职责与边界 | 关键文件 |
| :--- | :--- | :--- |
| **`OpenCap.Core`** | 领域契约、NativeAOT 源码生成 JSON、会议目录存储（一会议一目录）、SQLite 中文检索、导出器、设置与可选音频插件契约。零 UI 依赖。 | `Simple/AppSettings.cs`, `Simple/MeetingStore.cs`, `Simple/CommercialContracts.cs`, `Plugins/AudioPluginContracts.cs` |
| **`OpenCap.Platform`** | **单一跨平台采集工程**：`Common/` 放抽象接口与缓冲会话；`Windows/` 放 WGC/GDI + WASAPI；`MacOS/` 放 Swift `OpenCapMacBridge.swift`（MSBuild 自动编入 `obj/libopencap_macos.dylib`）+ ScreenCaptureKit / CoreAudio 桥接。通过 `<Compile Remove>` 按 `OpenCapTargetOS` 条件剔除非目标 OS 代码，兼顾代码整洁与 NativeAOT 零膨胀。 | `Common/ICapturePlatformServices.cs`, `Windows/WindowsCapturePlatformServices.cs`, `MacOS/MacCapturePlatformServices.cs`, `MacOS/Native/OpenCapMacBridge.swift` |
| **`OpenCap.Media`** | FFmpeg 9 动态绑定与 CLI 封装：进程内 `libavfilter` 降噪/自动发闷检测（`SpectralTiltAnalyzer` + `anlmdn` 尾部对齐防护 + Clarity EQ + `loudnorm`）、WebRTC AEC3 协调器 + SIMD NLMS 兜底、双轨混音、快剪与多段拼接、波形提取。 | `FfmpegAudioFilterGraph.cs`, `DualTrackAecCoordinator.cs`, `FallbackNlmsAec.cs`, `FfmpegCli.cs` |
| **`OpenCap.Speech`** | 全面迁移至 `SherpaOnnx 2.0.4` 官方托管 API：`SpeechHistoryRing` 250ms 句首防吞预卷、`VadModelFactory`（`TEN-VAD` + `Silero VAD`）、`NeuralSpeechDenoiser`（`GTCRN` + `DPDFNet`）、`SharedOfflineInferenceScheduler`（单模型双轨共享）、`DualTrackEchoGuard`、`GlossaryPostProcessor` 与 `Channels/` 6 渠道注册中心。 | `OfflineFileTranscriber.cs`, `LiveSentenceTranscriber.cs`, `SharedOfflineInferenceScheduler.cs`, `Channels/AsrChannelRegistry.cs` |
| **`OpenCap.AI`** | OpenAI / Anthropic 兼容流式客户端，支持多配置管理、远端 `/models` 拉取、会中实时纪要、会后全文校对、双语字幕翻译与会议问答。 | `OpenAiCompatibleClient.cs` |
| **`OpenCap.App`** | AwAUI `0.3.25` 桌面宿主与 UI：`.awaui` 单文件页面、Tailwind v4 + 4 层 OKLCH CSS、隔离零重绘叶子组件（预览、电平表、计时器、波形、`ItemsRepeater` 字幕）、`AwAUI.Media` 跨平台播放器、`Platform.Tray` / `Platform.SecureStorage` 集成及 `RecordingEngine` 编排。 | `Shell/StudioShell.awaui`, `Pages/*.awaui`, `Components/*.cs`, `RecordingEngine.cs` |

---

## 2. 核心数据流

### 2.1 双轨录制与实时转写链路
1. **统一时钟启动**：`RecordingEngine` 通过 `ICapturePlatformServices.CreateSharedClock()` 创建单一单调时钟，并行拉起画面、系统声（远端）与麦克风（本机）三条采集流。
2. **无损落盘 + 净化转写分叉**：
   - 原始音频无损分别落盘为 `tracks/system.m4a` 与 `tracks/microphone.m4a`（并混流输出兼容单轨 `recording.mp4` / `recording.m4a`）；
   - 麦克风转写支路实时经 `DualTrackAecCoordinator`（以系统声作为远端参考信号做 WebRTC AEC3 回声消除），再进入本地 `SharedOfflineInferenceScheduler` 或所选云端 ASR 渠道；
   - 两条轨产出的句段再经 `DualTrackEchoGuard`（过滤残余串音）与 `GlossaryPostProcessor`（确定性术语纠偏），按 120ms 节流推送到独立组件 `LiveTranscriptPanel`。
3. **零中断热切**：录中切换窗口/显示器/框选区域/仅录音时，仅重建画面会话并沿用同一 `SharedRecordingClock`，音频采集与实时转写全程不中断。

### 2.2 高性能零重绘 UI 分层
- **AwAUI 渲染管线**：使用纯 C# 自绘 GPU RHI（macOS `AwAUI.Rhi.Metal`、Windows `AwAUI.Rhi.D3D11`、Linux `AwAUI.Rhi.Vulkan`/`Gles`），**无 Skia、无 WebView**。
- **高频状态隔离**：
  - `RecordingTimerLeaf`：使用 `Text.BindFormatted<TimeSpan>` + `contain: layout size`，计时跳动零整页重绘；
  - `DualAudioMeterLeaf`：直接通过 `Element.SetVisualOverride(ScaleX)` 在 GPU 侧更新进度条，零布局回流；
  - `LivePreviewStageLeaf`：独占订阅 `PreviewFrame`，15fps 预览帧绝不触发配置栏与字幕重绘；
  - `LiveTranscriptPanel` & `VirtualizedTranscriptEditor`：使用 `ItemsRepeater` 虚拟化与静态 CSS 类（`oc-spk-0..5`）保持 `O(1)` 样式共享。

### 2.3 本地隐私与存储布局
每个会议独立存放于单个目录，全部元数据采用 NativeAOT 源生成 JSON：
```text
<MeetingsRoot>/<MeetingFolder>/
├── meeting.json          # 会议元数据、标题、时长、媒体路径与模式
├── recording.mp4 | .m4a  # 兼容主媒体文件（快剪/降噪绝不覆盖原文件）
├── tracks/               # system.m4a / microphone.m4a / tracks.json（双轨分轨留存）
├── transcript.json       # 带时间戳、说话人、保留/剪除标记、双语译文与语气词标记的逐字稿
├── summary.md            # AI 结构化会议纪要
└── notes.txt             # 会中手工笔记
```
全局检索使用独立可重建的 SQLite FTS 索引；AI 与云端 ASR API Key 经 `SecretVault` 写入操作系统安全凭据库（`Platform.SecureStorage`）。
