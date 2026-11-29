using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CanLogLab.Core;
using Microsoft.Win32;

namespace CanLogLab.Wpf;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _statsTimer;
    private CanLogIndex? _index;
    private FrameVirtualList? _view;
    private List<NaiveCanFrame>? _naive;
    private string? _file;
    private CancellationTokenSource? _filterCts;
    private bool _syncScroll;

    public MainWindow()
    {
        InitializeComponent();

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _statsTimer.Tick += (_, _) => UpdateStats();
        _statsTimer.Start();

        Canvas.TopRowChanged += OnCanvasTopRowChanged;
        Canvas.SizeChanged += (_, _) =>
        {
            if (SelfDrawnHost.Visibility == Visibility.Visible)
            {
                SyncScrollRange();
            }
        };

        Loaded += OnWindowLoaded;
    }

    private string Mode => (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Inline";

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        string[] args = Environment.GetCommandLineArgs();
        int fileIndex = Array.IndexOf(args, "--file");
        if (fileIndex < 0 || fileIndex + 1 >= args.Length)
        {
            return;
        }

        string path = args[fileIndex + 1];
        if (!File.Exists(path))
        {
            return;
        }

        int modeIndex = Array.IndexOf(args, "--mode");
        if (modeIndex >= 0 && modeIndex + 1 < args.Length)
        {
            string wanted = args[modeIndex + 1];
            foreach (var item in ModeBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    ModeBox.SelectedItem = item;
                    break;
                }
            }
        }

        _file = path;
        await LoadAsync();

        IdFilter.Text = GetArgument(args, "--id") ?? string.Empty;
        PayloadFilter.Text = GetArgument(args, "--payload") ?? string.Empty;
        HighlightFilter.Text = GetArgument(args, "--highlight") ?? string.Empty;
        ChannelFilter.Text = GetArgument(args, "--channel") ?? string.Empty;

        string? direction = GetArgument(args, "--dir");
        if (direction is not null)
        {
            DirFilter.SelectedIndex = direction.Equals("Rx", StringComparison.OrdinalIgnoreCase) ? 1
                : direction.Equals("Tx", StringComparison.OrdinalIgnoreCase) ? 2
                : 0;
        }

        if (IdFilter.Text.Length > 0 || PayloadFilter.Text.Length > 0 ||
            HighlightFilter.Text.Length > 0 || ChannelFilter.Text.Length > 0 || direction is not null)
        {
            await ApplyFilterAsync();
        }
    }

    private static string? GetArgument(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "CAN 日志 (*.asc;)|*.asc;|所有文件 (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
        {
            _file = dialog.FileName;
            await LoadAsync();
        }
    }

    private async void OnGenerate(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(GenCount.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int frames) || frames <= 0)
        {
            MessageBox.Show(this, "请输入正整数帧数", "参数错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CanLogLab");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"demo_{frames}.asc");

        SetBusy(true, $"生成 {frames:N0} 帧合成日志...");
        try
        {
            var sw = Stopwatch.StartNew();
            await Task.Run(() => SyntheticLogGenerator.Generate(path, frames));
            LoadInfo.Text = $"已生成 {Path.GetFileName(path)}（{new FileInfo(path).Length / 1048576d:N1} MB，{sw.ElapsedMilliseconds:N0} ms）";
            _file = path;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.ToString(), "生成失败", MessageBoxButton.OK, MessageBoxImage.Error);
            SetBusy(false, null);
            return;
        }

        SetBusy(false, null);
        await LoadAsync();
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        if (_file is null)
        {
            MessageBox.Show(this, "先打开日志或生成示例", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await LoadAsync();
    }

    /// <summary>
    /// 切换显示方案时自动重新加载，便于对比内存。
    /// 启动阶段 IsLoaded 为 false，或尚未加载过数据时不做任何事。
    /// </summary>
    private async void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _file is null)
        {
            return;
        }
        if (_index is null && _naive is null)
        {
            return;
        }
        await LoadAsync();
    }

    /// <summary>
    /// 按当前模式加载日志。解析/构建全部在后台线程完成，
    /// UI 线程只负责赋值 ItemsSource 和更新进度。
    /// </summary>
    private async Task LoadAsync()
    {
        if (_file is null)
        {
            return;
        }

        string file = _file;
        string mode = Mode;
        SetBusy(true, $"加载 {Path.GetFileName(file)} ...");
        ReleaseData();

        try
        {
            var sw = Stopwatch.StartNew();
            if (mode == "Naive")
            {
                // 对照实现：每帧一个带字符串的对象，仅用于展示内存差异。
                var frames = await Task.Run(() => NaiveLogLoader.Load(file));
                _naive = frames;
                ShowDataGrid();
                FrameGrid.ItemsSource = frames;
                LoadInfo.Text = $"{Path.GetFileName(file)} | 朴素 POCO | {frames.Count:N0} 行 | 加载 {sw.ElapsedMilliseconds:N0} ms";
            }
            else
            {
                var payloadMode = mode == "Lazy" ? PayloadMode.LazyFile : PayloadMode.Inline;
                // Progress<T> 会回到创建它的同步上下文（UI 线程），可以直接改控件。
                var progress = new Progress<double>(value =>
                {
                    BuildProgress.IsIndeterminate = false;
                    BuildProgress.Value = Math.Clamp(value * 100, 0, 100);
                });

                // await 之后回到 UI 线程；构建本身在后台完成，不阻塞界面。
                var index = await Task.Run(() => AschParser.Build(file, payloadMode, progress));
                _index = index;
                _view = new FrameVirtualList(index);

                if (mode == "SelfDrawn")
                {
                    ShowCanvas(_view);
                }
                else
                {
                    ShowDataGrid();
                    FrameGrid.ItemsSource = _view;
                }

                LoadInfo.Text = $"{Path.GetFileName(file)} | 列式索引 ({payloadMode}) | {index.Count:N0} 行 | " +
                                $"索引 {index.IndexBytes / 1048576d:N1} MB | 构建 {sw.ElapsedMilliseconds:N0} ms";
            }

            UpdateStats();
        }
        catch (Exception ex)
        {
            LoadInfo.Text = "加载失败";
            MessageBox.Show(this, ex.ToString(), "加载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    /// <summary>
    /// 释放旧数据。顺序很重要：先清空 UI 引用，再 Dispose 索引，
    /// 避免仍被 DataGrid/自绘控件持有的行对象访问已释放的列数组或文件句柄。
    /// 这里的强制 GC 只用于让演示中的内存数字及时回落，生产代码不需要。
    /// </summary>
    private void ReleaseData()
    {
        _filterCts?.Cancel();
        _filterCts = null;

        FrameGrid.ItemsSource = null;
        Canvas.Items = null;
        _view = null;
        _naive = null;

        var index = _index;
        _index = null;
        index?.Dispose();

        VScroll.Maximum = 0;
        VScroll.Value = 0;

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private async void OnApplyFilter(object sender, RoutedEventArgs e) => await ApplyFilterAsync();

    /// <summary>
    /// 执行过滤与高亮。
    /// 过滤在后台线程扫描列数组，返回 int[] 行号；高亮是 BitArray；
    /// 两者都完成后才在 UI 线程创建新视图，避免界面被扫描阻塞。
    /// 连续点击时通过 CancellationTokenSource 取消上一次过滤，
    /// 并用引用比较确保过期结果不会覆盖新结果。
    /// </summary>
    private async Task ApplyFilterAsync()
    {
        if (_index is null && _naive is null)
        {
            MessageBox.Show(this, "先加载日志", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FrameQuery query;
        byte[]? highlightPattern;
        try
        {
            query = BuildQuery();
            highlightPattern = ParseHexBytes(HighlightFilter.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "过滤条件无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _filterCts?.Cancel();
        var cts = new CancellationTokenSource();
        _filterCts = cts;

        SetBusy(true, "过滤中...");
        var sw = Stopwatch.StartNew();
        try
        {
            if (_naive is not null)
            {
                var naive = _naive;
                var filtered = await Task.Run(() => naive.Where(frame => MatchNaive(frame, query)).ToList(), cts.Token);
                ShowDataGrid();
                FrameGrid.ItemsSource = filtered;
                LoadInfo.Text = $"朴素 POCO | 过滤后 {filtered.Count:N0} / {naive.Count:N0} 行 | {sw.ElapsedMilliseconds:N0} ms";
            }
            else if (_index is not null)
            {
                var index = _index;
                int[]? rows = await Task.Run(() => query.Execute(index, cts.Token), cts.Token);

                BitArray? highlight = null;
                if (highlightPattern is { Length: > 0 })
                {
                    var pattern = highlightPattern;
                    highlight = await Task.Run(() => FrameQuery.ByPayload(pattern).ExecuteMask(index, cts.Token), cts.Token);
                }

                var view = new FrameVirtualList(index, rows, highlight);
                _view = view;

                if (Mode == "SelfDrawn")
                {
                    ShowCanvas(view);
                }
                else
                {
                    ShowDataGrid();
                    FrameGrid.ItemsSource = view;
                }

                LoadInfo.Text = $"列式 | 显示 {view.Count:N0} / {index.Count:N0} 行" +
                                (highlight is null ? string.Empty : "，已高亮匹配行") +
                                $" | 过滤 {sw.ElapsedMilliseconds:N0} ms";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.ToString(), "过滤失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (ReferenceEquals(_filterCts, cts))
            {
                _filterCts = null;
                SetBusy(false, null);
            }
        }

        UpdateStats();
    }

    /// <summary>清空条件并重建全量视图（不重新解析文件）。</summary>
    private void OnClearFilter(object sender, RoutedEventArgs e)
    {
        IdFilter.Text = string.Empty;
        ChannelFilter.Text = string.Empty;
        DirFilter.SelectedIndex = 0;
        PayloadFilter.Text = string.Empty;
        HighlightFilter.Text = string.Empty;

        if (_index is not null)
        {
            var view = new FrameVirtualList(_index);
            _view = view;
            if (Mode == "SelfDrawn")
            {
                ShowCanvas(view);
            }
            else
            {
                ShowDataGrid();
                FrameGrid.ItemsSource = view;
            }
            LoadInfo.Text = $"列式 | 显示全部 {view.Count:N0} 行";
        }
        else if (_naive is not null)
        {
            ShowDataGrid();
            FrameGrid.ItemsSource = _naive;
            LoadInfo.Text = $"朴素 POCO | 显示全部 {_naive.Count:N0} 行";
        }

        UpdateStats();
    }

    private FrameQuery BuildQuery()
    {
        uint? id = null;
        string idText = IdFilter.Text.Trim();
        if (idText.Length > 0)
        {
            if (idText.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                idText = idText[2..];
            }
            if (idText.EndsWith('x') || idText.EndsWith('X'))
            {
                idText = idText[..^1];
            }
            if (!uint.TryParse(idText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint parsedId))
            {
                throw new FormatException("ID 必须是十六进制，例如 18FEF100");
            }
            id = parsedId;
        }

        byte? channel = null;
        string channelText = ChannelFilter.Text.Trim();
        if (channelText.Length > 0)
        {
            if (!byte.TryParse(channelText, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedChannel))
            {
                throw new FormatException("通道必须是 0-255 的整数");
            }
            channel = parsedChannel;
        }

        bool? isTx = DirFilter.SelectedIndex switch
        {
            1 => false,
            2 => true,
            _ => null,
        };

        return new FrameQuery
        {
            Id = id,
            Channel = channel,
            IsTx = isTx,
            PayloadContains = ParseHexBytes(PayloadFilter.Text),
        };
    }

    /// <summary>
    /// 解析用户输入的十六进制字节串。允许空格、逗号、连字符和 0x 前缀，
    /// 例如 "DE AD BE EF"、"DEADBEEF"、"0xDE,0xAD"。
    /// 空串返回 null（表示不启用该条件）。
    /// </summary>
    private static byte[]? ParseHexBytes(string text)
    {
        string cleaned = text
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty)
            .Replace(",", string.Empty)
            .Replace("-", string.Empty)
            .Trim();

        if (cleaned.Length == 0)
        {
            return null;
        }
        if (cleaned.Length % 2 != 0)
        {
            throw new FormatException("十六进制字节必须是偶数位，例如 DE AD BE EF");
        }

        var bytes = new byte[cleaned.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(cleaned.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                throw new FormatException($"无效的十六进制字节: {cleaned.Substring(i * 2, 2)}");
            }
        }
        return bytes;
    }

    private static bool MatchNaive(NaiveCanFrame frame, FrameQuery query)
    {
        if (query.Id is uint id)
        {
            string target = id.ToString("X", CultureInfo.InvariantCulture);
            string actual = frame.Id.TrimEnd('x', 'X');
            if (!actual.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        if (query.Channel is byte channel)
        {
            if (!byte.TryParse(frame.Channel, out byte actualChannel) || actualChannel != channel)
            {
                return false;
            }
        }
        if (query.IsTx is bool isTx)
        {
            bool frameIsTx = frame.Direction.StartsWith("T", StringComparison.OrdinalIgnoreCase);
            if (frameIsTx != isTx)
            {
                return false;
            }
        }
        if (query.PayloadContains is { Length: > 0 } payload)
        {
            string text = AschFormat.FormatData(payload);
            if (!frame.Data.Contains(text, StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (query.FromUs is long from && frame.TimestampUs < from)
        {
            return false;
        }
        if (query.ToUs is long to && frame.TimestampUs > to)
        {
            return false;
        }
        return true;
    }

    private void ShowDataGrid()
    {
        SelfDrawnHost.Visibility = Visibility.Collapsed;
        FrameGrid.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 切换到自绘模式。滚动条范围依赖控件实际高度，
    /// 所以等布局完成（Loaded 优先级）后再同步，否则按 0 行计算。
    /// </summary>
    private void ShowCanvas(FrameVirtualList view)
    {
        FrameGrid.Visibility = Visibility.Collapsed;
        SelfDrawnHost.Visibility = Visibility.Visible;
        Canvas.Items = view;
        Canvas.TopRow = 0;
        Canvas.SelectedRow = -1;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncScrollRange));
    }

    /// <summary>
    /// 根据总行数和可见行数更新 ScrollBar 的范围。
    /// Maximum = 总行数 - 可见行数，这样拖到底时最后一行刚好在底部。
    /// </summary>
    private void SyncScrollRange()
    {
        if (_view is null)
        {
            VScroll.Maximum = 0;
            return;
        }

        _syncScroll = true;
        int visible = Math.Max(1, Canvas.VisibleRowCount);
        VScroll.ViewportSize = visible;
        VScroll.LargeChange = Math.Max(1, visible - 1);
        VScroll.SmallChange = 1;
        VScroll.Maximum = Math.Max(0, _view.Count - visible);
        VScroll.Value = Math.Clamp(Canvas.TopRow, VScroll.Minimum, VScroll.Maximum);
        _syncScroll = false;
    }

    /// <summary>自绘控件滚动后同步滚动条；_syncScroll 防止双方互相触发。</summary>
    private void OnCanvasTopRowChanged(object? sender, EventArgs e)
    {
        if (_syncScroll)
        {
            return;
        }
        _syncScroll = true;
        VScroll.Value = Math.Clamp(Canvas.TopRow, VScroll.Minimum, VScroll.Maximum);
        _syncScroll = false;
    }

    /// <summary>拖动/点击滚动条后更新自绘控件的首行。</summary>
    private void OnScrollBarValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncScroll)
        {
            return;
        }
        _syncScroll = true;
        Canvas.TopRow = (int)Math.Round(e.NewValue);
        _syncScroll = false;
    }

    /// <summary>切换忙碌状态：显示进度条、等待光标，并可更新状态文本。</summary>
    private void SetBusy(bool busy, string? message)
    {
        BuildProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BuildProgress.IsIndeterminate = busy;
        if (!busy)
        {
            BuildProgress.Value = 0;
        }
        if (message is not null)
        {
            LoadInfo.Text = message;
        }
        Cursor = busy ? Cursors.Wait : null;
    }

    /// <summary>
    /// 每秒刷新内存/行数统计。使用 GC.GetTotalMemory(false) 避免触发回收，
    /// 用 PrivateMemorySize64 展示进程总量（包含运行时基线，不能直接当数据量看）。
    /// </summary>
    private void UpdateStats()
    {
        if (!IsLoaded)
        {
            return;
        }

        long rows = _view?.Count ?? _naive?.Count ?? 0;
        long managed = GC.GetTotalMemory(false);
        using var process = Process.GetCurrentProcess();
        process.Refresh();

        Stats.Text =
            $"显示行数 {rows:N0} | 索引 {(_index?.IndexBytes ?? 0) / 1048576d:N1} MB | " +
            $"托管堆 {managed / 1048576d:N1} MB | 私有内存 {process.PrivateMemorySize64 / 1048576d:N1} MB | " +
            $"工作集 {process.WorkingSet64 / 1048576d:N1} MB";
    }

    protected override void OnClosed(EventArgs e)
    {
        _statsTimer.Stop();
        _index?.Dispose();
        base.OnClosed(e);
    }
}
