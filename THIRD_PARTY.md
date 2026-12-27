# 第三方依赖与许可声明

本项目自有源码采用 **MIT License**（详见 [LICENSE](LICENSE)）。以下列出当前 `Directory.Packages.props` 声明的核心第三方运行库与对应许可（以 `dotnet restore` 实际还原为准）：

| 组件 / NuGet 包 | 版本 | 许可类型 | 用途 |
| :--- | :--- | :--- | :--- |
| **AwAUI**（`AwAUI.Desktop.App` / `Markup` / `Tailwind` / `Controls` / `Icons.Lucide` / `Media` / `Media.Desktop` / `DevTools` / `Headless`） | `0.3.25` | 上游许可 | 纯 C# 跨平台自绘 GPU RHI UI 引擎（Metal / D3D11 / Vulkan / GLES）与原生音视频播放 |
| **AwA.Arc**（`AwAUI.Arc` / `Themes.Corners` / `Markdown` / `StreamMark` / `Chat`） | `0.3.10` | MIT | OKLCH 设计系统、弹簧动效组件、流式 Markdown 与 AI 对话组件 |
| **Sherpa-ONNX**（`org.k2fsa.sherpa.onnx`） | `2.0.4` | Apache-2.0 | 本地离线/流式语音识别、VAD（Silero / TEN-VAD）、标点、声纹与神经降噪推理（模型按需下载，不纳入本仓库） |
| **SoundFlow WebRTC APM**（`SoundFlow.Extensions.WebRtc.Apm`） | `1.4.2` | MIT / BSD-3-Clause (WebRTC) | 实时声学回声消除（AEC3）、高通滤波与自动增益控制 |
| **FFmpeg.AutoGen**（`FFmpeg.AutoGen.Bindings.DynamicallyLoaded`） | `9.0.1.1` | LGPL-3.0 | FFmpeg 9 C ABI 动态绑定 |
| **DevEnvy FFmpeg Binaries**（`DevEnvy.FFmpeg.Binaries.GPLv3.Runtime.*`） | `9.0.2.1800` | GPL-3.0 | 跨平台 FFmpeg 9 共享库（解码、编码、进程内滤镜 `anlmdn` / Clarity EQ / `loudnorm`） |
| **Microsoft.Data.Sqlite** / **Microsoft.Extensions.DependencyInjection** | `11.0.1` | MIT | 本地会议 FTS 检索索引与依赖注入 |
| **xUnit v3**（`xunit.v3` / `xunit.runner.visualstudio` / `Microsoft.NET.Test.Sdk`） | `4.0.4` / `4.0.2` / `18.13.0` | Apache-2.0 / MIT | 仅测试工程使用，不随应用分发 |
