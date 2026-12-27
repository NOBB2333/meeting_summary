# C# 15 / .NET 11 破坏性变更与升级迁移清单

本清单整理自 `dotnet/roslyn` 官方文档《Compiler Breaking Changes - DotNet 11》（覆盖 .NET 10.0.100 之后至 .NET 11.0.100 / Visual Studio 2026 的全部编译器破坏性变更），用于在项目升级到 `net11.0` / C# 15 时快速定位和修复编译错误。

---

## 1. 上下文关键字与语法解析变更

### 1.1 集合表达式中的 `with(...)`（VS 2026 18.4 / C# 15）
- **变更**：在 `LangVersion >= 15` 时，集合表达式中的 `with(...)` 总是解析为集合构造参数，不再解析为调用名为 `with` 的方法。
- **修复**：使用 `@with(...)` 转义方法调用。
```csharp
// ❌ C# 15：尝试向 object[] 传集合构造参数，报编译错误
// object[] items = [with(x, y), z];

// ✅ 修复
object[] items = [@with(x, y), z];
```

### 1.2 `union` 成为类型声明上下文关键字（VS 2026 18.10 / C# 15）
- **变更**：`union` 后接标识符可能被解析为联合类型声明，导致原有名为 `union` 的类型字段声明报 **CS9370**。
- **修复**：在类型声明及引用处加 `@union` 转义。
```csharp
class @union { }

class Holder
{
    @union _current; // ✅ 代替 union _current;
}
```

### 1.3 `closed` 成为类型/成员声明上下文关键字（VS 2026 18.10 / C# 15）
- **变更**：直接声明名为 `closed` 的类型或别名报 **CS9380**；在成员声明位置使用 `closed` 作为类型名会被解析为修饰符并报 **CS1519**。
- **修复**：在声明与引用处加 `@closed` 转义。
```csharp
class @closed { }

class Holder
{
    @closed _current; // ✅ 代替 closed _current;
}
```

### 1.4 `switch` 表达式臂中 `(X.Y) when` 的解析修正（VS 2026 18.4）
- **变更**：`x switch { (X.Y) when a > b => ... }` 过去被错误解析为强转 `(X.Y)when`，现正确解析为常量模式 `(X.Y)` + `when` 守卫子句。一般为正向修复，仅极少数把名为 `when` 的常量强转的怪异代码受影响。

---

## 2. 安全上下文与语义严格化变更

### 2.1 `Span<T>` / `ReadOnlySpan<T>` 集合表达式的 *safe-context* 收窄（VS 2026 18.3）
- **变更**：为严格遵守 C# 12 规范，目标为 `Span<T>` 或 `ReadOnlySpan<T>` 的集合表达式，其 *safe-context* 从 *function-member* 修正为 ***declaration-block***。在循环体或内层块中创建 `Span<T>` 集合表达式并赋值给外层 `scoped Span<T>` 变量现在会报错！
- **修复方案**（二选一）：
```csharp
// ❌ .NET 11 下编译报错
scoped Span<int> s1 = default;
foreach (var x in new[] { 1, 2 })
{
    Span<int> items = [x];
    if (x == 1) s1 = items; // 错误：items 的 safe-context 仅限 foreach 块内
}

// ✅ 修复方案 A：改用数组类型（堆分配，支持隐式转 Span<T>）
scoped Span<int> s1 = default;
foreach (var x in new[] { 1, 2 })
{
    int[] items = [x];
    if (x == 1) s1 = items;
}

// ✅ 修复方案 B：将 Span 集合表达式提升到外层作用域
scoped Span<int> s1 = default;
Span<int> items = [0];
foreach (var x in new[] { 1, 2 })
{
    items[0] = x;
    if (x == 1) s1 = items;
}
```

### 2.2 特性中禁止 `nameof(this.Member)` / `nameof(base.Member)`（VS 2026 18.3 / .NET 10.0.200+）
- **变更**：C# 12 曾误允许在特性中使用 `nameof(this.P)`，现已按规范禁止。
- **修复**：去掉 `this.` 或 `base.` 限定符。
```csharp
class Service
{
    public string Name { get; set; } = "";

    // [Obsolete(nameof(this.Name))] // ❌ 现已禁止
    [Obsolete(nameof(Name))]         // ✅ 正确写法
    public void Run() { }
}
```

### 2.3 接口类型作为左侧操作数的动态 `&&` / `||` 编译期报错（VS 2026 18.3）
- **变更**：`I1 x; dynamic y; _ = x && y;` 过去在运行时才抛 `RuntimeBinderException`，现直接报编译错误 **CS7083**。
- **修复**：将左操作数显式转换为具体类类型 `(C1)x && y` 或 `(dynamic)x && y`。

### 2.4 `ref readonly` 合成委托与本地函数要求存在 `InAttribute`（VS 2026 18.3）
- **变更**：使用 `var d = ref readonly int () => ref x;` 或 `ref readonly` 本地函数时，编译器要求目标框架包含 `System.Runtime.InteropServices.InAttribute`，极简无标准库（bare-metal/自定义 corlib）项目可能报 **CS0518**。
- **修复**：确保引用定义了 `System.Runtime.InteropServices.InAttribute` 的程序集。

---

## 3. 预览 / 面向 C# 16 的提前预警（仅启用 `preview` 时触发）

如果在 .NET 11 项目中启用了 `<LangVersion>preview</LangVersion>`（或升级到 C# 16），还需注意以下与内存安全演进相关的变更：

1. **指针类型合法化带来的 Lambda 重载歧义（CS0121）**：
   - 过去在安全上下文中 `M(unsafe delegate void F1(int* x))` 不可用，Lambda `M(x => { })` 自动落到 `M(delegate void F2(int x))`；现在两者皆可选，报 CS0121。
   - **修复**：显式标注 Lambda 参数类型 `M((int x) => { })`。
2. **`safe` 成为成员修饰符上下文关键字**：
   - 若有名为 `safe` 的自定义类型作为方法返回类型（如 `safe M1()`），需改为 `@safe M1()`。
3. **更多含指针成员强制要求 `unsafe`（CS9363）**：
   - 如调用 `public unsafe int this[int* x]` 在 C# 15 中曾漏检 `c[null]`，在预览/C# 16 中报 CS9363，需改为 `unsafe(c[null])`。

---

## 4. 项目升级到 C# 15 / .NET 11 操作清单

1. **确认 SDK 版本**：运行 `dotnet --version`，确认已安装 `.NET 11.0.100` 及以上 SDK。
2. **更新目标框架**：将 `.csproj` 中 `<TargetFramework>` 更新为 `net11.0`（自动默认 C# 15，无需手动写 `<LangVersion>latest</LangVersion>`；仅多目标旧框架库需显式写 `<LangVersion>15</LangVersion>`）。
3. **运行基线编译并修复破坏性变更**：执行 `dotnet build`，按本文第 1、2 节排查 `Span<T>` 安全上下文、`@with`/`@union`/`@closed`、特性 `nameof(this.)` 等问题。
4. **配置分析器与代码风格**：在 `.editorconfig` 中确认 `csharp_style_prefer_labeled_jump_statements = true`（`IDE0410`）。
5. **渐进式采用 C# 15 新特性**：
   - 先用 `[with(capacity: ...)]` / `[with(comparer)]` 清理现有 `new List<T>(cap) { ... }` 与 `new HashSet<T>(cmp) { ... }`；
   - 用带标签 `break`/`continue` 清理 `IDE0410` 标记的标志位与 `goto`；
   - 梳理领域模型：外部组合类型改用 `union`，内部封闭 ADT 改用 `closed record class` + `sealed` 叶子，并结合 .NET 11 `System.Text.Json` 精简序列化样板代码。
