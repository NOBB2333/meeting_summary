# 脚本入口

在仓库根目录执行。Windows 需要 Rust、Visual Studio C++ 构建工具、Windows SDK（含 `fxc.exe`）和命令行可用的 7-Zip；首次准备会下载项目固定版本的 FFmpeg。

## Windows 本机打包

```powershell
.\scripts\setup.ps1
.\scripts\dev.ps1 build -Release
.\scripts\package.ps1 -Release
```

便携目录为 `release\OpenCap`，压缩包为 `release\OpenCap-windows-x64.zip`。默认是本机测试包；公开发行时需按 `THIRD_PARTY.md` 提供对应源码，使用 `-CorrespondingSourceDir <目录>`。开发运行使用 `.\scripts\dev.ps1`，测试和静态检查分别使用 `.\scripts\dev.ps1 test`、`.\scripts\dev.ps1 lint -- -D warnings`。

## macOS / Linux

```sh
./scripts/setup.sh
./scripts/dev.sh build --release
./scripts/package.sh
```

开发运行使用 `./scripts/dev.sh`。macOS/Linux 的默认调试运行复用 `target/debug`；Windows 开发运行以及带 `--release` 的开发运行使用 `target/opencap-dev`，正式构建使用 `target/release`。不同目标目录首次构建都会编译依赖。

### macOS 独立评审包

在仓库根目录执行以下命令，编译并打包调试版评审应用：

```sh
./scripts/package.sh --review --profile debug
```

默认产物为 `release/OpenCap Review.app`，Bundle ID 和签名标识均为 `org.opencap.OpenCap.Review`；应用名称和主窗口标题为 `OpenCap Review`。`--review` 是编译期身份，与正式版及 `--dev` 开发版分开；它不能与 `--dev` 同时使用。编译目录为 `target/opencap-review`；省略 `--profile debug` 时默认编译 release。`--output <新路径.app>` 只改变保存位置，同一评审包的多个副本仍共用评审身份。正式版和开发版的默认路径不会被评审包占用；目标应用正在运行时，默认会改存到 `release/builds/`，已有默认包会在替换前保留到该目录。

如需复用已编译的评审二进制，可使用：

```sh
./scripts/package.sh --review --profile debug --no-build --binary "$PWD/target/opencap-review/debug/opencap"
```

打包脚本会调用二进制的 `--build-identity`（只输出身份并退出），拒绝正式版或开发版二进制。请使用生成的 `.app` 进行后续评审，勿直接运行 `target` 中的可执行文件：该文件内嵌的单文件工具 plist 仍使用正式版标识；评审 bundle 的 plist 与签名标识才是独立的。

评审版默认将设置、会议索引、模型等保存在 `~/Library/Application Support/org.OpenCap.OpenCap-Review/`，录制输出在 `~/Movies/OpenCap Review/`，AI 凭据名称也使用 `OpenCap Review`。它继承开发版对 `OPENCAP_MODEL_DIR` 的忽略规则。用户在评审版中手动选择的目录或导入的文件不受沙箱隔离，应使用副本并避免选择正式版或开发版目录。

默认使用本机 ad-hoc 签名，重新构建后系统可能再次要求权限。如需尽量维持签名身份，使用同一个本机可用的 Apple Development 或 Developer ID 证书，例如：

```sh
./scripts/package.sh --review --profile debug --identity "Apple Development: YOUR NAME (TEAMID)"
```

也可设置 `OPENCAP_SIGNING_IDENTITY`；`--identity` 优先。权限由 macOS 按签名要求管理，稳定证书不能保证不再提示权限。打包时二进制仅以 `--build-identity` 启动并立即退出，不打开应用界面或请求采集权限。

## 其他脚本

- `runtime.ps1`、`toolchain.ps1`、`test-runtime.ps1`：Windows 依赖、工具链和运行库检查，由开发、打包和 CI 调用。
- `benchmark.ps1`、`diagnose-windows.ps1`：Windows 性能测量和诊断。
- `package-macos.py`、`package-linux.py`、`release.py`、`build-ffmpeg.sh`、`linux/`：跨平台打包及 GitHub Actions 发行工具。
- `create-upgrade-fixtures.sh`、`score-*-poc.py`：合成测试素材及模型评估工具；`tests/` 覆盖打包和发布。
