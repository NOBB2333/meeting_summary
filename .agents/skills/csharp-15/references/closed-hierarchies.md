# C# 15 封闭继承层次（Closed Hierarchies）深度参考

C# 15 引入上下文关键字 `closed` 作为类修饰符，用于声明**封闭类（closed class）**。封闭类的直接子类只能声明在**同一程序集与同一模块**中，编译器因此在所有消费方程序集都掌握完整的直接派生类集合，从而实现真正的**穷尽 `switch` 表达式检查**与更严格的接口转换静态校验。

---

## 1. 声明语法与核心规则

```csharp
// Assembly 1
public closed record class JobStatus;
public sealed record class Queued : JobStatus;
public sealed record class Running(int PercentComplete) : JobStatus;
public sealed record class Completed(TimeSpan Elapsed) : JobStatus;
public sealed record class Failed(string Error) : JobStatus;

// Assembly 2
// public record class Paused : JobStatus; // ❌ 编译错误：'JobStatus' 是 closed 类
```

### 声明规则清单
1. **仅适用于类（`class` / `record class`）**：暂不支持 `closed interface`（规范中留作未来可选扩展）。
2. **隐式 `abstract`**：`closed` 类不能直接实例化，**禁止**同时写 `abstract`、`sealed` 或 `static` 修饰符。
3. **同程序集 + 同模块限制**：所有直接派生类必须与 `closed` 基类位于同一程序集且同一模块。
4. **不具有传递性（关键陷阱！）**：
   - 继承自 `closed` 类的子类本身**默认不是封闭的**！
   - 如果 `Failed` 没有标 `sealed` 或 `closed`，外部程序集仍然可以 `public record RetryableFailed(...) : Failed(...)`。
   - **最佳实践**：
     - 叶子节点一律标注 **`sealed`**。
     - 若需多层封闭层次（如 `Expr` -> `BinaryExpr` -> `AddExpr`/`MulExpr`），中间抽象层必须**同样标注 `closed`**。
5. **上下文关键字冲突**：在 C# 15 中，若旧代码存在名为 `closed` 的类型或别名，需使用 `@closed` 转义（否则可能触发 **CS9380** 或 **CS1519**）。

---

## 2. 泛型封闭层次规则

如果泛型类直接继承自 `closed` 类，则**派生类的每一个类型参数都必须出现在基类声明中**：

```csharp
public closed record class Tree<T>;

public sealed record class Leaf<T>(T Value) : Tree<T>;                       // ✅ T 出现在基类 Tree<T> 中
public sealed record class Branch<T>(Tree<T> Left, Tree<T> Right) : Tree<T>; // ✅ T 出现在基类 Tree<T> 中
public sealed record class ArrayLeaf<V>(V[] Values) : Tree<V[]>;             // ✅ V 出现在基类 Tree<V[]> 中

// ❌ 编译错误：类型参数 U 未出现在基类 Tree<int> 中
// public sealed record class Constant<U>(U Value) : Tree<int>;
```

**设计原因**：该规则确保对于任意封闭构造的基类型（如 `Tree<int>` 或 `Tree<string[]>`），每个直接派生类最多存在**唯一一个**对应的泛型实例化，从而使编译器能够静态计算出完整的可能子类型集合。

---

## 3. 穷尽性检查规则与边界条件

### 3.1 基础穷尽性与不可达分支错误

```csharp
// Assembly 2（跨程序集消费）
static string Describe(JobStatus status) => status switch
{
    Queued => "waiting",
    Running(var p) => $"{p}%",
    Completed(var elapsed) => $"done in {elapsed.TotalSeconds:F1}s",
    Failed(var err) => $"failed: {err}",
    // ✅ 无 CS8509 警告：覆盖了 JobStatus 的全部直接子类
};
```

因为所有直接子类已经穷尽基类，如果在其后再写一个匹配基类 `JobStatus` 的分支，编译器会直接报**不可达模式错误（subsumed）**：

```csharp
_ = status switch
{
    Queued => 1,
    Running => 2,
    Completed => 3,
    Failed => 4,
    JobStatus => 5, // ❌ 编译错误：前面的分支已完全涵盖 JobStatus
};
```

### 3.2 可空目标（`JobStatus?`）

当 `switch` 输入可为空时，必须显式包含 `null` 分支才算穷尽：

```csharp
static string DescribeOrUnknown(JobStatus? status) => status switch
{
    null => "unknown",
    Queued => "waiting",
    Running(var p) => $"{p}%",
    Completed(var elapsed) => $"done in {elapsed.TotalSeconds:F1}s",
    Failed(var err) => $"failed: {err}",
};
```

### 3.3 泛型特化的精确子集推导

对于 `Tree<string>`，因为 `string` 不是数组类型，`ArrayLeaf<V> : Tree<V[]>` 不存在任何合法构造，编译器**不要求**处理 `ArrayLeaf`：

```csharp
static int CountNodes(Tree<string> tree) => tree switch
{
    Leaf<string> => 1,
    Branch<string>(var l, var r) => CountNodes(l) + CountNodes(r),
    // ✅ 无需处理 ArrayLeaf<...>，因为不存在对应 Tree<string> 的实例化
};
```

### 3.4 泛型类型参数约束到 `closed` 类（支持穷尽！）

与 `union` 不同，如果方法或类型的泛型参数被约束为 `closed` 类，编译器同样对其执行穷尽检查：

```csharp
public static string DescribeJob<T>(T status) where T : JobStatus => status switch
{
    Queued => "waiting",
    Running(var p) => $"{p}%",
    Completed(var elapsed) => $"done in {elapsed.TotalSeconds:F1}s",
    Failed(var err) => $"failed: {err}",
    // ✅ 无警告！若再加 JobStatus => ... 会报不可达错误
};
```

### 3.5 四大边界陷阱（务必知晓）

1. **不可访问的子类破坏穷尽性**：如果 `closed` 类有 `internal` 或 `protected` 子类，在无法访问该子类的位置上无法仅靠可见子类穷尽，必须兜底处理基类（或 `_`）。
   - **最佳实践**：`public closed` 类的所有直接子类都应保持 `public`（除非刻意要求外部消费者写兜底分支）。
2. **不可拼写（non-speakable）的开放泛型子类**：在泛型方法 `M<X>(Tree<X> t)` 中，由于 `X` 未来可能是 `int[]`，`ArrayLeaf<V>` 无法以 `X` 拼写出来，因此 `Leaf<X>` + `Branch<X>` 无法穷尽 `Tree<X>`，需补充兜底分支。
3. **子类泛型约束不缩减穷尽集合**：即使 `D2<U2> : C<U2> where U2 : struct` 且调用处约束 `where X : class`，编译器不会按约束求解剔除 `D2<X>`，仍会提示 `C<X>` 未完全覆盖。
4. **0 子类的 `closed` 类**：没有声明任何子类的 `closed` 类，空 `switch { }` 仍报非穷尽警告（视作开发中的中间状态），需匹配基类 `C => ...`。

---

## 4. 密封封闭层次的接口转换静态校验

如果一个 `closed` 类及其所有后代均被标注为 `sealed` 或 `closed`（形成**密封层次 / sealed hierarchy**），编译器将启用类似 `sealed class` 的显式接口转换检查：

```csharp
public closed class Shape;
public sealed class Circle : Shape;
public sealed class Square : Shape;
public interface IResizable; // Shape 及其全部子类均未实现

void Test(Shape s)
{
    // ❌ 编译错误：编译器已知 Shape 的所有可能运行时类型均不可能实现 IResizable
    var r = (IResizable)s;
}
```
> 只要有一个子类未标 `sealed`/`closed`（允许外部继续派生实现 `IResizable`），该强转就不会在编译期报错。这也是**强烈建议叶子子类一律加 `sealed`** 的又一大理由！

---

## 5. 元数据与跨语言保护机制

编译器为 `closed` 类自动生成以下元数据：

```csharp
[System.Runtime.CompilerServices.IsClosedType]
public abstract class JobStatus
{
    [System.Runtime.CompilerServices.CompilerFeatureRequired("ClosedClasses")]
    protected JobStatus() { }
}
```

- **`[IsClosedType]`**：标记给消费端 C# 15+ 编译器及反射/序列化工具识别。
- **`[CompilerFeatureRequired("ClosedClasses")]`**：加在所有构造函数上，阻止旧版 C# 编译器、VB.NET 等不支持 `closed` 的编译器从外部非法继承该类（与 `required` 不同，**不会**额外生成 `[Obsolete]`）。
- 若类同时包含 `required` 成员，构造函数上会并存 `[CompilerFeatureRequired("RequiredMembers")]` 与 `[CompilerFeatureRequired("ClosedClasses")]`。

---

## 6. `.NET 11` 中 `System.Text.Json` 多态自动推导

.NET 11 的 `System.Text.Json` 可直接识别 `closed` 层次，自动发现所有派生类（包括嵌套 `closed` 层次和泛型特化）并分配确定性 `$type` 判别符，**无需手写一长串 `[JsonDerivedType]`**：

```csharp
using System.Text.Json.Serialization;

[JsonPolymorphic(InferClosedTypePolymorphism = true)]
public closed record class Shape;
public sealed record class Circle(double Radius) : Shape;
public sealed record class Square(double Length) : Shape;
```

可在三个作用域配置：
1. **单层次精确启用/禁用**：`[JsonPolymorphic(InferClosedTypePolymorphism = true)]`（或设为 `false` 覆盖全局配置）。
2. **源生成器上下文**：`[JsonSourceGenerationOptions(InferClosedTypePolymorphism = true)]`（推荐，兼容 Native AOT 与裁剪）。
3. **运行时全局配置**：`new JsonSerializerOptions { InferClosedTypePolymorphism = true }`（注意：若配合源生成，仅开运行时选项而未在源生成上下文开启会快速失败）。

**重要规则**：
- 若同时手写了显式 `[JsonDerivedType(...)]`，显式声明**会完全替换**（而非追加到）自动推导列表（源生成器会发出警告）。
- 将 `InferClosedTypePolymorphism = true` 写在非 `closed` 类型上，反射模式抛 `InvalidOperationException`，源生成模式直接报编译错误。
- .NET 11 还新增开放泛型派生注册：`[JsonDerivedType(typeof(Derived<>), "derived")]`，自动支持直接绑定、参数重排、部分具体化和嵌套容器参数。

---

## 7. 推荐生产模式与版本演进原则

### 推荐模式：多层封闭 AST / 状态机

```csharp
public closed record class PaymentEvent;
public sealed record class PaymentAuthorized(string AuthCode, decimal Amount) : PaymentEvent;
public sealed record class PaymentCaptured(decimal Amount) : PaymentEvent;

// 中间层同样标 closed，使消费方可直接展平匹配所有叶子节点
public closed record class PaymentFailed(string Reason) : PaymentEvent;
public sealed record class CardDeclined(string Reason, string DeclineCode) : PaymentFailed(Reason);
public sealed record class GatewayTimeout(string Reason, TimeSpan Waited) : PaymentFailed(Reason);
```

### 公有库演进警告
- **把现有 `public` 类改为 `closed`** 是源码/二进制破坏性变更（阻断外部继承）。
- **向已发布的 `public closed` 类新增直接子类** 会导致下游未写 `_` 的消费方在升级包后出现 CS8509 非穷尽警告（若对方开启 `TreatWarningsAsErrors` 则构建失败）。
- **结论**：对于内部应用域模型、编译器 AST、协议帧等完全受控的层次，大胆使用 `closed`；对于面向第三方公开的 NuGet 库，仅对明确承诺“枚举式封闭”的契约类型使用 `closed`。
