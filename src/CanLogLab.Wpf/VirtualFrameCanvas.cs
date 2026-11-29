using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CanLogLab.Core;

namespace CanLogLab.Wpf;

/// <summary>
/// 自绘虚拟列表：不创建任何 DataGridRow/DataGridCell，
/// 只对可见的 40 行做 FormattedText + DrawText，直接画在 DrawingContext 上。
/// 用于和 DataGrid 对比"UI 元素开销"这一层。
/// </summary>
public sealed class VirtualFrameCanvas : FrameworkElement
{
    private static readonly Typeface MonoTypeface = new(
        new FontFamily("Consolas"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    // 画刷和字体都只创建一次并 Freeze：避免每帧分配，也允许跨线程共享。
    private static readonly Brush BackgroundBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)));
    private static readonly Brush ForegroundBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)));
    private static readonly Brush HighlightBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xF0, 0x9A)));
    private static readonly Brush SelectionBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xD6, 0xE8, 0xFF)));
    private static readonly Brush PlaceholderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99)));

    private FrameVirtualList? _items;
    private int _topRow;
    private int _selectedRow = -1;

    public VirtualFrameCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        FocusVisualStyle = null;
    }

    public FrameVirtualList? Items
    {
        get => _items;
        set
        {
            // 换数据源时回到顶部并清除选中；高亮位由视图本身携带。
            _items = value;
            _topRow = 0;
            _selectedRow = -1;
            InvalidateVisual();
        }
    }

    public double RowHeight { get; set; } = 20;

    public double TextSize { get; set; } = 12.5;

    /// <summary>当前第一行（视图下标）。取值会被夹到 [0, Count-1]。</summary>
    public int TopRow
    {
        get => _topRow;
        set
        {
            int max = _items is null ? 0 : Math.Max(0, _items.Count - 1);
            int clamped = Math.Clamp(value, 0, max);
            if (clamped == _topRow)
            {
                return;
            }
            _topRow = clamped;
            InvalidateVisual();
            // 通知外部 ScrollBar 同步；外部更新时用标志位防重入。
            TopRowChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public int SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (_selectedRow == value)
            {
                return;
            }
            _selectedRow = value;
            InvalidateVisual();
        }
    }

    public int VisibleRowCount => Math.Max(1, (int)Math.Ceiling(ActualHeight / RowHeight));

    public event EventHandler? TopRowChanged;

    protected override void OnRender(DrawingContext drawingContext)
    {
        drawingContext.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));

        if (_items is null || _items.Count == 0)
        {
            DrawPlaceholder(drawingContext, "尚无数据");
            return;
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // 只画可见窗口，多渲染一行避免底部出现空白条。
        int start = Math.Clamp(_topRow, 0, _items.Count - 1);
        int count = Math.Min(VisibleRowCount + 1, _items.Count - start);

        for (int i = 0; i < count; i++)
        {
            int viewIndex = start + i;
            double y = i * RowHeight;

            // 先铺选中色，再铺高亮色；两者重叠时高亮优先。
            if (viewIndex == _selectedRow)
            {
                drawingContext.DrawRectangle(SelectionBrush, null, new Rect(0, y, ActualWidth, RowHeight));
            }

            var row = _items[viewIndex];
            if (row.IsHighlighted)
            {
                drawingContext.DrawRectangle(HighlightBrush, null, new Rect(0, y, ActualWidth, RowHeight));
            }

            // 每行一个 FormattedText；超出宽度用省略号裁掉，避免自动换行破坏行高。
            var text = new FormattedText(
                row.DisplayLine,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                TextSize,
                ForegroundBrush,
                dpi)
            {
                MaxTextWidth = Math.Max(1, ActualWidth - 16),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };

            drawingContext.DrawText(text, new Point(8, y + Math.Max(0, (RowHeight - text.Height) / 2)));
        }
    }

    private void DrawPlaceholder(DrawingContext drawingContext, string message)
    {
        var text = new FormattedText(
            message,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            13,
            PlaceholderBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        drawingContext.DrawText(text, new Point(12, 12));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        TopRow += e.Delta > 0 ? -3 : 3;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var point = e.GetPosition(this);
        int row = _topRow + (int)(point.Y / RowHeight);
        if (_items is not null && (uint)row < (uint)_items.Count)
        {
            SelectedRow = row;
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int page = Math.Max(1, VisibleRowCount - 1);
        int delta = e.Key switch
        {
            Key.Down => 1,
            Key.Up => -1,
            Key.PageDown => page,
            Key.PageUp => -page,
            Key.Home => -_topRow,
            Key.End => _items?.Count ?? 0,
            _ => 0,
        };

        if (delta != 0)
        {
            TopRow += delta;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) =>
        // FrameworkElement 默认按绘制内容做命中测试；这里让整个控件都可点击/滚动。
        new PointHitTestResult(this, hitTestParameters.HitPoint);

    private static Brush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
