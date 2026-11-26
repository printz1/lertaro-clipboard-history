using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lertaro.PluginSdk;
using Lertaro.PluginSdk.Abstractions.Plugins;
using Lertaro.PluginSdk.Services;
using Lertaro.PluginSdk.Windows;

namespace Lertaro.Plugins.ClipboardHistory;

/// <summary>
/// 剪贴板历史面板。设计参照市面主流工具（Ditto / CopyQ / ClipClip / Win+V）的共识做法：
///
/// 1. 瞬态优先：打开即用，不做成"需要打理的窗口"（ClipClip 就是因为把用户拽进管理界面而被批评）；
/// 2. 键盘唯一路径：打开后直接打字就过滤、方向键选、Enter 粘贴，全程不碰鼠标；
/// 3. Enter 之后把焦点还给用户原来所在的窗口 —— 少一次手动切换，这是"实用"的关键；
/// 4. 时间分组（今天/昨天/本周/更早）+ 相对时间（刚刚 / 5 分钟前），不用读时间戳；
/// 5. 类型筛选 chips 立在顶部，文件与图片接入后自动生效；
/// 6. 常驻快捷键提示，降低学习成本。
/// </summary>
internal static class ClipboardPanel
{
    private const int MaxRows = 150;

    /// <summary>输入去抖：快速打字时合并刷新，避免每次击键都重建整个列表。</summary>
    private const int RefreshDebounceMs = 90;

    private static PluginWindow? _window;
    private static ListBox? _list;

    /// <summary>
    /// 顶部筛选 chip 那一行的容器。**直接持有引用**，不要靠"遍历窗口内容树"去找它：
    /// 那条路径依赖宿主 PluginWindow 怎么包 Content，宿主一变就静默失败，
    /// 结果就是 ★收藏 / ☐待办 两个 chip 永远建不出来（v0.12.0 实测踩过）。
    /// </summary>
    private static Panel? _chipsRow;
    private static TextBox? _search;
    private static TextBlock? _watermark;
    private static TextBlock? _hint;
    private static IntPtr _previousForeground;
    private static ClipType _typeFilter = ClipType.All;

    /// <summary>当前空间：历史 / 收藏 / 队列。←→ 切换，打开面板时恢复上次所在的空间。</summary>
    private static PanelSpace _space = PanelSpace.History;

    /// <summary>
    /// 是否处于"浏览"状态（用过 ↑↓/jk 或点过行）。空格预览只在浏览态接管，
    /// 保证在搜索框里正常打空格 —— 多关键词检索依赖空格，不能被预览键吃掉。
    /// </summary>
    private static bool _browsing;

    /// <summary>当前检索关键词（供行内高亮用）。空 = 无高亮。</summary>
    private static IReadOnlyList<string> _highlightTokens = [];

    /// <summary>
    /// 匹配条数已顶到 <see cref="MaxRows"/>：底部提示要告诉用户"还能继续缩小范围"，
    /// 否则搜常见词时会以为一共就这么多。
    /// </summary>
    private static bool _hasMore;

    /// <summary>
    /// 本次刷新还允许回取几次全文做远端摘要。UI 线程上的全文 IndexOf 有代价，
    /// 长文本历史里若每行都探测，打字去抖后会有可感卡顿 —— 给个上限，超出的行保留原文预览。
    /// </summary>
    private static int _snippetBudget;

    private const int SnippetBudgetPerRefresh = 40;

    private static System.Windows.Threading.DispatcherTimer? _refreshTimer;
    /// <summary>时间选择弹窗复用的主题画刷（与面板同一套采样值）。</summary>
    internal static Brush ThemeSurface => _themeSurface ?? SystemColors.WindowBrush;

    internal static Brush ThemeBorder => _themeBorderBrush ?? SystemColors.ControlDarkBrush;

    internal static Brush ThemeText => _themeText ?? SystemColors.ControlTextBrush;

    internal static Brush ThemeHover => _themeHover ?? Brushes.Transparent;

    internal static Brush ThemeSelected => _themeSelected ?? Brushes.Transparent;

    internal static Brush ThemeAccent => _accentBrush;

    private static bool _rebuilding;

    private static Brush _accentBrush = Brushes.Transparent;
    private static ListBoxItem? _highlighted;

    private static Popup? _flyout;
    private static ListBoxItem? _flyoutItem;
    private static ContextMenu? _flyoutMenu;
    /// <summary>当前浮窗是否由"按住空格"打开（松开空格要关掉它）。</summary>
    private static bool _quickLook;
    private static System.Windows.Threading.DispatcherTimer? _flyoutCloseTimer;
    private static System.Windows.Threading.DispatcherTimer? _flyoutOpenTimer;
    private static ListBoxItem? _openPendingItem;
    private static ClipboardIndexEntry? _openPendingEntry;
    private static ClipboardStore? _openPendingStore;
    private static NativeMethods.POINT _cursorAtEnter;

    private static ComboBox? _sourceCombo;
    private static string? _sourceFilter;
    private static string _sourceSignature = string.Empty;
    private static bool _suppressComboEvents;
    private static Button? _closeButton;
    private static Popup? _newEntryPopup;

    private static DateTime? _timeFilterFrom;
    private static DateTime? _timeFilterTo;
    private static string? _timeFilterLabel;
    private static readonly List<TimelineRow> _timelineRows = [];
    private static int _timelineHighlight = -1;

    /// <summary>时间线里的一行：既用于渲染，也用于键盘导航（↑↓ + Enter）。</summary>
    private sealed record TimelineRow(Border Row, DateTime? From, DateTime? To, string Label);

    private static Popup? _timelinePopup;
    private static ListBoxItem? _timelineHeader;
    private static Brush? _themeSurface;
    private static Brush? _themeBorderBrush;
    private static Brush? _themeText;
    private static Brush? _themeHover;
    private static Brush? _themeSelected;
    private const string TimeHeaderTag = "cb-time-header";
    private static bool _copyBusy;

    /// <summary>缩略图缓存：id → 解码好的 44px 位图（Freeze 过，跨线程安全）。</summary>
    private static readonly Dictionary<long, BitmapSource> Thumbs = [];

    /// <summary>并发 2 路解码：避免打开面板瞬间 150 张图同时挤进 WIC。</summary>
    private static readonly SemaphoreSlim ThumbGate = new(2, 2);

    /// <summary>上一次渲染的结果签名：内容没变就不重建视觉树。</summary>
    private static string _lastSignature = string.Empty;

    private static readonly List<Row> Rows = [];

    private enum ClipType
    {
        All,
        Text,
        File,
        Image
    }

    /// <summary>面板的三个空间。它们是平级的工作区，不是筛选条件。</summary>
    private enum PanelSpace
    {
        History,
        Favorites,
        Queue
    }

    private sealed class Row
    {
        internal ClipboardIndexEntry Entry = null!;
        internal ListBoxItem Container = null!;
        internal Image? Thumbnail;
    }

    /// <summary>打开面板；已经打开则关闭（Win+V 式开关）。</summary>
    internal static void Toggle()
    {
        try
        {
            // 宿主 App 进程用宿主 UI 线程；hook 进程（无 Application.Current）
            // 用插件自管的 STA UI 线程 —— 5.8 起热键都落在 hook 进程，
            // 再退回宿主搜索窗面板就永远弹不出来了
            var ui = Application.Current?.Dispatcher ?? ClipboardUi.EnsureStarted();
            if (ui is null)
            {
                ClipboardListener.Log("no usable dispatcher for panel, falling back to search window", LogLevel.Warn);
                FallBackToSearchWindow();
                return;
            }

            if (!ui.CheckAccess())
            {
                ui.BeginInvoke(new Action(Toggle));
                return;
            }

            if (_window is not null)
            {
                _window.Close();
                return;
            }

            ShowPanel();
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("panel toggle failed: " + ex, LogLevel.Error);
        }
    }

    private static void FallBackToSearchWindow()
    {
        var keywords = ClipboardSettings.Current.TriggerKeywords;
        var keyword = keywords.Count > 0 ? keywords[0] : "cb";

        SearchWindowService.ShowWindow(keyword);

        try
        {
            SearchQueryService.ChangeQuery(keyword);
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("could not move caret to end of query: " + ex.Message, LogLevel.Debug);
        }

        SearchWindowService.FocusQueryTextBox();
    }

    private static void ShowPanel()
    {
        var store = ClipboardHistoryPlugin.Store;
        if (store is null)
        {
            return;
        }

        // 双进程数据兜底：捕获可能发生在另一个进程（5.8 起 hook 进程持有监听器，
        // 面板却可能由 App 进程打开，反之亦然），打开前把磁盘快照里的新条目并进来。
        // 已存在的指纹直接跳过，代价是一次 ~100KB 的 JSON 读取，可忽略。
        try
        {
            var merged = store.MergeFromDisk(
                Path.Combine(ClipboardSettings.SettingsDirectory, "history.json"),
                Path.Combine(ClipboardSettings.SettingsDirectory, "marks.json"));
            if (merged > 0)
            {
                ClipboardListener.Log("panel open merged " + merged + " entries from disk snapshot", LogLevel.Info);
            }
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("panel open merge failed: " + ex.Message, LogLevel.Warn);
        }

        // 记住用户按热键时所在的窗口，复制完把焦点还回去
        try
        {
            _previousForeground = NativeMethods.GetForegroundWindow();
        }
        catch
        {
            _previousForeground = IntPtr.Zero;
        }

        var isDark = IsDarkTheme();
        var accent = isDark
            ? Color.FromRgb(0x5D, 0xCA, 0xA5)
            : Color.FromRgb(0x0F, 0x6E, 0x56);

        _accentBrush = new SolidColorBrush(accent);
        _accentBrush.Freeze();
        _highlighted = null;
        _lastSignature = string.Empty;
        _sourceFilter = null;
        _sourceSignature = string.Empty;
        _browsing = false;
        _highlightTokens = [];

        // 恢复上次所在的空间（历史/收藏/队列）：收藏是长期存放的地方，
        // 每次打开都退回"历史"会让它很难用上。类型与时间筛选仍然重置，避免"东西不见了"。
        _space = (PanelSpace)Math.Clamp(ClipboardSettings.Current.LastSpace, 0, 2);
        _typeFilter = ClipType.All;
        _timeFilterFrom = null;
        _timeFilterTo = null;
        _timeFilterLabel = null;

        var root = new DockPanel { LastChildFill = true };

        // ---- 顶部：搜索框 + 来源下拉 + 类型筛选 ----
        var header = new StackPanel { Margin = new Thickness(12, 12, 12, 6) };

        var searchRow = new Grid();
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchHost = new Grid();
        _search = new TextBox
        {
            FontSize = 14,
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1)
        };

        _watermark = new TextBlock
        {
            Text = "输入即过滤；空格分隔多个关键词（AND）",
            FontSize = 14,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.45,
            IsHitTestVisible = false
        };

        _search.TextChanged += (_, _) =>
        {
            // 一旦开始打字就退出浏览态：空格恢复成普通字符，←→ 恢复成光标移动
            _browsing = false;
            UpdateWatermark();
            ScheduleRefresh(store);
        };

        searchHost.Children.Add(_search);
        searchHost.Children.Add(_watermark);
        Grid.SetColumn(searchHost, 0);
        searchRow.Children.Add(searchHost);

        // 来源下拉筛选器：列出历史里出现过的应用，与关键词/类型筛选叠加
        _sourceCombo = new ComboBox
        {
            Width = 150,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };

        _sourceCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressComboEvents)
            {
                return;
            }

            _sourceFilter = _sourceCombo.SelectedIndex > 0 ? _sourceCombo.SelectedItem as string : null;
            Refresh(store);
        };

        Grid.SetColumn(_sourceCombo, 1);
        searchRow.Children.Add(_sourceCombo);
        header.Children.Add(searchRow);

        // 用 WrapPanel：窗口只有 780 宽，空间 + 类型 + 时间三组 chip 在一起必然撑爆一行，
        // 换行比"截断/挤成两个像素"体面。chips 由 RebuildChips 统一重建。
        var chips = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0)
        };

        _chipsRow = chips;
        header.Children.Add(chips);

        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // ---- 底部提示：放进 Footer 与关闭按钮同一行（提示居中收紧、按钮靠右）----
        // Footer 是横向 StackPanel：给提示固定宽度 + TextAlignment.Center 实现视觉居中
        _hint = new TextBlock
        {
            FontSize = 12,
            Width = 612,
            Margin = new Thickness(12, 0, 12, 0),
            TextAlignment = TextAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.65,
            Text = "↑↓/jk 选择 · Enter 粘贴 · ←→ 切换历史/收藏/队列 · Ctrl+F 收藏 · Ctrl+Q 入队 · Ctrl+N 新建 · Del 删除"
        };

        // ---- 中部：列表（行高固定两行；全文走悬停浮窗，业内通行的 Ditto/CopyQ 模式）----
        _list = new ListBox
        {
            Margin = new Thickness(12, 0, 12, 0),
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        _list.SelectionChanged += (_, _) =>
        {
            UpdateAccents();
            CloseFlyout();
        };
        _list.MouseDoubleClick += (_, _) => CopySelected(store);

        root.Children.Add(_list);

        var window = new PluginWindow("剪贴板历史", 780, 560, PluginWindowMode.Dialog)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        window.ContentHostControl.Content = root;

        window.PreviewKeyDown += (_, e) =>
        {
            var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

            switch (e.Key)
            {
                case Key.Escape when _newEntryPopup is { IsOpen: true }:
                    CloseNewEntryPopup();
                    e.Handled = true;
                    break;

                case Key.Escape when _timelinePopup is { IsOpen: true }:
                    CloseTimeline();
                    e.Handled = true;
                    break;

                case Key.Escape when _flyout is not null:
                    CloseFlyout();
                    e.Handled = true;
                    break;

                case Key.Escape:
                    window.Close();
                    e.Handled = true;
                    break;

                case Key.Enter when _timelinePopup is { IsOpen: true }:
                    ActivateTimelineHighlight(store);
                    e.Handled = true;
                    break;

                case Key.Enter:
                    PasteSelected(store);
                    e.Handled = true;
                    break;

                // 按住空格快速预览（松开即关）。只在浏览态生效：一旦在搜索框里打字，
                // _browsing 立刻复位，空格恢复成普通字符 —— 多关键词检索依赖空格。
                case Key.Space when _browsing && !e.IsRepeat:
                    ShowQuickLook(store);
                    e.Handled = true;
                    break;

                // 时间线打开时方向键用于在区间里选择
                case Key.Down when _timelinePopup is { IsOpen: true }:
                    MoveTimelineHighlight(1);
                    e.Handled = true;
                    break;

                case Key.Up when _timelinePopup is { IsOpen: true }:
                    MoveTimelineHighlight(-1);
                    e.Handled = true;
                    break;

                // ←→ 切空间、j/k 漫游都只在浏览态接管，否则会抢走搜索框里的光标移动与字符输入
                case Key.Left when _browsing:
                    SwitchSpace(-1, store);
                    e.Handled = true;
                    break;

                case Key.Right when _browsing:
                    SwitchSpace(1, store);
                    e.Handled = true;
                    break;

                // 焦点在搜索框里也要能用方向键选，所以在这一层拦。
                // j/k **必须**跟 ↑↓ 一起受 _browsing 门控：PreviewKeyDown 置 Handled 后字符
                // 就进不了 TextBox，不门控的话搜索框里根本打不出 j 和 k（"jdk"、"kafka" 搜不了）。
                case Key.Down:
                    _browsing = true;
                    MoveSelection(1);
                    UpdateHint(store);
                    e.Handled = true;
                    break;

                case Key.J when !ctrl && _browsing:
                    MoveSelection(1);
                    UpdateHint(store);
                    e.Handled = true;
                    break;

                case Key.Up:
                    _browsing = true;
                    MoveSelection(-1);
                    UpdateHint(store);
                    e.Handled = true;
                    break;

                case Key.K when !ctrl && _browsing:
                    MoveSelection(-1);
                    UpdateHint(store);
                    e.Handled = true;
                    break;

                case Key.F when ctrl:
                    ToggleFavorite(store);
                    e.Handled = true;
                    break;

                case Key.Q when ctrl:
                    EnqueueSelected(store);
                    e.Handled = true;
                    break;

                case Key.N when ctrl:
                    OpenNewEntryPopup(store);
                    e.Handled = true;
                    break;

                case Key.Delete when ctrl:
                    DeleteSelected(store);
                    e.Handled = true;
                    break;

                // 手滑删错不用重开面板：撤销最近一次删除（单层）。
                // 搜索框里已经打了字时 Ctrl+Z 归文本框（撤销输入），不能抢；
                // 搜索框为空时焦点多半就在框里，此时 Ctrl+Z 用来撤销删除才符合直觉。
                case Key.Z when ctrl && (_search is null
                    || !_search.IsKeyboardFocusWithin
                    || _search.Text.Length == 0):
                    UndoDelete(store);
                    e.Handled = true;
                    break;
            }
        };

        // 松开空格即关预览：这正是"按住看一眼"的手感，不需要再去点别处
        window.PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Space && _quickLook)
            {
                CloseFlyout();
                e.Handled = true;
            }
        };

        // 点击时间线/时间选择器以外的地方时收起它们（点分组头本身交给它自己做开关）
        window.PreviewMouseLeftButtonDown += (_, e) =>
        {
            var source = e.OriginalSource as DependencyObject;
            var inTimeHeader = false;
            for (var node = source; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
            {
                if (node is Border { Tag: string tag } && tag == TimeHeaderTag)
                {
                    inTimeHeader = true;
                    break;
                }
            }

            if (_timelinePopup is { IsOpen: true } && !inTimeHeader)
            {
                CloseTimeline();
            }

            // 弹出层点外面即收起
            if (!inTimeHeader)
            {
                CloseNewEntryPopup();
            }
        };

        window.Closed += (_, _) =>
        {
            _refreshTimer?.Stop();
            _refreshTimer = null;

            _window = null;
            _list = null;
            _chipsRow = null;
            _search = null;
            _watermark = null;
            _hint = null;
            _sourceCombo = null;
            _sourceFilter = null;
            _browsing = false;
            _highlightTokens = [];
            CloseNewEntryPopup();
            _highlighted = null;
            Rows.Clear();
            Thumbs.Clear();
            CloseFlyout();
            CloseTimeline();

            // 记住停留的空间：下次打开直接回到收藏或队列
            ClipboardSettings.Current.RememberSpace((int)_space);
            ClipboardListener.Log("panel closed (space=" + _space + ")", LogLevel.Debug);
        };

        var closeButton = new Button
        {
            Content = "关闭 (Esc)",
            MinWidth = 100,
            Margin = new Thickness(6, 0, 4, 0)
        };

        _closeButton = closeButton;
        closeButton.Click += (_, _) => window.Close();

        // 提示条与关闭按钮同行；日志记录 Footer 实际面板类型，便于针对性调整布局
        window.Footer.Children.Insert(0, _hint);
        window.Footer.Children.Add(closeButton);
        ClipboardListener.Log("footer panel type: " + window.Footer.GetType().Name, LogLevel.Debug);

        _window = window;
        RebuildChips(store, accent);
        Refresh(store);
        window.Show();

        _search.Focus();
        UpdateWatermark();

        // 来源下拉的主题要等宿主把搜索框画出来之后才能采样
        _window.Dispatcher.BeginInvoke(new Action(ApplySourceComboTheme), System.Windows.Threading.DispatcherPriority.Loaded);

        // 默认来源强制回到"全部来源"（显式兜底，不依赖重建路径）
        _suppressComboEvents = true;
        try
        {
            if (_sourceCombo is not null)
            {
                _sourceCombo.SelectedIndex = 0;
            }
        }
        finally
        {
            _suppressComboEvents = false;
        }

        ClipboardListener.Log("panel shown, previous foreground captured", LogLevel.Debug);
    }

    /// <summary>
    /// 空间切换 chip（历史 / 收藏 / 队列）。视觉上比类型筛选重一档：
    /// 它是"换个工作区"，不是"筛一下"—— 两者混在一起会让人以为收藏只是个筛选条件。
    /// </summary>
    private static UIElement MakeSpaceChip(string label, PanelSpace space, ClipboardStore store, Color accent)
    {
        var active = _space == space;

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = active ? new SolidColorBrush(accent) : _themeText ?? SystemColors.ControlTextBrush,
            Opacity = active ? 1.0 : 0.72
        };

        var chip = new Border
        {
            Child = text,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = active
                ? new SolidColorBrush(accent)
                : _themeBorderBrush ?? SystemColors.ControlLightBrush,
            Background = active
                ? new SolidColorBrush(Color.FromArgb(24, accent.R, accent.G, accent.B))
                : Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SetSpace(space, store);
        };

        return chip;
    }

    /// <summary>类型筛选 chip。</summary>
    private static UIElement MakeChip(string label, ClipType type, ClipboardStore store, Color accent)
    {
        var active = _typeFilter == type && _space != PanelSpace.Queue;
        var enabled = _space != PanelSpace.Queue;

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = active ? new SolidColorBrush(accent) : _themeText ?? SystemColors.ControlTextBrush,
            Opacity = enabled ? 1.0 : 0.35
        };

        var chip = new Border
        {
            Child = text,
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 4, 0),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = active ? new SolidColorBrush(accent) : Brushes.Transparent,
            Background = active
                ? new SolidColorBrush(Color.FromArgb(22, accent.R, accent.G, accent.B))
                : Brushes.Transparent,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled
        };

        // 类型筛选在"收藏"空间照样生效（可以只看"图片收藏"）
        chip.MouseLeftButtonUp += (_, _) =>
        {
            _typeFilter = type;
            _browsing = false;
            RebuildChips(store, accent);
            Refresh(store);
        };

        return chip;
    }

    /// <summary>时间快选 chip：与分组头弹出的时间线共用同一套区间，再点一次取消。</summary>
    private static UIElement MakeTimeChip(string label, DateTime from, DateTime to, ClipboardStore store, Color accent)
    {
        var active = IsCurrentFilter(from, to) && _space != PanelSpace.Queue;
        var enabled = _space != PanelSpace.Queue;
        var textBrush = _themeText ?? SystemColors.ControlTextBrush;

        var chip = new Border
        {
            Child = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = active ? new SolidColorBrush(accent) : textBrush,
                Opacity = enabled ? 1.0 : 0.35
            },
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(0, 0, 4, 0),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = active ? new SolidColorBrush(accent) : Brushes.Transparent,
            Background = active
                ? new SolidColorBrush(Color.FromArgb(22, accent.R, accent.G, accent.B))
                : Brushes.Transparent,
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow,
            IsEnabled = enabled
        };

        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ApplyTimeFilter(from, to, label, store);
            RebuildChips(store, accent);
        };

        return chip;
    }

    /// <summary>有任一筛选条件时出现的"清除"chip：一键回到全部/全部时间/全部来源。</summary>
    private static UIElement MakeClearChip(ClipboardStore store, Color accent)
    {
        var chip = new Border
        {
            Child = new TextBlock
            {
                Text = "清除筛选 ×",
                FontSize = 12,
                Foreground = _themeText ?? SystemColors.ControlTextBrush,
                Opacity = 0.7
            },
            Padding = new Thickness(9, 4, 9, 4),
            Margin = new Thickness(6, 0, 0, 0),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlLightBrush,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand
        };

        chip.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ResetFilters(store, accent);
        };

        return chip;
    }

    /// <summary>清除类型 / 时间 / 来源三类筛选。搜索框里的关键词保留 —— 那是用户自己打的字。</summary>
    private static void ResetFilters(ClipboardStore store, Color accent)
    {
        _typeFilter = ClipType.All;
        _timeFilterFrom = null;
        _timeFilterTo = null;
        _timeFilterLabel = null;
        _sourceFilter = null;

        if (_sourceCombo is not null && _sourceCombo.SelectedIndex != 0)
        {
            _sourceCombo.SelectedIndex = 0;
        }

        _browsing = false;
        RebuildChips(store, accent);
        Refresh(store);
    }

    /// <summary>当前是否有筛选条件（决定要不要显示"清除"chip）。</summary>
    private static bool HasNarrowing =>
        _typeFilter != ClipType.All || _timeFilterFrom is not null || !string.IsNullOrEmpty(_sourceFilter);

    private static void RebuildChips(ClipboardStore store, Color accent)
    {
        var chips = _chipsRow;
        if (chips is null)
        {
            return;
        }

        chips.Children.Clear();

        // 左半：空间
        chips.Children.Add(MakeSpaceChip(ChipLabel("历史", store.Count), PanelSpace.History, store, accent));
        chips.Children.Add(MakeSpaceChip(ChipLabel("★ 收藏", store.FavoriteCount), PanelSpace.Favorites, store, accent));
        chips.Children.Add(MakeSpaceChip(ChipLabel("队列", ClipboardPasteQueue.Count), PanelSpace.Queue, store, accent));

        // 分隔：右侧是筛选，只在历史/收藏里有效
        chips.Children.Add(MakeChipSeparator());

        foreach (var (label, type) in new[]
        {
            ("全部", ClipType.All),
            ("文本", ClipType.Text),
            ("文件", ClipType.File),
            ("图片", ClipType.Image)
        })
        {
            chips.Children.Add(MakeChip(label, type, store, accent));
        }

        // 时间快选：以前只能点分组头再弹时间线，藏得太深；常用区间直接摆出来。
        var today = DateTime.Today;
        chips.Children.Add(MakeChipSeparator());
        chips.Children.Add(MakeTimeChip("今天", today, today, store, accent));
        chips.Children.Add(MakeTimeChip("近 7 天", today.AddDays(-6), today, store, accent));
        chips.Children.Add(MakeTimeChip("本月", new DateTime(today.Year, today.Month, 1), today, store, accent));

        // 队列空间不吃筛选条件，就别在那里摆一个"清除筛选"
        if (_space != PanelSpace.Queue && HasNarrowing)
        {
            chips.Children.Add(MakeClearChip(store, accent));
        }
    }

    private static UIElement MakeChipSeparator() => new Border
    {
        Width = 1,
        Margin = new Thickness(6, 4, 10, 4),
        Background = _themeBorderBrush ?? SystemColors.ControlLightBrush
    };

    private static string ChipLabel(string label, int count) => count > 0 ? label + " " + count : label;

    /// <summary>切到指定空间。重置浏览态，避免 ←→ 之后空格还在预览。</summary>
    private static void SetSpace(PanelSpace space, ClipboardStore store)
    {
        if (_space == space)
        {
            return;
        }

        _space = space;
        _browsing = false;
        CloseFlyout();
        CloseTimeline();

        RebuildChips(store, GetAccentColor());
        Refresh(store);

        if (_search is not null)
        {
            _search.Focus();
        }
    }

    /// <summary>←→ 在三个空间之间循环。</summary>
    private static void SwitchSpace(int delta, ClipboardStore store)
    {
        var count = 3;
        var next = ((int)_space + delta % count + count) % count;
        SetSpace((PanelSpace)next, store);
    }

    private static Color GetAccentColor() => IsDarkTheme()
        ? Color.FromRgb(0x5D, 0xCA, 0xA5)
        : Color.FromRgb(0x0F, 0x6E, 0x56);

    /// <summary>
    /// 去抖刷新：打字时只记一次待办，停手 RefreshDebounceMs 之后才真正重建列表。
    /// 重建一行要 5 个 WPF 元素，150 行就是 750 个 —— 每次击键都做会明显发涩。
    /// </summary>
    private static void ScheduleRefresh(ClipboardStore store)
    {
        if (_refreshTimer is null)
        {
            _refreshTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(RefreshDebounceMs)
            };

            _refreshTimer.Tick += (_, _) =>
            {
                _refreshTimer?.Stop();
                Refresh(store);
            };
        }

        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    private static void Refresh(ClipboardStore store)
    {
        if (_list is null)
        {
            return;
        }

        // 直接调用（收藏 / 删除 / 打字后立刻回车）时取消挂起的去抖刷新，避免同一结果重建两次
        _refreshTimer?.Stop();

        FillSourceCombo(store);

        // 队列是独立工作区：内容来自内存队列，不参与搜索与筛选
        if (_space == PanelSpace.Queue)
        {
            RefreshQueue(store);
            return;
        }

        if (_search is not null)
        {
            _search.IsEnabled = true;
        }

        if (_sourceCombo is not null)
        {
            _sourceCombo.IsEnabled = true;
        }

        var filter = _search?.Text?.Trim() ?? string.Empty;
        if (_sourceFilter is not null)
        {
            // 可视化来源筛选：复用 from: 记号语法，与文本关键词自然叠加
            filter = filter.Length > 0 ? filter + " from:" + _sourceFilter : "from:" + _sourceFilter;
        }

        // 高亮关键词与检索用同一份解析结果，避免"搜到了却没高亮"
        _highlightTokens = ClipboardSearchQuery.Parse(filter).Keywords;

        // 多取一条用来判断"是否还有更多"：命中数量不封顶时用户无从得知被截断
        var matched = store.Search(filter.Length == 0 ? null : filter, MaxRows + 1, IsMatch);
        _hasMore = matched.Count > MaxRows;
        if (_hasMore)
        {
            matched = new List<ClipboardIndexEntry>(matched.Take(MaxRows));
        }

        var visibleEntries = new List<ClipboardIndexEntry>();
        var signature = new StringBuilder(512);
        var visible = 0;
        var favoritesView = _space == PanelSpace.Favorites;

        // 一次遍历同时完成：类型过滤、渲染签名、收集可见条目。
        // 签名与上次一致就不动视觉树（输错又删掉等场景），整棵子树重建就此免掉。
        foreach (var entry in matched)
        {
            if (favoritesView && !entry.IsFavorite)
            {
                continue;
            }

            // 类型筛选在两个空间都生效（可以只看"图片收藏"）
            if (!PassesTypeFilter(entry))
            {
                continue;
            }

            // 时间筛选在两空间都生效。区间两端都按"天"归一化：
            // 快选传进来的是日期（今天=当天 00:00），不补到当天末尾的话
            // `CreatedAt > to` 会把今天 0 点之后复制的内容全判掉 —— "今天"永远筛出空结果。
            if (_timeFilterFrom is not null)
            {
                var fromDay = _timeFilterFrom.Value.Date;
                var toDay = _timeFilterTo is { } t ? t.Date.AddDays(1).AddTicks(-1) : DateTime.MaxValue;
                if (entry.CreatedAt < fromDay || entry.CreatedAt > toDay)
                {
                    continue;
                }
            }

            visible++;

            // 签名带上收藏位：只改标记时列表顺序可能没变，
            // 不带标记位就会因为"签名没变"跳过重建，行首的 ★ 要等下一次刷新才出现
            signature.Append(entry.Id).Append(entry.IsFavorite ? 'F' : '-').Append(',');
            visibleEntries.Add(entry);
        }

        signature.Append('|').Append((int)_space).Append('|').Append(visible).Append('|').Append(store.FavoriteCount);
        signature.Append('|').Append(_timeFilterFrom?.Ticks ?? 0).Append('-').Append(_timeFilterTo?.Ticks ?? 0);

        // 搜索词必须进签名：命中 id 列表不变而关键词变了（删一个词 / 常见词顶到 150 条上限）
        // 时，签名相同就会跳过整树重建 —— 结果是行没有高亮，或者残留上一个关键词的高亮。
        // 类型筛选同理：换 chip 后可见集合可能恰好一样，但空状态文案与行内容要跟着变。
        signature.Append('|').Append(filter).Append('|').Append((int)_typeFilter);
        var sign = signature.ToString();

        if (sign == _lastSignature && _list.Items.Count > 0)
        {
            UpdateHint(store, visible);
            return;
        }

        _lastSignature = sign;
        _snippetBudget = SnippetBudgetPerRefresh;

        _rebuilding = true;
        try
        {
            _list.Items.Clear();
            Rows.Clear();
            _highlighted = null;

            if (favoritesView)
            {
                if (visibleEntries.Count > 0)
                {
                    _list.Items.Add(MakeGroupHeader("收藏", visibleEntries.Count, store, clickable: false));
                    foreach (var entry in visibleEntries)
                    {
                        AddRow(entry, store);
                    }
                }
                else
                {
                    _list.Items.Add(store.FavoriteCount == 0
                        ? MakeEmptyHint("还没有收藏", "在历史里选中条目按 Ctrl+F 收藏，或按 Ctrl+N 直接新建一条")
                        : MakeEmptyHint("当前筛选下没有收藏", "收藏里没有符合这个类型或关键词的条目，放宽条件再试"));
                }
            }
            else
            {
                // 收藏不再单独成组置顶：它只是行首的一个 ★，条目仍留在时间轴原位。
                // 需要"只看收藏"时切到收藏空间（←→），这才是收藏该有的入口 ——
                // 早先"收藏组置顶 + 时间轴再出现一次"会让同一条记录在历史里出现两行，
                // 而且一收藏就跳走，历史顺序被收藏动作改写了。
                var groupCounts = new Dictionary<string, int>();
                foreach (var entry in visibleEntries)
                {
                    var label = GroupLabel(entry.CreatedAt);
                    groupCounts[label] = groupCounts.TryGetValue(label, out var n) ? n + 1 : 1;
                }

                string? currentGroup = null;
                foreach (var entry in visibleEntries)
                {
                    var group = GroupLabel(entry.CreatedAt);
                    if (group != currentGroup)
                    {
                        currentGroup = group;
                        _list.Items.Add(MakeGroupHeader(group, groupCounts.TryGetValue(group, out var c) ? c : 0, store, clickable: true));
                    }

                    AddRow(entry, store);
                }

                if (visibleEntries.Count == 0)
                {
                    // 空结果的三种原因要分开说：条件不同，下一步动作也不同
                    var timeNarrowed = _timeFilterFrom is not null;
                    _list.Items.Add(MakeEmptyHint(
                        filter.Length > 0 ? "没有匹配的记录"
                            : timeNarrowed ? "这个时间范围内没有记录"
                            : _typeFilter != ClipType.All ? "这个类型下没有记录"
                            : "历史还是空的",
                        filter.Length > 0
                            ? "多个关键词用空格分隔；退格可以逐步放宽条件"
                            : timeNarrowed || _typeFilter != ClipType.All
                                ? "点右侧的「清除筛选 ×」回到全部"
                                : "复制点什么就会出现在这里"));
                }
            }

            if (Rows.Count > 0)
            {
                _list.SelectedItem = Rows[0].Container;
            }
        }
        finally
        {
            _rebuilding = false;
        }

        UpdateAccents();
        UpdateHint(store, visible);
    }

    /// <summary>
    /// 队列空间。条目持有内容快照，所以不查历史、不参与搜索。
    /// 顺序按"接下来会取出的顺序"显示：FIFO 正序、LIFO 倒序。
    /// </summary>
    private static void RefreshQueue(ClipboardStore store)
    {
        if (_list is null)
        {
            return;
        }

        // 队列没有可检索的正文，搜索框与来源筛选在这里是无效控件，直接置灰
        if (_search is not null)
        {
            _search.IsEnabled = false;
        }

        if (_sourceCombo is not null)
        {
            _sourceCombo.IsEnabled = false;
        }

        var items = ClipboardPasteQueue.Snapshot();
        var ordered = ClipboardPasteQueue.Lifo ? Enumerable.Reverse(items).ToList() : items.ToList();

        var signature = new StringBuilder(128);
        signature.Append("Q|").Append(ClipboardPasteQueue.Lifo ? 'L' : 'F').Append('|').Append(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            signature.Append('|').Append(i).Append(':').Append(item.EnqueuedAt.Ticks).Append(':').Append(item.Preview);
        }

        var sign = signature.ToString();
        if (sign == _lastSignature && _list.Items.Count > 0)
        {
            UpdateHint(store, ordered.Count);
            return;
        }

        _lastSignature = sign;

        _rebuilding = true;
        try
        {
            _list.Items.Clear();
            Rows.Clear();
            _highlighted = null;

            if (ordered.Count == 0)
            {
                _list.Items.Add(MakeEmptyHint(
                    "队列是空的",
                    "在历史里选中条目按 Ctrl+Q 加入；回到这里按 Enter 逐条取出粘贴"));
            }
            else
            {
                var mode = ClipboardPasteQueue.Lifo ? "后入先出" : "先入先出";
                _list.Items.Add(MakeGroupHeader("队列 · " + mode + " / 共 " + ordered.Count + " 条", ordered.Count, store, clickable: false));
                foreach (var item in ordered)
                {
                    AddQueueRow(item, store);
                }
            }
        }
        finally
        {
            _rebuilding = false;
        }

        UpdateAccents();
        UpdateHint(store, ordered.Count);
    }

    /// <summary>空状态提示：一句话说明现状 + 一句话说明下一步怎么做。</summary>
    private static ListBoxItem MakeEmptyHint(string title, string detail)
    {
        var stack = new StackPanel
        {
            Margin = new Thickness(4, 18, 4, 8),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Opacity = 0.7,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        });

        stack.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Opacity = 0.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        });

        return new ListBoxItem
        {
            Focusable = false,
            IsEnabled = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = stack
        };
    }

    /// <summary>队列行：两行文本，没有缩略图与高亮 —— 队列只关心顺序和内容摘要。</summary>
    private static void AddQueueRow(ClipboardQueueItem item, ClipboardStore store)
    {
        if (_list is null)
        {
            return;
        }

        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = item.Preview,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        });

        stack.Children.Add(new TextBlock
        {
            Text = item.Subtitle,
            FontSize = 11.5,
            Opacity = 0.6,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        });

        var row = new ListBoxItem
        {
            Content = stack,
            Padding = new Thickness(8, 6, 8, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = item
        };

        row.ContextMenu = BuildQueueMenu(item, store);
        row.MouseDoubleClick += (_, _) => PasteQueueItem(item, store);

        _list.Items.Add(row);
    }

    private static ContextMenu BuildQueueMenu(ClipboardQueueItem item, ClipboardStore store)
    {
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            FontSize = 12.5,
            Background = _themeSurface ?? SystemColors.WindowBrush,
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlDarkBrush,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        };

        menu.Items.Add(NewMenuItem("粘贴这一条", () => PasteQueueItem(item, store)));
        menu.Items.Add(NewMenuItem("从队列移除", () =>
        {
            ClipboardPasteQueue.Remove(item);
            RebuildChips(store, GetAccentColor());
            Refresh(store);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(NewMenuItem(ClipboardPasteQueue.Lifo ? "改为先入先出" : "改为后入先出", () =>
        {
            ClipboardPasteQueue.Lifo = !ClipboardPasteQueue.Lifo;
            Refresh(store);
        }));
        menu.Items.Add(NewMenuItem("清空队列", () =>
        {
            ClipboardPasteQueue.Clear();
            RebuildChips(store, GetAccentColor());
            Refresh(store);
        }));

        return menu;
    }

    /// <summary>
    /// 底部提示：当前空间的条数 + 该空间的关键操作。
    /// visible 传 -1 表示"用当前已渲染的行数"（时间线重开时刷提示用）。
    /// </summary>
    private static void UpdateHint(ClipboardStore store, int visible = -1)
    {
        if (_hint is null)
        {
            return;
        }

        var shown = visible >= 0 ? visible : Rows.Count;
        var searching = !string.IsNullOrEmpty(_search?.Text);

        // 浏览态的键位与打字态完全不同（空格=预览、←→=切空间、j/k=移动），
        // 界面上必须有一处说出来，否则用户不知道为什么按键行为忽然变了。
        var mode = _browsing ? "浏览中 · 空格预览 · ←→ 切空间 · jk/↑↓ 移动 · " : string.Empty;

        _hint.Text = _space switch
        {
            PanelSpace.Queue => ClipboardPasteQueue.Count == 0
                ? "队列为空 · 在历史里选中条目按 Ctrl+Q 加入"
                : "队列 " + ClipboardPasteQueue.Count + " 条 · "
                    + (ClipboardPasteQueue.Lifo ? "后入先出" : "先入先出")
                    + (ClipboardPasteQueue.Count >= ClipboardPasteQueue.Capacity
                        ? " · 已满（再加会挤掉最早的）"
                        : string.Empty)
                    + " · Enter 取出下一条",

            PanelSpace.Favorites => mode
                + (_timeFilterLabel is null ? string.Empty : "已筛选 " + _timeFilterLabel + " · ")
                + "收藏 " + store.FavoriteCount + " 条"
                + (searching ? " · 匹配 " + shown : string.Empty)
                + " · Enter 粘贴 · Ctrl+F 取消收藏",

            _ => mode
                + (_timeFilterLabel is null ? string.Empty : "已筛选 " + _timeFilterLabel + " · ")
                + "显示 " + shown + " / 共 " + store.Count + " 条"
                + (_hasMore && searching ? "（已达上限，继续输入可缩小范围）" : string.Empty)
                + (store.FavoriteCount > 0 ? " · 收藏 " + store.FavoriteCount : string.Empty)
        };
    }

    private static void AddRow(ClipboardIndexEntry entry, ClipboardStore store)
    {
        if (_list is null)
        {
            return;
        }

        var (item, thumbnail) = MakeRow(entry, store);
        _list.Items.Add(item);
        Rows.Add(new Row { Entry = entry, Container = item, Thumbnail = thumbnail });

        if (entry.Kind == ClipboardEntryKind.Image)
        {
            RequestThumbnail(entry);
        }
    }

    private static ListBoxItem MakeGroupHeader(string label, int count, ClipboardStore store, bool clickable)
    {
        var text = new TextBlock
        {
            Text = clickable ? label + " · " + count + "  ▾" : label + " · " + count,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.55,
            Margin = new Thickness(2, 6, 2, 2)
        };

        var item = new ListBoxItem
        {
            Focusable = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        if (!clickable)
        {
            // 静态头（已固定）不需要交互
            item.IsEnabled = false;
            item.Content = text;
            return item;
        }

        // 可点击的时间头必须保持启用 —— v0.8.4 曾把 !clickable 写反，
        // 时间头被禁用后收不到任何鼠标事件，时间线永远弹不出来。
        // 吞掉 ListBoxItem 默认的悬停/选中高亮，视觉交给 border 自己
        item.Resources[SystemColors.HighlightBrushKey] = Brushes.Transparent;
        item.Resources[SystemColors.ControlBrushKey] = Brushes.Transparent;

        // 时间分组头可点击：点开时间线按天筛选。Border 截获点击，避免触发列表选中
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4, 2, 4, 2),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = text,
            Tag = TimeHeaderTag
        };

        border.MouseEnter += (_, _) => border.Background = _themeHover ?? Brushes.Transparent;
        border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        // Down 只拦截不放行：防止冒泡触发列表选中/双击复制并关面板（v0.8.7 的 bug）
        border.MouseLeftButtonDown += (_, e) => e.Handled = true;
        // 切换时间线放在 Up —— Down 会被宿主根拦截，chips 证明 Up 可达
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleTimeline(border, item, store);
        };

        item.Content = border;
        return item;
    }

    /// <summary>时间线：按天列出历史（带条数），点某天只看那天，"全部时间"恢复。</summary>
    private static void ToggleTimeline(Border headerBorder, ListBoxItem headerItem, ClipboardStore store)
    {
        if (_timelinePopup is not null && _timelinePopup.IsOpen && ReferenceEquals(_timelineHeader, headerItem))
        {
            CloseTimeline();
            return;
        }

        OpenTimeline(headerBorder, headerItem, store);
    }

    private static void OpenTimeline(Border headerBorder, ListBoxItem headerItem, ClipboardStore store)
    {
        CloseTimeline();
        CloseFlyout();
        // 清掉可能残留的旧错误提示（比如上一次写回失败留下的），避免误导
        UpdateHint(store);

        var days = new Dictionary<DateTime, int>();
        var oldest = DateTime.Today;
        var maxCount = 1;
        foreach (var entry in store.Snapshot())
        {
            var date = entry.CreatedAt.Date;
            days[date] = days.TryGetValue(date, out var n) ? n + 1 : 1;
            if (date < oldest)
            {
                oldest = date;
            }
        }

        foreach (var n in days.Values)
        {
            if (n > maxCount)
            {
                maxCount = n;
            }
        }

        var today = DateTime.Today;
        var monthStart = new DateTime(today.Year, today.Month, 1);
        var prevMonthStart = monthStart.AddMonths(-1);

        var root = new StackPanel { MinWidth = 240 };

        // ---- 快选区：相对区间，覆盖绝大多数场景，一眼可选 ----
        root.Children.Add(QuickRow("全部时间", null, null, store));
        root.Children.Add(QuickRow("今天", today, today, store));
        root.Children.Add(QuickRow("昨天", today.AddDays(-1), today.AddDays(-1), store));
        root.Children.Add(QuickRow("最近 7 天", today.AddDays(-6), today, store));
        root.Children.Add(QuickRow("最近 30 天", today.AddDays(-29), today, store));
        root.Children.Add(QuickRow("本月", monthStart, today, store));
        root.Children.Add(QuickRow("上月", prevMonthStart, monthStart.AddDays(-1), store));

        root.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(8, 6, 8, 6),
            Background = _themeBorderBrush ?? SystemColors.ControlLightBrush
        });

        // ---- 按天列表，按月分组；条数用条形长度表达，一眼看出哪天剪得多 ----
        string? currentMonth = null;
        foreach (var day in days.Keys.OrderByDescending(d => d))
        {
            var monthLabel = day.Year == today.Year ? day.Month + " 月" : day.Year + " 年 " + day.Month + " 月";
            if (monthLabel != currentMonth)
            {
                currentMonth = monthLabel;
                root.Children.Add(new TextBlock
                {
                    Text = monthLabel,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0.55,
                    Margin = new Thickness(10, 8, 10, 2),
                    Foreground = _themeText ?? SystemColors.ControlTextBrush
                });
            }

            root.Children.Add(DayRow(day, days[day], maxCount, store));
        }

        // ---- 底部：说明时间跨度的由来（保留策略决定，不是界面限制）----
        root.Children.Add(new TextBlock
        {
            Text = "历史最早到 " + oldest.ToString("yyyy-MM-dd")
                + "（保留 " + RetentionLabel() + "，可在设置中调整）",
            FontSize = 11,
            Opacity = 0.5,
            Margin = new Thickness(10, 8, 10, 2),
            TextWrapping = TextWrapping.Wrap
        });

        var viewer = new ScrollViewer
        {
            MaxHeight = 380,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = root
        };

        var host = new Border
        {
            Background = _themeSurface ?? SystemColors.WindowBrush,
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlDarkBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(5),
            Child = viewer
        };

        // StaysOpen=true：不捕获鼠标；关闭由"点击面板其他位置 / Esc / 选中日期"驱动
        _timelinePopup = new Popup
        {
            PlacementTarget = headerItem,
            Placement = PlacementMode.Right,
            HorizontalOffset = 4,
            StaysOpen = true,
            AllowsTransparency = true,
            Child = host
        };

        _timelineHeader = headerItem;
        _timelinePopup.IsOpen = true;
        ClipboardListener.Log("timeline opened: " + days.Count + " day(s)", LogLevel.Debug);
    }

    /// <summary>快选行：相对区间（今天/最近 7 天/本月…），点击即筛选，再点一次取消。</summary>
    private static UIElement QuickRow(string label, DateTime? from, DateTime? to, ClipboardStore store)
    {
        var selected = IsCurrentFilter(from, to);
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(2, 1, 2, 1),
            Background = selected ? _themeSelected ?? Brushes.Transparent : Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = _themeText ?? SystemColors.ControlTextBrush
            }
        };

        AttachTimelineRow(border, from, to, label, store);
        return border;
    }

    /// <summary>某一天的筛选行：日期 + 条形（条数相对长度）+ 条数。</summary>
    private static UIElement DayRow(DateTime day, int count, int maxCount, ClipboardStore store)
    {
        var from = day;
        var to = day.AddDays(1).AddTicks(-1);
        var selected = IsCurrentFilter(from, to);
        var textBrush = _themeText ?? SystemColors.ControlTextBrush;

        var panel = new StackPanel { Orientation = Orientation.Horizontal };

        panel.Children.Add(new TextBlock
        {
            Text = DayLabel(day),
            FontSize = 12.5,
            Width = 82,
            Foreground = textBrush,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal
        });

        panel.Children.Add(new Border
        {
            Height = 6,
            Width = Math.Max(3, Math.Round(70.0 * count / maxCount)),
            CornerRadius = new CornerRadius(3),
            Background = _themeSelected ?? Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });

        panel.Children.Add(new TextBlock
        {
            Text = count.ToString(),
            FontSize = 11.5,
            Width = 34,
            TextAlignment = TextAlignment.Right,
            Opacity = 0.6,
            Foreground = textBrush
        });

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(2, 1, 2, 1),
            Background = selected ? _themeSelected ?? Brushes.Transparent : Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = panel
        };

        AttachTimelineRow(border, from, to, DayLabel(day), store);
        return border;
    }

    /// <summary>统一挂交互并登记到键盘导航表（↑↓ + Enter 用）。</summary>
    private static void AttachTimelineRow(Border border, DateTime? from, DateTime? to, string label, ClipboardStore store)
    {
        var selected = IsCurrentFilter(from, to);
        _timelineRows.Add(new TimelineRow(border, from, to, label));

        border.MouseEnter += (_, _) => { if (!selected) border.Background = _themeHover ?? Brushes.Transparent; };
        border.MouseLeave += (_, _) => { if (!selected) border.Background = Brushes.Transparent; };
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ApplyTimeFilter(from, to, label, store);
        };
    }

    /// <summary>应用时间筛选；再次点击当前区间即取消（"全部时间"直接清除）。</summary>
    private static void ApplyTimeFilter(DateTime? from, DateTime? to, string label, ClipboardStore store)
    {
        if (from is not null && IsCurrentFilter(from, to))
        {
            _timeFilterFrom = null;
            _timeFilterTo = null;
            _timeFilterLabel = null;
        }
        else
        {
            _timeFilterFrom = from;
            _timeFilterTo = to;
            _timeFilterLabel = from is null ? null : label;
        }

        CloseTimeline();
        Refresh(store);
    }

    private static bool IsCurrentFilter(DateTime? from, DateTime? to)
        => _timeFilterFrom == from && _timeFilterTo == to;

    private static void MoveTimelineHighlight(int delta)
    {
        if (_timelineRows.Count == 0)
        {
            return;
        }

        var next = Math.Clamp(_timelineHighlight + delta, 0, _timelineRows.Count - 1);
        if (next == _timelineHighlight)
        {
            return;
        }

        if (_timelineHighlight >= 0 && _timelineHighlight < _timelineRows.Count)
        {
            var previous = _timelineRows[_timelineHighlight];
            if (!IsCurrentFilter(previous.From, previous.To))
            {
                previous.Row.Background = Brushes.Transparent;
            }
        }

        _timelineHighlight = next;
        _timelineRows[next].Row.Background = _themeHover ?? Brushes.Transparent;
        _timelineRows[next].Row.BringIntoView();
    }

    private static void ActivateTimelineHighlight(ClipboardStore store)
    {
        if (_timelineHighlight < 0 || _timelineHighlight >= _timelineRows.Count)
        {
            return;
        }

        var row = _timelineRows[_timelineHighlight];
        ApplyTimeFilter(row.From, row.To, row.Label, store);
    }

    private static string RetentionLabel()
    {
        var days = ClipboardSettings.Current.RetentionDays;
        return days <= 0 ? "不限时" : days + " 天";
    }

    private static string DayLabel(DateTime date)
    {
        var today = DateTime.Today;
        if (date == today)
        {
            return "今天";
        }

        if (date == today.AddDays(-1))
        {
            return "昨天";
        }

        var week = "日一二三四五六";
        var text = date.ToString("MM-dd") + " 周" + week[(int)date.DayOfWeek];
        return date.Year == today.Year ? text : date.Year + "-" + text;
    }

    private static void CloseTimeline()
    {
        if (_timelinePopup is not null)
        {
            _timelinePopup.IsOpen = false;
        }

        _timelinePopup = null;
        _timelineHeader = null;
        _timelineRows.Clear();
        _timelineHighlight = -1;
    }

    private static (ListBoxItem Item, Image? Thumbnail) MakeRow(ClipboardIndexEntry entry, ClipboardStore store)
    {
        // 这里**绝对不要**再放"选中行强调竖条"之类的固定宽度元素：
        // 默认 HorizontalAlignment=Stretch 时，带固定 Width 的元素会在它所在的 Auto 列里被
        // 水平居中，而 Auto 列的宽度是"整条文本的期望宽度"，于是 3px 的条子会跑到行中间，
        // 看起来就是一条莫名其妙的绿线（用户已经反馈过一次"不知道这是什么、很影响"）。
        // 选中反馈交给宿主 ListBoxItem 自带的行高亮 + 下面 UpdateAccents 的字重变化。
        var preview = BuildPreviewBlock(entry, store);

        var meta = new TextBlock
        {
            Text = Meta(entry),
            FontSize = 11.5,
            Opacity = 0.6,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var textColumn = new StackPanel();
        textColumn.Children.Add(preview);
        textColumn.Children.Add(meta);

        // 行首标记：★ 只作展示，收藏状态一眼可辨
        var markers = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top
        };

        if (entry.IsFavorite)
        {
            markers.Children.Add(new TextBlock
            {
                Text = "★",
                FontSize = 13,
                Margin = new Thickness(0, 0, 4, 0),
                Foreground = _accentBrush
            });
        }

        // 列布局：0 = 行首标记（没标记就不占列）｜1 = 图片缩略图｜末列（星号）= 文字。
        // 文字必须待在星号列，TextTrimming 才会按可用宽度截断；早先把 rowLayout 直接塞进
        // Auto 列（Grid.SetColumn 设的是它的子元素，不起作用），文本于是被撑到"整条文本的
        // 期望宽度"再裁掉，图片行的缩略图还会被挤到文字右边。
        var grid = new Grid();

        if (markers.Children.Count > 0)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(markers, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(markers);
        }

        Image? thumbnail = null;
        if (entry.Kind == ClipboardEntryKind.Image)
        {
            thumbnail = new Image
            {
                Height = 44,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Visibility = Visibility.Collapsed // 解码完成后显示，避免空框
            };

            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(thumbnail, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(thumbnail);
        }

        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(textColumn, grid.ColumnDefinitions.Count - 1);
        grid.Children.Add(textColumn);

        var item = new ListBoxItem
        {
            Content = grid,
            Padding = new Thickness(8, 6, 8, 6),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = entry
        };

        AttachHoverFlyout(item, entry, store);
        item.ContextMenu = BuildRowMenu(entry, store);

        return (item, thumbnail);
    }

    /// <summary>
    /// 预览行。有关键词时高亮命中处；若命中点不在行内预览的可见范围（长文本），
    /// 改用它附近的一段摘要 —— 否则会出现"明明搜到了，行里却看不到那个词"。
    /// </summary>
    private static TextBlock BuildPreviewBlock(ClipboardIndexEntry entry, ClipboardStore store)
    {
        var block = new TextBlock
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        };

        var text = entry.Preview;

        if (_highlightTokens.Count == 0 || entry.Kind == ClipboardEntryKind.Image)
        {
            block.Text = text;
            return block;
        }

        if (!ClipboardHighlight.HasHit(text, _highlightTokens))
        {
            // 命中点在 200 字预览之外才值得回取全文；预算用完就保留原文预览，
            // 否则长文本多的时候一次刷新要在 UI 线程上跑上百次全文 IndexOf。
            if (_snippetBudget <= 0)
            {
                block.Text = text;
                return block;
            }

            _snippetBudget--;
            var snippet = ClipboardHighlight.Snippet(store.TryGetText(entry.Id), _highlightTokens);
            if (snippet is not null)
            {
                text = snippet;
            }
        }

        AddHighlightedRuns(block, text, _highlightTokens);
        return block;
    }

    /// <summary>
    /// 把命中片段做成 Run 并加底色。区间计算交给 <see cref="ClipboardHighlight.Ranges"/>
    /// （已排序并合并重叠），这里只管 WPF 的 Run 拼装。
    /// 浅色主题用淡黄底，深色主题用暗琥珀底 + 亮字 —— 两种主题下都不刺眼。
    /// </summary>
    private static void AddHighlightedRuns(TextBlock block, string text, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var ranges = ClipboardHighlight.Ranges(text, tokens);
        if (ranges.Count == 0)
        {
            block.Text = text;
            return;
        }

        var dark = IsDarkTheme();
        var background = new SolidColorBrush(dark
            ? Color.FromRgb(0x4A, 0x3F, 0x16)
            : Color.FromRgb(0xFF, 0xF0, 0xB8));
        background.Freeze();

        var highlightText = dark ? new SolidColorBrush(Color.FromRgb(0xFF, 0xD4, 0x79)) : null;
        highlightText?.Freeze();

        var cursor = 0;
        foreach (var range in ranges)
        {
            var start = Math.Max(range.Start, cursor);
            if (start >= text.Length)
            {
                break;
            }

            var end = Math.Min(range.End, text.Length);
            if (end <= start)
            {
                continue;
            }

            if (start > cursor)
            {
                block.Inlines.Add(new Run(text[cursor..start]));
            }

            var run = new Run(text[start..end]) { Background = background };
            if (highlightText is not null)
            {
                run.Foreground = highlightText;
            }

            block.Inlines.Add(run);
            cursor = end;
        }

        if (cursor < text.Length)
        {
            block.Inlines.Add(new Run(text[cursor..]));
        }
    }

    /// <summary>
    /// 缩略图异步解码：背景线程 2 路并发，DecodePixelHeight 只解到目标高度。
    /// 完成后回到 UI 线程，行还活着才回填；缓存命中则立即上屏。
    /// </summary>
    private static void RequestThumbnail(ClipboardIndexEntry entry)
    {
        if (Thumbs.TryGetValue(entry.Id, out var ready))
        {
            ApplyThumbnail(entry.Id, ready);
            return;
        }

        var path = entry.ImagePath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        Task.Run(async () =>
        {
            await ThumbGate.WaitAsync();
            try
            {
                if (!Thumbs.TryGetValue(entry.Id, out var source))
                {
                    source = ClipboardImageCache.LoadThumbnail(path, 44);
                    if (source is not null)
                    {
                        Thumbs[entry.Id] = source;
                    }
                }

                if (source is not null)
                {
                    ApplyThumbnail(entry.Id, source);
                }
            }
            finally
            {
                ThumbGate.Release();
            }
        });
    }

    private static void ApplyThumbnail(long id, BitmapSource source)
    {
        // 与 Toggle 同一套调度器选择：hook 进程落到插件自管 UI 线程
        var ui = Application.Current?.Dispatcher ?? ClipboardUi.EnsureStarted();
        if (ui is null)
        {
            return;
        }

        if (!ui.CheckAccess())
        {
            ui.BeginInvoke(() => ApplyThumbnail(id, source));
            return;
        }

        foreach (var row in Rows)
        {
            if (row.Entry.Id == id && row.Thumbnail is not null)
            {
                row.Thumbnail.Source = source;
                row.Thumbnail.Visibility = Visibility.Visible;
            }
        }
    }

    /// <summary>
    /// 只动"旧选中"和"新选中"两行：选中反馈 = 宿主自带的行高亮 + 字重 SemiBold。
    /// **不再画任何强调色元素**（那条 3px 竖条会被布局居中到行中间，正是用户反馈的绿线）。
    /// </summary>
    private static void UpdateAccents()
    {
        if (_list is null || _rebuilding)
        {
            return;
        }

        var selected = _list.SelectedItem as ListBoxItem;

        if (_highlighted is not null && !ReferenceEquals(_highlighted, selected))
        {
            _highlighted.FontWeight = FontWeights.Normal;
        }

        if (selected is not null)
        {
            selected.FontWeight = FontWeights.SemiBold;
        }

        _highlighted = selected;
    }

    /// <summary>
    /// 悬停浮窗（Ditto/CopyQ 的通行模式）：悬停 450ms 且期间鼠标真实移动过才弹出，
    /// 鼠标可以移进浮窗继续操作 —— 文本/文件是只读文本框，可选中、可 Ctrl+C 复制；
    /// 图片显示 400px 大图。关闭时机：鼠标同时离开条目和浮窗（250ms 宽限），
    /// 或切换选中 / 列表刷新 / 关闭面板。
    /// </summary>
    private static void AttachHoverFlyout(ListBoxItem item, ClipboardIndexEntry entry, ClipboardStore store)
    {
        item.MouseEnter += (_, _) => StartFlyoutOpenTimer(item, entry, store);
        item.MouseLeave += (_, _) =>
        {
            CancelFlyoutOpen(item);
            ScheduleFlyoutClose(item);
        };
    }

    /// <summary>
    /// 延迟开浮窗。为什么不能在 MouseEnter 里直接开：
    /// 列表刷新或滚动时，新行会出现在静止的光标下方，WPF 照样触发 MouseEnter ——
    /// 不校验"鼠标真的动过"就会出现"没碰它也弹、还关不掉"。
    /// </summary>
    private static void StartFlyoutOpenTimer(ListBoxItem item, ClipboardIndexEntry entry, ClipboardStore store)
    {
        if (!ClipboardSettings.Current.HoverPreview)
        {
            return;
        }

        NativeMethods.GetCursorPos(out _cursorAtEnter);
        _openPendingItem = item;
        _openPendingEntry = entry;
        _openPendingStore = store;

        if (_flyoutOpenTimer is null)
        {
            _flyoutOpenTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(450)
            };

            _flyoutOpenTimer.Tick += (_, _) =>
            {
                _flyoutOpenTimer?.Stop();

                var pendingItem = _openPendingItem;
                var pendingEntry = _openPendingEntry;
                var pendingStore = _openPendingStore;
                _openPendingItem = null;
                _openPendingEntry = null;
                _openPendingStore = null;

                if (pendingItem is null || pendingEntry is null || pendingStore is null)
                {
                    return;
                }

                if (!ClipboardSettings.Current.HoverPreview || !pendingItem.IsMouseOver)
                {
                    return;
                }

                // 光标停在原地没动：是列表滚进来/重建出来的假 MouseEnter，不弹
                NativeMethods.GetCursorPos(out var now);
                if (now.X == _cursorAtEnter.X && now.Y == _cursorAtEnter.Y)
                {
                    return;
                }

                ShowFlyout(pendingItem, pendingEntry, pendingStore);
            };
        }

        _flyoutOpenTimer.Stop();
        _flyoutOpenTimer.Start();
    }

    private static void CancelFlyoutOpen(ListBoxItem item)
    {
        if (_openPendingItem is not null && ReferenceEquals(_openPendingItem, item))
        {
            _flyoutOpenTimer?.Stop();
            _openPendingItem = null;
            _openPendingEntry = null;
            _openPendingStore = null;
        }
    }

    private static void ShowFlyout(ListBoxItem item, ClipboardIndexEntry entry, ClipboardStore store)
    {
        CloseFlyout();

        UIElement content;
        if (entry.Kind == ClipboardEntryKind.Image)
        {
            content = BuildImageFlyout(entry);
        }
        else
        {
            var text = store.TryGetText(entry.Id);

            // 行内已能看全的（单行短文本，预览即全文）不弹浮窗，避免重复展示
            if (string.IsNullOrEmpty(text) || text == entry.Preview)
            {
                return;
            }

            var textBox = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                FontSize = 12.5,
                MaxWidth = 544,
                MaxHeight = 404,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AttachFlyoutContextMenu(textBox, item);
            content = textBox;
        }

        var host = new Border
        {
            Child = content,
            Background = SystemColors.WindowBrush,
            BorderBrush = SystemColors.ControlDarkBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            MaxWidth = 560
        };

        // StaysOpen=true：绝不捕获鼠标，否则条目收不到 MouseLeave，浮窗就关不掉
        _flyout = new Popup
        {
            PlacementTarget = item,
            Placement = PlacementMode.Right,
            HorizontalOffset = 8,
            StaysOpen = true,
            Child = host
        };

        _flyout.MouseEnter += (_, _) => _flyoutCloseTimer?.Stop();
        _flyout.MouseLeave += (_, _) => ScheduleFlyoutClose(item);

        _flyoutItem = item;
        _flyout.IsOpen = true;
    }

    /// <summary>
    /// 浮窗文本框的右键菜单（复制/全选）。关键坑：ContextMenu 打开会把鼠标捕获抢到菜单
    /// （独立弹层），浮窗和条目立刻收到 MouseLeave —— IsMouseOver 因捕获转移而变 false，
    /// 250ms 关闭定时器就会把浮窗连菜单一起关掉。所以菜单 Opened 时停掉关闭定时器，
    /// Closed 后再重新评估；关闭判定也必须跳过"菜单开着"的窗口期。
    /// </summary>
    private static void AttachFlyoutContextMenu(TextBox textBox, ListBoxItem item)
    {
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            FontSize = 12.5,
            Background = _themeSurface ?? SystemColors.WindowBrush,
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlDarkBrush,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        };

        menu.Items.Add(NewMenuItem("复制", () => textBox.Copy()));
        menu.Items.Add(NewMenuItem("全选", () => textBox.SelectAll()));

        menu.Opened += (_, _) => _flyoutCloseTimer?.Stop();
        menu.Closed += (_, _) => ScheduleFlyoutClose(item);

        textBox.ContextMenu = menu;
        _flyoutMenu = menu;
    }

    private static void ScheduleFlyoutClose(ListBoxItem owner)
    {
        if (_flyout is null || !ReferenceEquals(_flyoutItem, owner) || !_flyout.IsOpen)
        {
            return;
        }

        if (_flyoutCloseTimer is null)
        {
            _flyoutCloseTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };

            _flyoutCloseTimer.Tick += (_, _) =>
            {
                _flyoutCloseTimer?.Stop();

                // 右键菜单开着时鼠标捕获在菜单上，IsMouseOver 必然是 false —— 不能据此关浮窗；
                // 定时器停在这里即可，菜单 Closed 后会重新评估
                if (_flyoutMenu is { IsOpen: true })
                {
                    return;
                }

                if (_flyout is not null && _flyoutItem is not null && !_flyout.IsMouseOver && !_flyoutItem.IsMouseOver)
                {
                    CloseFlyout();
                }
            };
        }

        _flyoutCloseTimer.Stop();
        _flyoutCloseTimer.Start();
    }

    private static void CloseFlyout()
    {
        _flyoutCloseTimer?.Stop();
        if (_flyout is not null)
        {
            _flyout.IsOpen = false;
        }

        _flyout = null;
        _flyoutItem = null;
        _flyoutMenu = null;
        _quickLook = false;
    }

    /// <summary>
    /// 图片浮窗查看器：Ctrl+滚轮缩放（1x-8x），普通滚轮/滚动条上下滚动（长图跟文本一样），
    /// 双击还原。缩放用 LayoutTransform —— 测量尺寸随缩放变化，ScrollViewer 才能滚到放大后的区域。
    /// </summary>
    private static UIElement BuildImageFlyout(ClipboardIndexEntry entry)
    {
        var source = string.IsNullOrEmpty(entry.ImagePath)
            ? null
            : ClipboardImageCache.DecodeImageForFlyout(entry.ImagePath, entry.PixelWidth, entry.PixelHeight);

        if (source is null)
        {
            return new TextBlock { Text = "（图片已不在缓存中）" };
        }

        var transform = new ScaleTransform(1, 1);
        var image = new Image
        {
            Source = source,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            LayoutTransform = transform
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        var zoom = 1.0;
        var viewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxWidth = 544,
            MaxHeight = 400,
            Background = SystemColors.WindowBrush,
            Content = image
        };

        viewer.PreviewMouseWheel += (_, e) =>
        {
            // 普通滚轮留给滚动（长图往下看，跟文本一致）；Ctrl+滚轮才是缩放
            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
            {
                return;
            }

            e.Handled = true;
            zoom = Math.Clamp(zoom * (e.Delta > 0 ? 1.25 : 0.8), 1.0, 8.0);
            transform.ScaleX = zoom;
            transform.ScaleY = zoom;
        };

        image.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                zoom = 1.0;
                transform.ScaleX = 1;
                transform.ScaleY = 1;
            }
        };

        var hint = new TextBlock
        {
            Text = "Ctrl+滚轮 缩放  ·  滚动条/滚轮 上下看  ·  双击还原",
            FontSize = 11,
            Opacity = 0.65,
            Margin = new Thickness(0, 6, 0, 0)
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(hint, Dock.Bottom);
        root.Children.Add(hint);
        root.Children.Add(viewer);

        return root;
    }

    /// <summary>
    /// 来源下拉选项：历史里出现过的全部应用名。选项集合没变化时不动控件，
    /// 避免每次击键都重建下拉。手动输入的 from: 记号与下拉选择互不冲突（叠加生效）。
    /// </summary>
    private static void FillSourceCombo(ClipboardStore store)
    {
        if (_sourceCombo is null)
        {
            return;
        }

        var sources = store.SourceProcesses();
        var signature = string.Join("\u0001", sources);

        if (signature == _sourceSignature && _sourceCombo.Items.Count > 0)
        {
            return;
        }

        _sourceSignature = signature;
        _suppressComboEvents = true;
        try
        {
            _sourceCombo.Items.Clear();
            _sourceCombo.Items.Add("全部来源");
            foreach (var source in sources)
            {
                _sourceCombo.Items.Add(source);
            }

            var index = _sourceFilter is null ? 0 : sources.FindIndex(s => string.Equals(s, _sourceFilter, StringComparison.OrdinalIgnoreCase));
            _sourceCombo.SelectedIndex = index >= 0 ? index + 1 : 0;
            if (index < 0)
            {
                _sourceFilter = null; // 手动输入的来源已不在历史里，回退到全部
            }
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    /// <summary>
    /// 给来源下拉套用与面板一致的主题：直接从搜索框"采样"宿主渲染出来的
    /// 背景/边框/圆角/文字色（宿主怎么画搜索框，下拉就怎么长），
    /// 采样不到再按深浅色主题取兜底色。
    /// </summary>
    private static void ApplySourceComboTheme()
    {
        if (_sourceCombo is null || _search is null)
        {
            return;
        }

        var searchBorder = FindFirstBorder(_search);
        var isDark = IsDarkTheme();

        var surface = _search.Background ?? searchBorder?.Background
            ?? (isDark ? HexBrush("#2B2B2B") : SystemColors.WindowBrush);
        var borderBrush = _search.BorderBrush ?? searchBorder?.BorderBrush
            ?? (isDark ? HexBrush("#454545") : HexBrush("#DDDDDD"));
        var textBrush = _search.Foreground
            ?? (isDark ? HexBrush("#E6E6E6") : SystemColors.ControlTextBrush);

        var radius = 8.0;
        if (searchBorder is not null && searchBorder.CornerRadius.TopLeft > 0)
        {
            radius = searchBorder.CornerRadius.TopLeft;
        }

        var accent = ((SolidColorBrush)_accentBrush).Color;

        _themeSurface = surface;
        _themeBorderBrush = borderBrush;
        _themeText = textBrush;
        _themeHover = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B));
        _themeSelected = new SolidColorBrush(Color.FromArgb(64, accent.R, accent.G, accent.B));

        // 注册到窗口级资源：来源下拉与底部关闭按钮共用同一套主题
        var windowResources = _window?.Resources;
        if (windowResources is not null)
        {
            windowResources["CbSurface"] = surface;
            windowResources["CbBorder"] = borderBrush;
            windowResources["CbText"] = textBrush;
            windowResources["CbHover"] = _themeHover;
            windowResources["CbSelected"] = _themeSelected;
            windowResources["CbRadius"] = new CornerRadius(radius);
        }

        _sourceCombo.Foreground = textBrush;
        _sourceCombo.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(ComboTemplateXaml);
        _sourceCombo.ItemContainerStyle = (Style)System.Windows.Markup.XamlReader.Parse(ComboItemStyleXaml);

        if (_closeButton is not null)
        {
            _closeButton.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(CloseButtonTemplateXaml);
            _closeButton.Foreground = textBrush;
            _closeButton.Background = surface; // 模板用 TemplateBinding Background，不赋值就是默认灰底
        }

        // 主题采样发生在 Loaded 之后（要等宿主把搜索框画出来才能采到真实配色），
        // 晚于首次 RebuildChips，所以这里再建一次 chip：深色主题下 chip 文字才会是亮色。
        if (ClipboardHistoryPlugin.Store is { } store && _accentBrush is SolidColorBrush accentBrush)
        {
            RebuildChips(store, accentBrush.Color);
        }
    }

    private static Border? FindFirstBorder(DependencyObject root)
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Border border)
            {
                return border;
            }

            var found = FindFirstBorder(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static Brush HexBrush(string hex)
        => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private const string ComboTemplateXaml = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="{x:Type ComboBox}">
          <Grid>
            <ToggleButton Focusable="False" ClickMode="Press"
                          IsChecked="{Binding IsDropDownOpen, RelativeSource={RelativeSource TemplatedParent}, Mode=TwoWay}">
              <ToggleButton.Template>
                <ControlTemplate TargetType="{x:Type ToggleButton}">
                  <Border CornerRadius="{DynamicResource CbRadius}"
                          Background="{DynamicResource CbSurface}"
                          BorderBrush="{DynamicResource CbBorder}"
                          BorderThickness="1" />
                </ControlTemplate>
              </ToggleButton.Template>
            </ToggleButton>
            <ContentPresenter Content="{TemplateBinding SelectionBoxItem}"
                              ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                              Margin="10,5,26,5" VerticalAlignment="Center"
                              TextElement.Foreground="{DynamicResource CbText}"
                              IsHitTestVisible="False" />
            <Path Data="M 0 0 L 4 4 L 8 0 Z" Fill="{DynamicResource CbText}"
                  HorizontalAlignment="Right" VerticalAlignment="Center"
                  Margin="0,0,10,0" IsHitTestVisible="False" />
            <Popup x:Name="PART_Popup" IsOpen="{TemplateBinding IsDropDownOpen}"
                   AllowsTransparency="True" Placement="Bottom" Focusable="False"
                   PopupAnimation="Fade">
              <Border CornerRadius="{DynamicResource CbCorner}"
                      Background="{DynamicResource CbSurface}"
                      BorderBrush="{DynamicResource CbBorder}"
                      BorderThickness="1" Margin="0,2,0,0"
                      MinWidth="{TemplateBinding ActualWidth}" MaxHeight="320">
                <ScrollViewer VerticalScrollBarVisibility="Auto">
                  <ItemsPresenter Margin="2" />
                </ScrollViewer>
              </Border>
            </Popup>
          </Grid>
        </ControlTemplate>
        """;

    private const string ComboItemStyleXaml = """
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
               TargetType="{x:Type ComboBoxItem}">
          <Setter Property="Foreground" Value="{DynamicResource CbText}" />
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="{x:Type ComboBoxItem}">
                <Border x:Name="B" CornerRadius="6" Padding="8,5" Margin="4,1" Background="Transparent">
                  <ContentPresenter />
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsHighlighted" Value="True">
                    <Setter TargetName="B" Property="Background" Value="{DynamicResource CbHover}" />
                  </Trigger>
                  <Trigger Property="IsSelected" Value="True">
                    <Setter TargetName="B" Property="Background" Value="{DynamicResource CbSelected}" />
                  </Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    private const string CloseButtonTemplateXaml = """
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="{x:Type Button}">
          <Border x:Name="B" CornerRadius="{DynamicResource CbRadius}"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{DynamicResource CbBorder}" BorderThickness="1"
                  Padding="10,5">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="B" Property="Background" Value="{DynamicResource CbHover}" />
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="B" Property="Background" Value="{DynamicResource CbSelected}" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """;

    /// <summary>选中指定条目；当前筛选看不到它时先清空筛选再选中。</summary>
    private static void SelectEntryById(long entryId, ClipboardStore store)
    {
        if (SelectEntryCore(entryId))
        {
            return;
        }

        _space = PanelSpace.History;
        _browsing = false;
        _typeFilter = ClipType.All;
        _timeFilterFrom = null;
        _timeFilterTo = null;
        _timeFilterLabel = null;
        _sourceFilter = null;
        Refresh(store);
        SelectEntryCore(entryId);
    }

    private static bool SelectEntryCore(long entryId)
    {
        foreach (var row in Rows)
        {
            if (row.Entry.Id != entryId)
            {
                continue;
            }

            if (_list is not null)
            {
                _list.SelectedItem = row.Container;
                row.Container.BringIntoView();
            }

            return true;
        }

        return false;
    }

    private static void UpdateWatermark()
    {
        if (_watermark is not null && _search is not null)
        {
            _watermark.Visibility = string.IsNullOrEmpty(_search.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private static void MoveSelection(int delta)
    {
        if (_list is null || Rows.Count == 0)
        {
            return;
        }

        // 直接按 Rows 索引移动，天然跳过分组标题；当前选中不是条目行（比如选了分组头）
        // 时按 -1 处理，这样 ↓ 落到第一条、↑ 停在第一条，而不是从第二条开始
        var current = -1;
        for (var i = 0; i < Rows.Count; i++)
        {
            if (ReferenceEquals(Rows[i].Container, _list.SelectedItem))
            {
                current = i;
                break;
            }
        }

        var next = Math.Clamp(current + Math.Sign(delta), 0, Rows.Count - 1);
        _list.SelectedItem = Rows[next].Container;
        _list.ScrollIntoView(Rows[next].Container);
    }

    private static void CopySelected(ClipboardStore store, bool autoPaste = false)
    {
        // 打字后立刻回车：去抖可能还没触发，先补一次刷新，
        // 确保粘的是过滤结果里当前选中的那条，而不是旧列表的残留选中
        if (_refreshTimer is { IsEnabled: true })
        {
            Refresh(store);
        }

        if (_list?.SelectedItem is not ListBoxItem { Tag: ClipboardIndexEntry entry })
        {
            return;
        }

        if (entry.Kind == ClipboardEntryKind.Image)
        {
            CopyImageSelected(entry, autoPaste);
            return;
        }

        if (entry.Kind == ClipboardEntryKind.File)
        {
            CopyFilesSelected(store, entry, autoPaste);
            return;
        }

        var text = store.TryGetText(entry.Id);
        if (string.IsNullOrEmpty(text))
        {
            if (_hint is not null)
            {
                _hint.Text = "该条内容已不可用（可能已被淘汰）";
            }

            return;
        }

        // 写回放后台线程：外部进程占用剪贴板时重试窗口约 0.8 秒，不能让面板卡住
        if (_copyBusy)
        {
            return;
        }

        _copyBusy = true;
        if (_hint is not null)
        {
            _hint.Text = "正在写回，请稍候…";
        }

        Task.Run(() =>
        {
            ClipboardWriter.SetText(text, out var issue);
            return issue; // null = 写入成功
        })
            .ContinueWith(t =>
            {
                _copyBusy = false;
                if (t.Result is not null)
                {
                    if (_hint is not null)
                    {
                        _hint.Text = "写入剪贴板失败：" + t.Result;
                    }

                    return;
                }

                ClipboardListener.Log("copied back from panel: " + text.Length + " chars", LogLevel.Info);
                _window?.Close();
                if (autoPaste)
                {
                    PasteIntoPreviousWindow();
                }
                else
                {
                    ReturnFocusToPreviousWindow();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// 文件条目回写：负载是换行分隔的路径清单；写回时剔除已不存在的文件，
    /// 全部失效则提示。成功的场合若部分失效，把说明留在 hint 里。
    /// </summary>
    private static void CopyFilesSelected(ClipboardStore store, ClipboardIndexEntry entry, bool autoPaste = false)
    {
        var pathList = store.TryGetText(entry.Id);
        if (string.IsNullOrEmpty(pathList))
        {
            if (_hint is not null)
            {
                _hint.Text = "该条内容已不可用（可能已被淘汰）";
            }

            return;
        }

        var paths = pathList.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (!ClipboardWriter.SetFiles(paths, out var issue))
        {
            if (_hint is not null && issue is not null)
            {
                _hint.Text = issue;
            }

            return;
        }

        ClipboardListener.Log("copied file list back from panel: " + paths.Length + " path(s)", LogLevel.Info);
        _window?.Close();
        if (autoPaste)
        {
            PasteIntoPreviousWindow();
        }
        else
        {
            ReturnFocusToPreviousWindow();
        }
    }

    /// <summary>
    /// 图片写回：PNG 解码 + BMP 重编码在后台线程做（大图几百毫秒，不能卡 UI），
    /// 完成后回 UI 线程写剪贴板并关窗还原焦点。防重入：写回期间再按 Enter 无效。
    /// </summary>
    private static void CopyImageSelected(ClipboardIndexEntry entry, bool autoPaste = false)
    {
        if (_copyBusy)
        {
            return;
        }

        if (string.IsNullOrEmpty(entry.ImagePath))
        {
            if (_hint is not null)
            {
                _hint.Text = "该图片已不在缓存中（可能已被淘汰）";
            }

            return;
        }

        _copyBusy = true;
        if (_hint is not null)
        {
            _hint.Text = "正在写回图片，请稍候…";
        }

        var path = entry.ImagePath;
        Task.Run(() => ClipboardImageCache.LoadDibForPaste(path))
            .ContinueWith(t =>
            {
                _copyBusy = false;
                var dib = t.Result;

                if (dib is null)
                {
                    if (_hint is not null)
                    {
                        _hint.Text = "图片文件已丢失，无法写回";
                    }

                    return;
                }

                if (!ClipboardWriter.SetDib(dib))
                {
                    if (_hint is not null)
                    {
                        _hint.Text = "写回剪贴板失败，请再试一次";
                    }

                    return;
                }

                ClipboardListener.Log("copied image back from panel: " + ClipboardIndexEntry.FormatBytes(dib.Length), LogLevel.Info);
                _window?.Close();
                if (autoPaste)
                {
                    PasteIntoPreviousWindow();
                }
                else
                {
                    ReturnFocusToPreviousWindow();
                }
            }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>仅写回模式：把焦点还给用户按热键时所在的窗口，Ctrl+V 由用户自己按。</summary>
    private static void ReturnFocusToPreviousWindow()
    {
        if (_previousForeground == IntPtr.Zero)
        {
            return;
        }

        try
        {
            _ = NativeMethods.SetForegroundWindow(_previousForeground);
        }
        catch (Exception ex)
        {
            ClipboardListener.Log("could not restore previous foreground window: " + ex.Message, LogLevel.Debug);
        }
    }

    /// <summary>
    /// 真粘贴（Ditto 模式，仅右键菜单「粘贴到刚才的窗口」触发）：写回成功后切回用户
    /// 按热键时所在的窗口，等焦点真正落位，再补一次 Ctrl+V。安全降级：目标窗口已关、
    /// 或焦点始终切不过去（Windows 前台锁/目标是管理员权限窗口被 UIPI 拦）时
    /// 不发按键，只保留写回结果，用户自己 Ctrl+V，绝不粘进错误的窗口。
    /// </summary>
    private static void PasteIntoPreviousWindow()
    {
        var target = _previousForeground;
        if (target == IntPtr.Zero)
        {
            return;
        }

        // 后台线程做：SetForegroundWindow + 轮询等待 + 按键合成，整个过程最长 ~400ms，不能卡 UI
        Task.Run(() =>
        {
            try
            {
                if (!NativeMethods.IsWindow(target))
                {
                    ClipboardListener.Log("auto paste skipped: previous window is gone", LogLevel.Info);
                    return;
                }

                _ = NativeMethods.SetForegroundWindow(target);

                // 焦点动画/前台锁需要时间，轮询等它真正到位（最多 ~300ms）
                var focused = NativeMethods.GetForegroundWindow() == target;
                for (var i = 0; i < 15 && !focused; i++)
                {
                    Thread.Sleep(20);
                    focused = NativeMethods.GetForegroundWindow() == target;
                }

                if (!focused)
                {
                    ClipboardListener.Log("auto paste skipped: foreground did not return to target window", LogLevel.Info);
                    return;
                }

                NativeMethods.keybd_event(NativeMethods.VkControl, 0, 0, UIntPtr.Zero);
                NativeMethods.keybd_event(NativeMethods.VkV, 0, 0, UIntPtr.Zero);
                NativeMethods.keybd_event(NativeMethods.VkV, 0, NativeMethods.KeyeventfKeyup, UIntPtr.Zero);
                NativeMethods.keybd_event(NativeMethods.VkControl, 0, NativeMethods.KeyeventfKeyup, UIntPtr.Zero);
                ClipboardListener.Log("auto pasted into previous window", LogLevel.Debug);
            }
            catch (Exception ex)
            {
                ClipboardListener.Log("auto paste failed: " + ex.Message, LogLevel.Warn);
            }
        });
    }

    /// <summary>Ctrl+F：切换收藏。收藏是唯一标记：永不淘汰、随快照永久保留。</summary>
    private static void ToggleFavorite(ClipboardStore store)
    {
        if (_list?.SelectedItem is not ListBoxItem { Tag: ClipboardIndexEntry entry })
        {
            return;
        }

        var favorite = store.ToggleFavorite(entry.Id);
        ClipboardListener.Log("entry " + entry.Id + " favorite=" + favorite, LogLevel.Debug);
        RebuildChips(store, GetAccentColor());
        Refresh(store);
    }

    /// <summary>Ctrl+Q：把选中条目加入粘贴队列。留在面板里，方便连续挑几条。</summary>
    private static void EnqueueSelected(ClipboardStore store)
    {
        if (_list?.SelectedItem is not ListBoxItem { Tag: ClipboardIndexEntry entry })
        {
            return;
        }

        var item = ClipboardPasteQueue.FromEntry(entry, store);
        if (item is null)
        {
            if (_hint is not null)
            {
                _hint.Text = "这条内容已不可用（图片缓存被清理，或正文已被淘汰）";
            }

            return;
        }

        var added = ClipboardPasteQueue.Enqueue(item);
        RebuildChips(store, GetAccentColor());
        Refresh(store);

        if (_hint is not null)
        {
            _hint.Text = added
                ? "已加入队列（共 " + ClipboardPasteQueue.Count + " 条）· 按 → 切到队列取用"
                : "队列里已有相同内容";
        }
    }

    /// <summary>Del / Ctrl+Delete：历史空间删除条目，队列空间移出队列。</summary>
    private static void DeleteSelected(ClipboardStore store)
    {
        if (_list?.SelectedItem is not ListBoxItem item)
        {
            return;
        }

        if (item.Tag is ClipboardQueueItem queueItem)
        {
            ClipboardPasteQueue.Remove(queueItem);
            RebuildChips(store, GetAccentColor());
            Refresh(store);
            return;
        }

        if (item.Tag is not ClipboardIndexEntry entry)
        {
            return;
        }

        _ = store.Remove(entry.Id);
        ClipboardListener.Log("entry " + entry.Id + " removed from history", LogLevel.Debug);
        RebuildChips(store, GetAccentColor());
        Refresh(store);

        if (_hint is not null)
        {
            _hint.Text = "已删除 · Ctrl+Z 撤销";
        }
    }

    /// <summary>Ctrl+Z：撤销最近一次删除（只有一层，图片文件在撤销前不会被清掉）。</summary>
    private static void UndoDelete(ClipboardStore store)
    {
        var restored = store.TryUndoDelete();
        if (restored)
        {
            ClipboardListener.Log("last delete undone", LogLevel.Debug);
            RebuildChips(store, GetAccentColor());
            Refresh(store);

            if (_hint is not null)
            {
                _hint.Text = "已撤销删除";
            }

            return;
        }

        if (_hint is not null)
        {
            _hint.Text = "没有可撤销的删除（只能撤销最近一次，且撤销后不保留）";
        }
    }

    /// <summary>Enter：队列空间取出选中条目，历史/收藏空间粘贴选中条目。</summary>
    private static void PasteSelected(ClipboardStore store)
    {
        if (_space == PanelSpace.Queue)
        {
            if (_list?.SelectedItem is ListBoxItem { Tag: ClipboardQueueItem item })
            {
                PasteQueueItem(item, store);
            }

            return;
        }

        CopySelected(store);
    }

    /// <summary>
    /// 把队列里的一条写进剪贴板并从队列移除，然后关闭面板、还原焦点。
    /// 只写一次剪贴板，不自动连发 Ctrl+V —— 原因见 ClipboardPasteQueue 的类注释。
    /// </summary>
    private static void PasteQueueItem(ClipboardQueueItem item, ClipboardStore store)
    {
        if (_copyBusy)
        {
            return;
        }

        void Finish(string? failure)
        {
            if (failure is not null)
            {
                if (_hint is not null)
                {
                    _hint.Text = failure;
                }

                return;
            }

            ClipboardPasteQueue.Remove(item);
            RebuildChips(store, GetAccentColor());
            _window?.Close();
            ReturnFocusToPreviousWindow();
        }

        if (item.Kind == ClipboardQueueKind.Image)
        {
            if (string.IsNullOrEmpty(item.ImagePath) || !File.Exists(item.ImagePath))
            {
                Finish("图片文件已丢失，无法写回");
                return;
            }

            _copyBusy = true;
            var path = item.ImagePath;
            Task.Run(() => ClipboardImageCache.LoadDibForPaste(path))
                .ContinueWith(
                    t =>
                    {
                        _copyBusy = false;
                        var dib = t.Result;
                        if (dib is null)
                        {
                            Finish("图片文件已丢失，无法写回");
                            return;
                        }

                        Finish(ClipboardWriter.SetDib(dib) ? null : "写回剪贴板失败，请再试一次");
                    },
                    TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }

        if (item.Kind == ClipboardQueueKind.File)
        {
            var paths = (item.Text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (ClipboardWriter.SetFiles(paths, out var fileIssue))
            {
                ClipboardListener.Log("queued files copied back: " + paths.Length + " path(s)", LogLevel.Info);
                Finish(null);
            }
            else
            {
                Finish(fileIssue ?? "写回文件列表失败");
            }

            return;
        }

        if (string.IsNullOrEmpty(item.Text))
        {
            Finish("该条内容为空");
            return;
        }

        _copyBusy = true;
        var text = item.Text;
        Task.Run(() =>
            {
                ClipboardWriter.SetText(text, out var issue);
                return issue; // null = 写入成功
            })
            .ContinueWith(
                t =>
                {
                    _copyBusy = false;
                    Finish(t.Result);
                },
                TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>按住空格：把当前选中条目的完整内容弹出来看，松开即关。</summary>
    private static void ShowQuickLook(ClipboardStore store)
    {
        if (_list?.SelectedItem is not ListBoxItem { Tag: ClipboardIndexEntry entry } item)
        {
            return;
        }

        // 顺序要紧：ShowFlyout 内部先 CloseFlyout（会把 _quickLook 复位），所以之后才置位
        ShowFlyout(item, entry, store);
        _quickLook = _flyout is not null;
    }

    /// <summary>
    /// Ctrl+N：新建一条常驻收藏。为什么需要它：常用话术、命令片段、地址
    /// 并不是"复制过的东西"，只允许收藏已经复制过的内容，这个橱窗会一直缺东西。
    /// </summary>
    private static void OpenNewEntryPopup(ClipboardStore store)
    {
        CloseNewEntryPopup();

        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 12.5,
            Padding = new Thickness(6),
            Background = _themeSurface ?? SystemColors.WindowBrush,
            Foreground = _themeText ?? SystemColors.ControlTextBrush,
            BorderThickness = new Thickness(0)
        };

        var tip = new TextBlock
        {
            Text = "Ctrl+Enter 保存 · Esc 取消",
            FontSize = 11,
            Opacity = 0.55,
            Margin = new Thickness(0, 6, 0, 0),
            Cursor = Cursors.Hand,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        };

        var stack = new StackPanel { Width = 420 };
        stack.Children.Add(new TextBlock
        {
            Text = "新建收藏",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        });
        stack.Children.Add(box);
        stack.Children.Add(tip);

        var host = new Border
        {
            Background = _themeSurface ?? SystemColors.WindowBrush,
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlDarkBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = stack
        };

        _newEntryPopup = new Popup
        {
            PlacementTarget = _search ?? (FrameworkElement)_window!,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            StaysOpen = true,
            AllowsTransparency = true,
            Child = host
        };

        void Save()
        {
            var text = box.Text.Trim();
            if (text.Length == 0)
            {
                CloseNewEntryPopup();
                return;
            }

            var id = store.AddFavorite(text, "手动新建");
            CloseNewEntryPopup();
            RebuildChips(store, GetAccentColor());
            Refresh(store);
            SelectEntryById(id, store);

            if (_hint is not null)
            {
                _hint.Text = "已加入收藏";
            }
        }

        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                Save();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseNewEntryPopup();
                e.Handled = true;
            }
        };

        tip.MouseLeftButtonUp += (_, _) => Save();

        _newEntryPopup.IsOpen = true;
        box.Focus();
    }

    private static void CloseNewEntryPopup()
    {
        if (_newEntryPopup is not null)
        {
            _newEntryPopup.IsOpen = false;
        }

        _newEntryPopup = null;
    }

    /// <summary>
    /// 右键菜单：鼠标路径的操作入口（与快捷键等价）。
    /// 注意 ContextMenu 是独立视觉树，主题画刷要在菜单自己的资源里再注册一份。
    /// </summary>
    private static ContextMenu BuildRowMenu(ClipboardIndexEntry entry, ClipboardStore store)
    {
        var menu = new ContextMenu
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            FontSize = 12.5,
            Background = _themeSurface ?? SystemColors.WindowBrush,
            BorderBrush = _themeBorderBrush ?? SystemColors.ControlDarkBrush,
            Foreground = _themeText ?? SystemColors.ControlTextBrush
        };

        menu.Items.Add(NewMenuItem("粘贴到刚才的窗口", () => CopySelected(store, autoPaste: true)));

        menu.Items.Add(NewMenuItem(entry.IsFavorite ? "取消收藏" : "收藏", () =>
        {
            store.ToggleFavorite(entry.Id);
            RebuildChips(store, GetAccentColor());
            Refresh(store);
        }));

        menu.Items.Add(NewMenuItem("加入队列", () =>
        {
            var item = ClipboardPasteQueue.FromEntry(entry, store);
            if (item is null)
            {
                return;
            }

            ClipboardPasteQueue.Enqueue(item);
            RebuildChips(store, GetAccentColor());
            Refresh(store);
        }));

        menu.Items.Add(new Separator());
        menu.Items.Add(NewMenuItem("删除", () =>
        {
            _ = store.Remove(entry.Id);
            RebuildChips(store, GetAccentColor());
            Refresh(store);
        }));

        return menu;
    }

    private static MenuItem NewMenuItem(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>今天某点；已过则顺延到明天同时刻。</summary>
    private static DateTime TodayAt(int hour)
    {
        var at = DateTime.Today.AddHours(hour);
        return at <= DateTime.Now ? at.AddDays(1) : at;
    }

    /// <summary>通知点击进入：打开面板并选中对应条目（被筛选隐藏时只打开面板）。</summary>
    internal static void OpenTo(long entryId)
    {
        var store = ClipboardHistoryPlugin.Store;
        if (store is null)
        {
            return;
        }

        ShowPanel();

        foreach (var row in Rows)
        {
            if (row.Entry.Id != entryId)
            {
                continue;
            }

            if (_list is not null)
            {
                _list.SelectedItem = row.Container;
                row.Container.BringIntoView();
            }

            break;
        }
    }

    /// <summary>数据在别处发生变化（另一个进程写盘、宿主调用）时刷新已打开的面板。</summary>
    internal static void NotifyStoreChanged(ClipboardStore store)
    {
        if (_list is not null && _window is { IsVisible: true })
        {
            Refresh(store);
        }
    }

    private static bool PassesTypeFilter(ClipboardIndexEntry entry)
    {
        return _typeFilter switch
        {
            ClipType.All => true,
            ClipType.Text => entry.Kind == ClipboardEntryKind.Text,
            ClipType.Image => entry.Kind == ClipboardEntryKind.Image,
            ClipType.File => entry.Kind == ClipboardEntryKind.File,
            _ => false
        };
    }

    private static string GroupLabel(DateTime time)
    {
        var today = DateTime.Today;
        if (time.Date == today)
        {
            return "今天";
        }

        if (time.Date == today.AddDays(-1))
        {
            return "昨天";
        }

        return time.Date > today.AddDays(-7) ? "本周早些时候" : "更早";
    }

    private static string RelativeTime(DateTime time)
    {
        var delta = DateTime.Now - time;

        if (delta.TotalSeconds < 60)
        {
            return "刚刚";
        }

        if (delta.TotalMinutes < 60)
        {
            return (int)delta.TotalMinutes + " 分钟前";
        }

        var today = DateTime.Today;
        if (time.Date == today)
        {
            return time.ToString("HH:mm");
        }

        if (time.Date == today.AddDays(-1))
        {
            return "昨天 " + time.ToString("HH:mm");
        }

        return delta.TotalDays < 7
            ? time.ToString("MM-dd HH:mm")
            : time.ToString("yyyy-MM-dd HH:mm");
    }

    private static string Meta(ClipboardIndexEntry entry)
    {
        var parts = new List<string>(4)
        {
            RelativeTime(entry.CreatedAt),
            entry.Kind switch
            {
                ClipboardEntryKind.Image => entry.PixelWidth + "\u00D7" + entry.PixelHeight + " · " + ClipboardIndexEntry.FormatBytes(entry.Length),
                ClipboardEntryKind.File => entry.Length + " 个文件",
                _ => entry.Length.ToString("N0") + " 字符"
            }
        };

        if (ClipboardSettings.Current.ShowSourceProcess && !string.IsNullOrEmpty(entry.SourceProcess))
        {
            parts.Add(entry.SourceProcess!);
        }

        return string.Join("  ·  ", parts);
    }

    private static bool IsDarkTheme()
    {
        try
        {
            return ThemeService.IsDarkTheme;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsMatch(string filter, string text)
    {
        try
        {
            return FuzzyMatchService.IsMatch(filter, text);
        }
        catch
        {
            return text.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }
    }
}
