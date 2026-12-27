# C# 15 旧运行时上的非虚静态接口成员（Non-virtual Static Interface Members on Older Runtimes）深度参考

在 C# 15 之前，即使接口中仅包含最简单的非虚 `static` 辅助方法或静态常量/字段，只要目标框架不支持默认接口实现（DIM，例如 `.NET Framework 4.8`、`.NET Standard 2.0` 或不支持 DIM 的旧版运行时），编译器就会报错拒绝编译。

**自 C# 15 起**，编译器放宽了这项限制：只要是**非虚静态接口成员**，即可在不支持 DIM 的旧运行时上正常声明与调用——因为对 `IInterface.StaticMember(...)` 的调用是静态绑定，不依赖通过实现类型的运行时虚分派。

---

## 1. 语法与典型用法

```csharp
// 在 TargetFramework 为 netstandard2.0 或 net48（配合 <LangVersion>15</LangVersion>）下均可正常编译运行！
public interface IMeasurement
{
    double Centimeters { get; }

    // 非虚静态辅助方法
    public static double ToMeters(double centimeters) => centimeters / 100.0;

    // 非虚静态属性 / 常量 / 工厂方法
    public static double CentimetersPerMeter => 100.0;

    public static IMeasurement Zero { get; } = new FixedMeasurement(0);

    private sealed class FixedMeasurement(double cm) : IMeasurement
    {
        public double Centimeters { get; } = cm;
    }
}

// 直接通过接口类型调用，无需任何实现类参与分派
double meters = IMeasurement.ToMeters(250); // 2.5
IMeasurement zero = IMeasurement.Zero;
```

---

## 2. 支持与不支持矩阵（旧运行时 / 非 DIM 目标）

| 接口成员类别 | 在无 DIM 支持的旧运行时（如 `net48` / `netstandard2.0`）上是否可用？ | 原因说明 |
| :--- | :---: | :--- |
| 非虚 `static` 方法（`public` / `internal` / `private`） | **✅ 支持（C# 15 新增）** | 静态调用，不涉及接口虚表分派 |
| 非虚 `static` 属性、静态字段、静态事件、静态构造函数 | **✅ 支持（C# 15 新增）** | 直接归属接口类型元数据 |
| `const` 常量、嵌套类型 | **✅ 支持** | 编译期或类型元数据静态成员 |
| 实例默认接口实现（DIM，带方法体的实例成员） | **❌ 不支持** | 需要运行时支持接口虚默认分派 |
| `static abstract` / `static virtual` 成员 | **❌ 不支持** | 需要 .NET 7+ 运行时支持静态抽象接口分派 |
| 带 `protected`、`protected internal`、`private protected` 修饰符的接口成员 | **❌ 不支持** | 仍需支持 DIM 的运行时访问校验机制 |

---

## 3. 多目标 NuGet 库最佳实践

对于需要同时面向 `net48;netstandard2.0;net11.0` 的类库作者，过去常常不得不为每个接口维护一个冗余的伴生静态类（如 `IMeasurement` + `MeasurementHelper` 或 `Measurements`）。

现在只需在 `.csproj` 中将语言版本设为 `15`（或使用 .NET 11 SDK 默认高版本配合多目标）：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net48;net11.0</TargetFrameworks>
    <LangVersion>15</LangVersion>
  </PropertyGroup>
</Project>
```

就可以把**契约定义、默认值单例、解析/换算工厂**内聚在同一个 `interface` 中，既简化 API 发现性（用户键入 `IMeasurement.` 即可看到全部静态辅助能力），又保持对 `.NET Framework` / `.NET Standard 2.0` 的完整兼容性。

### 注意事项
- 接口中**带实现体的成员**若省略访问修饰符，默认访问级别是 **`private`**（区别于无实现体的抽象成员默认 `public`），因此对外公开的静态辅助方法请**显式写 `public static`**。
- 若多目标库需要在 `net11.0` 上提供 `static abstract`（泛型数学等）同时在 `netstandard2.0` 上提供静态辅助方法，可使用 `#if NET7_0_OR_GREATER` 条件编译隔离 `static abstract` 成员，而把通用非虚 `static` 成员保留在无条件编译区域。
