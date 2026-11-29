# 列式 CAN 日志索引设计文档

> 适用代码：`src/CanLogLab.Core` + `src/CanLogLab.Wpf`
> 目标场景：单个 1–10 GB 的 CAN/CAN FD 日志（ASC/BLF），需要全量加载后
> 滚动浏览、按 ID/通道/方向/时间/payload 过滤、高亮和快速统计。

---

## 1. 背景与目标

### 1.1 问题

把每条 CAN 帧解析成一个带 `string` 字段的 POCO，再全部交给 WPF `DataGrid`，会遇到三个叠加的问题：

1. **内存**：一帧对象 + 6 个字符串 ≈ 300 B，3000 万帧 ≈ 8.4 GB；
2. **GC**：每秒产生/丢弃大量字符串，滚动时触发 Gen2/LOH 回收，界面卡顿；
3. **过滤**：过滤要遍历对象图，缓存不友好，且容易产生第二份数据副本。

### 1.2 目标

| 目标 | 指标 |
|---|---|
| 内存 | 经典 CAN ≤ 25 B/帧；16 B CAN FD ≤ 40 B/帧（不含可选 payload 外置） |
| 加载 | 3 GB / 3000 万帧在数秒级完成，解析期间无大对象分配 |
| 过滤 | 全量扫描 O(n)，结果只占 `4 B × 命中数`；千万级行在百毫秒级 |
| 显示 | 滚动时只有可见行被物化；行对象数量与总行数无关 |
| 可扩展 | 增加一列或一种日志格式不需要改动查询/视图层 |

### 1.3 非目标

- 不做就地编辑、插入、删除（日志是只读的）。
- 不在核心层处理 DBC 信号解码（见 §13 演进路线）。
- 不实现 BLF 二进制解析（结构预留，见 §13）。
- 不追求通用数据库能力（聚合、连接、事务）。

---

## 2. 总体架构

```
                 ┌─────────────────────────────────────────────┐
  文件 ──► LineReader ──► LineParser ──► 列构建器 ──► CanLogIndex │
 (.asc)   (4 MB 块,      (Span 上切      (ChunkedBuilder)         │
          处理 CRLF)       token、解析)                             │
                                                                  │
  过滤条件 ──► FrameQuery.Execute ────────────────────────────────┤
                        │                                         │
                        ▼                                         │
                  int[] 行号视图                                   │
                        │                                         │
  高亮条件 ──► BitArray ─┤                                         │
                        ▼                                         │
              FrameVirtualList (IList)  ◄── 可见行按需取列值        │
                        │                                         │
                        ▼                                         │
        DataGrid（虚拟化）  或  VirtualFrameCanvas（自绘）           │
                        │                                         │
                        ▼                                         │
              可见 ~40 行 → CanFrameRow → 字符串                   │
                                                                  │
  CanLogIndex.Dispose ◄───────────────────────────────────────────┘
```

三个阶段严格分离：

| 阶段 | 产物 | 可变性 |
|---|---|---|
| 构建 | `CanLogIndex`（列数组） | 构建期可写，完成后只读 |
| 查询 | `int[]` 行号 / `BitArray` 高亮 | 每次过滤独立分配 |
| 物化 | `CanFrameRow` | 短命对象，随容器回收 |

---

## 3. 数据模型

### 3.1 列定义

| 列 | 类型 | 字节/帧 | 说明 |
|---|---|---:|---|
| `TimestampsUs` | `long` | 8 | 相对/绝对微秒，显示时才格式化 |
| `Ids` | `uint` | 4 | 11/29 位 ID，不含 `x` 后缀 |
| `Dlc` | `byte` | 1 | 实际 payload 字节数（0–64） |
| `Channels` | `byte` | 1 | 原始通道号 |
| `Flags` | `byte` | 1 | `Extended/Tx/Remote/Fd/Error` 位标志 |
| **基础合计** | | **15** | 所有模式都有 |

三种 payload 存储方式：

| 模式 | 追加列 | 每帧成本 |
|---|---|---:|
| Inline（经典） | `PayloadQwords: ulong` | +8 |
| Inline（含 CAN FD） | `PayloadQwords` + `PayloadExtraOffsets: long` + `PayloadExtraArena: byte` | +8，且所有行再加 8；FD 行再加 `Dlc-8` 字节 |
| LazyFile | `LineOffsets: long` | +8 |

> 实测：300 万经典帧 Inline/Lazy 都是 65.8 MB（23.0 B/帧）；
> 250 万帧、以 16 字节 CAN FD 为主的日志 Inline 为 91.8 MB（平均约 38.4 B/帧，
> 其中 16 B 帧 39 B、8 B 帧 31 B），LazyFile 为 54.9 MB（23.0 B/帧）。

### 3.2 分块数组 `ChunkedArray<T>`

```csharp
public sealed class ChunkedArray<T> where T : struct
{
    public const int ChunkShift = 20;          // 1,048,576 元素/块
    public const int ChunkSize  = 1 << ChunkShift;
    public const int ChunkMask  = ChunkSize - 1;

    private readonly T[][] _chunks;
    public int Count { get; }
    public T this[int index] =>
        _chunks[index >> ChunkShift][index & ChunkMask];
}
```

设计理由：

1. **绕过单数组 2 GB 上限**：`long[]` 最多约 2.68 亿个元素，3000 万帧没问题，
   但 payload arena 或未来更长的时间序列可能超限；分块后无上限。
2. **避免 LOH 碎片**：每块固定 1M 元素（8 MB 以内），进入 LOH 的块数量可控且可复用。
3. **可做跨块 Span 扫描**：`GetChunkSpan` 返回只读 Span，过滤循环按块进行，边界清晰。
4. **可跨块复制**：`CopyTo(sourceIndex, Span<T>)` 供 payload arena 读取使用。

写入使用 `ChunkedBuilder<T>`：

- `Add`：追加单值；
- `AddRange`：批量追加（payload arena）；
- `Build`：裁剪最后一块后移交所有权，之后不再分配。

### 3.3 payload 存储

#### Inline

- 前 8 字节直接打包进 `ulong`（小端顺序），取值时移位展开；
- 超过 8 字节的部分（CAN FD 12/16/20/…/64）追加到 `PayloadExtraArena`；
- `PayloadExtraOffsets[row]` 保存该行额外字节在 arena 中的起始位置，`-1` 表示无额外字节；
- 第一次遇到 `Dlc > 8` 时才创建偏移/arena 构建器，并为之前的行补 `-1`。
  因此**纯经典 CAN 日志不会承担这 8 B/帧的偏移开销**。

约束：

- `Dlc` 最大 64（CAN FD 上限）；
- arena 逻辑长度使用 `int` 定位，超过 2 GB 会在 `CopyTo` 时抛出
  `ArgumentOutOfRangeException`。超过该规模应改用 LazyFile 或按块拆分 arena（见 §13）。

#### LazyFile

- 每帧只保存该帧在原始文件中的**行起始字节偏移**（8 B）；
- 真正读取 payload 时用 `RandomAccess.Read` 读取最多 1 KB，按同一套 `LineParser`
  重新解析该行并抽取数据字节；
- 打开文件时保留只读 `FileStream`（`FileShare.ReadWrite`），`Dispose` 时释放。

特点：

- 内存最省，16 B CAN FD 约 22 B/帧；
- 滚动时每个新出现的可见行会产生一次随机读（page cache 命中时很快）；
- **payload 搜索不能逐行随机读**，必须顺序扫描文件（见 §6.5）。

### 3.4 内存核算

`CanLogIndex.IndexBytes` 汇总所有列数组的逻辑字节数，供 UI 展示和测试断言：

```text
经典 Inline : 15 + 8                         = 23 B/帧
LazyFile    : 15 + 8                         = 23 B/帧
FD Inline   : 15 + 8 + 8 + (Dlc - 8)         = 31 + (Dlc-8) B/帧
视图        : 4 B/命中的过滤结果 + 0.125 B/行高亮位图
行对象      : 仅可见行（约 40 个），随 DataGrid 回收
```

> 每个字节为什么能省下来，见 [内存是怎么被压缩下来的](memory-reduction.md)。

---

## 4. 写入路径：解析与构建

### 4.1 流式字节读取

`LineReader` 以 4 MB 块读取 `FileStream`，在字节数组上找 `\n`，返回
`ReadOnlySpan<byte>`（在下一次 `TryReadLine` 前有效），并给出行的绝对字节偏移。

- 处理 CRLF：行尾 `\r` 被裁掉；
- 处理末尾无换行：最后一次读取仍返回剩余行；
- 超长行（异常的二进制/系统变量行）作为一行返回，由解析器拒绝。

### 4.2 解析

`LineParser.Tokenize` 在 Span 上切分空白 token，`TryParse` 分派到两种方言：

```
经典 ASC:
    <time> <channel> <id[x]> <Rx|Tx> <d|r> <dlc> <data...>

Vector CANoe 12.x CAN FD:
    <time> CANFD <channel> <dir> <id[x]> <brs> <esi> <dlcCodeHex> <byteCount> <data...> <decoded...>
```

要点：

- `CANFD` 分支在 ID 后最多 12 个 token 内寻找 `<brs∈{0,1}> <esi∈{0,1}> <dlcCode≤15> <byteCount≤64>`，
  并用 CAN FD 的 DLC 编码表校验 `byteCount`；这兼容中间夹着符号名的变体；
- `byteCount` 之后恰好取 N 个 token 作为 payload，**其余信号解码列全部忽略**；
- 解析结果 `FrameLineData` 携带 `DataTokenIndex/DataTokenCount`，写列时不再假设数据从第 6 个 token 开始；
- 非帧行（`SV:`、`Statistic:`、`Diag:`、`CAN ... Status:`、`Begin/End Triggerblock` 等）
  在 token 形状校验阶段被拒绝，不进入索引；
- 时间戳用整数微秒，手工解析（支持负数），不经过 `double`；
- ID/通道/DLC/数据字节全部 `Utf8Parser` / 手写十六进制解析，不产生字符串。

### 4.3 列写入与 payload 处理

```text
for each line:
    if !TryParse(line): continue
    timestamps.Add(us); ids.Add(id); dlcs.Add(dlc)
    channels.Add(ch); flags.Add(flags)
    if Inline:
        pack first min(dlc,8) bytes into ulong; qwords.Add(qword)
        if dlc > 8:
            ensure offsets/arena builders
            append dlc-8 bytes to arena; offsets.Add(arenaOffset)
        else if offsets already created:
            offsets.Add(-1)
    else:
        lineOffsets.Add(lineStart)
```

- 进度：每处理约 16 MB 上报一次 `IProgress<double>`；
- 取消：每行检查 `CancellationToken`；
- 行数上限：`Count` 为 `int`，理论上限 2,147,483,647 帧。

### 4.4 构建完成后的状态

`CanLogIndex` 构造完成后：

- 所有列数组长度一致，`Count == TimestampsUs.Count`；
- 索引不可变，可被多个线程并发读取；
- `LazyFile` 模式持有一个只读文件句柄；
- 唯一允许的后续操作是 `Dispose()`（释放文件句柄并清空块引用）。

---

## 5. 读取路径：行物化

### 5.1 `CanFrameRow`

```csharp
public sealed class CanFrameRow
{
    private string? _time, _channel, _id, _direction, _dlc, _data, _displayLine;

    public string Time => _time ??= AschFormat.FormatTimestamp(TimestampUs);
    public string Id   => _id   ??= _index.FormatId(RowNumber);
    public string Data => _data ??= _index.FormatPayload(RowNumber);
    ...
}
```

- 构造函数只保存 `CanLogIndex + 原始行号 + 高亮位`，不读任何列；
- 每个显示字段第一次访问时才读取列、格式化并缓存在**该行对象**内；
- 没有 `INotifyPropertyChanged`（日志行不会变化）；
- 行对象被 DataGrid 回收后，其字符串随之释放；
- 40 个可见行的物化成本是微秒级。

### 5.2 行号的两层映射

```
视图下标（DataGrid 使用的 0..Count-1）
        │  rows[i]
        ▼
原始行号（列数组下标）
```

- 未过滤：`rows == null`，视图下标即原始行号；
- 过滤后：`rows` 是升序原始行号数组；
- 高亮位图按**原始行号**索引，长度为索引总行数。

`FrameVirtualList` 同时实现泛型和非泛型 `IList`：

- 索引器 O(1)，只创建一个 `CanFrameRow`；
- `IndexOf` **O(1)**：行对象携带 `Owner + ViewIndex`，只要对象由本视图创建就直接返回位置；
- `Add/Remove/Insert/Clear` 抛 `NotSupportedException`；
- `IsFixedSize = IsReadOnly = true`、`SyncRoot = this`。

> `IndexOf` 必须 O(1)：WPF 在选中、同步当前项、检查项归属时会调用它。
> 若线性扫描 3000 万行，每次都会创建几千万个临时行对象。

---

## 6. 查询与高亮

### 6.1 查询模型

```csharp
public sealed class FrameQuery
{
    public uint? Id;                  // 精确匹配
    public uint IdMask = 0xFFFFFFFF;  // 掩码匹配（前缀/网段）
    public byte? Channel;
    public bool? IsTx;
    public bool? IsExtended;
    public byte[]? PayloadContains;   // 子串匹配
    public long? FromUs, ToUs;        // 闭区间
}
```

所有条件按 **AND** 组合；`IsEmpty` 表示无过滤，`Execute` 返回 `null`（全量视图）。

### 6.2 执行策略

`FrameQuery.Execute` 按条件选择路径：

| 条件形态 | 路径 | 复杂度 |
|---|---|---|
| 仅 `Id` | `ScanIds`，按块 Span 扫描 `Ids` | O(n) |
| 仅 `Channel` | `ScanChannels` | O(n) |
| 仅时间范围 | `ScanTimestamps` | O(n) |
| `Id + Channel` | 双列同块扫描 | O(n) |
| 其他标量组合 | 单遍 `MatchesScalar` | O(n) |
| `PayloadContains` + Inline | 单遍 `MatchesScalar + PayloadContains` | O(n)，每行读 arena |
| `PayloadContains` + LazyFile | `LazyPayloadScanner` 顺序扫描文件 | O(文件大小) |

结果使用 `RowAccumulator` 单遍追加：

```text
初始容量 max(16, n/16)，最多 1M；
满时 Array.Resize 加倍；
结束后裁剪到实际命中数。
```

- 内存峰值约为结果的 2 倍以内；
- 不产生中间对象、不装箱；
- 每 1M 行检查一次取消。

> 为什么不两遍扫描？两遍（先计数再填充）能精确分配，但 CPU 翻倍。
> 对日志场景，结果比例通常不高，单遍 + 扩容更划算。

### 6.3 高亮

`ExecuteMask` = 先得到 `int[] rows`，再置位 `BitArray`：

- `BitArray` 每行 1 bit，3000 万行约 3.75 MB；
- 与过滤结果解耦：可以"显示全部，但高亮 payload 命中的行"；
- UI 通过 `CanFrameRow.IsHighlighted` 读取，`DataGridRow` 的 `DataTrigger` 着色；
  自绘控件直接画黄色矩形。

### 6.4 排序（尚未实现，设计约束）

排序不能交给 `DataGrid` 的 `SortDescription`：它会对 `IList` 逐项比较，
并且会尝试移动/重建视图。正确做法：

1. 选择排序列并生成键数组（`long[]/uint[]/byte[]`）；
2. 对**行号数组**排序：`Array.Sort(keys, rows)`；
3. 用排序后的 `rows` 重建 `FrameVirtualList`；
4. 排序是稳定/非稳定需明确约定（当前设计选择非稳定，允许按行号做次序键）。

### 6.5 LazyFile 的 payload 搜索

逐行 `RandomAccess.Read` 在 250 万行时是分钟级，因此：

```text
LazyPayloadScanner.Search:
    顺序读文件（LineReader）
    对每个成功解析的帧：
        row = 帧序号
        先做标量条件（MatchesScalar），避免不必要的 payload 抽取
        从当前行 token 中抽取 payload，做子串匹配
        命中则记录 row
```

代价是一次顺序 I/O（3 GB 文件大约数秒），换来与随机读相比 10–100 倍的加速。
如果 payload 搜索是高频操作，应改用 Inline 或引入页缓存。

---

## 7. UI 集成

### 7.1 `ItemsSource` 契约

WPF 的 `ListCollectionView` 在 `ItemsSource` 是**非泛型 `IList`** 时直接包装，不复制；
如果传入 `IEnumerable`（尤其是 LINQ 延迟查询），`CollectionView` 会先完整枚举到内部列表，
内存直接翻倍。因此 `FrameVirtualList`：

- 实现 `IList`（非泛型）和 `IList<CanFrameRow>`；
- 索引器 O(1)、`Count` O(1)、`IndexOf` O(1)；
- 只读、固定大小；
- 枚举器按需创建行对象（兼容某些框架路径），但正常滚动不会走到全量枚举。

### 7.2 DataGrid 设置

```xml
<DataGrid EnableRowVirtualization="True"
          EnableColumnVirtualization="True"
          VirtualizingPanel.IsVirtualizing="True"
          VirtualizingPanel.VirtualizationMode="Recycling"
          VirtualizingPanel.ScrollUnit="Item"
          ScrollViewer.CanContentScroll="True"
          ScrollViewer.IsDeferredScrollingEnabled="False"
          RowHeight="22"
          CanUserSortColumns="False"
          AutoGenerateColumns="False" />
```

- 固定 `RowHeight`：避免逐行测量；
- 关闭列排序：见 §6.4；
- 不能把 DataGrid 包进外层 `ScrollViewer`，否则虚拟化失效；
- 行高亮通过 `RowStyle` + `DataTrigger`，不修改单元格模板；
- 列模板保持最简，单元格里不做计算、查表、格式化以外的逻辑。

### 7.3 自绘 `VirtualFrameCanvas`

不创建任何 `DataGridRow/DataGridCell`：

- `OnRender` 只处理 `VisibleRowCount + 1` 行；
- 每行取 `CanFrameRow.DisplayLine`，一次 `FormattedText + DrawText`；
- 自带 `TopRow`、`SelectedRow`、滚轮、方向键/PageUp/PageDown/Home/End；
- 外部 `ScrollBar` 通过 `TopRowChanged` / `ValueChanged` 双向同步；
- 适用场景：纯展示 + 极高频滚动；代价是需要自己实现选中、复制、列宽、无障碍等。

### 7.4 线程模型

| 操作 | 线程 |
|---|---|
| 解析构建 | 后台线程（`Task.Run`），通过 `IProgress<double>` 回报 |
| 过滤/高亮 | 后台线程，`CancellationToken` 支持取消 |
| 赋值 `ItemsSource` / `Canvas.Items` | UI 线程 |
| 定时内存统计 | UI 线程（`DispatcherTimer`，1 s） |
| 并发读索引 | 安全（不可变 + `RandomAccess.Read` 定位读） |
| `Dispose` | UI 线程，且必须先清空 `ItemsSource` 和自绘控件引用 |

取消语义：新的过滤会取消旧的 `CancellationTokenSource`；旧的过滤即使完成，
其结果也不会被应用到 UI（通过 CTS 身份比较）。

---

## 8. 不变量与约束

1. 所有列的 `Count` 必须相等。
2. `Dlc ≤ 64`；`PayloadExtraOffsets[row] == -1` 表示该行没有外置 payload。
3. `PayloadExtraArena` 的逻辑长度必须能放进 `int`（当前实现限制）。
4. `Rows` 视图数组必须升序且在 `[0, Count)` 内；高亮位图长度必须等于 `Count`。
5. `CanFrameRow` 只在所属 `CanLogIndex` 存活期间有效；索引释放后不得再被 UI 持有。
6. `FrameVirtualList` 只读；任何修改操作抛异常。
7. 解析器对无法识别的行静默跳过，不记错误行（避免为坏行分配内存）。
8. 行号/索引统一使用 `int`；单文件帧数上限 2,147,483,647。

---

## 9. 失败模式与规避

| 症状 | 原因 | 规避 |
|---|---|---|
| 内存翻倍 | `ItemsSource` 收到 `IEnumerable`/LINQ | 用 `FrameVirtualList` 包装 `IList` |
| 一选中就卡死 | `IList.IndexOf` 线性扫描 | 行对象携带 Owner + ViewIndex |
| 滚动卡顿 | 外层 `ScrollViewer` 或未固定行高 | 去掉外层 ScrollViewer，设置 RowHeight |
| 点击列头卡死 | `DataGrid` 对全量做排序 | 禁用排序，自行对行号数组排序 |
| WPF 启动即崩溃 | 开了 `InvariantGlobalization` | 移除该属性（字体缓存需要真实 culture） |
| 过滤慢 | Lazy 模式逐行随机读 payload | 顺序扫描（已内置）或改 Inline |
| 内存超预期 | CAN FD payload 全部驻留 | LazyFile，或只缓存高频访问页 |
| 索引释放后异常 | UI 仍持有行对象/视图 | 先清空 ItemsSource/Canvas.Items 再 Dispose |

---

## 10. 性能实测

### 10.1 合成日志：300 万帧，138 MB，.NET 9 Release

| 方案 | 加载 | 托管堆 | 每帧 | ID 过滤 | payload 过滤 | 随机读 1 万行 |
|---|---:|---:|---:|---:|---:|---:|
| 朴素 POCO + string | 6,126 ms | 862.7 MB | 301.5 B | 137.3 ms | 218 ms | 1.7 ms |
| 列式 + Inline | 787 ms | 65.8 MB | 23.0 B | 3.3 ms | 64 ms | 4.7 ms |
| 列式 + LazyFile | 431 ms | 65.8 MB | 23.0 B | 3.2 ms | 437 ms | 0.9 ms |

（随机读/格式化各针对 1 万行；Lazy 的 payload 过滤是顺序扫描文件。）

### 10.2 真实日志：NI_HILLogging.asc，786.6 MB，2,503,542 帧 CAN FD

典型行：

```
0.003837 CANFD 2 Rx 617 0 0 a 16 <16 字节数据> <8 列信号解码值>
```

| 模式 | 索引 | 构建耗时 | WPF 托管堆 | WPF 私有内存 |
|---|---:|---:|---:|---:|
| Inline | 91.8 MB | 1.87 s | 139.8 MB | 238.4 MB |
| LazyFile | 54.9 MB | 1.60 s | 94.2 MB | 192.1 MB |

其中 Inline 平均约 38.4 B/帧：93% 的帧是 16 字节 payload（39 B/帧），
其余 8 字节帧为 31 B/帧。

按 ID `617` 过滤：77,801 / 2,503,542 行，146 ms。

---

## 11. 测试策略

当前 58 个 xUnit 测试，覆盖：

| 层 | 用例 |
|---|---|
| `ChunkedArray` | 跨块读写、末块裁剪、越界、跨块 `CopyTo`、`AddRange` |
| 解析 | 经典 ASC 字段、两个 CAN FD 方言、CRLF/无结尾换行、空文件、非法行、负时间戳、CAN FD 12/16 字节、符号名列 |
| payload | Inline/Lazy 一致性、FD 外置 arena 正确性、截断行补零 |
| 查询 | ID/掩码/通道/方向/时间/payload、组合条件、空结果、`ExecuteMask`、Lazy 顺序扫描 |
| 视图 | 全量/过滤映射、高亮位、非泛型 IList、`IndexOf` O(1)、枚举 |
| 一致性 | 朴素加载器与列式索引逐字段一致（含 CANFD） |
| 生成器 | 帧数、时间单调、标记 payload、可复现 |

推荐新增测试的模板：

- 新格式：给定的最小行样本 → 断言 `Count/Timestamp/Id/Dlc/Payload/Flags`；
- 新列：断言写入值、`IndexBytes` 增量、跨块边界；
- 新查询：与朴素 LINQ 实现对照，断言行号集合完全一致。

---

## 12. 备选方案与取舍

| 方案 | 优点 | 缺点 | 结论 |
|---|---|---|---|
| `List<POCO>` + DataGrid | 实现最简单 | 300 B/帧、GC 抖动、过滤慢 | 仅作对照 |
| `ObservableCollection` | 支持增量通知 | 每次 Add 触发集合变更和布局；更重 | 不适用 |
| `DataTable/DataView` | 自带排序/过滤 | 每格对象、内存和 CPU 开销大 | 不适用 |
| 内存 SQLite/DuckDB | SQL 查询、聚合强 | 导入耗时、内存/依赖、实时滚动需分页 | 分析场景可选 |
| 全文件 mmap + 每次现解析 | 零索引内存 | 每次滚动都重复解析；过滤全量重扫 | 仅适合一次性扫描 |
| 分页（每页 1 万行） | 内存有界、实现简单 | 无法跨页过滤/排序；跳转体验差 | 兜底方案 |
| **列式索引 + 虚拟视图（本方案）** | 内存/速度/过滤均衡，滚动稳定 | 需要自行维护编码、视图、排序 | **采用** |

---

## 13. 演进路线

按优先级：

1. **索引持久化（sidecar `.idx`）**
   - 头部：magic、版本、文件长度、mtime、可选内容哈希；
   - 主体：按块序列化各列；payload arena 可单独存或继续引用原文件；
   - 二次打开跳过解析，直接 `mmap`/读入。

2. **BLF**
   - 扫 object header 建同样的列：时间戳/ID/通道/标志/payload 对象偏移；
   - payload 可能压缩，按对象解码后写入 Inline/Lazy；
   - 索引结构和查询层不变。

3. **时间轴索引**
   - 记录每秒/每 N 帧的时间戳检查点，时间范围过滤改为二分定位；
   - 适合滚动定位和时间区间选择。

4. **排序与列过滤**
   - 对行号数组排序（§6.4）；
   - 每列一个值集合索引（通道、ID 去重）供下拉筛选。

5. **DBC 信号解码**
   - 方案 A：构建期把选定信号解码为额外列（内存换速度）；
   - 方案 B：只对可见行解码（`CanFrameRow` 缓存结果）；
   - 方案 C：独立 `SignalDecoder` 缓存，按 (ID, 起始位, 长度, 字节序) 复用。

6. **SIMD/向量化过滤**
   - `ScanIds/ScanChannels` 使用 `Vector<T>` 或 `TensorPrimitives`；
   - 先做块级"是否有命中"的快速判断，再回退逐元素。

7. **超大 payload arena**
   - 单 arena 超过 2 GB 时按 1 GB 分段，偏移改为 `(segment, offset)`；
   - 或直接退回 LazyFile。

8. **UI 增强**
   - 列宽调整、复制选中行、右键"在文件中定位"；
   - 自绘控件的无障碍与 IME 支持。

---

## 14. 附录

### 14.1 扩展一列的最小改动

1. `FrameLineData` 增加字段；
2. `LineParser.TryParse*` 赋值；
3. `CanLogIndex` 增加 `ChunkedArray<T>` 参数与属性；
4. `AschParser.Build` 增加 `ChunkedBuilder<T>`、写入、`Build()`；
5. `IndexBytes` 累加新列；
6. `ChunkedArray`/查询/视图无需改动（查询按需引用新列）；
7. 补测试：解析值、跨块、`IndexBytes`。

### 14.2 扩展一种日志格式

1. 在 `LineParser.TryParse` 中按特征 token 分派（参考 `CANFD`）；
2. 输出统一的 `FrameLineData`（时间戳/ID/DLC/通道/标志/payload token 位置）；
3. 其余层零改动；
4. 增加最小样本测试与真实文件 `--parse-only` 回归。

### 14.3 关键类型速查

| 类型 | 职责 |
|---|---|
| `AschParser` | 流式解析 + 构建 `CanLogIndex` |
| `LineReader` / `LineParser` | 字节块读取 / 行解析（经典 + CANFD） |
| `ChunkedArray<T>` / `ChunkedBuilder<T>` | 分块列存储 / 构建 |
| `CanLogIndex` | 不可变列集合、payload 访问、内存核算 |
| `FrameQuery` | 过滤条件与执行（含快路径、Lazy 搜索分派） |
| `LazyPayloadScanner` | Lazy 模式的顺序 payload 搜索 |
| `FrameVirtualList` | 虚拟 `IList` 视图（行号映射 + 高亮） |
| `CanFrameRow` | 按需物化的行对象 |
| `VirtualFrameCanvas` | 自绘虚拟列表 |
