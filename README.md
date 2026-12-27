# OpenCap · 本地优先会议录制、文字快剪与 AI 纪要工作台

> 基于 **`.NET 11` / `C# 15` + `AwAUI 0.3.25`（纯 C# 自绘 GPU RHI，无 Skia / 无 WebView）+ `AwA.Arc 0.3.10` + `AwAUI.Media 0.3.25` + `Sherpa-ONNX 2.0.4` + `WebRTC APM 1.4.2` + `FFmpeg 9`** 打造的跨平台（Windows / macOS）本地优先会议工作台：零遥测、音视频默认不出本机，支持 3–4 小时超长会议双轨录制、实时回声消除、多渠道转写（本地旗舰 + 6 大云端通道）、文字快剪、双语字幕与 AI 结构化纪要。
>
> **项目分支说明**：本仓库主分支 (`main`) 为 **C# / `.NET 11` / `AwAUI 0.3.25` 深度重构版（v3.0+）**；原 Rust + GPUI 版本完整保留在 [`rust`](https://github.com/NOBB2333/meeting_summary/tree/rust) 分支。

![录制工作台（浅色）](docs/screenshots/record-workbench-light.png)

---

## 核心特性

1. **双屏录制工作台（`.awaui` + Tailwind v4 + AwA.Arc 0.3.10）**
   - **第一屏**：左 64% 实时画面预览（`整个屏幕` / `应用窗口` / `指定区域` / `仅录音` 四模式、3 列缩略图选屏/选窗、鼠标框选、录中零中断热切）；右 36% 专属配置面板（系统声/麦克风独立开关与 60fps 零重绘 GPU 电平表、**WebRTC AEC3 回声消除**开关与降噪徽章、画质预设、6 档语音转写切换与主录制按钮）。
   - **第二屏（向下滚动）**：左 58% `LiveTranscriptPanel`（`ItemsRepeater` 虚拟化 + 智能自动滚动 + 向上翻阅浮窗定位 + 说话人色标）；右 42% `会中笔记`（支持一键插时间戳）与 `实时 AI 纪要`（`AwA.Arc.Markdown`）。
   - **全局 48px 录制状态条（`GlobalRecordingDock`）**：跨页面常驻，切去会议库或设置页也能随时看计时、双轨电平、暂停与停止。
2. **商业级双轨音频 DSP 与跨平台原生采集**
   - **双端统一采集**：Windows（WGC / GDI + WASAPI Loopback/Mic）与 macOS（Swift 原生桥接 `ScreenCaptureKit` + `CoreAudio` / `AVAudioEngine`），统一收口于单一 `OpenCap.Platform` 项目（按目标 OS 条件编译，NativeAOT 零冗余）。
   - **真实声学回声消除（AEC）**：`WebRTC AEC3 + HPF + AGC2` 主链 + SIMD NLMS 兜底（41.6 dB ERLE），仅净化麦克风转写支路，原始音轨完全无损留存（`tracks/system.m4a` + `tracks/microphone.m4a`）。
   - **进程内 `libavfilter` AutoDSP**：`SpectralTiltAnalyzer` 自动检测低频发闷会议录音，按需串联 `anlmdn`（含 FFmpeg 9 尾部对齐防护）+ Clarity EQ + `loudnorm`，非破坏性预处理不改动原文件。
3. **本地旗舰 ASR + 6 渠道商业级切换（`Sherpa-ONNX 2.0.4`）**
   - **本地共享调度**：`SharedOfflineInferenceScheduler` 让单个离线旗舰模型同时服务系统声与麦克风双轨，配合 250ms 句首防吞预卷（`SpeechHistoryRing`）、`TEN-VAD` / `Silero VAD`、`GTCRN` / `DPDFNet` 神经降噪、确定性术语表纠偏与双轨残余回声防护。
   - **覆盖 2024–2026 主流离线模型**：`FireRedASR2 AED / CTC`、`Qwen3-ASR 0.6B`、`FunASR-Nano`、`Whisper Large-v3 Turbo`、`Paraformer (INT8/FP32)`、`SenseVoice (INT8/FP32)`、`Zipformer` 流式与 `CAM++` / `ERes2Net` 声纹分离。
   - **6 大转写渠道热切换**：本地旗舰、本地流式、OpenAI 兼容（Whisper）、阿里百炼 DashScope、火山引擎豆包 ASR v3 / 本地桥接、Deepgram Nova-3（密钥存系统安全凭据库）。
4. **会议与剪辑工作室**
   - 内置 **`AwAUI.Media 0.3.25`** 跨平台原生音视频播放器（Windows Media Foundation / macOS AVFoundation / Linux GStreamer）+ 交互式波形条 + 点击句段跳播。
   - 语气词自动标记、文字勾选快剪、多段音视频拼接、中英双语 SRT 生成、流式 AI 纪要与 `AwA.Arc.Chat` 会议问答，支持导出 `TXT` / `MD` / `SRT` / `JSON` / `DOCX`。

---

## 项目结构（7 个工程，极简清晰）

```text
OpenCap.slnx
├── src/
│   ├── OpenCap.App/          # AwAUI 0.3.25 + .awaui + Tailwind v4 + AwA.Arc 0.3.10 + AwAUI.Media 桌面主程序
│   │   ├── Shell/            # StudioShell.awaui（可折叠侧栏、顶栏、全局录制条）
│   │   ├── Pages/            # RecordPage / LibraryPage / TranscribePage / SettingsPage (.awaui)
│   │   ├── Components/       # 零重绘叶子组件（Preview / Meters / Timer / Waveform / Virtualized Transcript）
│   │   ├── Styles/           # app.css (Tailwind v4) + 01-tokens ~ 04-workbench OKLCH 样式分层
│   │   └── RecordingEngine.cs# 共享时钟双轨录制、热切、AEC3、多渠道 ASR 编排
│   ├── OpenCap.Platform/     # 单一跨平台采集层（Common/ + Windows/ + MacOS/ + Swift 桥接，条件编译）
│   ├── OpenCap.Media/        # FFmpeg 9 进程内滤镜图 (AutoDSP/anlmdn)、WebRTC AEC3、NLMS、混音、快剪拼接
│   ├── OpenCap.Speech/       # Sherpa-ONNX 2.0.4、VAD/降噪/声纹、术语表、6 渠道 ASR 注册中心
│   ├── OpenCap.Core/         # NativeAOT 存储、SQLite FTS 检索、商业契约、插件槽位与设置
│   └── OpenCap.AI/           # 多厂商流式 LLM 纪要、校对、翻译与会议问答客户端
└── tests/
    └── OpenCap.Tests/        # xUnit v3 单元测试（28 用例：存储/检索/导出/AEC/DSP/VAD/回声防护/渠道）
```

---

## 快速启动与验证

- **环境要求**：**.NET 11 SDK (`11.0.100`)**；macOS 需已安装 Xcode Command Line Tools（用于 `swiftc` 编译原生桥接）。

### macOS（zsh）
```zsh
# 若本机 shell 的 DOTNET_ROOT 指向旧版 SDK，请显式指定 11.0.100
dotnet run --project src/OpenCap.App/OpenCap.App.csproj

# 热重载开发模式（需安装全局工具 AwAUI.Cli 0.3.25）
awaui dev src/OpenCap.App
```

### Windows（PowerShell）
```powershell
dotnet run --project src/OpenCap.App/OpenCap.App.csproj
# 或使用辅助脚本
pwsh -File scripts/run-desktop.ps1
```

### 编译、静态检查与测试
```sh
awaui check src/OpenCap.App
dotnet build OpenCap.slnx
dotnet test tests/OpenCap.Tests/OpenCap.Tests.csproj
```

### 本地打包与自动发布（GitHub Releases）

```sh
# macOS（支持在 Apple Silicon 上直接打包 osx-arm64 与交叉打包 osx-x64，默认 ad-hoc 签名）
bash scripts/package-macos-app.sh osx-arm64 3.0.0
bash scripts/package-macos-app.sh osx-x64 3.0.0

# Windows（支持 win-x64 与 win-arm64，自动生成 .zip 与 .sha256）
pwsh -File scripts/package-release.ps1 -Rid win-x64 -Version 3.0.0
pwsh -File scripts/package-release.ps1 -Rid win-arm64 -Version 3.0.0
```

推送版本标签即可自动触发 GitHub Actions [Release](.github/workflows/release.yml)（无需任何额外密钥即可产出 macOS ad-hoc `.dmg`/`.zip` + Windows `.zip` + `SHA256SUMS.txt` + `update.json` 供应用内版本检测使用；也可在 Actions 页面通过 `workflow_dispatch` 手动触发）：

```sh
git tag v3.0.0
git push origin v3.0.0
```

---

## 延伸文档

- [系统架构说明](docs/architecture.md)
- [多方案横评与 30s 真实模糊录音识别率实测](docs/benchmark-comparison.md)
- [AwAUI 0.3.25 / AwA.Arc 0.3.10 落地复盘、能力缺口与上游 Issue 追踪](docs/awaui-feedback-and-gaps.md)
- [第三方依赖与许可证声明](THIRD_PARTY.md)
