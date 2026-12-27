# AwAUI AI Agent Coding Rules (AGENTS.md / CLAUDE.md / .cursor/rules/awaui.mdc)

> Drop this file directly into your repository as `AGENTS.md`, `CLAUDE.md`, or `.cursor/rules/awaui.mdc` so Claude Code, Cursor, Codex, Windsurf, and Devin generate accurate, compile-ready pure C# AwAUI apps across Windows, macOS, Linux, Browser WebAssembly, Android, iOS, and HarmonyOS.
> Fetch latest: `curl -fsSL https://awaui.com/llms/rules.txt -o AGENTS.md`

## Recommended AI Fetch Strategy (Start Here)

Do **not** blindly download `/llms-full.txt` (~1,840 KB / ~471K tokens) unless you are building a local RAG index. Instead, load only what matches your task:

- **Always load first (system rules / AGENTS.md, ~4K tokens)**: `https://awaui.com/llms/rules.txt`
- **New modern SaaS / AI app (Shadcn + Tailwind v4)**: fetch `/llms/rules.txt` + `/llms/quickstart.txt` + `/llms/shadcn.txt`
- **New enterprise desktop / DataGrid / MVVM app (Fluent)**: fetch `/llms/rules.txt` + `/llms/quickstart.txt` + `/llms/fluent.txt`
- **Pure C# code-first UI (`AwAUIUseMarkup=false`) & 60fps zero-rebuild components**: fetch `/llms/rules.txt` + `/llms/csharp.txt`
- **Migrating an existing Avalonia 11/12 project**: fetch `/llms/rules.txt` + `/llms/migration.txt`
- **Migrating an existing WPF (.NET Framework 4.x / .NET 8–10) project**: fetch `/llms/rules.txt` + `/llms-wpf.txt` (or `/llms/wpf-migration.txt`)
- **Multi-window, Android/iOS, HarmonyOS (NativeAOT), Browser WASM, OS services (notifications/tray/menus/haptics/share/deep-links), `AwAUI.Media` audio/video, or `AwAUI.WebView`**: fetch `/llms/platforms.txt`
- **Charts, Lucide icons, `AwAUI.Media` playback, headless primitives, custom drawing, or 60fps animations**: fetch `/llms/visuals.txt`
- **Single doc page as raw Markdown**: `https://awaui.com/docs/{slug}.md` (append `?locale=zh-CN` for Chinese; `/llms.txt` and `/llms-full.txt` also support `?locale=zh-CN` and `ETag`/`304`)
- **Machine-readable JSON APIs**: `/api/v1/ai/packs`, `/api/v1/components?page=1&pageSize=100`, `/api/v1/components/{slug}`, `/api/v1/samples`, `/api/v1/docs/search?q=...`

## 14 Hard Anti-Hallucination Rules (MUST Follow)

1. **Only 7 runtime-supported intrinsic elements exist**: `div`, `text`, `span`, `img`, `input`, `textarea`, `svg` (`<path>` inside `<svg>` only; `<canvas>` and standalone `<path>` report `AW4012`). NEVER emit HTML tags like `<p>`, `<h1>`–`<h6>`, `<strong>`, `<header>`, `<main>`, `<section>`, `<ul>`, `<li>`, `<button>`, or `<a>`.
2. **`class` vs `Class` casing is strict**: Intrinsic elements (`<div>`, `<text>`, `<span>`) use lowercase `class="..."`; C#/`.awaui` components (`<Card>`, `<Button>`, `<Input>`) use PascalCase `Class="..."`.
3. **No `<LucideIcon>` component exists**: Render Lucide icons with `<Icon Document="@LucideIcons.Plus" Size="16px" />` (from `AwAUI.UI` + `AwAUI.Icons.Lucide`) or `<Svg Document="@LucideIcons.Sun" Class="..." />`.
4. **Window construction uses `WindowOptions` (prefer `Run<MainPage>(args, w => ...)` or `CreateMainView()`)**: NEVER write `new Window { Width = ..., Height = ... }`. For single-window cross-platform apps, pass `w => { w.Title = "..."; w.Size = new Size(1240, 820); }` to `Run<MainPage>(args, ...)` or override `Application.CreateMainView()` (`Node?`) + `ConfigureMainWindow(WindowOptions)`. Switch on `Lifetime` (`DesktopApplicationLifetime` / `SingleViewApplicationLifetime`) only for multi-window, tray, or custom shutdown lifetimes.
5. **Prevent Shadcn vs Fluent tag collisions**: Pick ONE primary visual stack per app. In Shadcn projects, add `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` to `.csproj` so `<Button>`, `<Slider>`, `<Calendar>`, and `<Tabs>` resolve unambiguously to `AwAUI.Shadcn`.
6. **Never use Avalonia XAML or Web/JS DOM APIs**: Do NOT emit `{Binding}`, `x:DataType`, `StackPanel.Orientation`, `StyledProperty`, `TopLevel.GetTopLevel`, `window`, `document`, or arbitrary DOM JS interop. AwAUI renders natively in pure C# (not a WebView shell); when hosting rich web widgets (ECharts, Monaco Editor), use the optional `AwAUI.WebView` host with `AutoFreezeOnOverlay = true` (see `https://awaui.com/docs/concepts/custom-controls.md`).
7. **Immutable updates for reactive collections**: When mutating `State<List<T>>`, replace the reference via `_items.Update(list => ...)` instead of calling `list.Add(...)` in place.
8. **Always put `@key` on `@foreach` items**: Every loop rendering components or interactive rows MUST supply a stable `@key="item.Id"`.
9. **Shared primitive enums**: Import `@using AwAUI.Controls.Primitives` in `_Imports.awaui` whenever using `Side`, `Orientation`, or `Direction`.
10. **Two-way binding & controlled props**: Intrinsic `<input>` supports `@bind="_draft"` (`State<string>`); Shadcn components expose `Value`/`ValueChanged`, `Checked`/`CheckedChanged`, `Open`/`OpenChanged`, `Pressed`/`PressedChanged` supporting `@bind-Value` / explicit callbacks.
11. **NativeAOT / Trim-safe by default**: `.awaui` compiles at build time via Roslyn source generation. Avoid `System.Reflection` or dynamic `Type.GetType` so `<PublishAot>true</PublishAot>` works cleanly on desktop and HarmonyOS.
12. **Clean host separation**: Keep shared UI (`MyApp`) decoupled from host heads (`MyApp.Desktop`, `MyApp.Browser`, `MyApp.Android`, `MyApp.iOS`, `MyApp.HarmonyOS`). Use the platform entry packages (`AwAUI.Desktop.App`, `AwAUI.Browser.App`, `AwAUI.iOS.App`, `AwAUI.Android.App`, `AwAUI.HarmonyOS.App`) and attach DevTools in `#if DEBUG` with `.UseDevToolsPanel()` (desktop/browser) or `.UseRemoteDevTools()` (mobile/HarmonyOS; Release defaults `AwAUI.Diagnostics.Enabled=false` so diagnostics are trimmed automatically).
13. **High-Performance Zero-Rebuild Components**: NEVER mutate `State<T>.Value` inside 16ms `UIClock.Schedule` loops, `OnPointerMove`, or `OnScroll` handlers, and NEVER read `ScrollController.ReactiveOffset*` inside `Build()`. Use `[Motion]` + `BindVisual` / `Element.SetVisualOverride(in VisualProps)` for zero-string/zero-cascade 60–120fps transforms, opacity, and scroll-linked effects (fall back to `Ref<Element>` + `Element.SetStyleOverride` / `SetStyleOverrides` only for layout-dimension springs), use `UIRoot.RequestAfterLayout` for zero-frame-flash FLIP layout animations, read `State<T>.Peek()` outside `Build()`, group multi-state writes in `Reactive.Batch(...)`, call `DrawingSurfaceElement.InvalidatePaint()` for custom vector canvases, and dispose all timers/adapters in `OnUnmount()`. See `https://awaui.com/docs/concepts/high-performance-components.md`.
14. **Use Unified `Platform` (`AwAUI.Platform`) & `AwAUI.Media` APIs (NEVER Hallucinate WPF/WinForms/MAUI/Avalonia OS APIs)**: Do NOT emit `OpenFileDialog`, `SaveFileDialog`, `NotifyIcon`, `MessageBox.Show`, `MediaElement`, `Microsoft.Maui.Essentials`, or `TopLevel.StorageProvider`. Always use the non-null `Platform` entry point on components, windows, and `Application` (`Platform.Clipboard`, `Platform.Files`, `Platform.Dialogs`, `Platform.Launcher`, `Platform.Paths`, `Platform.Notifications`, `Platform.HotKeys`, `Platform.Tray`, `Platform.MenuBar`, `Platform.Preferences`, `Platform.SecureStorage`, `Platform.Share`, `Platform.Haptics`, `Platform.Get<T>()`) and `AwAUI.Media` (`UseMedia()`, `<Video>`, `<Audio>`, `AudioPlayer`, `MediaController`, `IMediaDataSource`), check `IsSupported` / `PickerResult<T>.IsOk` cleanly, and use `AwAUI.Headless` test doubles in CI. See `https://awaui.com/docs/concepts/platform-services.md`.

## Basic-Usage Performance Guardrails (Avoid Silent Slow Paths)

- **Reactive state & `PropsEqual` stability**: Prefer `[State]` / `[Computed]` / `[Motion]` in `.awaui` `@code` over eager field initializers (`new List<>()`, `new State<T>(Expensive())`) which execute on every discarded child carrier. Never pass loop-capturing lambdas (`() => Select(item)`) or fresh `.ToList()` / non-`record` objects as child props in `@foreach` (breaks auto-generated `PropsEqual`); pass the item prop + a stable method group. Use `{ get; set; }` for mutable props (changing `{ get; init; }` forces full subtree unmount/remount).
- **Lists & virtualization**: Virtualize collections over ~100 items with `ItemsRepeater` (`ItemsControl`/`ListBox`/`TreeView` default `IsVirtualized = false`). Always give `ItemsRepeater` a constrained viewport (`height`/`max-height` or `flex: 1; min-height: 0` — any `Class`/`Style` removes its 240px fallback), fixed `ItemHeight`, and cached `ItemTemplate`/`ItemKey` delegates so scroll row reuse stays active. Keep repeated list rows clean (no per-row `style="..."`, `id`, `position: relative`, `opacity < 1`, or `transform`) to preserve O(1) StyleSharing and O(log N) monotonic culling/hit-testing.
- **Styling, compositing & scrolling**: Use static CSS classes (`ClassValue.Cx` for conditional classes) instead of interpolated `style="..."`. Avoid universal sharing-breaking selectors like `.list :nth-child(odd)` (write `.list > .row:nth-child(odd)`) and broad ancestor `:hover` rules (`.page:hover .item`). Prefer `rgba(...)` over `opacity < 1` on non-leaf containers (avoids offscreen `PushLayer`), declare `will-change: transform` before animating, avoid `backdrop-filter` and unnecessary `position: sticky` on heavy scroll views, and call `element.SetPointerCapture(e.PointerId)` during pointer drags.
- **Text, images & MVVM**: Use `Text.BindFormatted<T>` + CSS `contain: layout size` for high-frequency numeric/status text (zero string allocation, zero ancestor relayout); split streaming logs into `ItemsRepeater` rows instead of one huge `white-space: pre-wrap` block. Set explicit `Width`/`Height` hints on `<Image>` to prevent async load layout shift, always pass a stable `key` to `ImageSource.FromBytes`/`FromStream`, and pre-downscale oversized photos. In MVVM, avoid reflection string-path `Binding` (not NativeAOT-safe); use compiled `ObservableStateAdapter.For(...)` and dispose it in `OnUnmount()` (never `ToState`/`ToComputed` on long-lived ViewModels).

## Cross-Platform OS, Mobile & Media API Quick Lookup (Source-Verified)

| Capability | Primary Contract & Entrypoint | Key Methods / Properties | Raw Doc |
|---|---|---|---|
| **Clipboard** | `Platform.Clipboard` (`AwAUI.Platform.Clipboard`) | `GetTextAsync()`, `SetTextAsync(text)`, `GetHtmlAsync()`, `GetImageAsync()`, `SetDataAsync(mime, bytes, text)`, `GetDataAsync(mime)`, `SupportedFormats`, `ClearAsync()` | `https://awaui.com/docs/concepts/platform-services.md` |
| **File & Folder Pickers** | `Platform.Files` (`StorageProvider`) | `FilePickerOptions`, `PickFilesAsync(opts)`, `PickSaveFileAsync(opts)`, `PickFolderAsync(opts)` → `PickerResult<T>` (`IsOk`, `Status`: `Ok`/`Cancelled`/`Unsupported`/`Failed`), `Capabilities`, `StorageFile.OpenReadAsync()` / `OpenWriteAsync()` | `https://awaui.com/docs/concepts/platform-services.md` |
| **Global HotKeys & Storage** | `Platform.HotKeys`, `Platform.Preferences`, `Platform.SecureStorage` | `Register(...)`, typed key-value preferences, OS keychain/encrypted secret storage (check `IsSupported`) | `https://awaui.com/docs/concepts/platform-services.md` |
| **Dialogs & Launcher** | `Platform.Dialogs` / `Platform.Launcher` | `ConfirmAsync(...)`, `ShowMessageAsync(...)`, `LaunchUriAsync(uri)`, `RevealAsync(path)` | `https://awaui.com/docs/concepts/platform-services.md` |
| **System Notifications** | `Platform.Notifications` (`NotificationService`) | `IsSupported`, `Capabilities`, `RegisterChannelAsync(ch)`, `GetPermissionAsync()`, `RequestPermissionAsync()`, `ShowAsync(NotificationRequest)`, `CloseAsync(id)`, `Activated` / `Dismissed` | `https://awaui.com/docs/concepts/platform-services.md` |
| **Native Menu Bar** | `Platform.MenuBar` (`NativeMenuBar`) | `NativeMenu`, `NativeMenuItem` (`Gesture`, `IsChecked`, `Submenu`, `Role`), `NotifyChanged()` | `https://awaui.com/docs/concepts/platform-services.md` |
| **System Tray Icon** | `Platform.Tray` (`TrayIconProvider`) | `TrayIcon` (`Icon`, `ToolTip`, `Title`, `IsTemplateIcon`, `Menu`, `ClickBehavior`, `Clicked`, `IsVisible`, `Dispose()`); pair with `ShutdownMode.OnExplicitShutdown` | `https://awaui.com/docs/concepts/platform-services.md` |
| **Displays & HiDPI** | `Platform.Screens` (`Screens`) | `All`, `Primary`, `FromPoint(pt)`, `FromWindow(win)`, `Screen` (`Bounds`, `WorkingArea`, `Scaling`, `IsPrimary`), `Changed` | `https://awaui.com/docs/concepts/platform-services.md` |
| **OS Preferences & A11y** | `Platform.Settings` / `Platform.Get<T>()` (`PlatformSettings`, `IAppearancePreference`, `IReducedMotionPreference`) | `PrefersDark`, `PrefersReducedMotion`, `AccentColor`, `HighContrast`, `FontScale`, `PrimaryPointerCapability` (`Fine`/`Coarse`), `WindowImpl.Accessibility` | `https://awaui.com/docs/concepts/platform-services.md` |
| **Mobile & Share Services** | `Platform.Haptics` (`IHapticsService`), `Platform.Share` (`IShareService`), `Platform.Get<IAppActivationService>()` / `ISystemBarsService` / `IBackButtonService` | `Perform(HapticFeedbackKind)`, `ShareAsync(ShareRequest)`, `InitialActivation`/`Activated` (Deep Links), `SetStatusBarStyle(SystemBarStyle)`, `BackRequested`, `WindowImpl.SafeAreaInsets` | `https://awaui.com/docs/mobile.md` |
| **Audio & Video** | `AwAUI.Media` + `AwAUI.Media.Desktop` (`.UseMedia()`) / `Android`/`iOS`/`HarmonyOS` | `<Video Source="..." ShowControls="true" />`, `<Audio>`, `AudioPlayer`, `MediaController` (`Open`/`Play`/`Pause`/`Seek`/`Volume`/`PlaybackRate`), `MediaSource.FromUri`/`FromFile`/`FromStream`/`FromDataSource(IMediaDataSource)`, `HeadlessMediaBackend` | `https://awaui.com/docs/concepts/media-playback.md` |
| **Multi-Window & Chrome** | `Window`, `WindowOptions`, `IWindowChrome`, `WindowManager` | `ShowDialogAsync<T>(owner)`, `WindowDecorations.None`, `BeginDragResize`, `WindowCapabilities`, `RequestAttention`, `ClosingRequested` | `https://awaui.com/docs/concepts/multi-window.md` |
| **Input, IME & Drag-Drop** | `PointerEvent`, `KeyEvent`, `TextInputMethod`, `ITextInputClient`, `DragSource`, `DataTransfer` | `SetPointerCapture`/`ReleasePointerCapture`, `PhysicalKey`/`KeyValues`, `TextInputContentType`, `DragSource.StartDragAsync(data, effects)`, `IWindowDragDropEvents` | `https://awaui.com/docs/concepts/input-events.md` |
| **0.3.1–0.3.6 Additions** | `@inject` / `[Inject]` (0.3.2+), `TextSelection` / `HighlightSpans`, `Popup.AnchorRect` / `VirtualAnchor`, `AwAUI.UI.DesignMode` | Source-generated DI (`AW4007`/`AW1015`, `ServiceProviderBoundary`), `TextHighlightSpan`/`InputHighlightSpan`, editing/clipboard/IME events (`@ondblclick`/`@oncopy`/`@oncut`/`@onpaste`/`@onselectionchange`/`@oncomposition*`), `AwAUI.MacOS.ConsoleError.Enabled`, `UseSingleInstance()` on-demand linking | `https://awaui.com/docs/migrating-to-0-3.md` |
| **7-Platform Host Heads** | `AwAUI.Desktop.App` / `Browser.App` / `Android.App` / `iOS.App` / `HarmonyOS.App` / `Headless` | `AwAppBuilder.Create().Run<MainPage>(args)`, `BrowserAppBuilder.Create().RunAsync<MainPage>(args)`, `AwAUIActivity` / `AndroidAppBuilder` (`AwAUIAndroidActivity`), `IosAppBuilder.Create().Run<MainPage>(args)` (`IosApplication.Run`), `OhosAppBuilder.Create().Init<MainPage>(...)`, `HeadlessPlatform` | `https://awaui.com/docs/platforms.md` |

## Quick Product Starter (100% Source-Verified Golden Blueprints)

### 1. Choose Your Stack
- **Modern App / SaaS / AI UI (Recommended)**: `AwAUI.Desktop.App` + `AwAUI.Markup` + `AwAUI.Shadcn` + `AwAUI.Tailwind` + `AwAUI.Icons.Lucide` (+ optional `AwAUI.Charts`). Set `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` in `.csproj` and call `.UseShadcnTheme()` on the app builder.
- **Classic Desktop / DataGrid / Avalonia-style MVVM**: `AwAUI.Desktop.App` (includes `AwAUI.Controls` + default Fluent theme) + `AwAUI.Controls.DataGrid` + `AwAUI.Mvvm`.
- **Pure C# Code-First UI (No `.awaui` files)**: Set `<AwAUIUseMarkup>false</AwAUIUseMarkup>` and override `Component.Build()` with object-initializer `Node` trees (see `https://awaui.com/docs/csharp/code-first-ui.md`).
- **Cross-platform multi-head solution (`awaui-cross`)**: Scaffold a shared UI core + only the target heads you need via `awaui new MyApp -t awaui-cross --platforms desktop,browser,ios,android,harmony --ui shadcn` (or `dotnet new awaui-cross -n MyApp --Desktop --Browser --Ios --Android --Harmony`).
- **Cross-stack assets**: `AwAUI.Charts`, `AwAUI.Icons.Lucide` (`Icon` + `LucideIcons.*`), `AwAUI.Controls.Primitives`, and optional `AwAUI.WebView` (for ECharts/Monaco) work cleanly in both stacks.

### 2. Verified `.csproj` + `_Imports.awaui` (Shadcn Stack, AwAUI 0.3.6)
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <RootNamespace>MyApp</RootNamespace>
    <!-- Disables AwAUI.Controls built-in tag namespace so <Button>/<Slider>/<Tabs> resolve to AwAUI.Shadcn -->
    <AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="AwAUI.Desktop.App" Version="0.3.6" />
    <PackageReference Include="AwAUI.Markup" Version="0.3.6" />
    <PackageReference Include="AwAUI.Shadcn" Version="0.3.6" />
    <PackageReference Include="AwAUI.Tailwind" Version="0.3.6" />
    <PackageReference Include="AwAUI.Icons.Lucide" Version="0.3.6" />
    <PackageReference Include="AwAUI.DevTools" Version="0.3.6" Condition="'$(Configuration)' == 'Debug'" />
  </ItemGroup>
</Project>
```

> Upgrading from 0.2.x? See `https://awaui.com/docs/migrating-to-0-3.md`.

`_Imports.awaui`:
```razor
@using AwAUI.Controls.Primitives
@using AwAUI.Shadcn
@using AwAUI.Icons.Lucide
@using AwAUI.UI
@using AwAUI.Svg
```

### 3. Verified `Program.cs` & Cross-Platform `Application` Bootstrap
```csharp
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;

return AwAppBuilder.Create()
    .UseShadcnTheme()
#if DEBUG
    .UseDevToolsPanel()
#endif
    .Run<MyApplication>(args);

public sealed class MyApplication : Application
{
    protected override Node? CreateMainView() => new App();

    protected override void ConfigureMainWindow(WindowOptions options)
    {
        options.Title = "My AwAUI Product";
        options.Size = new Size(1240, 820);
    }
}
```

### 4. Verified Single-File `.awaui` Component (`App.awaui`)
```razor
@using System
@using System.Collections.Generic
@using AwAUI.Shadcn
@using AwAUI.Icons.Lucide
@using AwAUI.UI

<div class="flex h-full flex-col gap-6 bg-background p-8 text-foreground">
    <div class="flex items-center justify-between">
        <text class="text-2xl font-semibold">@_title</text>
        <Badge Variant="BadgeVariant.Secondary">Total: @_items.Count</Badge>
    </div>
    <Card Class="max-w-lg">
        <CardHeader>
            <CardTitle>Quick Task</CardTitle>
            <CardDescription>Pure C# reactive [State] + Tailwind v4 + NativeAOT</CardDescription>
        </CardHeader>
        <CardContent Class="flex flex-col gap-4">
            <Input Value="@_draft" ValueChanged="OnDraftChanged" Placeholder="Enter task title..." />
            <div class="flex items-center gap-2">
                <Button Variant="ButtonVariant.Default" @onclick="AddTask">
                    <Icon Document="@LucideIcons.Plus" Size="16px" /> Add Task
                </Button>
                <Button Variant="ButtonVariant.Outline" @onclick="ClearAll">Clear</Button>
            </div>
            <div class="flex flex-col gap-2">
                @foreach (var item in _items)
                {
                    <div @key="item.Id" class="flex items-center justify-between rounded-md border border-border px-3 py-2">
                        <text class="text-sm">@item.Title</text>
                    </div>
                }
            </div>
        </CardContent>
    </Card>
</div>

@code {
    sealed record TaskItem(Guid Id, string Title);

    [State] string _title = "AwAUI Workspace";
    [State] string _draft = string.Empty;
    [State] IReadOnlyList<TaskItem> _items = [];

    void OnDraftChanged(string? value) => _draft = value ?? string.Empty;

    void AddTask()
    {
        var title = Reactive.Untrack(() => _draft).Trim();
        if (title.Length == 0) return;
        Reactive.Batch(() =>
        {
            _items = [new TaskItem(Guid.NewGuid(), title), .._items];
            _draft = string.Empty;
        });
    }

    void ClearAll() => _items = [];
}
```

## Verified Component Quick Lookup (51 Families)

| Component | Stack | Package | Verified Snippet | Raw Doc |
|---|---|---|---|---|
| **ScrollViewer & Built-in Elements** | Core | `AwAUI.UI` | `<div class="flex flex-col gap-3 overflow-y-auto h-full"><text class="font-semibold">Hello AwAUI</text></div>` | `/docs/layout.md` |
| **Headless Primitives (Focus, Popper, Layer, Virtualizer)** | Core | `AwAUI.Controls` | `<FocusScope Trapped="true"><DismissableLayer OnDismiss="Close">...</DismissableLayer></FocusScope>` | `/docs/controls/primitives/focus-scope.md` |
| **Fluent Buttons (Button, SplitButton, DropDownButton)** | Fluent | `AwAUI.Controls` | `<Button IsAccent="true" @onclick="OnApply">Apply</Button>` | `/docs/controls/fluent/buttons.md` |
| **DataGrid** | Fluent | `AwAUI.Controls.DataGrid` | `<DataGrid ItemsSource="@_rows" Columns="@_columns" CanUserSortColumns="true" />` | `/docs/controls/fluent/datagrid.md` |
| **ListBox, TreeView, ItemsControl & ItemsRepeater** | Fluent | `AwAUI.Controls` | `<TreeView Items="@_nodes" />` | `/docs/controls/fluent/listbox-treeview.md` |
| **TreeDataGrid** | Fluent | `AwAUI.Controls.DataGrid` | `<TreeDataGrid Source="@_treeSource" />` | `/docs/controls/fluent/treedatagrid.md` |
| **InfoBar, ProgressBar, ProgressRing, Expander & ToolTip** | Fluent | `AwAUI.Controls` | `<InfoBar Severity="InfoBarSeverity.Success" Title="Build succeeded" IsOpen="true" />` | `/docs/controls/fluent/infobar-progress.md` |
| **ComboBox, DatePicker, CalendarDatePicker & TimePicker** | Fluent | `AwAUI.Controls` | `<ComboBox ItemsSource="@_themes" @bind-SelectedIndex="_selectedIndex" />` | `/docs/controls/fluent/combobox-autocomplete.md` |
| **TextBox, MaskedTextBox, NumericUpDown & AutoCompleteBox** | Fluent | `AwAUI.Controls` | `<NumericUpDown Value="@_port" Minimum="1024" Maximum="65535" />` | `/docs/controls/fluent/textbox.md` |
| **DockPanel, RelativePanel, GridSplitter, Viewbox & Canvas** | Fluent | `AwAUI.Controls` | `<DockPanel><Border data-dock="top">Toolbar</Border><div>Workspace</div></DockPanel>` | `/docs/controls/fluent/panels.md` |
| **TabControl, SplitView, Menu & MenuFlyout** | Fluent | `AwAUI.Controls` | `<SplitView IsPaneOpen="true"><Pane>...</Pane><div>Workspace</div></SplitView>` | `/docs/controls/fluent/splitview-tabcontrol.md` |
| **Button** | Shadcn | `AwAUI.Shadcn` | `<Button Variant="ButtonVariant.Default" Size="ButtonSize.Default" @onclick="OnSave">Save changes</Button>` | `/docs/controls/shadcn/button.md` |
| **ButtonGroup** | Shadcn | `AwAUI.Shadcn` | `<ButtonGroup><Button Variant="ButtonVariant.Outline">Day</Button><Button Variant="ButtonVariant.Outline">Week</Button></ButtonGroup>` | `/docs/controls/shadcn/button.md` |
| **Toggle & ToggleGroup** | Shadcn | `AwAUI.Shadcn` | `<Toggle @bind-Pressed="_bold" Variant="ToggleVariant.Outline">Bold</Toggle>` | `/docs/controls/shadcn/toggle-group.md` |
| **AI Chat (Bubble, Message, Attachment, Questionnaire)** | Shadcn | `AwAUI.Shadcn` | `<MessageScroller><Message Align="MessageAlign.Start"><Bubble>Hello from AwAUI!</Bubble></Message></MessageScroller>` | `/docs/controls/shadcn/ai-chat.md` |
| **Table & DataTable** | Shadcn | `AwAUI.Shadcn` | `<DataTable Columns="@_columns" Rows="@_rows" />` | `/docs/controls/shadcn/data-table.md` |
| **Accordion, Collapsible & Carousel** | Shadcn | `AwAUI.Shadcn` | `<Accordion Collapsible="true"><AccordionItem Value="q1"><AccordionTrigger>Is AwAUI WebView?</AccordionTrigger><AccordionContent>No, 100% pure C#.</AccordionContent></AccordionItem></Accordion>` | `/docs/controls/shadcn/accordion-carousel.md` |
| **Badge & Avatar** | Shadcn | `AwAUI.Shadcn` | `<Badge Variant="BadgeVariant.Secondary">NativeAOT</Badge>` | `/docs/controls/shadcn/badge-avatar.md` |
| **CodeBlock & Kbd** | Shadcn | `AwAUI.Shadcn` | `<KbdGroup><Kbd>⌘</Kbd><Kbd>K</Kbd></KbdGroup>` | `/docs/controls/shadcn/code-block.md` |
| **Alert & Sonner (Toast)** | Shadcn | `AwAUI.Shadcn` | `<Alert Variant="AlertVariant.Default"><AlertTitle>NativeAOT Ready</AlertTitle><AlertDescription>Zero runtime reflection.</AlertDescription></Alert>` | `/docs/controls/shadcn/progress-skeleton.md` |
| **Progress, Skeleton & Spinner** | Shadcn | `AwAUI.Shadcn` | `<Progress Value="68" Class="w-64" />` | `/docs/controls/shadcn/progress-skeleton.md` |
| **Calendar & DatePicker** | Shadcn | `AwAUI.Shadcn` | `<DatePicker @bind-SelectedDate="_releaseDate" Placeholder="Pick a date" />` | `/docs/controls/shadcn/calendar-datepicker.md` |
| **Checkbox & RadioGroup** | Shadcn | `AwAUI.Shadcn` | `<Checkbox @bind-Checked="_agreed" />` | `/docs/controls/shadcn/checkbox.md` |
| **Combobox** | Shadcn | `AwAUI.Shadcn` | `<Combobox @bind-Value="_selected" Placeholder="Search stack..."><ComboboxItem Value="awaui">AwAUI</ComboboxItem><ComboboxEmpty>No results.</ComboboxEmpty></Combobox>` | `/docs/controls/shadcn/combobox.md` |
| **Form, Field & Label** | Shadcn | `AwAUI.Shadcn` | `<Field><Label For="name">Project name</Label><Input Id="name" @bind-Value="_name" /></Field>` | `/docs/controls/shadcn/form-validation.md` |
| **Input & InputGroup** | Shadcn | `AwAUI.Shadcn` | `<Input @bind-Value="_email" InputType="email" Placeholder="you@awaui.com" />` | `/docs/controls/shadcn/input.md` |
| **InputOTP** | Shadcn | `AwAUI.Shadcn` | `<InputOTP MaxLength="6" @bind-Value="_code" />` | `/docs/controls/shadcn/input-otp.md` |
| **Select & NativeSelect** | Shadcn | `AwAUI.Shadcn` | `<Select @bind-Value="_target"><SelectTrigger><SelectValue Placeholder="Select target" /></SelectTrigger><SelectContent><SelectItem Value="desktop">Desktop</SelectItem><SelectItem Value="harmony">HarmonyOS</SelectItem></SelectContent></Select>` | `/docs/controls/shadcn/select.md` |
| **Slider** | Shadcn | `AwAUI.Shadcn` | `<Slider Min="0" Max="100" Step="5" @bind-Value="_volume" />` | `/docs/controls/shadcn/slider.md` |
| **Switch** | Shadcn | `AwAUI.Shadcn` | `<Switch @bind-Checked="_darkMode" Size="SwitchSize.Default" />` | `/docs/controls/shadcn/switch.md` |
| **Textarea** | Shadcn | `AwAUI.Shadcn` | `<Textarea @bind-Value="_notes" Placeholder="Write release notes..." Class="min-h-24" />` | `/docs/controls/shadcn/textarea.md` |
| **Card** | Shadcn | `AwAUI.Shadcn` | `<Card Class="w-96"><CardHeader><CardTitle>Deployments</CardTitle><CardDescription>Production targets</CardDescription></CardHeader><CardContent><text>All healthy</text></CardContent></Card>` | `/docs/controls/shadcn/card.md` |
| **Empty & Item** | Shadcn | `AwAUI.Shadcn` | `<Empty><EmptyTitle>No projects yet</EmptyTitle><EmptyDescription>Create your first AwAUI app.</EmptyDescription></Empty>` | `/docs/controls/shadcn/card.md` |
| **Resizable** | Shadcn | `AwAUI.Shadcn` | `<ResizablePanelGroup><ResizablePanel>Sidebar</ResizablePanel><ResizableHandle /><ResizablePanel>Editor</ResizablePanel></ResizablePanelGroup>` | `/docs/controls/shadcn/resizable.md` |
| **ScrollArea** | Shadcn | `AwAUI.Shadcn` | `<ScrollArea Class="h-72 rounded-md border p-4">...</ScrollArea>` | `/docs/controls/shadcn/scroll-area.md` |
| **Separator & AspectRatio** | Shadcn | `AwAUI.Shadcn` | `<Separator Orientation="SeparatorOrientation.Horizontal" Class="my-4" />` | `/docs/controls/shadcn/card.md` |
| **Sidebar** | Shadcn | `AwAUI.Shadcn` | `<Sidebar><SidebarHeader>Workspace</SidebarHeader><SidebarContent>...</SidebarContent></Sidebar>` | `/docs/controls/shadcn/sidebar.md` |
| **Command** | Shadcn | `AwAUI.Shadcn` | `<Command><CommandInput Placeholder="Type a command..." /><CommandList><CommandItem OnSelect="OpenDocs">Open Docs</CommandItem></CommandList></Command>` | `/docs/controls/shadcn/command.md` |
| **DropdownMenu & ContextMenu** | Shadcn | `AwAUI.Shadcn` | `<DropdownMenu><DropdownMenuTrigger><Button>Actions</Button></DropdownMenuTrigger><DropdownMenuContent><DropdownMenuItem>Duplicate</DropdownMenuItem></DropdownMenuContent></DropdownMenu>` | `/docs/controls/shadcn/dropdown-context-menu.md` |
| **NavigationMenu, Menubar & Breadcrumb** | Shadcn | `AwAUI.Shadcn` | `<Breadcrumb><BreadcrumbList><BreadcrumbItem><BreadcrumbLink Href="/">Home</BreadcrumbLink></BreadcrumbItem></BreadcrumbList></Breadcrumb>` | `/docs/controls/shadcn/breadcrumb-pagination.md` |
| **Tabs** | Shadcn | `AwAUI.Shadcn` | `<Tabs DefaultValue="overview"><TabsList><TabsTrigger Value="overview">Overview</TabsTrigger><TabsTrigger Value="code">Code</TabsTrigger></TabsList><TabsContent Value="overview">...</TabsContent></Tabs>` | `/docs/controls/shadcn/tabs.md` |
| **Dialog & AlertDialog** | Shadcn | `AwAUI.Shadcn` | `<Dialog @bind-Open="_open"><DialogContent><DialogHeader><DialogTitle>Confirm deploy</DialogTitle></DialogHeader><DialogFooter><Button @onclick="Confirm">Deploy</Button></DialogFooter></DialogContent></Dialog>` | `/docs/controls/shadcn/dialog.md` |
| **Popover, HoverCard & Tooltip** | Shadcn | `AwAUI.Shadcn` | `<Tooltip><TooltipTrigger><Button Size="ButtonSize.Icon">?</Button></TooltipTrigger><TooltipContent>Press F12 for DevTools</TooltipContent></Tooltip>` | `/docs/controls/shadcn/popover-tooltip.md` |
| **Sheet & Drawer** | Shadcn | `AwAUI.Shadcn` | `<Sheet @bind-Open="_inspectorOpen"><SheetContent><SheetHeader><SheetTitle>Inspector</SheetTitle></SheetHeader></SheetContent></Sheet>` | `/docs/controls/shadcn/sheet-drawer.md` |
| **BarChart** | Charts | `AwAUI.Charts` | `<BarChart Series="@_sales" Categories="@_months" Mode="BarChartMode.Grouped" ShowValueLabels="true" />` | `/docs/controls/charts/bar-chart.md` |
| **CandlestickChart** | Charts | `AwAUI.Charts` | `<CandlestickChart Candles="@_candles" CandleWidthRatio="0.65f" ShowCrosshair="true" />` | `/docs/controls/charts/candlestick-chart.md` |
| **LineChart** | Charts | `AwAUI.Charts` | `<LineChart Series="@_metrics" Smooth="true" ShowGridLines="true" />` | `/docs/controls/charts/line-chart.md` |
| **PieChart** | Charts | `AwAUI.Charts` | `<PieChart Slices="@_distribution" InnerRadiusRatio="0.55f" />` | `/docs/controls/charts/pie-chart.md` |
| **ScatterChart** | Charts | `AwAUI.Charts` | `<ScatterChart Series="@_series" ShowGridLines="true" ShowCrosshair="true" />` | `/docs/controls/charts/scatter-chart.md` |
| **StreamingLineChart** | Charts | `AwAUI.Charts` | `<StreamingLineChart Series="@_channels" YMin="0" YMax="100" ShowGridLines="true" />` | `/docs/controls/charts/streaming-line-chart.md` |
| **Icon & LucideIcons** | Icons | `AwAUI.Icons.Lucide` | `<Icon Document="@LucideIcons.Search" Size="18px" Label="Search" />` | `/docs/controls/icons/lucide-icon.md` |

## Verification Loop (Run Before Finishing)

```sh
awaui check                         # Fast .awaui markup + CSS diagnostics
dotnet build                        # Compile Roslyn-generated .awaui components
dotnet test                         # Run AwAUI.Headless UI interaction tests
dotnet run -- --devtools            # Launch desktop host with built-in F12 DevTools
```

