# AwA.Arc quickstart for agents

Version: 0.3.9. Canonical index: https://awaui.com/arc/llms.txt

## Install

Core components:

```bash
dotnet add package AwAUI.Arc
```

Common optional families:

```bash
dotnet add package AwAUI.Arc.Special
dotnet add package AwAUI.Arc.Special.Ai
dotnet add package AwAUI.Arc.Mobile
dotnet add package AwAUI.Arc.Markdown
dotnet add package AwAUI.Arc.Chat
```

Package IDs use `AwAUI.Arc.*`; namespaces generally remain `AwA.Arc` or a child namespace.

## Register and attach

```csharp
using AwA.Arc;
using AwAUI.UI;

// During Application.Initialize or equivalent startup:
ArcTheme.Register();
ArcControls.Register();

// If using optional packages, call their documented registrar too, for example:
// AwA.Arc.Special.ArcSpecialControls.Register();
// AwA.Arc.Mobile.ArcMobileControls.Register();

// After creating/resolving the root:
ArcTheme.Attach(root);
```

## First component in C#

```csharp
using AwA.Arc;
using AwAUI.UI;

var saveButton = new Button
{
    Variant = ButtonVariant.Primary,
    Children = [new Text("Save changes")],
    OnClick = _ => Save(),
};
```

## First component in .awaui

```xml
@using AwA.Arc

<Button Variant="ButtonVariant.Primary" OnClick="_ => Save()">
    Save changes
</Button>
```

Use `.awaui` only in AwAUI markup files. In ordinary C# use object initializers and Node composition.