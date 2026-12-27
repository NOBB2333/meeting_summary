# OpenCap — AI Agent Coding Rules (`AGENTS.md`)

> Workspace: **OpenCap** (`.NET 11` / `C# 15` / `AwAUI 0.3.25` + `AwA.Arc 0.3.10` + `AwAUI.Media 0.3.25` + `Sherpa-ONNX 2.0.4` + `WebRTC APM 1.4.2` + `FFmpeg 9`)
> Official AwAUI Docs: `https://awaui.com/llms.txt` · Rules: `https://awaui.com/llms/rules.txt`
> Official AwA.Arc Docs: `https://awaui.com/arc/llms.txt` · Rules: `https://awaui.com/arc/packs/rules.txt`

---

## 1. Workspace Skills (Load On Demand)

Before editing UI, CSS, `.awaui` markup, AwA.Arc components, or C# 15 code, activate the matching skill under `.agents/skills/`:

| Skill | Path | When to use |
| :--- | :--- | :--- |
| **`awaui-debug`** | `.agents/skills/awaui-debug/SKILL.md` | Live UI snapshot, inspect, hot-reload verification, metrics, a11y, screenshots (`awaui dev` / `awaui debug`) |
| **`awaui-authoring`** | `.agents/skills/awaui-authoring/SKILL.md` | Writing `.awaui` SFC or pure C# UI, Tailwind v4 CSS, Shadcn/Fluent stacks, `Platform` & `AwAUI.Media` APIs |
| **`awa-arc`** | `.agents/skills/awa-arc/SKILL.md` | Using `AwAUI.Arc.*` (`AwA.Arc`) components, OKLCH design tokens, `ArcTheme`, Motion, `Audio`/`Video`/`Chat`/`Markdown` |
| **`csharp-15`** | `.agents/skills/csharp-15/SKILL.md` | `.NET 11` / `C# 15` syntax (`union`, `closed class`, `with(...)` collection args, extension indexers, memory safety) |

<!-- awaui-debug -->
For AwAUI desktop UI changes, use the `awaui-debug` skill (`.agents/skills/awaui-debug/SKILL.md`). Reuse a live session, snapshot before editing, and verify the hot-reloaded UI before finishing.

---

## 2. Official AwAUI AI Context Packs (Tiered Fetch Strategy)

Do **not** blindly fetch `/llms-full.txt` (~1.8 MB). Pull only the task-scoped pack needed:

- **Base rules**: `https://awaui.com/llms/rules.txt` (local mirror: `.agents/skills/awaui-authoring/references/awaui-rules-full.md`)
- **Scaffolding / `.awaui` / Tailwind v4**: `https://awaui.com/llms/quickstart.txt`
- **Pure C# code-first UI & 60fps zero-rebuild**: `https://awaui.com/llms/csharp.txt`
- **Shadcn UI stack**: `https://awaui.com/llms/shadcn.txt`
- **Fluent / DataGrid / MVVM stack**: `https://awaui.com/llms/fluent.txt`
- **Cross-platform hosting, OS services, `AwAUI.Media`, `AwAUI.WebView`**: `https://awaui.com/llms/platforms.txt`
- **Charts, Lucide icons, custom rendering, animations**: `https://awaui.com/llms/visuals.txt`
- **AwA.Arc design system**: `https://awaui.com/arc/llms.txt` + `https://awaui.com/arc/catalog.json`
- **Single doc page as Markdown**: `https://awaui.com/docs/{slug}.md` (append `?locale=zh-CN` for Chinese)

---

## 3. AwAUI 14 Hard Anti-Hallucination Rules (MUST Follow)

1. **Only 7 runtime-supported intrinsic elements exist**: `div`, `text`, `span`, `img`, `input`, `textarea`, `svg` (`<path>` inside `<svg>` only; `<canvas>` and standalone `<path>` report `AW4012`). NEVER emit HTML tags like `<p>`, `<h1>`–`<h6>`, `<strong>`, `<header>`, `<main>`, `<section>`, `<ul>`, `<li>`, `<button>`, or `<a>`.
2. **`class` vs `Class` casing is strict**: Intrinsic elements (`<div>`, `<text>`, `<span>`) use lowercase `class="..."`; C#/`.awaui` components (`<Card>`, `<Button>`, `<Input>`) use PascalCase `Class="..."`.
3. **No `<LucideIcon>` component exists**: Render Lucide icons with `<Icon Document="@LucideIcons.Plus" Size="16px" />` (`AwAUI.UI` + `AwAUI.Icons.Lucide`) or `<Svg Document="@LucideIcons.Sun" Class="..." />`.
4. **Window construction uses `WindowOptions`**: NEVER write `new Window { Width = ..., Height = ... }`. Override `Application.CreateMainView()` + `ConfigureMainWindow(WindowOptions)` or pass `w => ...` to `Run<MainPage>(args, ...)`.
5. **Prevent visual stack tag collisions**: Pick ONE primary visual stack per app (`AwA.Arc`, `AwAUI.Shadcn`, or `AwAUI.Controls` Fluent). In Shadcn projects, set `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` in `.csproj`.
6. **Never use Avalonia XAML or Web/JS DOM APIs**: Do NOT emit `{Binding}`, `x:DataType`, `StackPanel.Orientation`, `StyledProperty`, `TopLevel.GetTopLevel`, `window`, `document`, React/JSX, or npm instructions.
7. **Immutable updates for reactive collections**: Replace collection references (`_items.Update(list => ...)` or assign a new list) instead of mutating `List<T>` in place.
8. **Always put `@key` / `Key` on loop items**: Every loop rendering components or interactive rows MUST supply a stable key (`@key="item.Id"` or `Key = item.Id`).
9. **Shared primitive enums**: Import `@using AwAUI.Controls.Primitives` in `_Imports.awaui` whenever using `Side`, `Orientation`, or `Direction`.
10. **Controlled props & bindings**: Intrinsic `<input>` supports `@bind`; components expose `Value`/`ValueChanged`, `Checked`/`CheckedChanged`, `Open`/`OpenChanged`, `Pressed`/`PressedChanged`.
11. **NativeAOT / Trim-safe & `partial` C# Components by default**: Avoid `System.Reflection` or dynamic `Type.GetType`; use Roslyn source-generated `.awaui`, `System.Text.Json` source generation, and explicit registrars. **EVERY custom C# `Component` subclass with public properties MUST be declared `partial`** (`public sealed partial class ... : Component`) so `AwAUI.Generators` generates `PropsEqual` and `AdoptProps` — omitting `partial` causes `Component.PropsEqual` to default to `true`, silently freezing the entire child subtree against parent re-renders!
12. **Clean host separation**: Keep shared UI decoupled from platform heads (`Desktop.Windows`, `Desktop.macOS`, `Desktop.Linux`). Attach DevTools only in `#if DEBUG` via `.UseDevToolsPanel()`.
13. **High-Performance Zero-Rebuild Components**:
    - NEVER mutate `State<T>.Value` inside 16ms frame loops, `OnPointerMove`, or `OnScroll`, and NEVER read `ScrollController.ReactiveOffset*` inside `Build()`.
    - Isolate high-frequency indicators (timers, audio meters, preview frames) into small leaf components; use `Text.BindFormatted<T>` + `contain: layout size` for counters/timers, `[Motion]` + `BindVisual` / `Element.SetVisualOverride` for 60–120fps motion, `State<T>.Peek()` outside `Build()`, and `Reactive.Batch(...)` for multi-state updates.
    - Dispose all timers, sessions, and adapters in `OnUnmount()`.
14. **Use Unified `AwAUI.Platform` & `AwAUI.Media` APIs**: NEVER hallucinate WPF/WinForms/MAUI/Avalonia OS APIs (`OpenFileDialog`, `NotifyIcon`, `MessageBox.Show`, `MediaElement`, `StorageProvider`). Use `Platform.Files`, `Platform.Clipboard`, `Platform.Dialogs`, `Platform.Launcher`, `Platform.Tray`, `Platform.HotKeys`, `Platform.SecureStorage`, `Platform.Settings`, and `AwAUI.Media` / `AwAUI.Arc.Audio` / `AwAUI.Arc.Video`.

---

## 4. AwAUI Performance & CSS Guardrails

- **No disk/IO work in `Build()`**: Never call `Directory.*`, `File.*`, or model catalog scans (`FindKnownLocations()`) inside `Component.Build()`. Cache results in state and refresh asynchronously.
- **Virtualize long lists**: Collections > ~100 items (such as 3–4h meeting transcripts with 2,000+ segments) MUST use `ItemsRepeater` with a constrained viewport (`flex: 1; min-height: 0`), fixed `ItemHeight`, and cached `ItemTemplate`/`ItemKey` delegates.
- **Preserve O(1) StyleSharing**: Avoid per-row inline `style="..."`, per-row `id`, `opacity < 1`, or `position: relative` on repeated list rows; use static CSS classes or Tailwind v4 utilities instead.
- **Avoid `PropsEqual` churn**: Do not pass fresh `.ToList()` snapshots or loop-capturing closures as child props in loops when stable props/method groups work.
- **No hard-coded colors or OS-specific fonts**: Use semantic OKLCH design tokens (`--arc-*` or Tailwind semantic tokens) and cross-platform font stacks (do not hard-code `Consolas` only).

---

## 5. AwA.Arc & AwAUI.Media Non-Negotiable Rules (Current Stack)

- Install `AwAUI.Arc.*` (`0.3.10`) NuGet packages; namespaces generally use `AwA.Arc.*`.
- Register ALL needed Arc styles before mounting: `ArcTheme.Register(); ArcControls.Register(); ArcExtrasControls.Register();` (required for `FileDropzone`) and attach `ArcTheme.Attach(root)` (or use `.UseArcTheme(...)`).
- Dark mode root selector in `AwA.Arc 0.3.10` is `[data-arc-theme="dark"]` (NOT `.arc-dark` or `[data-theme="dark"]`).
- Use `AwA.Arc.NumberField` for desktop numeric steppers (`NumberStepper` is Mobile-only).
- For real cross-platform audio/video playback (Win MF / macOS AVFoundation / Linux GStreamer), use `AwAUI.Media` + `AwAUI.Media.Desktop` (`.UseMedia()`) rather than `AwAUI.Arc.Audio/Video` (whose native backend is macOS-only). On `MediaStateChangedEventArgs`, read `e.CurrentState` (NOT `e.State`), and bind `SuppressNativeView` on `<Video>` when modal dialogs open.
- Use exact PascalCase component names, property names, and C# enum values (`ButtonVariant.Primary`, `ControlSize.Small`) — never convert enums to lowercase strings.
- Respect `ArcThemeManager.MotionLevel` and reduced-motion preferences.
- Always consult `https://awaui.com/arc/catalog.json` or the specific item doc before using an unfamiliar `AwA.Arc` component.

---

## 6. OpenCap Domain Guardrails

- **Local-first privacy**: Never upload raw audio/video without explicit user action; store API keys via secure OS credential storage (`Platform.SecureStorage` / `AiCredentialStore`), not plaintext JSON.
- **Audio & ASR fidelity**: Preserve a 250ms VAD start pre-roll (`SpeechHistory`) for sentence/offline segmentation; keep system & microphone tracks cleanly synchronized on a shared clock; keep denoise preprocessing (`anlmdn`) non-destructive so original recordings are never modified.
- **License hygiene**: Keep third-party proprietary client DLLs/dylibs out of repository releases and default builds.

---

## 7. Verification Loop

```sh
awaui check                         # Fast .awaui markup + CSS diagnostics (when using .awaui)
dotnet build OpenCap.slnx           # Verify Roslyn compilation
dotnet test tests/OpenCap.Tests/OpenCap.Tests.csproj
```
