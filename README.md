# snap v2

断点命中或抛异常时，把调试器"那一刻"看到的东西（调用栈、局部变量、watch、线程）存成给 AI 读的 JSON，之后可以随时查看、对比。相当于给 AI 用的轻量版 "Save Dump As"。

底层驱动 [netcoredbg](https://github.com/Samsung/netcoredbg)（MIT），走它的 GDB/MI 接口。除 .NET 8 SDK 外不依赖任何 NuGet 包。目前只支持 .NET（Core/5+），不支持 .NET Framework（netcoredbg 本身不支持）。

## 用法

```bash
export NETCOREDBG=/path/to/netcoredbg/netcoredbg     # 或者每次传 --netcoredbg
cd snap && dotnet build -c Release && cd ..
SNAP="dotnet snap/bin/Release/net8.0/Snap.dll"

# 断点 + 异常触发，外加两个 watch
$SNAP run App.dll --break Program.cs:38 --on-exception --watch "c.Pending.Status" --out s.json -- app参数

$SNAP view s.json                    # 人看：树状文本
$SNAP view s.json --hit 2 --json     # 给 AI：单次命中的紧凑 JSON（可以直接管道给模型）
$SNAP diff s.json --hit 1 --hit 3    # 两次命中之间哪些值变了（也可以跨两个文件）
```

`--on-exception` 后面可以跟类型名过滤，用逗号分隔，短名也行：`--on-exception InvalidOperationException,KeyNotFoundException`。

## 采集规则："默认只抓确定安全的，其他的用白名单补"

对每个对象：

| 成员 | 处理方式 |
|---|---|
| public 字段 | 采集 |
| public **自动属性**：有 `<Name>k__BackingField`，**并且** getter 带 `[CompilerGenerated]` | 单独求值采集。这种 getter 只有一句 `return 字段`，不可能有副作用 |
| 手写 getter 的属性 | 不求值，名字列进 `$notEvaluated`，方便知道还能 watch 什么 |
| 私有/internal 成员 | 不要 |
| `List<T>` / `Dictionary<K,V>` / `HashSet<T>` / 数组 | 读内部存储，输出成 JSON 数组或对象 |
| `DateTime` / `TimeSpan` / `Guid` / `DateTimeOffset` | 在 snap 这边用私有字段还原成字符串（被调试进程里不执行任何代码） |
| 其他框架类型 | 基本是黑盒。框架里的属性全是手写 getter，比如 `Task.Result`、`Lazy.Value` 会被这条规则自动排除，不用写特例 |

例外：少量已知无副作用的框架 getter 也会求值，包括 `Exception.Message/InnerException`、`Task.Status`、`Lazy.IsValueCreated`、`Thread.Name/ManagedThreadId`、`KeyValuePair.Key/Value`。

`--watch EXPR` 允许执行 getter，用来查看规则过滤掉的东西。`--no-eval` 则完全不执行任何 getter，连自动属性也不求值。

成员是不是自动属性、可见性如何，这些信息不是从 netcoredbg 拿的（它既隐藏 backing field，也不给可见性），而是 snap 在自己进程里用反射读被调试程序 dll 的元数据得到的。如果类型解析失败，就退回按命名规范判断：只保留首字母大写、而且不需要求值的成员。

## 体积控制

- `--max-string 1000`：字符串截到 1000 个字符，末尾加上 `…TRUNCATED`
- `--budget 2000`：每个变量最多约 2000 个 JSON 字符，**广度优先**展开。先列出所有顶层成员，预算还有剩余再往下一层。没展开的对象写成 `{"$type": ..., "$truncated": "budget"}`，集合末尾写 `"…(N more items …)"`。结果始终是合法 JSON
- `--max-children 50`、`--depth 6`：兜底上限
- `--frames 3`：只抓栈顶 3 帧的局部变量。调用栈本身总是完整记录；线程列表只记每个线程栈顶的 8 帧

示例程序的实测：一次命中、十几个局部变量（包括 300 个元素的 List 和 Dictionary），JSON 大约 10KB。

## 输出格式（每次命中）

```json
{
  "index": 2, "trigger": "exception",
  "exception": {"type": "System.InvalidOperationException", "message": "attempt 2 failed for Alice", "stage": "throw"},
  "location": "Program.cs:37", "threadId": "409",
  "frames": [{"level": 0, "function": "Shop.Program.Process()", "file": "...", "line": 37,
              "locals": {"c": {"$type": "Shop.Customer", "Name": "Alice", "Tags": ["vip","early"], "$notEvaluated": ["Upper"]}, "attempt": 2}}],
  "watches": {"c.Pending.Status": "WaitingForActivation"},
  "threads": [{"id": "409", "name": "Main Thread", "current": true, "frames": ["Shop.Program.Process()  Program.cs:37"]}]
}
```

文件头部还记录了程序 dll 和所有涉及的源文件的 sha256，以及 git commit。`view` 时如果这些文件已经变了，会给出警告。

## 一路上发现的 netcoredbg 特性（都是实测出来的，文档里没写）

1. **MI 的 `--evalFlags 128` 可以关闭隐式函数求值**，DAP 接口没有对应的开关，所以 snap 用 MI。
2. **变量对象的 evalFlags 在创建时就固定了**：用 128 创建的对象，之后列子项时再传 `--evalFlags 0` 也没用。所以自动属性要用表达式路径（`c.Home.City`）单独创建，而且必须带上 `--thread/--frame`，否则会在第 0 帧求值。
3. **`-var-delete` 会导致撞名**：新对象按"当前对象数+1"命名，删掉根对象后子对象还在，下一个新名字就会和它们撞上。所以 snap 从不删除变量对象。
4. **backing field 不在子项列表里**，`c.<Name>k__BackingField` 也没法求值（会被当成 C# 语法错误）。
5. **异常断点只认完整类型名**，所以 snap 统一用 `throw *` 停下，再自己按名字过滤。
6. **被调试程序的输出走 `=message` 记录**，snap 会转发到 stderr，前缀是 `[app]`。
7. `string.Length` 这种表达式求值会失败；私有字段路径（`c.Tags._items[1]`）倒是可以。

## 性能

func eval 是主要开销：每个自动属性都要劫持一次线程去跑 getter。示例程序（十几个局部变量）一次命中约 0.8–1 秒，`--no-eval` 约 0.4 秒。

试过一个优化：如果某个类型的所有 getter 都是编译器生成的，就一次性列出所有子项并顺便求值。结果输出一致，**但更慢了**。说明瓶颈在 func eval 本身，不在 MI 的往返次数，所以已经撤掉。

## 已知限制

- 只抓停下的那个线程的局部变量，其他线程只记调用栈
- 不检测循环引用：没有对象地址，只能靠 depth 和 budget 截断（见示例里的环形链表）
- 静态成员不抓
- 老式写法的属性（`get { return _name; }`）会被当成手写 getter 跳过。以后可以按 IL 判断"只返回一个字段"的平凡 getter 来补上
- 依赖反射加载被调试程序的 dll：如果目标框架比 snap 自己用的新（比如 net9 程序配 net8 的 snap），可能会解析失败，退回命名规范判断

## 下一步方向

- **自己写一个 `ICorDebug` 后端**：直接按元数据读 backing field（不需要 func eval，更快也更安全），能拿到对象地址（可以检测循环引用，也能和 dump 关联），还能同时支持 .NET Framework
- 包一层 MCP，让 AI 自己决定在哪打断点、watch 什么

## 文件

- `snap/Program.cs`：整个工具
- `samples/Sample2`：自动属性、Task、Lazy、异常、长字符串、环形链表、后台线程
- `samples/Sample3`：各种边角类型（接口、继承、泛型、嵌套类、struct、元组、可空、DateTime/Guid/TimeSpan、HashSet、300 个元素的集合、装箱）
- `examples/`：上面两个示例的快照 JSON、`view` 输出和 `diff` 输出
