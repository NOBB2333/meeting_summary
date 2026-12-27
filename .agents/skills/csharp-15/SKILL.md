---
name: csharp-15
description: >-
  Comprehensive guide, idioms, compiler rules, and migration playbook for C# 15 (.NET 11).
  Use this skill whenever writing, reviewing, refactoring, or explaining C# 15 / .NET 11 code,
  or when working with union types (`union`, `[Union]`, `IUnion`, `IUnionMembers`, `JsonUnion`),
  closed hierarchies (`closed class` / `closed record`), collection expression arguments (`[with(...)]`),
  extension indexers (`extension(...) { this[...] }`), labeled `break`/`continue` (IDE0410),
  non-virtual static interface members on down-level runtimes, the C# 15 memory safety preview
  (`unsafe(expr)`, `safe`, `updated-memory-safety-rules`), or migrating projects from C# 14 to C# 15.
---

# C# 15 (.NET 11) 现代开发与最佳实践指南

本 Skill 基于 Microsoft Learn 官方文档、`dotnet/csharplang`（`proposals/csharp-15.0/`）规范以及 `dotnet/roslyn`（.NET 11 SDK）编译器实现整理，用于在编写、重构和审查 C# 15 代码时提供精准的语法规则、架构选型、避坑指南与地道写法。

> **环境基线**：在 .NET 11 SDK（Visual Studio 2026）中，面向 `net11.0` 的项目默认启用 **C# 15**。仅「内存安全更新模型（Memory safety）」属于预览特性，需要显式开启 `<LangVersion>preview</LangVersion>`（及可选特性标志 `updated-memory-safety-rules`）。

---

## 1. C# 15 新特性总览

| 特性 | 状态 | 核心语法 / 机制 | 适用场景 | 深度参考 |
| :--- | :--- | :--- | :--- | :--- |
| **联合类型（Union types）** | GA | `public union Pet(Cat, Dog, Bird);`、`[Union]`、`IUnion`、`IUnionMembers` | 组合互不继承的封闭类型集合（Result/Option/多态载荷）并获得穷尽模式匹配与隐式转换 | [union-types.md](./references/union-types.md) |
| **封闭继承层次（Closed hierarchies）** | GA | `public closed record class GateState;` | 限制类只能在声明程序集内被直接继承，使消费方 `switch` 表达式天然穷尽 | [closed-hierarchies.md](./references/closed-hierarchies.md) |
| **集合表达式参数（Collection expression arguments）** | GA | `[with(capacity: 32), ..items]`、`[with(comparer), "a", "b"]` | 向集合构造函数或 `[CollectionBuilder]` 工厂传递容量、比较器或必需构造参数 | [collection-expression-arguments.md](./references/collection-expression-arguments.md) |
| **扩展索引器（Extension indexers）** | GA | `extension(T x) { public R this[int i] => ...; }` | 为外部类型补充 `[]`、`^1`、`1..3` 切片及列表模式（List patterns）能力 | [extension-indexers.md](./references/extension-indexers.md) |
| **带标签的 `break` / `continue`** | GA | `outer: for (...) { break outer; continue outer; }` | 替代多层嵌套循环中的布尔标志位与 `goto`（配合分析器规则 `IDE0410`） | [labeled-break-continue.md](./references/labeled-break-continue.md) |
| **旧运行时上的非虚静态接口成员** | GA | `interface I { public static T Helper() => ...; }` | 在不支持默认接口实现（DIM）的旧运行时（如 .NET Framework / .NET Standard 2.0）使用静态接口辅助成员 | [static-interface-members.md](./references/static-interface-members.md) |
| **内存安全更新模型（Memory safety）** | Preview | `unsafe(expr)`、`safe` 修饰符、`updated-memory-safety-rules` | 将 `unsafe` 精准收窄到非托管内存访问点，并向调用方传播可审计的安全契约 | [memory-safety-preview.md](./references/memory-safety-preview.md) |
| **破坏性变更与迁移** | GA | `@with`、`@union`、`@closed`、`Span<T>` 安全上下文收窄 | 从 C# 14 / .NET 10 升级至 C# 15 / .NET 11 时的编译错误排查与迁移 | [breaking-changes-migration.md](./references/breaking-changes-migration.md) |

---

## 2. 架构选型决策指南

### 2.1 `union` vs `closed class` vs 普通 `interface`

当需要表达“值只能是有限几种情况之一”时，按以下矩阵做技术选型：

| 维度 | `union`（联合类型） | `closed class` / `closed record`（封闭层次） | 普通 `interface` / `abstract class` |
| :--- | :--- | :--- | :--- |
| **成员间是否需继承关系** | **不需要**（可组合任意已有类型，含 `int`、`string`、第三方类、接口） | **需要**（所有直接子类必须继承该 `closed` 基类） | 需要继承/实现 |
| **默认底层形态** | 生成值类型 `struct`（单 `object?` 字段，值类型 case 会装箱；可手写非装箱自定义 union） | 引用类型 `class` / `record class`（隐式 `abstract`） | 引用类型或接口 |
| **隐式转换** | **支持**（各 case 类型可隐式转为 union 及 `Union?`） | 标准子类向上转型 | 标准实现向上转型 |
| **`switch` 穷尽检查** | **支持**（覆盖所有 case 类型即可无警告） | **支持**（覆盖当前程序集所有直接子类即可无警告，支持 `where T : ClosedBase`） | 不支持（必须写 `_`） |
| **跨程序集扩展** | 不可扩展（case 列表在声明处固定） | 直接子类不可跨程序集；**非 `closed`/`sealed` 的子类仍可被外部继承** | 任意扩展 |
| **默认零值风险** | `default(MyUnion)` 的 `Value` 为 `null`（可能触发 `SwitchExpressionException`） | 引用类型遵循标准可空分析（非空引用不会隐式为 `null`） | 遵循可空分析 |
| **`.NET 11 System.Text.Json`** | 直接序列化内部活跃值（无 `$type` 包装），同为对象时用 `[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]` | 使用 `[JsonPolymorphic(InferClosedTypePolymorphism = true)]` 自动推导派生类与判别符 | 需手写所有 `[JsonDerivedType]` |

**选型口诀**：
- 需要组合**现有/不相关类型**、做 `Result<T, E>` / `OneOrMore<T>` / JSON 裸值多态 → 选 **`union`**。
- 需要**领域代数数据类型（ADT）**、共享基类状态/行为、`record` 值相等与解构、或带 `$type` 判别符的多态 JSON → 选 **`closed record class`**（并将叶子类型标为 `sealed`）。
- 需要**开放式插件扩展** → 保留普通 **`interface`** 或非封闭 **`abstract class`**。

### 2.2 集合表达式 `with(...)` 选型

- 已知容量或需跳过多次扩容（如 `List<T>`、`IList<T>`、`ICollection<T>`）→ `[with(capacity: n), ..source]`。
- 需要自定义比较器（`HashSet<T>`、`Dictionary<K, V>`、`SortedSet<T>`、`FrozenSet<T>` 等）→ `[with(StringComparer.OrdinalIgnoreCase), "a", "A"]`。
- 集合类型**没有无参构造函数**（必须传上下文/名称/配置）→ C# 15 起可直接使用 `[with(requiredArg), e1, e2]`。
- 自定义 `[CollectionBuilder]` 类型 → 将配置参数写在 `ReadOnlySpan<T>` **之前**，允许同时支持 `params ReadOnlySpan<T>` 直接调用与 `[with(...), ...]`。

### 2.3 多层嵌套循环控制流选型

- 仅涉及 2~3 层循环跳出/跳过外层且逻辑内聚 → 优先使用 **带标签的 `break label;` / `continue label;`**（并开启 `IDE0410`）。
- 嵌套逻辑复杂、需要携带计算结果返回或独立测试 → 优先**提取为本地函数或私有方法**直接 `return`。
- 禁止再用“外层声明 `bool found = false` + 逐层 `if (found) break;`”或“循环尾部放 `NEXT: ;` 配合 `goto`”。

---

## 3. 高频实战速查与必避陷阱

在编写或审查 C# 15 代码时，务必遵守以下关键规则（详情见对应 `references/` 文档）：

### 联合类型（Union）
1. **用 `null =>` 替代 `_ =>` 处理空内容**：写 `_ =>` 会吞掉未来新增 case 时的穷尽性警告；写 `null =>` 既处理空值又保留编译器的新增 case 检查。
2. **警惕 `default(UnionStruct)`**：即使所有 case 类型都是非可空类型，`default(Pet)` 或未初始化数组元素中的 `Value` 仍为 `null`，若 `switch` 未处理 `null` 运行时会抛出 `SwitchExpressionException`。
3. **区分“匹配内容”与“匹配联合体自身”**：
   - `pet is Dog { Breed: "Labrador" }` / `pet is Dog d` / `pet is 42` / `pet is > 0` → 解包测试内部 `Value`。
   - `pet is { Name: "Rex" }` / `pet is { }` / `pet is var p` / `pet is [...]` → **不解包**，直接作用于联合体实例自身。
   - `pet is Pet` 会报 **CS8121**（因为 case 类型中不包含 `Pet`）；检查是否有值应写 `pet is not null`。
4. **高性能值类型联合体**：`union` 简写会装箱值类型；热路径请手写 `[Union] struct` 并实现非装箱访问模式（`HasValue` + `TryGetValue(out T)`）。

### 封闭层次（Closed Hierarchies）
1. **`closed` 隐式等价 `abstract`**：不要写 `closed abstract class`（编译错误），也不能与 `sealed`/`static` 混用。
2. **`closed` 不具传递性**：派生自 `closed` 类的子类默认仍是开放的，叶子子类应显式标 `sealed`，中间抽象层应显式标 `closed`。
3. **泛型派生规则**：直接继承 `closed` 类的泛型子类，其**所有类型参数**必须出现在基类声明中（如 `Branch<T> : Tree<T>` 合法，`Constant<U> : Tree<int>` 非法）。
4. **公有库契约意识**：向已发布的 `closed` 类新增直接子类会破坏下游消费方的穷尽 `switch`（产生新警告），发布前需确认集合确实稳定。

### 集合表达式参数（`with(...)`）
1. **必须位于首位**：`with(...)` 只能作为集合表达式的第一个元素，且不支持 `dynamic` 参数。
2. **不支持数组与 Span**：`int[]`、`Span<T>`、`ReadOnlySpan<T>` 连空的 `[with()]` 都不支持。
3. **不参与外层重载决议与泛型推断**：`Print([with(comparer), "a"])` 在 `Print(List<string>)` 与 `Print(HashSet<string>)` 之间仍报 **CS0121**；`Use([with(10)])` 报 **CS0411**。需要显式指定目标类型或泛型实参。
4. **方法名冲突**：若作用域内存在名为 `with` 的方法，集合表达式里要写成 `[@with(x), y]`。

### 扩展索引器（Extension Indexers）
1. **必须有具名接收者参数**：索引器只能是实例成员，`extension(IEnumerable<int> seq)` 中的 `seq` 不可省略。
2. **明确 4 级查找优先级**：实例真索引器 → 实例隐式 `Index`/`Range` 索引器 → 扩展真索引器 → 扩展隐式 `Index`/`Range` 索引器。
3. **三大硬限制**：对 **`string` 和数组完全不生效**；**不可用于表达式树（Expression Trees）**；扩展 `Length`/`Count` 不参与集合表达式展开（`..`）的预分配优化。

### 带标签的 `break` / `continue`
1. **标签必须紧贴目标语句**：在 `a: b: while (...)` 中，只有 `b` 标记该 `while` 循环，`break a;` / `continue a;` 是编译错误。
2. **`continue` 不能指向 `switch`**：`break label;` 可指向循环或 `switch`，`continue label;` 只能指向 `for`/`foreach`/`while`/`do`。
3. **不可跨越 `finally` 块**：与普通 `break`/`continue` 一致，不能从 `finally` 内部跳出到外部标签；跨越 `try` 块时会正确依次执行所有中间 `finally`。

### 内存安全预览（Memory Safety Preview）
1. **两层开启机制**：`<LangVersion>preview</LangVersion>` 解锁指针放宽、`unsafe(expr)` 与 `safe` 语法；加上 `<Features>$(Features);updated-memory-safety-rules</Features>` 才启用 *requires-unsafe* 调用方契约与 `[MemorySafetyRules]` 特性。
2. **职责拆分**：在更新模型下，方法签名上的 `unsafe` 只表示“调用方必须处于 unsafe 上下文”，**不再自动为方法体开启 unsafe 上下文**——方法体内部对指针的解引用仍需独立的 `unsafe { }` 或 `unsafe(expr)`，并建议配齐 `/// <safety>` 与 `// SAFETY:` 注释。

---

## 4. 按需阅读深度参考文档

执行具体开发或评审任务时，按主题查阅以下参考文件以获取完整语法、编译器生成细节、边界条件与完整代码模板：

- **联合类型全解**（语法、Lowering、自定义非装箱联合体、`IUnionMembers`、模式匹配表、`System.Text.Json`）：[references/union-types.md](./references/union-types.md)
- **封闭继承层次全解**（语法、泛型规则、穷尽性边界条件、接口可转换性、元数据、`JsonPolymorphic`）：[references/closed-hierarchies.md](./references/closed-hierarchies.md)
- **集合表达式参数全解**（构造函数、`CollectionBuilder`、接口映射表、求值顺序、Ref Safety、重载陷阱）：[references/collection-expression-arguments.md](./references/collection-expression-arguments.md)
- **扩展索引器全解**（声明规则、`Index`/`Range` 与 List Patterns、4 级查找顺序、元数据与 disambiguation）：[references/extension-indexers.md](./references/extension-indexers.md)
- **带标签 `break`/`continue` 全解**（语义规范、`IDE0410` 规则与 3 种重构对照、`.editorconfig`）：[references/labeled-break-continue.md](./references/labeled-break-continue.md)
- **旧运行时非虚静态接口成员**（支持/不支持矩阵、多目标库设计模式）：[references/static-interface-members.md](./references/static-interface-members.md)
- **内存安全预览模型全解**（新旧模型对照、`unsafe(expr)`、传播与卸责边界、`safe`、`extern`/`StructLayout` 要求）：[references/memory-safety-preview.md](./references/memory-safety-preview.md)
- **破坏性变更与升级清单**（.NET 11 Roslyn 全部破坏性变更、错误码对照与修复模板）：[references/breaking-changes-migration.md](./references/breaking-changes-migration.md)

---

## 5. 代码生成与审查自检清单

在提交或评审使用 C# 15 特性的代码前，逐项核对：

1. **项目配置**：确认 `<TargetFramework>net11.0</TargetFramework>`（或已安装 .NET 11 SDK 且 `<LangVersion>15</LangVersion>`）；使用内存安全预览特性时确认已设置 `<LangVersion>preview</LangVersion>` 与（如需）`<Features>$(Features);updated-memory-safety-rules</Features>`。
2. **Union 安全性**：检查所有 `union` 上的 `switch` 是否避免使用 `_ =>` 掩盖新增 case；评估 `default(Union)` 是否可能流入，必要时显式处理 `null =>`。
3. **Closed 完整性**：确认 `closed` 基类未冗余写 `abstract`，叶子子类标为 `sealed`，跨程序集暴露前确认集合封闭性承诺。
4. **`with(...)` 边界**：确认 `with(...)` 位于集合表达式首位，未用于数组/`Span<T>`，且外层无重载歧义或类型推断失败。
5. **扩展索引器范围**：确认未试图扩展 `string` 或数组，未在 LINQ `Expression<Func<...>>` 中使用扩展索引器。
6. **标签与风格**：检查嵌套循环是否已消除 `goto` 和多余布尔标志，必要时在 `.editorconfig` 中配置 `csharp_style_prefer_labeled_jump_statements = true`。
7. **构建验证**：运行 `dotnet build`（建议开启 `/warnaserror` 或检查 CS8509/CS8655/IDE0410 诊断）验证穷尽性与可空性无告警。
