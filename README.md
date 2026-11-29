# CanLogLab — WPF 大文件 CAN 日志：列式索引 + 数据虚拟化

面对几个 G 的 `.asc/.asch`（`.blf` 结构同理）日志时，把每帧变成一个 C# 对象、每个字段变成
`string`，再全部塞给 `DataGrid`，内存一定会涨到 GB 级，滚动时还会被 GC 拖死。

解析器同时支持两种常见 ASC 方言：

- 经典 ASC：`<time> <ch> <id> Rx d 8 11 22 ...`
- Vector CANoe 12.x CAN FD：`<time> CANFD <ch> <dir> <id> <brs> <esi> <dlcCode> <byteCount> <data...> <decoded...>`
  （后面的信号解码列会被自动忽略）

这个仓库用一个可运行的 WPF 程序、58 个单元测试和独立的基准程序，演示另一条路：

- **一次流式解析 → 列式索引**：经典帧 23 B/帧，不再有 per-frame 对象
- **DataGrid 的 ItemsSource 是虚拟 `IList`**：屏幕上只有几十个行对象，`Count` 可以是几千万
- **过滤和高亮在索引数组上做**：产出 `int[]` 行号 / `BitArray`，不重新解析文件
- **payload 两种存法**：Inline（前 8 B 内联，超出部分放 arena）或 LazyFile（只存行偏移，按需读原文件）
- **可选自绘渲染**：不用 `DataGridRow/Cell`，直接 `DrawingContext.DrawText` 画可见行

## 设计文档

- [列式索引设计](docs/columnar-design.md)：数据模型、读写路径、不变量、性能数据和演进路线
- [内存是怎么被压缩下来的](docs/memory-reduction.md)：逐字节拆解 300 B/帧 → 23 B/帧，
  七个来源对账、实测核对和自查清单

## 实测结果

### 基准程序：300 万帧，138 MB ASC，.NET 9 Release

| 方案 | 加载耗时 | 托管堆增量 | 每帧 | ID 过滤 | payload 过滤 | 随机读 1 万行 |
|---|---:|---:|---:|---:|---:|---:|
| 朴素 POCO + `string` + `List<T>` | 6,126 ms | 862.7 MB | 301.5 B | 137.3 ms | 218 ms | 1.7 ms |
| 列式 + Inline payload | **787 ms** | **65.8 MB** | **23.0 B** | **3.3 ms** | 64 ms | 4.7 ms |
| 列式 + LazyFile payload | 431 ms | 65.8 MB | 23.0 B | 3.2 ms | 437 ms | 0.9 ms |

> 过滤列是各自实现的最快路径：朴素方案用字符串比较，列式方案用分块 `Span` 扫描；
> LazyFile 的 payload 搜索会顺序扫一遍文件，而不是逐行随机读。
> 301.5 B/帧 × 3000 万帧 ≈ **8.4 GB**；列式 23 B/帧 × 3000 万帧 ≈ **658 MB**。

WPF 程序里 100 万帧的实测（私有内存 = 进程总量，含运行时基线）：

| 模式 | 托管堆 | 私有内存 | 加载/构建 |
|---|---:|---:|---:|
| 朴素 POCO + DataGrid | 291 MB | 410 MB | ~2.0 s |
| 列式 + DataGrid（Inline） | 62 MB | 160 MB | ~0.8 s |
| 列式 + DataGrid（LazyFile） | 61 MB | 158 MB | ~0.8 s |
| 列式 + 自绘虚拟列表 | 57 MB | 151 MB | ~0.7 s |

过滤 `DE AD BE EF`（命中 19 行并高亮）：约 200~260 ms，内存无增长。

### 真实文件：NI_HILLogging.asc（825 MB / 250 万帧 CAN FD）

这是带 16 字节 payload、混合 `SV:` / `Statistic:` / `Diag:` 行的 CANoe 12.x 日志，
其中只有约 45% 的行是 CAN FD 帧，其余都必须跳过。

| 模式 | 解析行数 | 索引内存 | 构建耗时 | 托管堆 | 私有内存 |
|---|---:|---:|---:|---:|---:|
| Inline | 2,503,542 | 91.8 MB | 1.87 s | 139.8 MB | 238.4 MB |
| LazyFile | 2,503,542 | 54.9 MB | 1.60 s | 94.2 MB | 192.1 MB |

按 ID `617` 过滤：`77,801 / 2,503,542` 行，146 ms。

![真实 CAN FD 日志](docs/screenshots/07-ni-hillogging.png)

## 截图

### 1. 朴素 POCO：1M 行，堆 291 MB
![朴素 POCO](docs/screenshots/01-naive.png)

### 2. 列式 + DataGrid：同样 1M 行，堆 62 MB
![列式 + DataGrid](docs/screenshots/02-inline.png)

### 3. 列式 + LazyFile：payload 不驻留内存
![列式 + LazyFile](docs/screenshots/03-lazy.png)

### 4. 列式 + 自绘虚拟列表：不创建 DataGrid 元素
![自绘虚拟列表](docs/screenshots/04-selfdrawn.png)

### 5. payload 过滤 + 高亮（自绘）
![自绘过滤高亮](docs/screenshots/05-selfdrawn-filter.png)

### 6. payload 过滤 + 高亮（DataGrid）
![DataGrid 过滤高亮](docs/screenshots/06-inline-filter.png)

## 快速开始

要求：Windows + .NET 9 SDK。

```powershell
cd source\repos\CanLogLab
dotnet build CanLogLab.sln -c Release
dotnet run --project src\CanLogLab.Wpf -c Release
```

- 点“生成并加载”会生成 `%LOCALAPPDATA%\CanLogLab\demo_<帧数>.asc` 并加载（默认 100 万帧，约 46 MB）
- 也可以“打开日志...”选择自己的 ASC 文件
- 切换“显示方案”会自动重新加载，方便对比内存

命令行参数（便于截图/自动化）：

```powershell
dotnet run --project src\CanLogLab.Wpf -c Release -- `
  --file path\to\log.asc --mode Inline|Lazy|Naive|SelfDrawn `
  --id 18FEF100 --channel 1 --dir Rx --payload DEADBEEF --highlight DEADBEEF
```

## 测试与基准

```powershell
dotnet test tests\CanLogLab.Tests\CanLogLab.Tests.csproj

# 生成/复用 bench-data/canlog_3000000.asc 并输出对比表
dotnet run -c Release --project bench\CanLogLab.Bench -- --frames 3000000

# 只解析某个真实日志，打印帧数和前几帧
dotnet run -c Release --project bench\CanLogLab.Bench -- --file path\to\log.asc --parse-only
```

覆盖内容：分块数组边界、经典 ASC / Vector CANFD 字段解析、CRLF/无结尾换行/空文件、负时间戳、
CAN FD 长 payload、Lazy/Inline 一致性、过滤条件组合、`BitArray` 高亮、
虚拟列表映射、`IndexOf` 走 O(1) 身份判断、朴素实现与列式实现结果一致等。

## 代码结构

```
src/CanLogLab.Core
  AschParser.cs          字节级流式解析 + LineReader/LineParser（经典 ASC 与 Vector CANFD）
  CanLogIndex.cs         列式索引（时间戳/ID/DLC/通道/标志/行偏移）
  ChunkedArray.cs        1M 元素分块数组，绕开 2 GB 单数组上限和 LOH 碎片
  FrameVirtualList.cs    非泛型 IList + O(1) 索引器 + O(1) IndexOf
  CanFrameRow.cs         轻量行对象，字符串按需生成并缓存
  FrameQuery.cs          列式扫描过滤；ID/通道/时间有专用快路径
  LazyPayloadScanner.cs  Lazy 模式的 payload 搜索：顺序扫一遍文件
  LazyLinePayloadReader.cs 按行偏移 + RandomAccess.Read 懒解码
  SyntheticLogGenerator.cs 合成 ASC（含每 5 万帧一组的标记 payload）
  NaiveLog.cs            仅用于对比的朴素实现

src/CanLogLab.Wpf
  MainWindow.xaml(.cs)   四种模式、过滤、高亮、内存统计
  VirtualFrameCanvas.cs  自绘虚拟列表（无 DataGrid 元素）

tests/CanLogLab.Tests    58 个 xUnit 测试
bench/CanLogLab.Bench    三方案基准，输出 Markdown 表
docs/screenshots         运行截图
```

## 核心设计说明

### 1. 解析：只建索引，不建对象

`AschParser` 用 4 MB 缓冲逐块读文件，在 `ReadOnlySpan<byte>` 上找换行、切 token、
解析十六进制，全程不产生 `string`。时间戳存 `long` 微秒，ID 存 `uint`，
字节 payload 最多 8 字节内联到 `ulong`，更长的部分追加到统一 arena（按 `long` 偏移索引）。
3 GB 文件解析时不会出现 GC 抖动，也不会为每帧分配 `byte[]`。

### 2. 索引：分块列数组

每列是 `ChunkedArray<T>`，每块 1M 元素：

```
chunk = index >> 20
offset = index & 0xFFFFF
```

3000 万帧时每列 30 个块，单块最大 8 MB，不会被 2 GB 数组上限卡住，也不会把
LOH 撕成碎片。索引本身 23 B/帧。

### 3. 视图：`FrameVirtualList : IList`

这是最关键的一层。WPF 的 `ListCollectionView` 拿到非泛型 `IList` 会直接包一层，
**不会枚举复制**；如果传的是 `IEnumerable`/LINQ 查询，WPF 会先完整枚举一遍，
内存直接翻倍。

索引器每次只创建一个 `CanFrameRow`，字符串字段首次访问时才生成：

```csharp
public CanFrameRow this[int index] => new(_index, Map(index), isHighlighted, this, index);
```

另外 `IndexOf` 必须 O(1)：WPF 在选中/同步当前项时会调用它，30M 行上线性扫描是灾难。
行对象带 `Owner + ViewIndex`，`IndexOf` 直接返回位置。

### 4. UI：DataGrid 虚拟化 + 自绘

DataGrid 侧的关键设置：

```xml
<DataGrid EnableRowVirtualization="True" EnableColumnVirtualization="True"
          VirtualizingPanel.IsVirtualizing="True"
          VirtualizingPanel.VirtualizationMode="Recycling"
          VirtualizingPanel.ScrollUnit="Item"
          ScrollViewer.CanContentScroll="True"
          RowHeight="22" CanUserSortColumns="False" AutoGenerateColumns="False" />
```

- 不能把 DataGrid 包在外层 `ScrollViewer` 里，否则虚拟化失效
- 固定 `RowHeight`，避免逐行测量
- 关闭列排序（30M 行交给 `SortDescription` 会卡死；排序应作用在行号数组上）
- 行高亮用 `DataTrigger Binding="{Binding IsHighlighted}"`
- 不要给 WPF 项目开 `<InvariantGlobalization>true</InvariantGlobalization>`，字体缓存会抛
  `CultureNotFoundException`

`VirtualFrameCanvas` 演示更极端的一层：不创建任何 `DataGridRow/DataGridCell`，
在自己的 `OnRender` 里只画可见的 40 行，滚动/键盘/选中自己处理。

## 接入你现有项目的顺序

1. **先把字段从 `string` 改成数值**：时间戳 `long` 微秒、ID `uint`、payload 用偏移或 8 字节整数
2. **建列式索引**：解析一次，落 `.idx` sidecar（头部存文件长度 + mtime），二次打开秒开
3. **把 `ItemsSource` 换成虚拟 `IList`**：确认它是非泛型 `IList`、索引器 O(1)、`IndexOf` O(1)
4. **过滤/排序/高亮都作用在索引数组上**，产出 `int[]`/`BitArray` 再重建视图
5. **最后再考虑自绘**：DataGrid 的每格都要 `DataGridCell + ContentPresenter + Border`，
   纯展示场景自绘能再省一层

## 局限与后续

- 解析器已支持经典 ASC 和 Vector CANoe 12.x 的 CANFD 方言（包括 payload 后面的信号解码列，
  这些列会被忽略）。BLF 是二进制对象流，尚未实现，思路一样：扫 object header 建
  `{时间戳/ID/通道/payload 偏移}` 列，payload 从 mmap 按需读；BLF 的 payload 可能是压缩的，
  需要按对象解码，但**索引结构不需要变**。
- Inline 模式前 8 字节内联在 `ulong`，超出部分追加到统一 arena；250 万帧、以 16 字节 CAN FD
  为主的日志索引是 91.8 MB（平均约 38.4 B/帧）。64 字节 payload 时成本约为 `15 + 8 + 8 + 64 = 95 B/帧`，
  只做显示/查询时优先考虑 LazyFile（同文件 54.9 MB）。
- LazyFile 的 payload 搜索是“顺序扫文件 + 重新解析”，按列过滤仍然很快；
  如果 payload 搜索是高频操作，用 Inline 或混合模式（最近访问页缓存）。
- 还没有做：BLF、DBC 信号解码、按列排序、时间轴缩放、导出。信号解码只应对可见行做，
  或把解码结果作为额外列存起来。
- 如果分析以聚合/分组查询为主，解析一次落 DuckDB/Parquet 也是合理选择，UI 分页查询即可。

## 一句话结论

内存暴涨的根因不是 DataGrid 虚拟化没开，而是**数据对象本身**。
把“每帧一个带字符串的对象”换成“列式数组 + 按需物化的行”，
3000 万帧从 8.4 GB 降到 658 MB，过滤从秒级降到几十毫秒。
