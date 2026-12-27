# C# 15 集合表达式参数（Collection Expression Arguments）深度参考

C# 15 扩展了集合表达式（Collection expressions），允许将 **`with(...)` 作为第一个元素**，把容量、比较器或自定义构造参数直接传递给底层集合的构造函数或 `[CollectionBuilder]` 工厂方法。

---

## 1. 语法与基本用法

```csharp
string[] values = ["one", "two", "three"];

// 1. 为 List<T> 预分配容量（支持命名实参）
List<string> names = [with(capacity: values.Length * 2), .. values];

// 2. 为 HashSet<T> 指定忽略大小写的比较器
HashSet<string> unique = [with(StringComparer.OrdinalIgnoreCase), "Hello", "HELLO", "hello"];
// unique.Count == 1

// 3. 为 IList<T> / ICollection<T> 指定容量（底层构造 List<T>(capacity)）
IList<int> buffer = [with(capacity: 128), 1, 2, 3];

// 4. 在集合初始化属性中直接使用
var config = new SearchConfig
{
    StopWords = [with(StringComparer.OrdinalIgnoreCase), "the", "and", "of"],
};
```

### 语法要点
- 词法上，凡在集合表达式元素位置以 token 序列 `with` `(` 开头，一律解析为 `with_element`。
- **`with(...)` 必须是集合表达式的第一个元素**，出现在其他位置报编译错误。
- 允许空的 `[with(), ...]`（适用于支持无参构造/工厂/接口的目标类型，但不适用于数组和 `Span`）。
- 实参可以是任意合法表达式，支持位置实参、命名实参、可选参数与 `params` 展开；**禁止 `dynamic` 类型实参**。

---

## 2. 三类目标类型的绑定与编译降级

### 2.1 构造器驱动类型（实现 `IEnumerable` 且无 `[CollectionBuilder]`）

编译器按标准重载决议在目标类型的所有可访问实例构造函数中寻找最佳匹配并调用：

```csharp
// List<T> 候选构造：List<T>()、List<T>(int capacity)、List<T>(IEnumerable<T>)
List<int> a = [with(capacity: 10), 1, 2]; // -> new List<int>(capacity: 10) + Add(1), Add(2)
List<int> b = [with([1, 2]), 3];          // -> new List<int>([1, 2]) + Add(3)
// List<int> c = [with(default)];         // ❌ 编译错误：int 与 IEnumerable<int> 重载歧义
```

**重大能力解锁：支持没有无参构造函数的自定义集合！**

在 C# 12–14 中，没有无参构造函数的集合无法使用集合表达式；C# 15 起，只要提供 `with(...)` 满足任一可访问构造函数即可使用：

```csharp
public class NamedValues(string name) : List<int>
{
    public string Name { get; } = name;
}

// NamedValues bad = [1, 2, 3];                // ❌ 错误：无无参构造
NamedValues readings = [with("temperature"), 18, 21, 24]; // ✅ 合法！
```

### 2.2 `[CollectionBuilder]` 工厂驱动类型

C# 15 允许 `[CollectionBuilder]` 指向的 `Create` 方法存在**多个重载**，且可在 `ReadOnlySpan<T>` **之前**声明任意配置参数。

**参数顺序硬规定**：`ReadOnlySpan<T>` 元素参数必须始终位于**最后一位**（这样工厂方法还可以写成 `params ReadOnlySpan<T>` 以便普通代码直接调用）。

```csharp
using System.Collections;
using System.Runtime.CompilerServices;

[CollectionBuilder(typeof(OrderedSetBuilder), nameof(OrderedSetBuilder.Create))]
public sealed class OrderedSet<T> : IEnumerable<T>
{
    private readonly SortedSet<T> _set;

    internal OrderedSet(ReadOnlySpan<T> items, IComparer<T>? comparer = null)
    {
        _set = new SortedSet<T>(comparer);
        foreach (var item in items) _set.Add(item);
    }

    public IEnumerator<T> GetEnumerator() => _set.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public static class OrderedSetBuilder
{
    // 重载 1：无额外配置
    public static OrderedSet<T> Create<T>(params ReadOnlySpan<T> items)
        => new(items);

    // 重载 2：前置配置参数 + 末尾 ReadOnlySpan<T>
    public static OrderedSet<T> Create<T>(IComparer<T>? comparer, params ReadOnlySpan<T> items)
        => new(items, comparer);
}

// 使用方式：
OrderedSet<string> s1 = ["b", "a"];
OrderedSet<string> s2 = [with(StringComparer.OrdinalIgnoreCase), "B", "a", "b"];
```

编译器执行重载决议时，会将每个 `Create` 方法去掉末尾 `ReadOnlySpan<T>` 形成“投影方法”，用 `with(...)` 中的实参做重载决议，选中后把 `with(...)` 实参放在前面、元素 `ReadOnlySpan<T>` 放在末尾调用：
```csharp
// 降级示意
IComparer<string> _tmp1 = StringComparer.OrdinalIgnoreCase;
ReadOnlySpan<string> _tmp2 = ["B", "a", "b"];
OrderedSet<string> s2 = OrderedSetBuilder.Create<string>(_tmp1, _tmp2);
```

### 2.3 接口目标类型支持表

接口类型使用编译器精选的候选签名集合：

| 目标接口 | 允许的 `with(...)` 签名 | 底层构造策略 |
| :--- | :--- | :--- |
| `IEnumerable<T>`、`IReadOnlyCollection<T>`、`IReadOnlyList<T>` | 仅 `()`（空参数） | 等同于无 `with()` |
| `ICollection<T>`、`IList<T>` | `()`、`(int capacity)` | 实例化 `new List<T>()` 或 `new List<T>(capacity)` |

> **不支持的目标类型**：数组（`T[]`）、`Span<T>`、`ReadOnlySpan<T>` 均**不支持** `with(...)`，即使写空的 `[with(), 1, 2]` 也会报绑定错误。

---

## 3. 求值顺序与 Ref Safety

### 3.1 求值顺序细则
- `with(...)` 内的实参按**从左到右**顺序各求值一次，且**早于**后面的集合元素表达式。
- **重要细节（Spread 元素）**：对于展开元素 `.. GetItems()`，调用 `GetItems()` 获取集合对象的时机严格按从左到右发生，但编译器**可能延迟对该集合的枚举（`foreach`）**直到后续元素表达式求值完成。**切勿依赖 spread 枚举过程中的副作用在后续元素求值之前发生。**

### 3.2 `ref struct` 集合的 Ref Safety
- 若目标是带 `[CollectionBuilder]` 的 `ref struct` 集合，其 `safe-context` 与参数匹配检查等价于直接调用 `Create(withArgs..., elementsSpan)`。
- 若目标是构造器驱动的 `ref struct` 集合，其 `safe-context` 取 `new C(withArgs...)` 与所有元素表达式/spread 表达式中最窄的作用域。

---

## 4. 四大高频陷阱与应对方案

### 陷阱 1：`with(...)` 不参与外层方法重载决议（CS0121）
```csharp
static void Print(List<string> values) { }
static void Print(HashSet<string> values) { }

// ❌ CS0121 歧义！尽管只有 HashSet 接受 StringComparer，外层重载决议会忽略 with(...) 实参
// Print([with(StringComparer.OrdinalIgnoreCase), "one", "ONE"]);

// ✅ 修复：显式声明变量或强制转换确定目标类型
HashSet<string> set = [with(StringComparer.OrdinalIgnoreCase), "one", "ONE"];
Print(set);
```

### 陷阱 2：`with(...)` 不参与泛型类型推断（CS0411）
```csharp
static void Use<T>(List<T> values) { }

// ❌ CS0411：with(10) 不提供 T 的类型，且集合无元素
// Use([with(10)]);

// ✅ 修复：显式指定泛型参数
Use<int>([with(10)]);
```

### 陷阱 3：与名为 `with` 的方法冲突（破坏性变更）
C# 15 下，集合表达式首位的 `with(...)` 总是解析为集合参数而非方法调用。若旧代码调用了名为 `with` 的方法，需加 `@` 转义：
```csharp
object[] items = [@with(x, y), z]; // ✅ 调用名为 with 的方法
```

### 陷阱 4：不要在“无实参必要”时滥用空 `with()`
`[with(), 1, 2]` 虽然对 `List<int>` / `IList<int>` 合法，但没有语义增益且降低了可读性；仅在传实参或统一代码生成模板时使用。
