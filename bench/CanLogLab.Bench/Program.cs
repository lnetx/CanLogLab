using System.Diagnostics;
using System.Globalization;
using CanLogLab.Core;

// 对比三种实现：朴素 POCO / 列式 + inline payload / 列式 + 懒加载 payload
// 用法: dotnet run -c Release --project bench/CanLogLab.Bench -- --frames 2000000

int frames = 2_000_000;
string? file = null;
bool skipNaive = false;
bool parseOnly = false;
const int RandomSample = 10_000;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--frames" when i + 1 < args.Length:
            frames = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--file" when i + 1 < args.Length:
            file = args[++i];
            break;
        case "--no-naive":
            skipNaive = true;
            break;
        case "--parse-only":
            parseOnly = true;
            break;
        case "--help" or "-h":
            Console.WriteLine("用法: CanLogLab.Bench [--frames N] [--file path.asc] [--no-naive]");
            return;
        default:
            Console.WriteLine($"未知参数: {args[i]}");
            return;
    }
}

file ??= Path.GetFullPath(Path.Combine("bench-data", $"canlog_{frames}.asc"));

Console.WriteLine("== CanLogLab 基准测试 ==");
Console.WriteLine($"文件: {file}");

if (!File.Exists(file))
{
    Console.WriteLine($"文件不存在，生成 {frames:N0} 帧合成 ASC ...");
    var generate = Stopwatch.StartNew();
    SyntheticLogGenerator.Generate(file, frames);
    generate.Stop();
    Console.WriteLine($"生成完成: {generate.ElapsedMilliseconds:N0} ms, {FormatBytes(new FileInfo(file).Length)}");
}

long fileSize = new FileInfo(file).Length;
Console.WriteLine($"文件大小: {FormatBytes(fileSize)}");
Console.WriteLine();

if (parseOnly)
{
    var parseTimer = Stopwatch.StartNew();
    using var parsed = AschParser.Build(file, PayloadMode.Inline);
    parseTimer.Stop();
    Console.WriteLine($"解析完成: {parsed.Count:N0} 帧, 索引 {FormatBytes(parsed.IndexBytes)}, " +
                      $"{parseTimer.ElapsedMilliseconds:N0} ms, 托管堆 {FormatBytes(GC.GetTotalMemory(false))}, " +
                      $"私有内存 {FormatBytes(PrivateBytes())}");
    for (int i = 0; i < Math.Min(8, parsed.Count); i++)
    {
        string data = parsed.FormatPayload(i);
        if (data.Length > 80)
        {
            data = data[..80] + "...";
        }
        Console.WriteLine($"  [{i}] ch={parsed.Channels[i]} {parsed.DirectionText(i)} " +
                          $"{parsed.FormatId(i)} dlc={parsed.Dlc[i]} {data}");
    }
    return;
}

const uint targetId = 0x18FEF100;
string targetIdText = "18FEF100x";
byte[] marker = SyntheticLogGenerator.MarkerPayload;

var rows = new List<StatRow>();

StatRow? naive = null;
if (!skipNaive)
{
    Console.WriteLine("--- 方案 1: 朴素 POCO + List<string>（对照）---");
    naive = RunNaive(file, frames, targetIdText, marker);
    PrintRow(naive);
}

Console.WriteLine();
Console.WriteLine("--- 方案 2: 列式索引 + Inline payload ---");
var inline = RunColumnar(file, frames, PayloadMode.Inline, targetId, marker);
PrintRow(inline);

Console.WriteLine();
Console.WriteLine("--- 方案 3: 列式索引 + LazyFile payload（只存行偏移）---");
var lazy = RunColumnar(file, frames, PayloadMode.LazyFile, targetId, marker);
PrintRow(lazy);

rows.AddRange(new[] { naive, inline, lazy }.Where(r => r is not null).Select(r => r!));

if (naive is not null)
{
    Check("ID 过滤结果一致", naive.IdMatches, inline.IdMatches);
    Check("payload 过滤结果一致", naive.PayloadMatches, inline.PayloadMatches);
}
Check("Inline/Lazy 行数一致", inline.FrameCount, lazy.FrameCount);

Console.WriteLine();
Console.WriteLine("========== 汇总（Markdown） ==========");
Console.WriteLine();
Console.WriteLine("| 方案 | 加载耗时 | 托管堆增量 | 每帧 | 进程私有内存增量 | ID 过滤 | payload 过滤 | 随机读 1 万行 | 格式化 1 万行 |");
Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
foreach (var row in rows)
{
    Console.WriteLine(
        $"| {row.Name} | {row.LoadMs:N0} ms | {FormatBytes(row.ManagedDelta)} | {row.PerFrameBytes:N1} B | " +
        $"{FormatBytes(row.PrivateDelta)} | {row.IdFilterMs:N1} ms | {row.PayloadFilterMs:N0} ms | " +
        $"{row.RandomAccessMs:N1} ms | {row.FormatMs:N1} ms |");
}

Console.WriteLine();
Console.WriteLine("注: 过滤列是各自实现的最快路径（Naive 用 LINQ/字符串，列式用数组/分块 Span 扫描）；");
Console.WriteLine("    LazyFile 模式的 payload 搜索走一次顺序文件扫描，而不是逐行随机读；");
Console.WriteLine($"    随机读/格式化针对 {RandomSample:N0} 行；进程私有内存包含 JIT/运行时基线，看增量更有意义。");
Console.WriteLine();
Console.WriteLine("========== 外推到 3000 万帧 ==========");
foreach (var row in rows)
{
    double scale = 30_000_000d / Math.Max(1, row.FrameCount);
    Console.WriteLine($"{row.Name}: 托管堆 ≈ {FormatBytes((long)(row.ManagedDelta * scale))}, " +
                      $"ID 过滤 ≈ {row.IdFilterMs * scale:N0} ms");
}
Console.WriteLine();
Console.WriteLine("完成。");

return;

// ------------------------------------------------------------------

static StatRow RunNaive(string file, int maxFrames, string targetIdText, byte[] marker)
{
    ForceGc();
    long heapBefore = GC.GetTotalMemory(true);
    long privateBefore = PrivateBytes();

    var sw = Stopwatch.StartNew();
    var frames = NaiveLogLoader.Load(file, maxFrames);
    sw.Stop();
    long loadMs = sw.ElapsedMilliseconds;

    ForceGc();
    long heapAfter = GC.GetTotalMemory(true);
    long privateAfter = PrivateBytes();

    // ID 过滤（字符串等值），先预热再计时
    int warmup = 0;
    foreach (var frame in frames)
    {
        if (frame.Id.Equals(targetIdText, StringComparison.OrdinalIgnoreCase))
        {
            warmup++;
        }
    }
    sw.Restart();
    int idMatches = 0;
    foreach (var frame in frames)
    {
        if (frame.Id.Equals(targetIdText, StringComparison.OrdinalIgnoreCase))
        {
            idMatches++;
        }
    }
    sw.Stop();
    double idFilterMs = sw.Elapsed.TotalMilliseconds;
    GC.KeepAlive(warmup);

    // payload 过滤（字符串包含）
    string markerText = AschFormat.FormatData(marker);
    warmup = 0;
    foreach (var frame in frames)
    {
        if (frame.Data.Contains(markerText, StringComparison.Ordinal))
        {
            warmup++;
        }
    }
    sw.Restart();
    int payloadMatches = 0;
    foreach (var frame in frames)
    {
        if (frame.Data.Contains(markerText, StringComparison.Ordinal))
        {
            payloadMatches++;
        }
    }
    sw.Stop();
    double payloadFilterMs = sw.Elapsed.TotalMilliseconds;

    // 随机读 1 万行（模拟滚动时取行）
    var random = new Random(12345);
    long checksum = 0;
    for (int i = 0; i < 1_000; i++)
    {
        var frame = frames[random.Next(frames.Count)];
        checksum += frame.Data.Length;
    }
    sw.Restart();
    for (int i = 0; i < RandomSample; i++)
    {
        var frame = frames[random.Next(frames.Count)];
        checksum += frame.Data.Length + frame.Timestamp.Length + frame.Id.Length;
    }
    sw.Stop();
    double randomMs = sw.Elapsed.TotalMilliseconds;

    // 格式化/拼行 1 万行
    sw.Restart();
    for (int i = 0; i < RandomSample; i++)
    {
        var frame = frames[random.Next(frames.Count)];
        checksum += frame.ToString().Length;
    }
    sw.Stop();
    double formatMs = sw.Elapsed.TotalMilliseconds;

    GC.KeepAlive(checksum);

    var row = new StatRow(
        Name: "朴素 POCO + string",
        FrameCount: frames.Count,
        LoadMs: loadMs,
        ManagedDelta: Math.Max(0, heapAfter - heapBefore),
        PrivateDelta: Math.Max(0, privateAfter - privateBefore),
        IndexBytes: frames.Capacity * IntPtr.Size,
        IdFilterMs: idFilterMs,
        IdMatches: idMatches,
        PayloadFilterMs: payloadFilterMs,
        PayloadMatches: payloadMatches,
        RandomAccessMs: randomMs,
        FormatMs: formatMs);

    frames.Clear();
    return row;
}

static StatRow RunColumnar(string file, int maxFrames, PayloadMode mode, uint targetId, byte[] marker)
{
    ForceGc();
    long heapBefore = GC.GetTotalMemory(true);
    long privateBefore = PrivateBytes();

    var sw = Stopwatch.StartNew();
    using var index = AschParser.Build(file, mode);
    sw.Stop();
    long buildMs = sw.ElapsedMilliseconds;

    ForceGc();
    long heapAfter = GC.GetTotalMemory(true);
    long privateAfter = PrivateBytes();

    var query = FrameQuery.ById(targetId);
    _ = query.Execute(index); // 预热 JIT
    sw.Restart();
    int[]? idRows = query.Execute(index);
    sw.Stop();
    double idFilterMs = sw.Elapsed.TotalMilliseconds;

    var payloadQuery = FrameQuery.ByPayload(marker);
    _ = payloadQuery.Execute(index); // 预热（Lazy 模式会顺序扫一遍文件）
    sw.Restart();
    int[]? payloadRows = payloadQuery.Execute(index);
    sw.Stop();
    double payloadFilterMs = sw.Elapsed.TotalMilliseconds;

    var random = new Random(12345);
    long checksum = 0;
    for (int i = 0; i < 1_000; i++)
    {
        checksum += index.Ids[random.Next(index.Count)];
    }
    sw.Restart();
    for (int i = 0; i < RandomSample; i++)
    {
        int row = random.Next(index.Count);
        checksum += index.Ids[row] + index.Dlc[row];
    }
    sw.Stop();
    double randomMs = sw.Elapsed.TotalMilliseconds;

    // 模拟 DataGrid 物化 1 万行：创建行对象 + 读取全部显示字段
    for (int i = 0; i < 200; i++)
    {
        checksum += new CanFrameRow(index, random.Next(index.Count)).DisplayLine.Length;
    }
    sw.Restart();
    for (int i = 0; i < RandomSample; i++)
    {
        var row = new CanFrameRow(index, random.Next(index.Count));
        checksum += row.DisplayLine.Length;
    }
    sw.Stop();
    double formatMs = sw.Elapsed.TotalMilliseconds;
    GC.KeepAlive(checksum);

    return new StatRow(
        Name: mode == PayloadMode.Inline ? "列式 + Inline payload" : "列式 + LazyFile payload",
        FrameCount: index.Count,
        LoadMs: buildMs,
        ManagedDelta: Math.Max(0, heapAfter - heapBefore),
        PrivateDelta: Math.Max(0, privateAfter - privateBefore),
        IndexBytes: index.IndexBytes,
        IdFilterMs: idFilterMs,
        IdMatches: idRows?.Length ?? index.Count,
        PayloadFilterMs: payloadFilterMs,
        PayloadMatches: payloadRows?.Length ?? 0,
        RandomAccessMs: randomMs,
        FormatMs: formatMs);
}

static void PrintRow(StatRow row)
{
    Console.WriteLine($"  帧数: {row.FrameCount:N0}");
    Console.WriteLine($"  加载: {row.LoadMs:N0} ms");
    Console.WriteLine($"  托管堆增量: {FormatBytes(row.ManagedDelta)}（{row.PerFrameBytes:N1} B/帧）");
    Console.WriteLine($"  索引本身: {FormatBytes(row.IndexBytes)}");
    Console.WriteLine($"  ID 过滤: {row.IdFilterMs:N1} ms, 命中 {row.IdMatches:N0}");
    Console.WriteLine($"  payload 过滤: {row.PayloadFilterMs:N0} ms, 命中 {row.PayloadMatches:N0}");
    Console.WriteLine($"  随机读 1 万行: {row.RandomAccessMs:N1} ms");
    Console.WriteLine($"  格式化 1 万行: {row.FormatMs:N1} ms");
}

static void Check(string name, long a, long b)
{
    Console.WriteLine($"{(a == b ? "OK  " : "FAIL")} {name}: {a:N0} vs {b:N0}");
    if (a != b)
    {
        Environment.ExitCode = 2;
    }
}

static void ForceGc()
{
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
}

static long PrivateBytes()
{
    using var process = Process.GetCurrentProcess();
    process.Refresh();
    return process.PrivateMemorySize64;
}

static string FormatBytes(long bytes) => bytes switch
{
    >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("N2", CultureInfo.InvariantCulture) + " GB",
    >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("N1", CultureInfo.InvariantCulture) + " MB",
    >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("N1", CultureInfo.InvariantCulture) + " KB",
    _ => bytes.ToString("N0", CultureInfo.InvariantCulture) + " B",
};

internal sealed record StatRow(
    string Name,
    int FrameCount,
    long LoadMs,
    long ManagedDelta,
    long PrivateDelta,
    long IndexBytes,
    double IdFilterMs,
    int IdMatches,
    double PayloadFilterMs,
    int PayloadMatches,
    double RandomAccessMs,
    double FormatMs)
{
    public double PerFrameBytes => FrameCount == 0 ? 0 : ManagedDelta / (double)FrameCount;
}
