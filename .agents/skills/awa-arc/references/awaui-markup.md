# AwA.Arc .awaui authoring pack

.awaui is AwAUI markup. It is not HTML, Razor, XAML, or JSX. Use PascalCase component tags and exact C# enum/property names. Expressions are C# expressions.

## Getting started / Preview

```xml
@using AwA.Arc

<Card Elevated="true">
    <CardHeader>
        <CardTitle>Arc Runtime Connected</CardTitle>
        <CardDescription>Every attached AwA.Arc component updates immediately when theme tokens change.</CardDescription>
    </CardHeader>
    <CardFooter>
        <Button Variant="ButtonVariant.Primary" OnClick="@(_ => ArcTheme.Apply(t => t.Dark(!_isDark)))">
            Toggle appearance
        </Button>
    </CardFooter>
</Card>
```

## Getting started / Fluent theme presets

```xml
@using AwA.Arc

<div class="flex flex-wrap items-center gap-2">
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Accent(ArcAccentPreset.Violet)))">Violet</Button>
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Accent(ArcAccentPreset.Blue)))">Blue</Button>
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Accent(ArcAccentPreset.Green)))">Green</Button>
</div>
```

## Design tokens / Preview

```xml
@using AwA.Arc

<div class="rounded-panel border border-border bg-surface p-4 shadow-resting">
    <span class="text-sm font-semibold text-foreground">Reactive OKLCH Surface</span>
    <span class="text-xs text-accent">Accent: @Oklch.ToCssHex(ArcTheme.Tokens.Accent)</span>
</div>
```

## Design tokens / Density & geometry tokens

```xml
@using AwA.Arc

<SegmentedControl Size="ControlSize.Small"
                  Options="@_densityOptions"
                  Value="@(ArcTheme.Tokens.Density == ArcDensity.Compact ? "compact" : "comfortable")"
                  ValueChanged="@(v => ArcTheme.Apply(t => t.Compact(v == "compact")))" />
```

## Motion & corners / Preview

```xml
@using AwA.Arc
@using AwA.Arc.Themes.Corners

<div class="flex flex-wrap items-center gap-2">
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Corners(ArcCornerStyle.Default)))">Default (1.0×)</Button>
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Corners(ArcCornerStyle.Half)))">Half (0.5×)</Button>
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Corners(ArcCornerStyle.Square)))">Square (0×)</Button>
</div>
```

## Motion & corners / Damped harmonic spring curves

```xml
@using AwA.Arc
@using AwA.Arc.Motion

<div class="flex items-center gap-3">
    <AnimatedCounter Value="@_value.Value" Spring="ArcSpring.Snappy" Class="text-xl font-semibold" />
    <Button Variant="ButtonVariant.Secondary" Size="ControlSize.Small" OnClick="@(_ => ArcTheme.Apply(t => t.Motion(ArcMotionLevel.Reduced)))">Reduced motion</Button>
</div>
```

## Button / Playground

```xml
@using AwA.Arc

<Button Variant="ButtonVariant.Primary">Save changes</Button>
```

## Button / Variants

```xml
@using AwA.Arc

<div class="flex flex-wrap items-center gap-3">
    <Button Variant="ButtonVariant.Primary">Save changes</Button>
    <Button Variant="ButtonVariant.Secondary">Cancel</Button>
    <Button Variant="ButtonVariant.Ghost">Learn more</Button>
    <Button Variant="ButtonVariant.Danger">Delete project</Button>
    <Button Variant="ButtonVariant.Text">Edit</Button>
</div>
```

Rules:
- Do not convert enum values to strings such as `primary`; use `ButtonVariant.Primary` unless the example explicitly shows otherwise.
- Bind state with the same AwAUI `State<T>` model used in C# examples.
- If a component has no .awaui example in its item file, use the C# object-initializer form instead of inventing markup.
- Individual component examples: https://awaui.com/arc/llms.txt
