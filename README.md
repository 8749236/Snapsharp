# snap v3.2

断点命中或抛异常时，把调试器"那一刻"看到的东西（调用栈、局部变量、watch、线程）存成给 AI 读的 JSON，之后可以随时查看、对比。相当于给 AI 用的轻量版 "Save Dump As"。

v3 新增了一个**直接基于 `ICorDebug` 的引擎**（默认使用）：不再经过 netcoredbg，**从不在被调试进程里执行任何代码**，速度快几十倍，同时支持 .NET Framework（已在 Windows 11 + .NET Framework 4.8 的 x64 和 x86 上实测，输出与 Linux/.NET 8 逐字一致）。

## 用法

```bash
export NETCOREDBG=/path/to/netcoredbg/netcoredbg   # cordebug 引擎只借用它旁边的 libdbgshim.so；也可以用 --dbgshim 指定
cd snap && dotnet build -c Release && cd ..
SNAP="dotnet snap/bin/Release/net8.0/Snap.dll"

$SNAP run App.dll --break Program.cs:38 --on-exception --watch "order.Items[0].Sku" --out s.json -- app参数
$SNAP view s.json                    # 人看：树状文本
$SNAP view s.json --hit 2 --json     # 给 AI：单次命中的紧凑 JSON
$SNAP diff s.json --hit 1 --hit 3    # 两次命中之间哪些值变了
```

除 .NET 8 SDK 外不依赖任何 NuGet 包。`Snap.dll` 是跨平台的，Windows 上同样用 `dotnet Snap.dll` 运行。

## 两个引擎

| | `--engine cordebug`（默认） | `--engine netcoredbg` |
|---|---|---|
| 实现 | 直接调用 CLR 调试 API（手写的 COM 互操作，照 `cordebug.idl` 写的） | 通过 GDB/MI 驱动 netcoredbg |
| 自动属性 | **直接读 backing field**，不执行 getter | 对 getter 做 func eval |
| 执行被调试代码 | **从不**，所以没有副作用，捕获期间也不会触发 GC | 会执行自动属性 getter 和 watch 表达式 |
| 速度（示例程序） | 首次 110–170 ms，之后每次 **1–10 ms** | 首次 300–1000 ms，之后每次 15–470 ms |
| .NET Framework | **支持**（Windows，net48 x64/x86 实测通过） | 不支持 |
| watch 表达式 | 成员路径：`a.b[0].c`、`map["key"]`。可以访问任意可见性的字段和自动属性；手写 getter 会报错，不执行 | 完整的 C# 表达式，可以执行 getter |

两个引擎在 4 个示例程序上抓到的局部变量**逐字段一致**，唯一的差别是多维数组：cordebug 输出成嵌套形式 `[[1,2,3],[4,5,6]]`，netcoredbg 输出成平铺的 `[1,…,6]`。

## 采集规则："默认只抓确定安全的，其他的用白名单补"

| 成员 | 处理方式 |
|---|---|
| public 字段 | 采集 |
| public **自动属性**（有 `<Name>k__BackingField`，并且 getter 带 `[CompilerGenerated]`） | cordebug：读 backing field；netcoredbg：执行 getter |
| 手写 getter | 不读，名字列进 `$notEvaluated`（只对你自己的类型列，框架类型不列） |
| 私有 / internal | 不要 |
| `List` / `Dictionary` / `HashSet` / 数组 | 读内部存储；多维数组按维度嵌套 |
| `DateTime` / `TimeSpan` / `Guid` / `DateTimeOffset` / `decimal` / 枚举 / 可空 / 装箱值 | 用私有字段还原成值 |
| 框架类型 | 基本是黑盒。例外：`Exception.Message/InnerException`、`Thread.Name/ManagedThreadId`、`KeyValuePair.Key/Value` 直接读私有字段；`Task.Status`、`Lazy.IsValueCreated` 照 BCL getter 的逻辑从私有字段算出来 |

框架内部字段名在 .NET 和 .NET Framework 之间不一样（`_entries` 和 `entries`、`_dateData` 和 `dateData`、`_flags/_hi32/_lo64` 和 `flags/hi/lo/mid`……），两种都兼容。

## 编译器生成的代码（cordebug 引擎）

- **async / 迭代器方法**：局部变量被提升到状态机的字段里（`<loaded>5__2`），会还原成原来的名字显示。函数名 `<LoadAsync>d__3.MoveNext()` 显示成 `Service.LoadAsync() [async]`，迭代器标 `[iterator]`
- **lambda**：被捕获的变量展平成局部变量，包括闭包对象又被提升进 async 状态机这种嵌套情况
- **外部代码**：连续的框架帧折叠成一条 `{"externalCode": 10, "top": "…"}`（类似 IDE 里的 "External Code"）。`--frames N` 按有源码的帧来计数
- **重复的异常**：同一个异常对象被再次抛出时（rethrow、async 里的 `ExceptionDispatchInfo.Throw`），只记录一次

## 帧身份 `frameId`（cordebug 引擎）

每个有源码的帧都带一个 `frameId`（如 `"f3"`）。**同一次调用在多次命中之间 id 不变，不同的调用 id 不同。**`diff` 会据此告诉你两次命中是不是同一次调用：

```
(same invocation of Ids.Program.Loop(): frame f1)            ← 循环里命中了好几次
(different invocations of Ids.Program.Work(): frame f3 vs f4) ← 函数被调用了好几次
```

实现方式：
- **普通帧**：用 `(线程, 栈地址)` 识别。栈地址只在帧活着时唯一：函数返回后，下一次从同一个调用点调用，几乎一定拿到同一个地址。所以第一次见到某个帧时，给它挂一个 StepOut stepper，帧返回时会收到通知，就把这个地址作废。
  - 坑：帧内 catch 到异常时，stepper 会以"到达异常处理程序"为原因提前完成，而 catch 块（funclet）有自己的栈地址。这种情况下改为跟踪 funclet，等回到方法体再重新挂 stepper。
- **async / 迭代器帧**：await 之后可能换线程、换栈，所以改用**状态机对象**来标识这一次调用，通过弱 GC 句柄（`ICorDebugHeapValue2.CreateHandle`）跟踪。GC 搬动对象时句柄会跟着更新。这就是以后做"对象身份"（VS 的 Make Object ID）要用的机制。

已验证的情况：同一次调用里的循环、同一调用点的多次调用、递归、async 跨 await 换线程、帧被异常展开、帧内自己 catch 之后再返回。

## 同名变量

- **不同函数里的同名变量**本来就不会混：局部变量挂在各自的帧下面（函数名 + 文件:行号 + frameId）
- **async 方法里平级代码块的同名变量**（都被提升成状态机字段）：读 PDB 的 `StateMachineHoistedLocalScopes`，只显示当前 IL 位置在作用域内的那个（和 VS、netcoredbg 的行为一致）
- **lambda 遮蔽外层变量**（C# 8 起允许，而且几个 lambda 会共用一个闭包类）：lambda 自己的变量保留原名，闭包里的外层变量加 ` (captured)` 后缀

## 体积控制

- `--max-string 1000`：字符串截断，末尾加 `…TRUNCATED`
- `--budget 2000`：每个变量最多约 2000 个 JSON 字符，广度优先展开，结果始终是合法 JSON
- `--max-children 50`、`--depth 6`、`--frames 3`

## .NET Framework（cordebug 引擎，Windows）

`.exe` 旁边如果没有 `runtimeconfig.json`，会自动当作 Framework 程序处理（也可以加 `--framework` 强制）。启动路径是 `mscoree!CLRCreateInstance → ICLRMetaHost.GetRuntime("v4.0.30319") → ICLRRuntimeInfo.GetInterface(CLSID_CLRDebuggingLegacy) → ICorDebug.CreateProcess`，后面的断点和读值逻辑跟 .NET 完全共用。

**已在 Windows 11 + .NET Framework 4.8 上实测通过（x64 和 x86），没改任何逻辑代码就跑通了。** Sample2/3/5 移植到 net48 以后，每次命中的帧都和 Linux/.NET 8 的输出逐字一致。Windows 上的 .NET 8（配官方 dbgshim 10.0）同样通过。使用时注意：
- snap 的位数要和目标程序一致：AnyCPU + Prefer32Bit 的老项目实际以 32 位运行，这时需要用 x86 的 dotnet 来跑 snap
- 只支持 portable PDB：老式 csproj 要加 `<DebugType>portable</DebugType>`。遇到 Windows PDB 时 snap 会给出提示
- 报错时错误信息会带上 HRESULT。位数不匹配会给出明确提示：64 位 snap 调 32 位目标返回 `0x80131C30`，32 位 snap 调 64 位目标返回 `0x80070032`
- AnyCPU + Prefer32Bit 这种组合还没单独测过（x86 目标配 x86 dotnet 已测）

## 一路上发现的坑

netcoredbg 的（已绕开）：
1. MI 的 `--evalFlags 128` 可以关闭隐式求值，DAP 没有对应开关
2. 变量对象的 evalFlags 在创建时就固定了，之后改不了
3. `-var-delete` 会导致新变量对象撞名
4. backing field 被隐藏，也没法用表达式访问
5. 异常断点只认完整类型名
6. 被调试程序的输出走 `=message` 记录

ICorDebug 引擎的：
7. NuGet 用不了（被代理拦了），所以 COM 接口是照着 `cordebug.idl` 手写的。.NET 8 的 `[GeneratedComInterface]` 在 Linux 上也能用
8. 所有接口必须按 IDL 的 vtable 顺序列出全部方法，用不到的方法也得占位，否则调用会错位
9. 用 dbgshim 的 `RegisterForRuntimeStartup` 时，要在启动回调里完成 `Initialize`/`SetManagedHandler`/`DebugActiveProcess`，否则可能错过早期加载的模块
10. 性能结论：netcoredbg 的瓶颈在 func eval 本身，不在 MI 往返。直接读字段把这部分开销整个去掉了

## 已知限制

- 只抓停下的那个线程的局部变量
- 不检测循环引用（只要值，不要地址）：靠 depth 和 budget 截断
- 静态成员不抓
- 老式写法的属性（`get { return _name; }`）会被当成手写 getter 跳过
- cordebug 引擎的 watch 只支持成员路径，不执行 getter
- 被调试程序的输出直接写到终端，不加 `[app]` 前缀，也拿不到退出码

## 文件

- `snap/Program.cs`：命令行、netcoredbg 引擎、view/diff
- `snap/CorDebug/Interop.cs`：ICorDebug 和 .NET Framework 宿主接口的 COM 定义
- `snap/CorDebug/Engine.cs`：启动（dbgshim / Framework）、回调、断点绑定、栈、展平编译器生成的代码
- `snap/CorDebug/Symbols.cs`：portable PDB 和元数据（`System.Reflection.Metadata`）
- `snap/CorDebug/Reader.cs`：读值并转成 JSON
- `samples/`：Sample2（自动属性、Task、Lazy、异常）、Sample3（边角类型）、Sample4（async、lambda、类库、未处理异常）、Sample5（struct、ref/out、泛型方法、迭代器、多维数组）、Sample6（frameId 的各种情况、async 同名作用域）
- `examples/`：cordebug 引擎在这几个示例上的快照、`view` 输出和 `diff` 输出
