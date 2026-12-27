# C# 15 内存安全更新模型（Memory Safety Preview）深度参考

.NET 11 SDK / C# 15 启动了一项跨多个版本的语言演进（"Unsafe Evolution"），以**预览特性（Preview）**形式引入全新的内存安全模型。

**核心设计哲学转变**：
- **旧模型（C# 1.0–15 默认）**：`unsafe` 绑定在“是否出现指针类型/语法”上；方法签名上的 `unsafe` 只开放方法体权限，**不向调用方传递安全审查义务**。
- **新模型（Preview）**：`unsafe` 绑定在“**实际访问非托管内存的操作**”上（持有指针本身不危险，**解引用**才危险）；方法签名上的 `unsafe` 成为**调用方契约（*requires-unsafe*）**，迫使调用方要么继续向上传播，要么在经过校验的安全边界内“卸责（discharge）”。

---

## 1. 启用配置矩阵（两层开关 + 独立 `AllowUnsafeBlocks`）

内存安全预览分为**两个独立层级**：

| 配置项 | 启用效果 | `.csproj` 配置 | File-based App 指令 |
| :--- | :--- | :--- | :--- |
| **第 1 层：语法与指针放宽** | 允许安全代码声明指针、`&`、`fixed`、`stackalloc -> T*`、`sizeof(T)`；解锁 `unsafe(expr)` 与 `safe` 关键字语法 | `<LangVersion>preview</LangVersion>` | `#:property LangVersion=preview` |
| **第 2 层：更新安全规则** | 启用 *requires-unsafe* 调用方义务、方法签名 `unsafe` 与方法体拆分、强制 `extern`/显式布局字段标注 `safe`/`unsafe`，并在程序集写入 `[MemorySafetyRules]` | `<Features>$(Features);updated-memory-safety-rules</Features>` | `#:property Features=$(Features);updated-memory-safety-rules` |
| **独立开关：允许 `unsafe` 代码** | 控制源码中能否使用 `unsafe` 关键字。即使设为 `false`，开启第 2 层后调用 *requires-unsafe* API 仍会直接报错拦截 | `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` | `#:property AllowUnsafeBlocks=true` |

完整开启示例（`.csproj`）：
```xml
<PropertyGroup>
  <TargetFramework>net11.0</TargetFramework>
  <LangVersion>preview</LangVersion>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
  <Features>$(Features);updated-memory-safety-rules</Features>
</PropertyGroup>
```

> 备注：微软计划在特性正式结束预览后提供稳定属性 `<MemorySafetyRules>2</MemorySafetyRules>`，在 .NET 11 中尚未实现，当前请使用上述 `Features` 标志。

---

## 2. 新旧模型对照表：哪些操作需要 `unsafe` 上下文？

| 操作 | 旧模型（默认） | 新模型（Preview） |
| :--- | :--- | :--- |
| 声明指针类型（`int*`、`delegate*<void>`） | 需要 `unsafe` | **安全代码允许** |
| 取地址运算符 `&x` | 需要 `unsafe` | **安全代码允许** |
| `fixed` 固定语句（pinning） | 需要 `unsafe` | **安全代码允许** |
| 将 `stackalloc` 转换为指针 | 需要 `unsafe` | **安全代码允许** |
| 对任意非托管类型使用 `sizeof(T)` | 需要 `unsafe` | **安全代码允许** |
| 指针解引用（`*p`）、成员访问（`p->m`）、下标访问（`p[i]`） | 需要 `unsafe` | **仍需 `unsafe`** |
| 调用函数指针（`fnPtr(...)`） | 需要 `unsafe` | **仍需 `unsafe`** |
| 访问固定大小缓冲区（fixed-size buffer）元素 | 需要 `unsafe` | **仍需 `unsafe`** |
| 调用标有 `unsafe` 修饰符的成员（*requires-unsafe*） | 无调用方要求 | **调用方必须处于 `unsafe` 上下文** |

```csharp
// 在 <LangVersion>preview</LangVersion> 下，声明、取址、fixed 均可在安全代码中完成：
int number = 42;
int* ptr = &number;

int[] numbers = [10, 20, 30];
fixed (int* first = numbers)
{
    // 只有真正读写指针所指内存时，才需要局部 unsafe 块：
    unsafe
    {
        int head = *first;
    }
}
```

---

## 3. `unsafe(expression)` 表达式

C# 15 预览新增表达式级 `unsafe(expr)`，用于**语法上无法放置 `unsafe { }` 语句块**的位置，且安全作用域精准终止于右括号 `)`：

1. **字段初始化器**
2. **构造函数初始化器（`: base(...)` / `: this(...)`）**
3. **`catch (...) when (...)` 异常过滤器**
4. **仅包裹 `await` 的操作数**（让 `await` 本身留在安全上下文，只把生成 `Task` 的调用包在 `unsafe(...)` 内）

```csharp
class Header
{
    // 字段初始化器不能写 unsafe { } 块，但可以写 unsafe(...) 表达式
    static readonly int Signature = unsafe(ReadSignature());

    static unsafe int ReadSignature()
    {
        unsafe
        {
            int rawValue = 0x1234;
            int* p = &rawValue;
            return *p;
        }
    }

    async Task LoadAsync(byte* nativeHandle)
    {
        // 仅 ReadAsync(nativeHandle) 处于 unsafe 上下文，await 本身位于外部安全上下文
        var data = await unsafe(ReadAsync(nativeHandle));
    }

    static unsafe Task<byte[]> ReadAsync(byte* handle) => Task.FromResult(Array.Empty<byte>());
}
```

---

## 4. *Requires-Unsafe* 契约：传播（Propagate）vs 卸责（Discharge）

启用 `updated-memory-safety-rules` 后，成员签名上的 `unsafe` **不再自动开启方法体内的 unsafe 上下文**，而是专职声明“调用方必须满足安全前提”。

### 4.1 传播（Propagate）—— 当本方法无法验证前提时
签名加 `unsafe`，方法体内部用独立 `unsafe { }` 包裹内存访问，并用 `/// <safety>` 与 `// SAFETY:` 记录审计依据：

```csharp
/// <summary>从非托管内存读取单个字节。</summary>
/// <safety>
/// <paramref name="ptr"/> + <paramref name="offset"/> 必须指向调用方有权读取的有效字节地址。
/// </safety>
public static unsafe byte ReadByte(nint ptr, int offset)
{
    byte* address = (byte*)ptr;
    unsafe
    {
        // SAFETY: 依赖上方 <safety> 块声明的调用方前置条件。
        return address[offset];
    }
}
```

### 4.2 卸责（Discharge）—— 构建安全边界（Unsafe Boundary）
签名保持**不带 `unsafe`**，通过运行时边界校验彻底消除越界/悬空风险，在内部局部 `unsafe` 块完成访问，对外暴露完全安全的 API：

```csharp
public static int SumBytes(byte[] source)
{
    ArgumentNullException.ThrowIfNull(source);

    fixed (byte* first = source)
    {
        unsafe
        {
            // SAFETY: 已完成空检查，且循环上界受限于已固定数组的 source.Length。
            int total = 0;
            for (int i = 0; i < source.Length; i++)
            {
                total += first[i];
            }
            return total;
        }
    }
}
```

### 4.3 `unsafe` 修饰符的收紧规则
在更新模型下：
- **禁止**把 `unsafe` 修饰符写在 **类型声明**（`unsafe class/struct`）、**静态构造函数**、**终结器（finalizer）** 或 **`delegate` 声明**上（它们没有可承接安全契约的调用方）。
- **带 `unsafe` 无参构造的类型与泛型约束（CS9376）**：不能在声明处（如基类、字段类型、类型别名）满足 `where T : new()` 或 `struct` 约束；但在表达式位置可以在 `unsafe { var box = new Box<NativeResource>(); }` 中满足。
- **`unsafe` 字段**：当类型需维护“指针指向的长度等于 `Length`”这类类型系统无法表达的不变式时，将字段标为 `private unsafe byte* _pointer;`（可配合 `readonly unsafe`），强制所有对该字段的写入必须落在 `unsafe` 块中以便集中审计。

---

## 5. `safe` 上下文关键字

新模型引入上下文关键字 `safe`，用于在**编译器无法自动判定安全性、强制开发者显式表态**的声明上作出安全背书（不可与 `unsafe` 同时使用，且不会抵消外层 `unsafe` 块）：

### 5.1 强制标注位置一：`extern` 与 `[LibraryImport]` P/Invoke 声明

```csharp
[LibraryImport("libc")]
internal static safe partial int getpid(); // 无指针、纯基元返回，作者背书为安全调用

[LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
internal static unsafe partial nint strlen(byte* str); // 解引用原始指针，向调用方传播 unsafe
```
省略 `safe`/`unsafe` 均会编译报错，杜绝“忘记审查 P/Invoke 安全性”。

### 5.2 强制标注位置二：显式/扩展布局或自定义 `Pack`/`Size` 结构的实例字段（CS9392）

在以下类型的**所有实例字段**（静态字段与常量除外；自动属性/事件标注在属性或事件声明上）必须显式写 `safe` 或 `unsafe`：
- `[StructLayout(LayoutKind.Explicit)]`
- `[ExtendedLayout]`
- `StructLayoutAttribute.Pack` 或 `StructLayoutAttribute.Size` 为非零值（即使是 `Sequential` 或 `Auto` 布局）

---

## 6. 跨程序集互操作矩阵

当不同程序集处于不同内存安全模型时，编译器按以下规则互操作：

| 调用方模型 | 被调用方模型 | 互操作行为 |
| :--- | :--- | :--- |
| **新模型** | **新模型** | 元数据中精确传递 *requires-unsafe* 标记，调用方必须用 `unsafe` 包裹 |
| **新模型** | **旧模型** | **兼容模式生效**：凡被调用方签名中出现指针类型的成员，一律视作 *requires-unsafe*，防止旧指针 API 静默丧失保护 |
| **旧模型** | **新模型** | 按旧指针规则编译；若新模型中某 *requires-unsafe* 成员签名不含指针（如仅收 `nint`），旧模型调用方无法识别新标记，可能从安全代码直接调用 |
