# C# 15 联合类型（Union Types）深度参考

联合类型（Union types）是 C# 15 的核心类型系统特性，用于在**不要求继承或共享接口**的前提下，表达“一个值只能是固定几个 *case 类型* 之一”，并获得编译器原生的**隐式转换**、**解包模式匹配**、**`switch` 穷尽检查**和**增强可空性分析**。

底层依赖 .NET 11 运行时新增的 `System.Runtime.CompilerServices.UnionAttribute` 和 `System.Runtime.CompilerServices.IUnion`。

---

## 1. 声明语法与编译器 Lowering

### 1.1 简写 `union` 声明

```csharp
public record class Cat(string Name);
public record class Dog(string Name);
public record class Bird(string Name);

// 基础声明
public union Pet(Cat, Dog, Bird);

// 泛型联合类型
public readonly record struct None;
public readonly record struct Some<T>(T Value);
public union Option<T>(None, Some<T>);

// 带成员体的联合类型（可实现接口、带泛型约束、带方法与只读计算属性）
public record class Meters(double Value);
public record class Feet(double Value);

public union Length(Meters, Feet)
{
    public double TotalMeters => this switch
    {
        Meters m => m.Value,
        Feet f => f.Value * 0.3048,
        null => throw new InvalidOperationException("Length 未初始化（default）。"),
    };

    public Length Add(Length other) => new Meters(TotalMeters + other.TotalMeters);
}
```

### 1.2 Case 类型与成员体限制

- **Case 类型**：可以是任何可转换为 `object` 的类型，包括 `class`、`struct`、`interface`、泛型类型参数、可空类型以及其他 `union`（支持重叠类型与嵌套联合体）。不能是 `ref struct` 或指针类型。
- **如果构造/工厂参数为可空值类型（如 `int?`）**：对应的 case 类型为底层非可空值类型（`int`），同时 `null` 也是合法内容。
- **成员体限制**：
  - 不允许声明**实例字段**、**自动属性（auto-properties）**或**类字段事件（field-like events）**。
  - 不允许显式声明**单参数的 `public` 构造函数**（与编译器生成的 case 构造函数冲突）。
  - 显式声明的其他构造函数（如多参数构造函数）必须使用 `this(...)` 初始化器直接或间接委托给编译器生成的某个构造函数。
  - **注意**：`union` 简写生成的是普通 `struct`，**不是** `record struct`（不支持 `record union` 语法，也不自动生成值相等/解构/`ToString`；如需 `record` 语义请使用自定义联合类型）。

### 1.3 编译器 Lowering 等价代码

```csharp
// 源码
public union Pet(Cat, Dog);

// 编译器实际生成的结构（概念等价）
[System.Runtime.CompilerServices.Union]
public struct Pet : System.Runtime.CompilerServices.IUnion
{
    public Pet(Cat value) => Value = value;
    public Pet(Dog value) => Value = value;

    public object? Value { get; }
}
```

- **内存特征**：仅包含单个 `object?` 引用字段（紧凑），但当 case 为值类型（如 `int`、`DateTime`）时，存入联合体会发生**装箱（boxing）**。
- **运行时通用访问**：由于实现了 `IUnion`，可在通用框架代码中通过 `if (obj is IUnion { Value: var inner })` 检查底层值。

---

## 2. 联合转换（Union Conversions）规则

1. **隐式转换**：只要源表达式 `E` 存在到某个 case 类型 `C` 的**标准隐式转换**，就存在从 `E` 到联合类型 `U` 的隐式联合转换，编译器将其降级为调用对应的构造函数或 `IUnionMembers.Create(...)`。
2. **可空联合体包裹（`U?`）**：若 `U` 是值类型 union，则同时支持从 `E` 隐式转换到 `U?`（先执行 `E -> U`，再包裹为 `Nullable<U>`）。
3. **非传递、无显式扩展、无提升转换**：
   - 联合转换不是标准隐式转换，因此**不能串联**进另一个用户自定义隐式转换或嵌套 union 转换。
   - 不存在“因为 `E` 可显式转 `C` 所以 `(U)E` 合法”的规则。
   - **不支持提升转换（lifted conversions）**：如果 `S1` 的 case 是 `(int, string)`，`int?` **不能**隐式转换为 `S1` 或 `S1?`（会报 CS0029）。
4. **与自定义转换运算符的优先级**：
   - 存在适用的 `implicit operator` 时，**用户自定义隐式运算符优先于联合转换**（保障已有类型迁移为 union 的兼容性）。
   - 使用显式强转 `(U)x` 时，用户自定义 `explicit operator` 优先于联合转换；不使用强转时，联合转换生效。
5. **歧义报错**：若源表达式对多个 case 构造函数同等适用，则编译报错（无法确定唯一最佳成员）。

---

## 3. 模式匹配规则全表（核心易错点）

对联合类型（或 `Nullable<StructUnion>`）应用模式匹配时，**模式的形式决定了测试对象是“内部 `Value`”还是“联合体实例自身”**：

| 模式种类 | 示例 | 作用于谁？ | 关键行为说明 |
| :--- | :--- | :--- | :--- |
| **类型 / 声明模式** | `pet is Dog`、`pet is Dog d` | **内部 `Value`** | 类型必须与至少一个 case 兼容，否则报 **CS8121**（因此 `pet is Pet` 是编译错误！） |
| **带类型的属性/位置模式** | `Dog { Breed: "Lab" }`、`Cat("Misty")` | **内部 `Value`** | 等价于 `Dog and { Breed: "Lab" }`，先解包再对 case 实例做子模式匹配 |
| **无类型的属性/位置模式** | `{ Name: "Rex" }`、`{ }`、`("Fido")` | **联合体实例自身** | 不解包！访问联合体自身声明的属性或 `Deconstruct`；`{ }` 对非空 struct union 永远为 `true`（即使 `Value` 为 `null`） |
| **列表模式（List pattern）** | `u is [1, ..]` | **联合体实例自身** | 不解包！作用于联合体自身的 `Length`/`Count` 和索引器 |
| **`var` / 弃元 `_` 模式** | `var p`、`_` | **联合体实例自身** | 捕获或匹配联合体本身，不解包 |
| **`null` 常量模式** | `pet is null` | **联合体 + 内部 `Value`** | Struct union：检查 `Value == null`；Class union / `StructUnion?`：联合体自身为 `null` **或** `Value == null` 均匹配 |
| **非空常量 / 关系模式** | `val is 10`、`val is > 0` | **内部 `Value`** | 联合体非空且 `Value` 匹配常量/关系条件，输出收窄为该常量类型 |
| **`not` 逻辑模式** | `pet is not null` | 取决于内嵌模式，但输出保持原输入 | `pet is not null` 是推荐的“是否有值”判断；`not null and var p` 中 `p` 仍是整个联合体 |
| **`and` / `or` 逻辑模式** | `Dog and { Age: > 2 }`、`1 or "a"` | 遵循值源传递 | 左侧若发生解包（如 `Dog`），右侧输入变为解包后的 `Dog`；`not` / `var` 不改变右侧输入值源 |

```csharp
public union Pet(Cat, Dog)
{
    public string Name => this switch
    {
        Cat c => c.Name,
        Dog d => d.Name,
        null => "(none)",
    };
}

Pet pet = new Dog("Rex");

bool a = pet is Dog { Name: "Rex" };   // ✅ 解包测试 Dog
bool b = pet is { Name: "Rex" };       // ✅ 不解包，测试 Pet.Name 属性
bool c = pet is not null;              // ✅ 测试内部 Value != null
bool d = pet is { };                   // ⚠️ 永远为 true（即使 pet = default）！不要用来判空
// bool e = pet is Pet;                // ❌ 编译错误 CS8121：没有 case 与 Pet 兼容
```

> **泛型约束注意**：受限于联合类基类的类型参数（`where T : MyClassUnion`）**不会被视为联合类型**，在其上写 `u is int` 不触发联合解包匹配（与 `closed class` 的约束行为不同）。

---

## 4. 穷尽性检查与可空性分析

### 4.1 穷尽 `switch` 与最佳写法

```csharp
static string Describe(Pet pet) => pet switch
{
    Cat c => $"Cat: {c.Name}",
    Dog d => $"Dog: {d.Name}",
    Bird b => $"Bird: {b.Name}",
    // ✅ 所有 case 已覆盖且无 nullable case，无需 _ 臂
};
```

**为什么要用 `null =>` 而不是 `_ =>`？**
- 当需要处理空内容时，写 `null => "No pet"` 既能拦截 `default(Pet)` 或传入的 `null`，又能在以后给 `Pet` 新增 `Fish` case 时**立即触发 CS8509 非穷尽告警**。
- 如果写成 `_ => "No pet"`，弃元分支会静默吞掉未来的 `Fish` case，丧失编译期安全网。

### 4.2 `Value` 可空状态追踪规则

1. **默认空状态**：若任意 case 类型的默认可空状态为 `maybe null`（例如 `union NullablePet(Cat?, Dog)`），则 `Value` 默认状态为 `maybe null`——省略 `null` 分支将产生 **CS8655** 警告；若所有 case 均非空，则 `Value` 默认状态为 `not null`。
2. **构造传播**：通过构造函数或联合转换创建联合体时，`Value` 继承传入实参的可空状态（例如 `Pet p = GetNullableDog();` 会使 `p.Value` 变为 `maybe null`，触发 `switch` 的 CS8655）。
3. **非装箱成员流分析**：调用 `HasValue` 或 `TryGetValue(...)` 在 `true` 分支中会将 `Value` 的状态收窄为 `not null`。
4. **`default(StructUnion)` 陷阱**：即使所有 case 非空，结构体零值（`default(Pet)`、未赋值字段、`new Pet[5]`）的 `Value` 在运行时仍是 `null`。若可能存在零值流入，务必显式写 `null => ...`，否则运行时抛出 `SwitchExpressionException`。

---

## 5. 自定义联合类型（高级场景）

当需要**避免值类型装箱**、**使用引用语义 / `record class`**、**自定义存储布局**或**私有构造函数 / 工厂模式**时，可手动实现联合类型。

### 5.1 必备行为契约（Well-formedness）

编译器依赖自定义联合类型满足以下 4 条不变式：
1. **Soundness（健全性）**：`Value` 永远只返回 `null` 或某一 case 类型的值（包括 `default` 值）。
2. **Stability（稳定性）**：由某 case 类型创建后，`Value` 必匹配该 case 类型（传入 `null` 则为 `null`）。
3. **Creation equivalence（创建等价性）**：若某值可隐式转给两个不同 case，两者构造结果在可观测行为上等价。
4. **Access pattern consistency（访问一致性）**：`HasValue` 与 `TryGetValue` 的行为必须与直接检查 `Value` 等价。

### 5.2 非装箱访问模式（高性能值类型联合体）

实现 `HasValue` 与各 case 对应的 `TryGetValue(out T)` 后，编译器在模式匹配中：
- 类型模式（`u is int x`）直接生成 `TryGetValue(out int x)` 调用，**零装箱**；
- `null` 模式（`u is null`）直接生成 `!u.HasValue` 检查，**零装箱**；
- 两者相互独立，缺失哪个就仅该类模式退回到 `Value` 属性。

```csharp
using System.Runtime.CompilerServices;

[Union]
public readonly struct IntOrBool : IUnion
{
    private readonly int _intValue;
    private readonly bool _boolValue;
    private readonly byte _tag; // 0 = empty, 1 = int, 2 = bool

    public IntOrBool(int value) => (_intValue, _tag) = (value, 1);
    public IntOrBool(bool value) => (_boolValue, _tag) = (value, 2);

    // 基础模式必需：供通用路径与 IUnion 反射/序列化使用
    public object? Value => _tag switch
    {
        1 => _intValue,
        2 => _boolValue,
        _ => null,
    };

    // 非装箱访问模式：编译器模式匹配优先调用
    public bool HasValue => _tag != 0;

    public bool TryGetValue(out int value)
    {
        value = _intValue;
        return _tag == 1;
    }

    public bool TryGetValue(out bool value)
    {
        value = _boolValue;
        return _tag == 2;
    }
}
```

### 5.3 联合体成员提供者（`IUnionMembers`）—— 适合 `record class` 与私有构造

若在联合类型内部直接声明并实现 `public interface IUnionMembers`，编译器会**仅从 `IUnionMembers`**（含其继承接口）查找联合体成员，使用 `static Create(...)` 替代单参构造函数：

```csharp
using System.Runtime.CompilerServices;

[Union]
public sealed record class Outcome<T> : Outcome<T>.IUnionMembers
{
    private readonly object? _value;
    private Outcome(object? value) => _value = value;

    public interface IUnionMembers
    {
        static Outcome<T> Create(T value) => new(value);
        static Outcome<T> Create(Exception error) => new(error);

        object? Value { get; }
        bool HasValue { get; }
        bool TryGetValue(out T value);
        bool TryGetValue(out Exception error);
    }

    object? IUnionMembers.Value => _value;
    bool IUnionMembers.HasValue => _value is not null;

    public bool TryGetValue(out T value)
    {
        if (_value is T t) { value = t; return true; }
        value = default!;
        return false;
    }

    public bool TryGetValue(out Exception error)
    {
        if (_value is Exception e) { error = e; return true; }
        error = default!;
        return false;
    }
}

// 使用体验与简写 union 完全一致
Outcome<string> res = "ok";
string text = res switch
{
    string s => s,
    Exception e => e.Message,
    null => "empty",
};
```

### 5.4 基于类的联合类型（Class-based Union）

```csharp
[Union]
public sealed class Result<T> : IUnion
{
    public Result(T value) => Value = value;
    public Result(Exception error) => Value = error;
    public object? Value { get; }
}
```
> **注意**：对 class union 使用 `result is null` 时，**引用本身为 `null`** 或 **`result.Value == null`** 都会匹配。建议将 class union 标为 `sealed`，避免子类继承 `IUnion` 却定义不同构造函数导致的语义困惑。

---

## 6. `.NET 11` 中 `System.Text.Json` 原生支持

.NET 11 的 `System.Text.Json` 开箱支持 C# 15 联合类型，**直接写出活跃 case 的原始 JSON**（无外层包装对象，无 `$type` 字段）：

```csharp
public union Reading(int, string);

// 序列化
JsonSerializer.Serialize<Reading>(42);       // -> 42
JsonSerializer.Serialize<Reading>("hello");  // -> "hello"
JsonSerializer.Serialize<Reading>(default);  // -> null

// 反序列化（默认按 JSON token 类型自动分发：number -> int，string -> string）
Reading r = JsonSerializer.Deserialize<Reading>("\"hello\"");
```

### 多个对象 Case 的结构分类器（Structural Classifier）

当联合体包含多个 JSON 对象 case 时（token 类型同为 `{ ... }`），使用 `[JsonUnion]` 指定内置的 `JsonUnionTypeStructuralClassifier`，按根级属性名与必需属性自动区分（完全兼容源生成与 Native AOT）：

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
public union PetUnion(Dog, Cat);

public sealed record Dog(string Name, string Breed);
public sealed record Cat(string Name, int Lives);

[JsonSerializable(typeof(PetUnion))]
internal partial class PetJsonContext : JsonSerializerContext;

PetUnion pet = JsonSerializer.Deserialize(
    """{"Name":"Misty","Lives":9}""",
    PetJsonContext.Default.PetUnion);
// pet is Cat { Name: "Misty", Lives: 9 }
```

- **结构分类器限制**：仅检查根级属性名与必需属性（不检查属性值或嵌套内容）；匹配 0 个或多个 case 时抛 `JsonException`；不支持多个同 token 类型的非对象 case、嵌套 union、多态 case 或 `ReferenceHandler.Preserve`。
- **自定义分类规则**：继承 `JsonTypeClassifierFactory`，可注册在 `[JsonUnion(TypeClassifier = ...)]`、`JsonSerializerOptions.TypeClassifiers` 或 `[JsonSourceGenerationOptions(TypeClassifiers = ...)]`。

---

## 7. 推荐生产模式

### 模式 A：无异常业务结果 `Result<TValue, TError>`

```csharp
public sealed record ValidationError(string Field, string Message);
public sealed record NotFoundError(string Entity, string Id);
public sealed record ConflictError(string Reason);

public union CreateUserResult(User, ValidationError, ConflictError);

public CreateUserResult CreateUser(CreateUserCommand cmd)
{
    if (string.IsNullOrWhiteSpace(cmd.Email))
        return new ValidationError(nameof(cmd.Email), "Email is required.");

    if (_repo.Exists(cmd.Email))
        return new ConflictError("Email already registered.");

    return new User(cmd.Email);
}

// 消费方（如 Minimal API）获得强编译期穷尽保证
IResult ToHttp(CreateUserResult result) => result switch
{
    User u => Results.Created($"/users/{u.Id}", u),
    ValidationError v => Results.BadRequest(v),
    ConflictError c => Results.Conflict(c),
    null => Results.StatusCode(500),
};
```

### 模式 B：`OneOrMore<T>` 避免单元素集合分配

```csharp
public union OneOrMore<T>(T, IReadOnlyList<T>)
{
    public int Count => this switch
    {
        IReadOnlyList<T> list => list.Count,
        T => 1,
        null => 0,
    };

    public IEnumerable<T> AsEnumerable() => this switch
    {
        IReadOnlyList<T> list => list,
        T single => [single],
        null => [],
    };
}
```
> **注意顺序**：当 case 类型可能重叠（如 `T` 与 `IReadOnlyList<T>`，因为 `T` 可能是 `List<int>`）时，在 `switch` 中务必把更具体的类型（`IReadOnlyList<T>`）放在更宽泛的类型（`T`）之前！
