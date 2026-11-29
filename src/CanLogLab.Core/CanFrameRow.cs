using System.Globalization;

namespace CanLogLab.Core;

/// <summary>
/// 供 WPF 绑定使用的轻量行对象：只在真正需要显示时创建（虚拟化后屏幕上只有几十个），
/// 字段按需从列式索引读取，字符串在行对象内缓存。没有 INotifyPropertyChanged。
/// </summary>
public sealed class CanFrameRow
{
    private readonly CanLogIndex _index;
    // 通过列表索引器创建时记录归属和视图位置，供 O(1) IndexOf 使用；
    // 直接 new 的行（例如基准测试）这两个字段为 null/-1。
    private readonly FrameVirtualList? _owner;
    private readonly int _viewIndex;
    // 行对象只存在于可见期间；这些字段是“首次访问时生成并缓存”的显示字符串，
    // 避免同一行被多列绑定时重复格式化。
    private string? _time;
    private string? _channel;
    private string? _id;
    private string? _direction;
    private string? _dlc;
    private string? _data;
    private string? _displayLine;

    public CanFrameRow(CanLogIndex index, int row, bool highlighted = false)
        : this(index, row, highlighted, null, -1)
    {
    }

    /// <summary>
    /// 构造时不读取任何列，也不生成字符串；所有字段都在属性 getter 中按需读取。
    /// owner/viewIndex 用于 FrameVirtualList.IndexOf 的 O(1) 身份判断。
    /// </summary>
    internal CanFrameRow(CanLogIndex index, int row, bool highlighted, FrameVirtualList? owner, int viewIndex)
    {
        _index = index;
        _owner = owner;
        _viewIndex = viewIndex;
        RowNumber = row;
        IsHighlighted = highlighted;
    }

    /// <summary>在原始索引中的行号。</summary>
    public int RowNumber { get; }

    internal int ViewIndex => _viewIndex;

    internal bool BelongsTo(FrameVirtualList list) => ReferenceEquals(_owner, list);

    public bool IsHighlighted { get; }

    public long TimestampUs => _index.TimestampsUs[RowNumber];

    public string Time => _time ??= AschFormat.FormatTimestamp(TimestampUs);

    public string Channel => _channel ??= _index.Channels[RowNumber].ToString(CultureInfo.InvariantCulture);

    public string Id => _id ??= _index.FormatId(RowNumber);

    public string Direction => _direction ??= _index.DirectionText(RowNumber);

    public string Dlc => _dlc ??= _index.Dlc[RowNumber].ToString(CultureInfo.InvariantCulture);

    public string Data => _data ??= _index.FormatPayload(RowNumber);

    /// <summary>
    /// 自绘控件用的单行文本。列宽用字符数补齐，配合等宽字体即可对齐；
    /// 结果缓存在行对象内，滚动时每行只拼一次。
    /// </summary>
    public string DisplayLine => _displayLine ??=
        Time.PadLeft(14) + " " +
        Channel.PadLeft(2) + "  " +
        Id.PadRight(11) + " " +
        Direction.PadRight(2) + "  " +
        Dlc.PadLeft(2) + "  " +
        Data;

    public override string ToString() => DisplayLine;
}
