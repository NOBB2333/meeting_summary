# AwAUI `0.3.25` & AwA.Arc `0.3.10` 生产落地复盘：架构澄清、能力缺口与上游 Issue 追踪

> **背景**：本文记录将跨平台实时录屏与会议纪要桌面应用 **OpenCap**（`.NET 11` / `C# 15` / Windows + macOS）完整升级到 **`AwAUI 0.3.25`** + **`AwA.Arc 0.3.10`** + **`AwAUI.Media 0.3.25`** 的真实工程复盘，全部结论均直接核验自 NuGet 还原产物及上游仓库源码（[`AwAUI/AwAUI`](https://github.com/AwAUI/AwAUI) 与 [`AwAUI/AwA.Arc`](https://github.com/AwAUI/AwA.Arc)）。

---

## 一、两项关键事实澄清

### 1. 渲染后端澄清：AwAUI `0.3.25` **完全没有 Skia**
经过直接检查 `AwAUI.Desktop.App` / `AwAUI.Render` / `AwAUI.Desktop.macOS` `0.3.25` 的 `.nuspec` 与依赖图，AwAUI 已彻底移除 Skia，采用**纯 C# 自绘渲染引擎 + 原生 GPU RHI 抽象层**：
- 场景与图形层：`AwAUI.Render` + `AwAUI.Scene` + `AwAUI.Graphics` + `AwAUI.Text` + `AwAUI.Svg` + `AwAUI.Imaging`
- 平台 GPU RHI 后端：
  - macOS：`AwAUI.MacOS` + **`AwAUI.Rhi.Metal`**
  - Windows：`AwAUI.Win32` + **`AwAUI.Rhi.D3D11`**
  - Linux：`AwAUI.X11` / `AwAUI.Wayland` + **`AwAUI.Rhi.Vulkan`** / **`AwAUI.Rhi.Gles`**

### 2. 版本号澄清：`0.3.25` 与 `0.3.10` 是两个独立仓库的最新版本
- **`AwAUI.*`（核心框架与媒体）**：来自 `AwAUI/AwAUI`，最新稳定版 **`0.3.25`**（OpenCap 已全部升级至 `0.3.25`）。
- **`AwAUI.Arc.*`（AwA.Arc 设计系统与 AI/Markdown 组件）**：来自独立仓库 `AwAUI/AwA.Arc`，最新稳定版就是 **`0.3.10`**（依赖 `AwAUI >= 0.3.23`），并非落后版本。

---

## 二、向 `AwAUI/AwAUI` 反馈的真实缺失能力与文档问题

| 编号 | 模块 | 实测问题 / 缺失能力（源码核验） | 建议改进方案 |
| :--- | :--- | :--- | :--- |
| **A-1** | `AwAUI.Platform`（`WindowCapabilities` / `WindowOptions`） | `WindowCapabilities` 已覆盖 `MultipleWindows`、`Topmost`、`TransparentBackground`、`CanActivate`、`DesktopLayer` 等 21 项能力，但**缺少窗口防录屏排除 API（`ExcludeFromCapture`）**。录屏、会议、提词器、隐私工具每端都不得不手写 Win32 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 与 macOS `NSWindow.sharingType = .none` P/Invoke。 | 在 `WindowCapabilities` 增加 `ExcludeFromCapture` 标志，并在 `WindowOptions` / `WindowImpl` 提供跨平台 `SetExcludeFromCapture(bool)`。 |
| **A-2** | `AwAUI.Media`（`MediaContracts.cs` / `Video.cs`） | 1）`MediaPresentationMode` 目前仅有 `NativeOverlay`（经 `NativeViewHost` 叠加，会产生 **Airspace 遮挡**，弹窗/下拉菜单被原生视频层盖住，业务层必须手动把每个弹窗状态绑到 `SuppressNativeView`）与 `HeadlessOrSoftware`。<br>2）**文档字段名与实际 API 不一致**：官方文档示例中写 `e.State`，实际 `MediaStateChangedEventArgs`（`src/Media/AwAUI.Media/MediaContracts.cs:210-220`）的属性名是 **`e.CurrentState`** 与 `e.PreviousState`。 | 1）规划基于 `AwAUI.Rhi.*` 共享纹理（D3D11 Shared Texture / Metal `CVMetalTextureCache` / Vulkan External Memory）的 GPU 合成模式，使 `<Video>` 正常参与 CSS z-index、圆角与字幕浮层合成；<br>2）同步修正 `AwAUI.Media` 文档中的 `e.State` → `e.CurrentState`。 |
| **A-3** | `AwAUI.Media`（采集侧） | `AwAUI.Media` 当前仅覆盖**播放**，缺少跨平台音视频采集与设备枚举抽象（麦克风、系统声 Loopback、屏幕/窗口列表与预览帧），录屏/会议/语音输入应用必须在各平台分别维护 WASAPI/WGC 与 Swift ScreenCaptureKit/CoreAudio 桥接。 | 建议作为长期路线图评估独立的 `AwAUI.Media.Capture` 可选包（至少提供跨平台音频输入设备枚举与权限状态查询）。 |
| **A-4** | `AwAUI.Shadcn` | `AwAUI.Shadcn` 目前仅有 `CodeBlock`，**缺少 Markdown / 流式 Markdown 渲染组件**，导致需要流式 AI 纪要/对话的桌面工具无法在纯 Shadcn 栈内闭环，只能切换至 `AwA.Arc` 或混用组件库。 | 建议将 Markdown 渲染能力下沉为框架无关的基础包，或在 `AwAUI.Shadcn` 中补齐官方 Markdown 渲染组件。 |
| **A-5** | `AwAUI.UI` / `AwAUI.Desktop.App` / `AwAUI.Generators`（**高严重度 DX Bug**） | `AwAUI.Generators 0.3.25` 虽已发布，但**未被 `AwAUI.UI` / `AwAUI` / `AwAUI.Desktop.App` / `AwAUI.Markup` 随包引入**。`AwAUI.Markup` 仅为 `.awaui` 文件生成代码；项目里所有手写纯 C# `Component` 子类（如 `ScrollPane`、`SplitPanels` 等容器组件）若未显式安装 `AwAUI.Generators` 且未手动覆写 `PropsEqual` / `AdoptProps`，将**零警告静默继承** `Component.PropsEqual => true` / `AdoptProps => {}`，导致父级 `.awaui` 状态更新后容器下整棵子树永远停留在首次挂载帧、按钮看起来“全部点不动”。 | 1）随 `AwAUI.UI`（或 `AwAUI` / `AwAUI.Desktop.App`）默认下发 `AwAUI.Generators` 分析器，让纯 C# `Component` 开箱获得 `ComponentGlueGenerator` 与诊断；<br>2）对声明了公开可写 Props / `Children` 却未覆写 `PropsEqual`/`AdoptProps` 的组件在编译期或 Debug 运行期发出明确告警。 |

---

## 三、向 `AwAUI/AwA.Arc` 反馈的真实缺陷与 DX 痛点

| 编号 | 模块 | 实测问题（源码核验） | 建议改进方案 |
| :--- | :--- | :--- | :--- |
| **R-1** | `AwAUI.Arc.Audio` & `AwAUI.Arc.Video` (`0.3.10`) | **Windows 与 Linux 无原生播放后端，静默回落到 Mock**。上游 `main` 实测：`src/AwA.Arc.Audio/` 仅有 `MacAvAudioBackend.cs` 与 `SimulatedAudioBackend.cs`；`src/AwA.Arc.Video/Playback/` 仅有 `MacAvVideoBackend.cs` 与 `SimulatedVideoBackend.cs`。跨平台应用在 Windows/Linux 上引入后进度条会动但完全无真实音画输出。 | 1）将 `AwA.Arc.Audio` / `AwA.Arc.Video` 底层桥接到官方已实现三端原生播放的 **`AwAUI.Media`**（Win Media Foundation / macOS AVFoundation / Linux GStreamer）；<br>2）在尚未支持前，于 `catalog.json` 与运行时日志明确提示当前运行在模拟后端，避免静默假播放。 |
| **R-2** | `AwA.Arc.Extras` / `StatusDot` / 文档细节 | 1）`FileDropzone` 需显式调用 `ArcExtrasControls.Register()`，仅调 `ArcControls.Register()` 时会完全无样式且无警告；<br>2）`StatusDot` 默认 `ShowLabel = true` 且硬编码英文 `"Online"`/`"Offline"`，在中文界面仅作圆点指示器时容易意外露出英文（需逐处手写 `ShowLabel="false"`）；<br>3）暗黑模式选择器 `[data-arc-theme="dark"]` 与桌面端用 `NumberField`（而非移动端 `NumberStepper`）建议在 Quickstart/llms 文档顶部醒目标注。 | 1）`ArcTheme.Register()` 或首次挂载未注册 Extras 控件时在 Debug 模式输出明确诊断提示；<br>2）`StatusDot` 在未显式提供 `Label` 时支持纯圆点模式或接入本地化目录（关联 `#74`）；<br>3）补充文档醒目提示。 |

---

## 四、已提交上游 GitHub Issue 追踪

| 上游仓库 | Issue | 主题 | 状态 |
| :--- | :--- | :--- | :--- |
| **`AwAUI/AwAUI`** | [#274](https://github.com/AwAUI/AwAUI/issues/274) | 桌面录屏与媒体场景能力补齐建议（`Window ExcludeFromCapture`、`AwAUI.Media` 纹理合成与 `e.CurrentState` 文档勘误、`AwAUI.Media.Capture`、`AwAUI.Shadcn` Markdown） | Open (2026-12-27) |
| **`AwAUI/AwAUI`** | [#275](https://github.com/AwAUI/AwAUI/issues/275) | `AwAUI.UI` / `AwAUI.Desktop.App` 未随包分发 `AwAUI.Generators`，导致手写 C# `Component` 子类静默继承 `PropsEqual => true` 并冻结整棵子树（OpenCap 已在全部 13 个纯 C# 组件显式覆写 `PropsEqual` / `AdoptProps` 完成规避） | Open (2026-12-27) |
| **`AwAUI/AwA.Arc`** | [#75](https://github.com/AwAUI/AwA.Arc/issues/75) | `AwAUI.Arc.Audio` & `Video` 在 Windows/Linux 静默回落模拟后端，建议桥接至 `AwAUI.Media`（附 `ArcExtrasControls.Register()` / `StatusDot` / 文档 DX 建议） | Open (2026-12-27) |
