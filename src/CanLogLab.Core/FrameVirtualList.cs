using System.Collections;
using System.Globalization;

namespace CanLogLab.Core;

/// <summary>
/// 虚拟列表：实现非泛型 <see cref="IList"/> 且索引器 O(1)，WPF 的 ListCollectionView
/// 会直接包一层而不会枚举复制。索引器每次只构造一个轻量行对象，不持有全量数据。
/// 30M 行时 Count 很大，但屏幕上同时只有几十个行对象存在。
/// </summary>
public sealed class FrameVirtualList : IList, IList<CanFrameRow>
{
    private readonly CanLogIndex _index;
    private readonly int[]? _rows;
    private readonly BitArray? _highlight;

    /// <param name="index">列式索引。</param>
    /// <param name="rows">过滤后的原始行号视图；null 表示全量。</param>
    /// <param name="highlight">按原始行号索引的高亮位图；null 表示无高亮。</param>
    public FrameVirtualList(CanLogIndex index, int[]? rows = null, BitArray? highlight = null)
    {
        _index = index ?? throw new ArgumentNullException(nameof(index));
        _rows = rows;
        _highlight = highlight;
        if (highlight is not null && highlight.Length != index.Count)
        {
            throw new ArgumentException("高亮位图长度必须与索引行数一致", nameof(highlight));
        }
    }

    public CanLogIndex Index => _index;

    /// <summary>
    /// 视图行数：过滤时是命中数，全量时等于索引行数。
    /// 只有 Count 和索引器会被 WPF 频繁调用，二者都是 O(1)。
    /// </summary>
    public int Count => _rows?.Length ?? _index.Count;

    public CanFrameRow this[int index]
    {
        get
        {
            int row = Map(index);
            // 行对象携带本视图和视图下标，供 IndexOf 做 O(1) 身份判断。
            // 高亮位图按“原始行号”索引，而不是视图下标。
            return new CanFrameRow(_index, row, _highlight is not null && _highlight[row], this, index);
        }
    }

    public int GetOriginalRow(int viewIndex) => Map(viewIndex);

    private int Map(int viewIndex)
    {
        if ((uint)viewIndex >= (uint)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(viewIndex), viewIndex, $"索引超出范围 [0, {Count})");
        }
        return _rows is null ? viewIndex : _rows[viewIndex];
    }

    public int IndexOf(CanFrameRow item)
    {
        // 不做线性扫描：WPF 在选中/同步当前项时会调用 IndexOf，
        // 30M 行上 O(n) 且每次还要新建行对象是不可接受的。
        return item is not null && item.BelongsTo(this) ? item.ViewIndex : -1;
    }

    public bool Contains(CanFrameRow item) => IndexOf(item) >= 0;

    public void CopyTo(CanFrameRow[] array, int arrayIndex)
    {
        for (int i = 0; i < Count; i++)
        {
            array[arrayIndex + i] = this[i];
        }
    }

    /// <summary>
    /// 按需枚举。正常滚动时 WPF 走索引器，不会调用这里；
    /// 但某些框架路径（复制、绑定校验）可能枚举，因此实现为惰性生成而不是预建列表。
    /// </summary>
    public IEnumerator<CanFrameRow> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ---- 非泛型 IList：WPF 走的就是这套接口 ----
    // 声明为固定大小 + 只读，避免 ItemsControl 尝试对虚拟视图执行增删改或排序移动。

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("虚拟列表是只读视图");
    }

    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;

    int IList.Add(object? value) => throw new NotSupportedException("虚拟列表是只读视图");
    void IList.Clear() => throw new NotSupportedException("虚拟列表是只读视图");
    void IList.Insert(int index, object? value) => throw new NotSupportedException("虚拟列表是只读视图");
    void IList.Remove(object? value) => throw new NotSupportedException("虚拟列表是只读视图");
    void IList.RemoveAt(int index) => throw new NotSupportedException("虚拟列表是只读视图");

    bool IList.Contains(object? value) => value is CanFrameRow row && Contains(row);
    int IList.IndexOf(object? value) => value is CanFrameRow row ? IndexOf(row) : -1;

    void ICollection.CopyTo(Array array, int index)
    {
        for (int i = 0; i < Count; i++)
        {
            array.SetValue(this[i], index + i);
        }
    }

    bool ICollection<CanFrameRow>.IsReadOnly => true;
    CanFrameRow IList<CanFrameRow>.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("虚拟列表是只读视图");
    }
    void IList<CanFrameRow>.Insert(int index, CanFrameRow item) => throw new NotSupportedException("虚拟列表是只读视图");
    void IList<CanFrameRow>.RemoveAt(int index) => throw new NotSupportedException("虚拟列表是只读视图");
    void ICollection<CanFrameRow>.Add(CanFrameRow item) => throw new NotSupportedException("虚拟列表是只读视图");
    void ICollection<CanFrameRow>.Clear() => throw new NotSupportedException("虚拟列表是只读视图");
    bool ICollection<CanFrameRow>.Remove(CanFrameRow item) => throw new NotSupportedException("虚拟列表是只读视图");
}
