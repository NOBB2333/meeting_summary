# AwA.Arc C# authoring pack

AwA.Arc components are AwAUI components configured with PascalCase C# properties. Typical usage is a node-producing method returning `Node` or composing `NodeList` children.

```csharp
new Button
{
    Variant = ButtonVariant.Primary,
    Children = [new Text("Save changes")],
};
```

Key patterns:
- Object initializers set configuration once; mutable UI state normally lives in `State<T>`.
- `Children` accepts `NodeList` collection expressions such as `[new Text("Save")]`.
- Callbacks are C# delegates such as `Action<PointerEvent>` or item-specific generic delegates. Check each API table exactly.
- `Class` merges Tailwind/Arc utility classes; prefer semantic tokens over raw hex colors.
- `Rest` forwards unmatched attributes to the rendered root where supported.
- Blocks and screens are composition blueprints, not page framework magic; wire their data records and callbacks into application state.

Machine-readable API source: https://awaui.com/arc/catalog.json
