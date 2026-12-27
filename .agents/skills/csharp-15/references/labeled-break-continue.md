# C# 15 带标签的 `break` 和 `continue`（Labeled Break & Continue）深度参考

C# 15 允许 `break` 和 `continue` 语句指定外层语句的标签名，直接退出或继续指定层级的循环或 `switch`，彻底消除多层嵌套循环中繁琐的布尔标志变量与脆弱的 `goto` 写法。

---

## 1. 语法与基本用法

```csharp
outer: for (int row = 0; row < grid.Height; row++)
{
    for (int col = 0; col < grid.Width; col++)
    {
        var cell = grid[row, col];

        if (cell.IsBlocked)
        {
            // 跳过当前行剩余列，直接进入外层 for 的下一次迭代（执行 row++）
            continue outer;
        }

        if (cell.IsGoal)
        {
            // 直接跳出外层 for 循环
            break outer;
        }
    }
}
```

### 在循环嵌套 `switch` 中的典型用法

```csharp
scan: foreach (var token in tokens)
{
    switch (token.Kind)
    {
        case TokenKind.Comment:
            continue scan; // 跳到下一 token（普通 continue 也可，但带标签意图更明确）

        case TokenKind.EndOfFile:
            break scan;    // 普通 break 只退出 switch；break scan 直接退出外层 foreach！

        default:
            Process(token);
            break;         // 无标签仍仅退出最近的 switch
    }
}
```

---

## 2. 精确语言规范与边界规则

1. **合法目标类型**：
   - `break <label>;`：目标必须是包围当前位置的 **迭代语句**（`for`、`foreach`、`while`、`do`）或 **`switch` 语句**。
   - `continue <label>;`：目标必须是包围当前位置的 **迭代语句**（`for`、`foreach`、`while`、`do`）；**不能**指向 `switch` 语句。
   - 无标签的 `break;` / `continue;` 保持原有行为，始终作用于最近的内层适用语句。
2. **紧邻绑定规则（核心易错点！）**：
   - 只有**紧跟在标签之后的直接内嵌语句**才被该标签标记。
   - 在连续标签 `a: b: while (cond) { ... }` 中，`b` 标记 `while` 语句，而 `a` 标记的是内层带标签语句 `b: while (...)`（它不是迭代语句或 `switch` 语句）。
   - 因此，在循环体内写 `break a;` 或 `continue a;` 是**编译错误**，只有 `break b;` / `continue b;` 合法。
3. **标签作用域规则**：
   - 遵循既有 C# 标签声明空间规则：同一块及其嵌套块内不允许声明重名标签；目标标签必须包围当前 `break`/`continue` 语句。
   - 即使块内某处有普通标签 `foo: Console.WriteLine();`，随后循环内的 `break foo;` 依然报错（未包围该语句且不是循环/`switch`）。
4. **`try` / `finally` 交互规则**：
   - 跨越一个或多个 `try` 块时，运行时会**从内到外依次执行所有中间的 `finally` 块**，然后再跳转到目标点。
   - **禁止跨出 `finally` 块**：位于 `finally` 内部的 `break <label>;` / `continue <label>;`，其目标必须位于同一个 `finally` 块内部，否则报编译错误。
5. **与 `goto` 的核心优势对比**：
   - 同一标签可以同时供 `break outer;` 和 `continue outer;` 复用（`goto` 必须定义一前一后两个标签，且 `continue` 还要在循环尾部写丑陋的空语句 `NEXT: ;`）。
   - 维护时不会因为误在 `goto` 标签和循环之间插入语句而破坏控制流。

---

## 3. 代码分析器规则 `IDE0410`（自动检测与重构）

.NET 11 SDK 内置样式规则 **IDE0410: Use labeled jump statement**（适用于 C# 15+），自动识别 3 种旧式反模式并提供一键修复：

### 配置 `.editorconfig`

```ini
[*.cs]
# 默认即为 true；建议将严重级别设为 suggestion 或 warning 推动团队统一迁移
csharp_style_prefer_labeled_jump_statements = true
dotnet_diagnostic.IDE0410.severity = suggestion
```

### 模式 1：`goto` 跳到循环之后 → `break <label>`

```csharp
// ❌ 触发 IDE0410
for (int x = 0; x < 10; x++)
{
    for (int y = 0; y < 10; y++)
    {
        if (x * y > 20)
            goto found;
    }
}
found:
Console.WriteLine("Done");

// ✅ C# 15 推荐写法
found: for (int x = 0; x < 10; x++)
{
    for (int y = 0; y < 10; y++)
    {
        if (x * y > 20)
            break found;
    }
}
Console.WriteLine("Done");
```

### 模式 2：`goto` 跳到循环体末尾空标签 → `continue <label>`

```csharp
// ❌ 触发 IDE0410
for (int i = 0; i < 10; i++)
{
    for (int j = 0; j < 10; j++)
    {
        if (j == 5)
            goto next;
    }
    next: ;
}

// ✅ C# 15 推荐写法
next: for (int i = 0; i < 10; i++)
{
    for (int j = 0; j < 10; j++)
    {
        if (j == 5)
            continue next;
    }
}
```

### 模式 3：外层布尔标志位逐层传递 → 单条 `break <label>`

```csharp
// ❌ 触发 IDE0410
bool found = false;
for (int i = 0; i < 10; i++)
{
    for (int j = 0; j < 10; j++)
    {
        if (i * j > 20)
        {
            found = true;
            break;
        }
    }
    if (found)
        break;
}

// ✅ C# 15 推荐写法
search: for (int i = 0; i < 10; i++)
{
    for (int j = 0; j < 10; j++)
    {
        if (i * j > 20)
            break search;
    }
}
```

---

## 4. 工程可读性最佳实践

- **使用表达业务含义的标签名**：优先写 `rows:`、`packets:`、`scan:`、`batchLoop:`，避免无意义的 `l1:`、`loop1:`。
- **何时仍应提取方法**：如果嵌套循环体超过 ~30 行，或跳出后需要带出复杂状态，提取为本地函数（`local function`）并用 `return` 直接返回结果通常更清晰；带标签 `break`/`continue` 最适合紧凑的二维扫描、状态机解析与早退校验。
