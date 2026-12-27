# C# 15 扩展索引器（Extension Indexers）深度参考

C# 14 引入了 `extension` 块语法以支持扩展方法、扩展属性与扩展运算符；**C# 15 在 `extension` 块中进一步新增了扩展索引器（Extension indexers）**，同时打通了扩展成员对隐式 `System.Index`（`^1`）、`System.Range`（`1..3`）及 **列表模式（List patterns）** 的全面支持。

---

## 1. 声明语法与支持的能力

索引器本质上只能是**实例成员**，因此声明扩展索引器的 `extension` 块**必须提供具名接收者参数**（`extension(T receiver)`，不能只写类型）。

```csharp
public static class SequenceIndexers
{
    extension<T>(IEnumerable<T> source)
    {
        // 只读表达式体扩展索引器
        public T this[int index] => source.ElementAt(index);
    }
}

IEnumerable<int> numbers = Enumerable.Range(1, 10);
int third = numbers[2]; // 3
```

### 支持的全部索引器特性
- `get` 和 `set` 访问器（支持读写、仅读、仅写）
- 表达式体访问器、完整块体访问器
- `ref` 返回与 `ref readonly` 返回访问器
- 多参数索引器（如 `this[int row, int col]`）
- `params` 参数、默认参数、`scoped` 参数、自定义特性
- `[IndexerName("CustomName")]`（控制生成的元数据属性名、`get_CustomName`/`set_CustomName` 与 `[DefaultMember("CustomName")]`）
- 与 `?.[]` 空条件元素访问、对象初始化器中的索引赋值、列表模式无缝协作

### 禁止的修饰符与语法
- 与其他扩展成员相同：**禁止** `abstract`、`virtual`、`override`、`new`、`sealed`、`partial`、`protected`（及 `protected internal`/`private protected`）、`init` 访问器。
- 扩展成员体内**没有**隐式或显式 `this`（使用 `extension(...)` 声明的接收者参数名）。
- **类型参数可推断规则**：`extension<T>(...)` 块中声明的所有类型参数都必须在接收者参数与索引器参数的组合列表中出现。

---

## 2. 隐式 `Index` / `Range` 与列表模式支持（重大联动）

C# 15 允许扩展属性（`Length` / `Count`）、扩展索引器（`this[int]`）和扩展方法（`Slice(int, int)`，无论经典 `this` 写法还是新 `extension` 块写法）共同组合，使**任何外部类型**（即使原类型未定义任何索引能力）瞬间获得：
1. 正向索引 `x[0]`
2. 倒数索引 `x[^1]`
3. 切片范围 `x[1..3]`
4. 列表模式匹配 `x is [10, .., 40]`

```csharp
public sealed class Readings(int[] values)
{
    public int[] Values { get; } = values;
}

public static class ReadingExtensions
{
    extension(Readings readings)
    {
        public int Count => readings.Values.Length;

        public int this[int index] => readings.Values[index];

        public Readings Slice(int start, int length)
            => new(readings.Values.AsSpan(start, length).ToArray());
    }
}

// 消费方同时解锁 4 种语法：
Readings readings = new([10, 20, 30, 40]);
int first = readings[0];                     // 10
int last = readings[^1];                     // 40（隐式 Index 索引）
Readings mid = readings[1..3];               // [20, 30]（隐式 Range 切片）
bool ok = readings is [10, .., 40];          // true（List patterns！）
```

> 也可以混合使用：例如原类型自带 `Count`，扩展块仅补充 `this[int]` 和 `Slice(int, int)`，照样生效！

---

## 3. 精确的 4 级查找优先级

遇到元素访问 `receiver[args]` 时，编译器严格按以下 4 步顺序查找（前一步找到适用候选即停止，绝不回落到后一步）：

1. **实例真索引器**：接收者类型自身声明或继承的索引器。
2. **实例隐式索引器**：仅使用接收者自身实例成员（`Length`/`Count` + `this[int]` 或 `Slice(int, int)`）构成的 `Index`/`Range` 访问。
3. **扩展真索引器**：按常规扩展方法作用域链（当前作用域 → 外层作用域 → `using` / `using static`）查找适用的扩展索引器。
4. **扩展隐式索引器**：综合实例与扩展成员查找 `Length`/`Count` 与 `this[int]` / `Slice(int, int)`。

**补充细则**：
- **`Length` vs `Count`**：逐作用域查找（先实例作用域，再逐层扩展作用域），在同一作用域内 **`Length` 优先于 `Count`**。
- **反直觉案例**：若类型 `C` 自身已有 `public int Length` 和 `public int this[int i]`，即便你写了 `extension(C c) { public int this[Index i] => ...; }`，写 `c[^1]` 仍会命中第 2 步（实例隐式索引器），**不会**调用第 3 步的扩展 `this[Index]`（避免破坏向后兼容）。

---

## 4. 硬性限制与高频陷阱

| 限制 / 陷阱 | 具体表现 | 说明与替代方案 |
| :--- | :--- | :--- |
| **对 `string` 和数组不生效** | 即使编译允许声明 `extension(int[] a) { public int this[MyKey k] => ...; }`，调用 `arr[key]` 仍报错 | 规范明确排除数组访问与字符串访问（LDM 2026-04-07 决议）；请改用普通扩展方法或包装 `ReadOnlySpan<T>` / 自定义类型 |
| **不支持表达式树** | `Expression<Func<IEnumerable<int>, int>> e = s => s[0];` 报编译错误 | 扩展属性与扩展索引器均不可在 `Expression` 树中捕获；在 EF Core/LINQ 表达式中请改用显式方法调用 |
| **不支持 `base[...]`** | `base[i]` 永不查找扩展索引器 | 与扩展方法一致 |
| **动态实参绕过扩展索引器** | `receiver[dynamicArg]` 按动态元素访问绑定，不走扩展索引器 | 若需调用扩展索引器，先将实参转为静态类型 |
| **赋值右值不参与泛型推断** | `extension<T>(int i) { public T this[int j, T t] { set { } } }` 中 `i[42, null] = new object()` 推断失败 | 泛型推断仅依赖接收者与方括号内实参，不看 `=` 右侧值；可显式调用静态实现方法 `E.set_Item(i, 42, null, new object())` 消歧 |
| **不参与集合展开优化** | `int[] arr = [0, ..myReadings];` 不会用扩展 `Count`/`Length` 预分配数组 | 编译器认为扩展计数属性未必 O(1)，故故意不用于 spread 预分配优化 |
| **警惕对 `IEnumerable<T>` 滥用 `this[int]`** | 在循环中写 `for (int i = 0; i < n; i++) _ = seq[i];` 若底层调用 `ElementAt(i)` 会退化为 $O(n^2)$ | **最佳实践**：尽量把扩展索引器定义在 O(1) 随机访问类型（如 `IReadOnlyList<T>`、数组包装类、位域整数、矩阵）或字典/配置视图上，不要轻易给通用 `IEnumerable<T>` 挂全局 O(n) 索引器 |

---

## 5. 元数据 Lowering、消歧与 XML 文档

### 5.1 编译器生成的静态实现方法

```csharp
public static class BitExtensions
{
    extension(ref uint bits)
    {
        public bool this[int index]
        {
            get => (bits & (1u << index)) != 0;
            set
            {
                if (value) bits |= (1u << index);
                else bits &= ~(1u << index);
            }
        }
    }
}
```

编译器在 `BitExtensions` 静态类上生成：
- 扩展分组类型（标记 `[Extension, SpecialName, DefaultMember("Item")]`）及标记类型；
- 静态实现方法：`public static bool get_Item(ref uint bits, int index)` 和 `public static void set_Item(ref uint bits, int index, bool value)`。

当两个导入的命名空间同时为同一类型提供冲突的扩展索引器时，可直接调用静态实现方法消歧：
```csharp
bool bit = BitExtensions.get_Item(ref flags, 3);
BitExtensions.set_Item(ref flags, 3, true);
```

### 5.2 XML 文档 `cref` 写法

```csharp
/// <see cref="BitExtensions.extension(ref uint).this[int]"/>
/// <see cref="BitExtensions.get_Item(ref uint, int)"/>
/// <see cref="BitExtensions.set_Item(ref uint, int, bool)"/>
```

---

## 6. 推荐生产用法：值类型位索引 & `ref` 返回扩展索引器

> 注意：`T[]` 与多维数组 `T[,]` 属于数组访问，扩展索引器不会生效；如需多维或自定义索引语义，请定义在自定义结构（如 `Grid<T>`）上：

```csharp
public readonly struct Grid<T>(T[] data, int width)
{
    internal readonly T[] Data = data;
    public int Width { get; } = width;
    public int Height => Data.Length / Width;
}

public static class GridExtensions
{
    extension<T>(Grid<T> grid)
    {
        // 支持 ref 返回，可直接就地修改元素且零拷贝
        public ref T this[int row, int col] => ref grid.Data[row * grid.Width + col];
    }
}

// 使用：
var grid = new Grid<int>(new int[9], 3);
grid[1, 2] = 42;
ref int cell = ref grid[1, 2];
cell += 8; // grid[1, 2] == 50
```
