---
name: awaui-authoring
description: >-
  Use when designing, writing, or refactoring AwAUI 0.3.x UI screens, .awaui single-file
  components, pure C# Component.Build() views, Tailwind v4 / CSS stylesheets, Shadcn or Fluent
  component stacks, or AwAUI.Platform / AwAUI.Media integrations.
---

# AwAUI 0.3.x Authoring & CSS Refactoring Skill

## 1. Choose the Right Authoring Mode

AwAUI compiles both `.awaui` single-file components and pure C# `Component.Build()` to the exact same retained `Element` tree runtime, and both can coexist in the same project.

- **Use `.awaui` SFC + `AwAUI.Tailwind`** for product pages, shells, forms, modals, and layout-heavy screens:
  - Clear visual hierarchy for humans and AI agents
  - Fast CSS / `.awaui` hot reload via `awaui dev --agent` + `awaui-debug`
  - Scoped CSS and Tailwind v4 utilities without verbose C# `new Div { Children = [...] }` nesting
- **Use pure C# `Component.Build()`** for dynamic/schema-driven trees, custom primitives, low-level controls, and headless unit tests.

## 2. Choose ONE Primary Visual Stack (Never Mix)

| Stack | Packages | Best For | Builder Hook |
| :--- | :--- | :--- | :--- |
| **AwA.Arc** *(currently used by OpenCap)* | `AwAUI.Arc`, `AwAUI.Arc.Themes.Corners`, `AwAUI.Arc.Markdown`, `AwAUI.Arc.StreamMark`, `AwAUI.Arc.Audio`, `AwAUI.Arc.Video`, `AwAUI.Arc.Chat` | Polished consumer/studio desktop apps with spring motion, OKLCH tokens, media & AI chat | `.UseArcTheme(...)` + `ArcControls.Register()` |
| **AwAUI.Shadcn** *(official first-class)* | `AwAUI.Desktop.App`, `AwAUI.Markup`, `AwAUI.Shadcn`, `AwAUI.Tailwind`, `AwAUI.Icons.Lucide`, `AwAUI.Media` | Modern SaaS / AI workspaces (`Sidebar`, `ResizablePanelGroup`, `Tabs`, `Command`, `Dialog`, `Sheet`, `AI Chat`) | `.UseShadcnTheme()` + `<AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>` |
| **AwAUI.Controls (Fluent)** *(official first-class)* | `AwAUI.Desktop.App`, `AwAUI.Controls.DataGrid`, `AwAUI.Mvvm` | High-density enterprise tools, IDEs, DataGrid/TreeDataGrid, classic MVVM | Default Fluent theme |

## 3. Non-Negotiable Coding & Layout Rules

1. **7 intrinsics only**: `div`, `text`, `span`, `img`, `input`, `textarea`, `svg` (`<path>` inside `<svg>` only). Never emit HTML tags (`<p>`, `<h1>`, `<button>`, `<section>`, etc.).
2. **`class` vs `Class`**: lowercase `class` on intrinsics, PascalCase `Class` on components.
3. **Icons**: `<Icon Document="@LucideIcons.Plus" Size="16px" />` (never `<LucideIcon>`).
4. **Loop identity & virtualization**: Always set `@key` / `Key`; use `ItemsRepeater` with `flex: 1; min-height: 0` and fixed `ItemHeight` for lists exceeding ~100 items.
5. **Viewport-locked desktop layout**: Root shell uses `width: 100%; height: 100%; overflow: hidden;`, main pane uses `flex: 1; min-width: 0; min-height: 0;`, and only inner content panes scroll (`overflow-y: auto`). Never stack fixed-height screens inside a single outer scroll container when action buttons or live captions must remain visible.
6. **Zero inline-style sprawl**: Move repeated layout/color/typography styles into Tailwind utilities or modular CSS classes; never hard-code hex colors or Windows-only fonts (`Consolas`).
7. **Isolate high-frequency reactive reads**: Keep timers (`Text.BindFormatted<T>` + `contain: layout size`), audio meters, and live video frames in dedicated leaf components so 8–60fps updates never rebuild parent forms or sidebars.

## 4. Reference Documentation

- Full verified rules, 51-family component lookup, Platform API table, and starter templates:
  [`./references/awaui-rules-full.md`](./references/awaui-rules-full.md)
- Live remote task-scoped packs (fetch only what matches your task):
  - `https://awaui.com/llms/quickstart.txt`
  - `https://awaui.com/llms/shadcn.txt`
  - `https://awaui.com/llms/fluent.txt`
  - `https://awaui.com/llms/csharp.txt`
  - `https://awaui.com/llms/platforms.txt`
  - `https://awaui.com/llms/visuals.txt`
  - `https://awaui.com/docs/concepts/high-performance-components.md`

## 5. Verification

```sh
awaui check
dotnet build
dotnet test
```
