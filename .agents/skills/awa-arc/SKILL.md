---
name: awa-arc
description: >-
  Use when building or styling UI with AwA.Arc (AwAUI.Arc.*) packages, OKLCH design tokens,
  ArcTheme, spring motion, AwAUI.Arc.Audio, AwAUI.Arc.Video, AwAUI.Arc.Chat,
  AwAUI.Arc.Markdown, or AwAUI.Arc.StreamMark in either C# or .awaui files.
---

# AwA.Arc Design System Skill

Canonical index: `https://awaui.com/arc/llms.txt` · Catalog JSON: `https://awaui.com/arc/catalog.json`

## 1. Non-Negotiable Rules

1. **Pure C# / AwAUI only**: Never emit React, JSX, npm commands, HTML event props, or camelCase React props.
2. **Exact package & API naming**: NuGet package IDs use `AwAUI.Arc.*` (e.g., `AwAUI.Arc`, `AwAUI.Arc.Audio`, `AwAUI.Arc.Video`, `AwAUI.Arc.Chat`, `AwAUI.Arc.Markdown`, `AwAUI.Arc.StreamMark`, `AwAUI.Arc.Themes.Corners`); C# namespaces generally use `AwA.Arc.*`.
3. **Startup registration & theme attachment**:
   - Call `ArcTheme.Register();` and `ArcControls.Register();` (plus any optional `*Controls.Register()`) during `Application.Initialize()`.
   - Attach `ArcTheme.Attach(root);` on the `UIRoot`.
4. **Exact C# enums & PascalCase properties**: Use `ButtonVariant.Primary`, `ControlSize.Small`, `BadgeVariant.Outline` — never convert enums to lowercase strings.
5. **Semantic OKLCH tokens only**: Use `--arc-background`, `--arc-surface`, `--arc-surface-muted`, `--arc-foreground`, `--arc-text-secondary`, `--arc-text-muted`, `--arc-border`, `--arc-border-subtle`, `--arc-accent`, `--arc-danger`, `--arc-success` (or Arc Tailwind utilities like `bg-surface`, `text-foreground`, `border-border`) instead of hard-coded colors.
6. **Respect motion & accessibility**: Honor `ArcThemeManager.MotionLevel` (`Full` / `Reduced` / `Off`), keyboard focus visibility, labels, contrast, and target sizes.
7. **Do not invent properties**: If a property is not in the component's documented API or `catalog.json`, compose with documented slots/`Children`/`Class` or pick another documented component.

## 2. Recommended OpenCap Arc Packages

- Core controls & theme: `AwAUI.Arc`, `AwAUI.Arc.Themes.Corners`
- Built-in playback (replaces external player fallback): `AwAUI.Arc.Audio`, `AwAUI.Arc.Video`
- AI workspace & streaming minutes: `AwAUI.Arc.Chat`, `AwAUI.Arc.Markdown`, `AwAUI.Arc.StreamMark`

## 3. Agent Validation Workflow

1. Check [`./references/quickstart.md`](./references/quickstart.md), [`./references/awaui-markup.md`](./references/awaui-markup.md), or [`./references/csharp-authoring.md`](./references/csharp-authoring.md).
2. For specific components (e.g., `media-player`, `ai-chat`, `segmented-control`, `select`, `resizable`), fetch `https://awaui.com/arc/components/{slug}.md` or query `https://awaui.com/arc/catalog.json`.
3. Copy exact package ID, registrar, namespace, and property names from the doc.
4. Build and verify against the installed package version (`dotnet build` + `awaui debug verify`).
