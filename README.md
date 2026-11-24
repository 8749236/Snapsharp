# snap

断点命中时，把调试器"那一刻"看到的东西（调用栈 + 各帧局部变量）存成 JSON，之后随时加载查看。

底层驱动 [netcoredbg](https://github.com/Samsung/netcoredbg)（MIT），走它的 GDB/MI 接口。除 .NET 8 SDK 外不依赖任何 NuGet 包。

## 用法

```bash
export NETCOREDBG=/path/to/netcoredbg/netcoredbg   # 或者用 --netcoredbg

cd snap && dotnet build -c Release
dotnet bin/Release/net8.0/Snap.dll run  path/to/App.dll --break Program.cs:43 --out snap.json -- app参数...
dotnet bin/Release/net8.0/Snap.dll view snap.json            # 全部命中
dotnet bin/Release/net8.0/Snap.dll view snap.json --hit 2    # 只看第 2 次命中
```

`run` 的选项：

| 选项 | 默认值 | 含义 |
|---|---|---|
| `--break File.cs:LINE` | 必填，可多个 | 断点 |
| `--hits N` | 20 | 抓满 N 次后删掉断点，让程序跑完 |
| `--depth N` | 3 | 对象展开深度 |
| `--frames N` | 3 | 抓取顶部 N 帧的局部变量（调用栈本身总是完整记录） |
| `--max-children N` | 50 | 每个对象/数组最多抓多少个子项 |
| `--props` | 关 | 求值 property getter（会在被调试进程里执行代码，有副作用） |

## 设计要点

- **默认不跑 getter。** 用 netcoredbg MI 的 `--evalFlags 128` 关掉隐式函数求值，所以 property 在快照里显示为"未求值"。示例程序里 `Order.Total` 的 getter 会给计数器加一：默认模式下程序结束时计数是 3（只有程序自己的调用），加上 `--props` 后是 18，多出来的 15 次全是调试器读快照时执行的。
- **集合显示的是逻辑内容。** 不跑 getter 就拿不到 VS 里的 "Results View"，所以 `List<T>` 和 `Dictionary<K,V>` 是直接读私有字段（`_items/_size`、`_entries/_count`）重建出来的。其他集合类型显示原始字段。
- **防过时。** JSON 里记录了程序 dll 和所有涉及的源文件的 sha256，以及 git commit。`view` 时如果文件已经变了会给出警告。
- **为什么用 MI 不用 DAP：** netcoredbg 的 DAP 接口没有关闭函数求值的开关，展开对象时每个 property getter 都会被执行。

## 已知限制

- 只抓命中断点的那个线程。
- 每次命中耗时：第一次约 200ms，之后每次 10–20ms（示例程序，深度 3）。对象大、深度深时会明显变慢，不要把断点设在热循环里。
- 目前只支持 `File.cs:LINE` 形式的断点，不支持条件断点。netcoredbg 本身支持条件断点，加上不难。
- 不调用 `-var-delete`：netcoredbg 3.2 按"当前变量对象数+1"给新变量对象命名，删掉根对象后它的子对象还留着，下一个新名字就会和这些子对象撞名。所以变量对象会在一次运行内一直累积。

## 文件

- `snap/Program.cs`：整个工具（MI 客户端、抓取、查看器）
- `sample/`：示例程序（`Order.Total` 是一个带副作用的 getter）
- `example-snapshot.json` / `example-view.txt`：示例程序在 `Program.cs:43` 处的 3 次命中
