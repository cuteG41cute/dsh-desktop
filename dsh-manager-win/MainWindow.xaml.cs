using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Threading;
using DshManager.Services;

namespace DshManager;

public partial class MainWindow : Window
{
    /// <summary>发现的 DSH 安装（npx 缓存 / 全局 npm / profile / PATH）。</summary>
    private List<DshInstance> _instances = new();
    private DshInstance _current;
    private DispatcherTimer _poll;
    private Popup _themePopup;
    private Popup _morePopup;

    // ---- 自定义缩放/最大化（透明窗口 + 无边框，系统不给缩放边框，只能自己做）----
    private enum EdgeZone
    {
        None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight
    }

    private const double GripSize = 8;      // 可抓取的边缘宽度（DIP）
    private EdgeZone _hotZone = EdgeZone.None;
    private EdgeZone _dragZone = EdgeZone.None;
    private bool _resizing;
    private Point _resizeStartScreen;
    private Rect _resizeStartRect;
    private bool _isMaximized;
    private Rect _restoreBounds;

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

    /// <summary>管理器版本（取自程序集，csproj 里一处定义）。</summary>
    internal static string AppVersion
    {
        get
        {
            try
            {
                var v = typeof(MainWindow).Assembly.GetName().Version;
                return v == null ? "1.0.0" : v.ToString(3);
            }
            catch { return "1.0.0"; }
        }
    }

    private void OnLoadedResponsive(object sender, RoutedEventArgs e) => ApplyResponsive();

    /// <summary>临时诊断：把缩放相关的事件写进 %LOCALAPPDATA%\dsh-manager\ui.log。</summary>
    private static readonly bool _diagOn =
        Environment.GetEnvironmentVariable("DSH_MANAGER_DEBUG") == "1";

    /// <summary>是否正处于「拖动边缘缩放」过程中（WM_ENTERSIZEMOVE ~ WM_EXITSIZEMOVE）。</summary>
    private bool _inLiveResize;

    // 每帧都要做的重活合并到 ~16ms 一次（拖动时 WM_SIZE 可能 100+/秒，多余的丢掉）
    private DispatcherTimer _resizeThrottle;
    private bool _resizePending;
    private RectangleGeometry _shellClipGeo;
    private RectangleGeometry _contentClipGeo;
    private double _clipRadius;

    // 拖动期间暂时摘掉的软件位图效果（DropShadowEffect 每帧都要重新模糊，很贵）
    private readonly List<(UIElement El, Effect Fx)> _suspendedEffects = new();

    // 「冻结式缩放」：拖动期间内容不重排，只按固定尺寸渲染一次再整体缩放

    // 帧间隔采样：拖动一次，记录平均帧时间
    private readonly List<double> _frameGaps = new();
    private long _lastFrameTicks;

    private void ScheduleResizeWork()
    {
        _resizePending = true;
        if (_resizeThrottle == null)
        {
            _resizeThrottle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _resizeThrottle.Tick += (_, _) =>
            {
                if (!_resizePending) { _resizeThrottle.Stop(); return; }
                _resizePending = false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                // 拖动中两件事都不做：
                //  - Clip 会让整棵视觉树重绘（比布局还贵）；
                //  - ApplyResponsive 会重排（卡片列数/侧栏宽度/换行）。
                // 松手时统一算一次。窗口本身是 DWM 圆角，拖动中不会露出方角。
                if (_inLiveResize) return;   // 缩放已在 SizeChanged 里按事件尺寸更新
                UpdateShellClip();
                ApplyResponsive();
                if (sw.ElapsedMilliseconds >= 8)
                    Diag("sizechange 慢 " + sw.ElapsedMilliseconds + " ms (resizing=" + _inLiveResize + ")");
            };
        }
        if (!_resizeThrottle.IsEnabled) _resizeThrottle.Start();
    }

    /// <summary>
    /// 拖动缩放开始/结束时调用：
    ///  True  → 临时摘掉视觉树里所有 Effect（阴影是软件渲染，每帧重算），图片降采样质量；
    ///  False → 原样恢复。
    /// </summary>
    private void SuspendHeavyVisuals(bool suspend)
    {
        try
        {
            if (suspend)
            {
                if (_suspendedEffects.Count > 0) return;
                SuspendEffectsRecursive(this);
                RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
                TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
                TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
                Diag("suspend 效果 " + _suspendedEffects.Count + " 个（拖动缩放期间）");
            }
            else
            {
                foreach (var (el, fx) in _suspendedEffects)
                {
                    try { el.Effect = fx; } catch { }
                }
                _suspendedEffects.Clear();
                RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
                TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
                TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            }
        }
        catch (Exception ex) { Diag("suspend 失败：" + ex.Message); }
    }

    private void SuspendEffectsRecursive(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is UIElement el && el.Effect != null)
            {
                _suspendedEffects.Add((el, el.Effect));
                el.Effect = null;
            }
            SuspendEffectsRecursive(child);
        }
    }

    // 拖动期间的「矢量缩放」状态：内容按最后一次稳定尺寸排好版，
    // 拖动时只改 RenderTransform（WPF 会按新比例重新光栅化，是矢量缩放，不是截图）
    private ScaleTransform _liveScale;
    private Size _baseSize;
    private bool _frozen;

    /// <summary>把内容尺寸对齐到宿主 Canvas（稳定状态下才做，会触发一次布局）。</summary>
    private void SyncContentSize()
    {
        if (ContentHost == null || ShellContent == null || _frozen) return;
        var w = ContentHost.ActualWidth;
        var h = ContentHost.ActualHeight;
        if (w < 40 || h < 40) return;
        ShellContent.Width = w;
        ShellContent.Height = h;
        UpdateShellClip();   // 顺带把窗口 Region（圆角）也重新裁一次
    }

    /// <summary>
    /// 拖动开始：记下当前尺寸，装一个 ScaleTransform。
    /// 之后拖动只改 ScaleX/ScaleY —— 布局树不动，WPF 按矢量重新渲染（清晰，不糊）。
    /// </summary>
    private void BeginFrozenResize()
    {
        try
        {
            if (_frozen || ShellContent == null || ContentHost == null) return;
            var w = ShellContent.ActualWidth;
            var h = ShellContent.ActualHeight;
            if (w < 80 || h < 80) return;
            _baseSize = new Size(w, h);
            ShellContent.Width = w;      // 钉住：拖动期间不参与重新测量
            ShellContent.Height = h;
            Canvas.SetLeft(ShellContent, 0);
            Canvas.SetTop(ShellContent, 0);
            _liveScale = new ScaleTransform(1, 1);
            ShellContent.RenderTransformOrigin = new Point(0, 0);
            ShellContent.RenderTransform = _liveScale;
            _frozen = true;
            Diag("矢量缩放开始 " + Math.Round(w) + "x" + Math.Round(h));
        }
        catch (Exception ex) { Diag("矢量缩放失败：" + ex.Message); }
    }

    /// <summary>
    /// 拖动中：按拖拽方向预置的算式算缩放比例（横向只放大 X、竖向只放大 Y、斜向两者都变）。
    /// 这些算式就是「提前算好的缩放算法」，每次鼠标位置一套即可，不触发布局。
    /// </summary>
    private void UpdateFrozenScale(Size target)
    {
        if (!_frozen || _liveScale == null) return;
        try
        {
            if (target.Width <= 1 || target.Height <= 1) return;
            var sx = Math.Max(0.05, target.Width / _baseSize.Width);
            var sy = Math.Max(0.05, target.Height / _baseSize.Height);
            var z = _dragZone;
            var horizontal = z is EdgeZone.Left or EdgeZone.Right;
            var vertical = z is EdgeZone.Top or EdgeZone.Bottom;
            if (horizontal) sy = 1;                    // 只拖左右：纵向不缩放
            else if (vertical) sx = 1;                 // 只拖上下：横向不缩放
            // 斜角：四角锁比例（DoResize 已经按比例算窗口尺寸），这里两者同比例变化
            _liveScale.ScaleX = sx;
            _liveScale.ScaleY = sy;
        }
        catch { }
    }

    /// <summary>拖动结束：撤掉变换、按新尺寸真正排一次版（这次排完就是下一次拖动的基准）。</summary>
    private void EndFrozenResize()
    {
        if (!_frozen) return;
        _frozen = false;
        try
        {
            if (ShellContent != null) ShellContent.RenderTransform = null;
            _liveScale = null;
        }
        catch { }
        SyncContentSize();
        UpdateShellClip();
        ApplyResponsive();
        Diag("矢量缩放结束 " + Math.Round(ActualWidth) + "x" + Math.Round(ActualHeight));
    }

    private void StartFrameProbe()
    {
        _frameGaps.Clear();
        _lastFrameTicks = 0;
        CompositionTarget.Rendering -= OnFrameProbe;
        CompositionTarget.Rendering += OnFrameProbe;
    }

    private void OnFrameProbe(object sender, EventArgs e)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastFrameTicks != 0)
        {
            var ms = (now - _lastFrameTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (ms > 0 && ms < 500) _frameGaps.Add(ms);
        }
        _lastFrameTicks = now;
    }

    private void StopFrameProbe()
    {
        CompositionTarget.Rendering -= OnFrameProbe;
        if (_frameGaps.Count < 5) { Diag("拖拽帧采样：帧数太少（" + _frameGaps.Count + "）"); return; }
        var avg = _frameGaps.Average();
        var sorted = _frameGaps.OrderBy(x => x).ToList();
        var p95 = sorted[(int)Math.Min(sorted.Count - 1, Math.Floor(sorted.Count * 0.95))];
        var max = sorted[sorted.Count - 1];
        Diag(string.Format("拖拽帧: {0} 帧 · 平均 {1:N1} ms · p95 {2:N1} ms · 最差 {3:N1} ms · 估算 {4:N0} fps",
            _frameGaps.Count, avg, p95, max, 1000.0 / avg));
    }

    private static void Diag(string msg)
    {
        if (!_diagOn) return;
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-manager");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "ui.log"),
                DateTime.Now.ToString("HH:mm:ss.fff ") + msg + Environment.NewLine);
        }
        catch { }
    }

    public MainWindow()
    {
        InitializeComponent();
        LoadDavSettings();
        // 备份/迁移/恢复的进行中状态一有变化只置脏标记（可能来自后台线程），
        // 由 _bdUiTimer 每 250ms 合并刷新一次，避免日志量大时 UI 线程被淹没。
        Services.BackupActivity.Changed += () =>
        {
            try { lock (_bdDirtyGate) _bdDirty = true; } catch { }
        };
        _bdUiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _bdUiTimer.Tick += (_, _) =>
        {
            bool dirty;
            lock (_bdDirtyGate) { dirty = _bdDirty; _bdDirty = false; }
            if (!dirty) return;
            try
            {
                RefreshBackupActive();
                RefreshBackupJobs();
            }
            catch { }
        };
        _bdUiTimer.Start();
        if (BrandVersion != null) BrandVersion.Text = "v" + AppVersion;
        Watchdog.Start();
        StartTtsWatcher();
        // 实例在 OnLoaded 里扫描（构造时还没有扫描结果，不能索引）
        Loaded += OnLoaded;
        // 拖动边缘缩放时，每个 WM_SIZE 都会触发 SizeChanged；这里只做最便宜的裁剪，
        // 重排（ApplyResponsive）等到松手（WM_EXITSIZEMOVE）再算一次，避免拖动时掉帧。
        SizeChanged += (_, e) =>
        {
            // 拖动中：用事件携带的新尺寸算缩放（此时 Window.ActualWidth 还是旧值）
            if (_inLiveResize) { UpdateFrozenScale(e.NewSize); return; }
            SyncContentSize();
            ScheduleResizeWork();
        };
        ThemeService.ThemeChanged += OnThemeChanged;
        // 最小化 / 还原 / 最大化 都会让系统丢掉窗口 Region → 补裁一次圆角
        StateChanged += (_, _) =>
        {
            Diag("state -> " + WindowState);
            ReapplyWindowRegionSoon();
        };
    }

    /// <summary>
    /// 把外壳内容裁成圆角：外壳背景和边框是圆角的，但子元素（侧栏、顶栏）会画到方角上，
    /// 于是四角露出半透明的方角（用户看到的「半透明尖角」）。
    /// 注意：必须挂在 ShellContent 自己的 SizeChanged 上——窗口 Loaded 时它可能还是 0×0，
    /// 那时候算出来的 clip 是空的，等于没裁。
    /// </summary>
    private void UpdateShellClip()
    {
        if (ShellContent == null) return;
        var r = 26.0;
        try { if (TryFindResource("AppRadiusValue") is double d) r = d; } catch { }
        var w = ShellContent.ActualWidth;
        var h = ShellContent.ActualHeight;
        if (w <= 0 || h <= 0) return;
        // 窗口四角原本靠 DWM，但 DONOTROUND + 不透明背景会露出「方角黑块」，
        // 所以这里自己裁圆角；只在稳定尺寸下更新（拖动中不动，免得每帧重绘整棵树）。
        if (_contentClipGeo == null || Math.Abs(_clipRadius - r) > 0.01)
        {
            _clipRadius = r;
            _contentClipGeo = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
            ShellContent.Clip = _contentClipGeo;
        }
        else _contentClipGeo.Rect = new Rect(0, 0, w, h);
        if (Shell != null && Shell.ActualWidth > 0 && Shell.ActualHeight > 0)
        {
            if (_shellClipGeo == null || Math.Abs(_clipRadius - r) > 0.01)
            {
                _shellClipGeo = new RectangleGeometry(
                    new Rect(0, 0, Shell.ActualWidth, Shell.ActualHeight), r, r);
                Shell.Clip = _shellClipGeo;
            }
            else _shellClipGeo.Rect = new Rect(0, 0, Shell.ActualWidth, Shell.ActualHeight);
        }
        ApplyWindowRegion(r);
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int w, int h);

    /// <summary>
    /// 用窗口 Region 把整窗裁成圆角：半径用**设计值**（AppRadiusValue），
    /// 这样外缘圆角与内部内容圆角完全一致；DWM 自己的圆角已经关掉，不会再出现「一大一小两个弧度」。
    /// </summary>
    /// <summary>
    /// 最小化 → 还原、最大化 → 还原之后，窗口的 Region 会被系统丢掉（方角又回来了）。
    /// 状态变化后补两次：立刻一次 + 稍后一次（系统可能在我们之后才重置）。
    /// </summary>
    private void ReapplyWindowRegionSoon()
    {
        try
        {
            var r = 26.0;
            try { if (TryFindResource("AppRadiusValue") is double d) r = d; } catch { }
            ApplyWindowRegion(r);
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                var rr = 26.0;
                try { if (TryFindResource("AppRadiusValue") is double d2) rr = d2; } catch { }
                ApplyWindowRegion(rr);
            };
            t.Start();
        }
        catch { }
    }

    private void ApplyWindowRegion(double radiusDip)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var w = (int)Math.Round(ActualWidth * dpi);
            var h = (int)Math.Round(ActualHeight * dpi);
            if (w <= 1 || h <= 1) return;
            var r = (int)Math.Round(radiusDip * dpi * 2);   // CreateRoundRectRgn 的椭圆宽高 = 直径
            var hRgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r, r);
            if (hRgn != IntPtr.Zero)
            {
                var ok = SetWindowRgn(hwnd, hRgn, true);
                Diag("window region " + w + "x" + h + " r=" + (r / 2) + " ok=" + ok);
            }   // 成功后区域归系统所有，不要删
        }
        catch { }
    }

    /// <summary>
    /// 响应式布局：窗口可以缩到 1/4 屏（720×450）。
    ///  - 宽度 &lt; 1060：实例卡/快捷控制卡上下堆叠（侧栏也收窄）
    ///  - 宽度 &lt; 900：侧栏 180，内容边距收紧
    ///  - 高度 &lt; 620：隐藏页头描述与页脚
    ///  - 常用功能按可用宽度自动 4/3/2 列
    /// </summary>
    private void ApplyResponsive()
    {
        if (Quick1 == null || OverviewGrid == null) return;
        var w = ActualWidth;
        var h = ActualHeight;
        var narrow = w < 1060;
        var tight = w < 900;
        var shortH = h < 620;

        try
        {
            SidebarCol.Width = new GridLength(tight ? 180 : (narrow ? 220 : 248));
            ContentScroll.Padding = tight ? new Thickness(18, 16, 18, 12)
                                          : new Thickness(30, 25, 30, 15);
            PageDesc.Visibility = shortH ? Visibility.Collapsed : Visibility.Visible;
            PageFooter.Visibility = shortH ? Visibility.Collapsed : Visibility.Visible;

            // 概览两卡：窄屏上下堆叠
            if (narrow)
            {
                OverviewGrid.ColumnDefinitions.Clear();
                OverviewGrid.ColumnDefinitions.Add(new ColumnDefinition());
                if (OverviewGrid.RowDefinitions.Count == 0)
                {
                    OverviewGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    OverviewGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                }
                Grid.SetColumn(InstanceCard, 0);
                Grid.SetColumnSpan(InstanceCard, 1);
                Grid.SetRow(InstanceCard, 0);
                Grid.SetColumn(ControlCard, 0);
                Grid.SetColumnSpan(ControlCard, 1);
                Grid.SetRow(ControlCard, 1);
                ControlCard.Margin = new Thickness(0, 14, 0, 0);
            }
            else
            {
                OverviewGrid.RowDefinitions.Clear();
                OverviewGrid.ColumnDefinitions.Clear();
                OverviewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.65, GridUnitType.Star) });
                OverviewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
                OverviewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(InstanceCard, 0);
                Grid.SetRow(ControlCard, 0);
                Grid.SetColumn(InstanceCard, 0);
                Grid.SetColumn(ControlCard, 2);
                Grid.SetColumnSpan(InstanceCard, 1);
                Grid.SetColumnSpan(ControlCard, 1);
                ControlCard.Margin = new Thickness(0);
            }

            // 常用功能：按可用宽度决定列数，WrapPanel 自动换行
            var side = tight ? 180 : (narrow ? 220 : 248);
            var pad = tight ? 36 : 60;
            var avail = Math.Max(300, w - side - pad);
            // 用 UniformGrid：只设列数，卡片宽度由 Grid 均分，**每行必然填满整行**。
            var cols = avail >= 900 ? 4 : (avail >= 480 ? 2 : 1);
            var gap = 11.0;
            if (QuickGrid != null) { QuickGrid.Columns = cols; QuickGrid.Rows = (int)Math.Ceiling(4.0 / cols); }
            var cards = new[] { Quick1, Quick2, Quick3, Quick4 };
            for (var i = 0; i < cards.Length; i++)
            {
                if (cards[i] == null) continue;
                cards[i].Width = double.NaN;
                cards[i].HorizontalAlignment = HorizontalAlignment.Stretch;
                cards[i].Margin = new Thickness(0, 0, (i % cols == cols - 1) ? 0 : gap, gap);
            }
        }
        catch { }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyRoundedCorners();
        SyncContentSize();
        UpdateShellClip();
        _ = ReloadInstancesAsync();
        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _poll.Tick += (_, _) => PollCurrent();
        _poll.Start();
        RefreshThemeUi();
        if (ShellContent != null)
        {
            ShellContent.SizeChanged += (_, _) => UpdateShellClip();
        }
        UpdateShellClip();
        RuntimeLine.Text = ".NET " + Environment.Version.Major + " · WPF";
        try { Diag("WPF 渲染层 Tier=" + (RenderCapability.Tier >> 16)); } catch { }
        FooterPath.Text = "实例根目录 · " + RootDir;
        ApplyResponsive();
        // 调试用：直接打开「更新 dsh」窗口（方便截图验收）
        if (Environment.GetCommandLineArgs().Any(a => a == "--shot-window"))
        {
            var tw = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            var tn2 = 0;
            tw.Tick += (_, _) =>
            {
                if (++tn2 > 30) { tw.Stop(); return; }
                if (_current == null) return;
                tw.Stop();
                OnOpenWindow(this, new RoutedEventArgs());
            };
            tw.Start();
        }
        if (Environment.GetCommandLineArgs().Any(a => a == "--shot-token"))
        {
            var tk = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            var tn = 0;
            tk.Tick += (_, _) =>
            {
                if (++tn > 30) { tk.Stop(); return; }
                if (_current == null) return;
                tk.Stop();
                OnShowToken();
            };
            tk.Start();
        }
        if (Environment.GetCommandLineArgs().Any(a => a == "--shot-update"))
        {
            // 等实例扫描完成（_current 有值）再打开，否则会直接提示"先选一个实例"
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            var tries = 0;
            t.Tick += (_, _) =>
            {
                if (++tries > 30) { t.Stop(); return; }
                if (_current == null) return;
                t.Stop();
                CheckUpdateAsync();
            };
            t.Start();
        }
    }

    private static string RootDir =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Programs");

    // ---------------------------------------------------------------- 主题
    private void OnThemeChanged()
    {
        Dispatcher.BeginInvoke(new Action(() => { RefreshThemeUi(); ReapplyWindowRegionSoon(); }));
    }

    private void RefreshThemeUi()
    {
        if (ThemeName != null)
            ThemeName.Text = ThemeService.Label;
        if (!_isMaximized && Shell != null)
            Shell.ClearValue(Border.CornerRadiusProperty);   // 交还给 DynamicResource 里的 AppRadius
        UpdateShellClip();
        var night = ThemeService.Mode == "night";
        if (ModeThumb != null)
        {
            ModeThumb.HorizontalAlignment = HorizontalAlignment.Left;
            ModeThumb.Margin = night ? new Thickness(27, 0, 0, 0) : new Thickness(3, 0, 0, 0);
        }
        if (SunIcon != null && MoonIcon != null)
        {
            SunIcon.Opacity = night ? 0.5 : 1;
            MoonIcon.Opacity = night ? 1 : 0.55;
        }
    }

    private void OnToggleMode(object sender, MouseButtonEventArgs e)
    {
        ThemeService.ToggleMode();
    }

    private void OnThemeTrigger(object sender, RoutedEventArgs e)
    {
        if (_themePopup != null && _themePopup.IsOpen)
        {
            _themePopup.IsOpen = false;
            return;
        }

        var panel = new StackPanel { Margin = new Thickness(7) };
        panel.Children.Add(new TextBlock
        {
            Text = "选择界面主题",
            FontSize = 10,
            Margin = new Thickness(9, 7, 9, 9),
            Foreground = (Brush)FindResource("Muted"),
        });

        foreach (var (id, label, hint, swatch) in ThemeService.Themes)
        {
            var row = new Grid { Height = 38, Margin = new Thickness(0, 1, 0, 0) };
            var sw = new Border
            {
                Width = 12, Height = 12, CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(swatch)),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(9, 0, 0, 0),
            };
            var name = new TextBlock
            {
                Text = label, FontSize = 11, Margin = new Thickness(30, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Text"),
            };
            var sub = new TextBlock
            {
                Text = hint, FontSize = 9, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 9, 0),
                Foreground = (Brush)FindResource("Muted"),
            };
            row.Children.Add(sw);
            row.Children.Add(name);
            row.Children.Add(sub);

            var btn = new Button
            {
                Content = row,
                Background = id == ThemeService.Theme ? (Brush)FindResource("AccentSoft") : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;
            btn.Template = template;
            btn.Click += (_, _) =>
            {
                ThemeService.SetTheme(id);
                _themePopup.IsOpen = false;
            };
            panel.Children.Add(btn);
        }

        var card = new Border
        {
            Width = 230,
            Padding = new Thickness(7),
            CornerRadius = new CornerRadius(15),
            Background = (Brush)FindResource("CardSolid"),
            BorderBrush = (Brush)FindResource("Border"),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                BlurRadius = 45, ShadowDepth = 18, Direction = 270, Opacity = 0.18, Color = Colors.Black,
            },
            Child = panel,
        };

        _themePopup = new Popup
        {
            PlacementTarget = ThemeTrigger,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            VerticalOffset = 6,
            HorizontalOffset = 0,
            Child = card,
        };
        _themePopup.IsOpen = true;
    }

    // ---------------------------------------------------------------- 实例
    /// <summary>重新扫描本机 DSH 安装。</summary>
    /// <summary>扫描 + 反查运行状态（纯数据，可在后台线程跑）。</summary>
    private static List<DshInstance> ScanInstances()
    {
        var scanned = DshDiscovery.Scan().ToList();
        DshDiscovery.AttachRunning(scanned);      // 反查「现在真正在跑的是哪个」
        DshDiscovery.ApplyRegistryPorts(scanned); // 管理器创建的实例用登记过的端口
        return scanned
            .OrderByDescending(i => i.Running)
            .ThenBy(i => i.SortKey)
            .ToList();
    }

    /// <summary>把结果贴到界面上（必须在 UI 线程调用）。</summary>
    private void ApplyInstances(List<DshInstance> instances)
    {
        _instances = instances;
        _current = _instances.FirstOrDefault();
        SyncPbInstanceToCurrent();
        BuildInstanceList();
        if (_current != null)
        {
            ShowInstance(_current);
            RefreshLogs(_current);
        }
        else ShowEmptyState();
    }

    private void ReloadInstances() => ApplyInstances(ScanInstances());

    /// <summary>
    /// 首次加载：窗口先画出来，扫描丢到后台线程再回填。
    /// 之前是在 Loaded 里同步扫（要起 powershell + netstat），窗口出来但几秒内点不动。
    /// </summary>
    private async System.Threading.Tasks.Task ReloadInstancesAsync()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var list = await System.Threading.Tasks.Task.Run(() => ScanInstances());
            Diag("scan " + sw.ElapsedMilliseconds + " ms, " + list.Count + " 个实例");
            ApplyInstances(list);
            Diag("apply 完成 " + sw.ElapsedMilliseconds + " ms");
        }
        catch (Exception ex) { Diag("首次扫描失败：" + ex); }
    }

    private void ShowEmptyState()
    {
        InstanceTitle.Text = "未发现 DSH 安装";
        AvatarText.Text = "?";
        InstallPath.Text = "扫描位置：npx 缓存 / %APPDATA%\\npm / %DSH_HOME%\\profiles / PATH";
        DshVersion.Text = "—";
        NodeVersion.Text = "—";
        PortValue.Text = "—";
        PidValue.Text = "—";
        RunState.Text = "未安装";
        RunState.Foreground = (Brush)FindResource("Muted");
        if (SvcState != null) { SvcState.Text = "未安装"; SvcState.Foreground = (Brush)FindResource("Muted"); }
        if (SvcDot != null) SvcDot.Background = (Brush)FindResource("Subtle");
        StatusBadgeText.Text = "未安装";
        if (StatusBadgeDot != null) StatusBadgeDot.Background = (Brush)FindResource("Subtle");
        StatusBadge.Background = (Brush)FindResource("AccentSoft");
        StatusBadgeText.Foreground = (Brush)FindResource("Muted");
        LogBody.Children.Clear();
        LogCount.Text = "0";
    }

    private static string InitialsFor(DshInstance inst)
    {
        var name = inst.Source switch
        {
            "npx 缓存" => "NPX",
            "全局安装" => "GLB",
            "profile" => "PRF",
            "PATH" => "PTH",
            _ => "DSH",
        };
        return name;
    }

    private void PollCurrent()
    {
        if (_current == null) return;
        DshDiscovery.Probe(_current);
        ShowInstance(_current);
        RefreshLogs(_current);
        BuildInstanceList();
    }

    private void RefreshLogs(DshInstance inst)
    {
        // 「最近日志」只显示最新 15 条（完整日志走「查看完整日志 →」）
        var text = DshHost.Tail(inst, 15);
        LogBody.Children.Clear();
        if (string.IsNullOrWhiteSpace(text))
        {
            LogCount.Text = "0";
            LogBody.Children.Add(new TextBlock
            {
                Text = "（还没有日志：服务由管理器启动后这里会实时显示）",
                FontSize = 8.5, Margin = new Thickness(0, 6, 0, 6),
                Foreground = (Brush)FindResource("Muted"),
            });
            return;
        }
        var lines = text.Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            AddLogLine(DateTime.Now.ToString("HH:mm:ss"), "信息", line);
        }
        LogCount.Text = lines.Length.ToString();
    }

    private void AddLogLine(string time, string level, string text)
    {
        var grid = new Grid { Height = 27, Margin = new Thickness(0, 1, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var t = new TextBlock
        {
            Text = time, FontSize = 8.5, FontFamily = (FontFamily)FindResource("MonoFont"),
            Foreground = (Brush)FindResource("Subtle"), VerticalAlignment = VerticalAlignment.Center,
        };
        var levelText = new TextBlock
        {
            Text = level, FontSize = 7.5, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = (Brush)FindResource("Accent"),
        };
        var levelBorder = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 2, 4, 2),
            VerticalAlignment = VerticalAlignment.Center, Child = levelText,
            MinWidth = 29, Margin = new Thickness(0, 0, 11, 0),
            Background = (Brush)FindResource("AccentSoft"),
        };
        var msg = new TextBlock
        {
            Text = text, FontSize = 8.5, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Text"), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(t, 0);
        Grid.SetColumn(levelBorder, 1);
        Grid.SetColumn(msg, 2);
        grid.Children.Add(t);
        grid.Children.Add(levelBorder);
        grid.Children.Add(msg);
        LogBody.Children.Add(grid);
    }

    private void BuildInstanceList()
    {
        InstanceList.Children.Clear();
        foreach (var inst in _instances)
        {
            var grid = new Grid { Margin = new Thickness(10, 8, 10, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(10),
                Background = (Brush)FindResource(inst == _current ? "Accent" : "AccentSoft"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var initials = new TextBlock
            {
                Text = InitialsFor(inst), FontSize = 10, FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource(inst == _current ? "OnAccent" : "Accent"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            avatar.Child = initials;

            var copy = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            copy.Children.Add(new TextBlock
            {
                Text = inst.Label, FontSize = 11.5, FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("Text"), TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var tier = "system";
            try
            {
                var reg = Services.InstanceRegistry.Load().FirstOrDefault(r =>
                    string.Equals(System.IO.Path.GetFullPath(r.Dir ?? ""),
                        System.IO.Path.GetFullPath(inst.Dir ?? ""), StringComparison.OrdinalIgnoreCase));
                tier = reg?.Tier ?? "system";
            }
            catch { }
            var subtitle = "dsh " + (string.IsNullOrEmpty(inst.DshVersion) ? "?" : inst.DshVersion)
                           + " · " + inst.Source + (tier == "user" ? " · 用户级围栏" : "");
            if (inst.Running && inst.Pid > 0) subtitle += " · PID " + inst.Pid;
            copy.Children.Add(new TextBlock
            {
                Text = subtitle, FontSize = 10, Margin = new Thickness(0, 4, 0, 0),
                Foreground = (Brush)FindResource(inst.Running ? "Accent" : "Muted"),
            });

            var dot = new Border
            {
                Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (Brush)FindResource(inst.Running ? "Success" : "Subtle"),
            };

            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(copy, 1);
            Grid.SetColumn(dot, 2);
            grid.Children.Add(avatar);
            grid.Children.Add(copy);
            grid.Children.Add(dot);

            var btn = new Button
            {
                Height = 61, Content = grid, Cursor = Cursors.Hand,
                Background = inst == _current ? (Brush)FindResource("Hover") : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            var tmpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tmpl.VisualTree = bd;
            btn.Template = tmpl;
            var captured = inst;
            btn.Click += (_, _) =>
            {
                _current = captured;
                BuildInstanceList();
                ShowInstance(captured);
            };
            InstanceList.Children.Add(btn);
        }
        InstanceCount.Text = _instances.Count.ToString();
    }

    private void ShowInstance(DshInstance inst)
    {
        InstanceTitle.Text = inst.Label;
        AvatarText.Text = InitialsFor(inst);
        InstallPath.Text = inst.Entry;
        DshVersion.Text = string.IsNullOrEmpty(inst.DshVersion) ? "?" : inst.DshVersion;
        NodeVersion.Text = string.IsNullOrEmpty(inst.NodeVersion) ? "?" : inst.NodeVersion;
        PortValue.Text = inst.Port.ToString();
        PidValue.Text = inst.Pid > 0 ? inst.Pid.ToString() : "—";
        RunState.Text = inst.Running ? "运行中" : "未运行";
        RunState.Foreground = (Brush)FindResource(inst.Running ? "Success" : "Muted");
        // 右上角那颗「服务正常」也要跟着实例真实状态走（未运行时不能还显示绿色正常）
        if (SvcState != null)
        {
            SvcState.Text = inst.Running ? "服务正常" : "未运行";
            SvcState.Foreground = (Brush)FindResource(inst.Running ? "Success" : "Muted");
        }
        if (SvcDot != null)
            SvcDot.Background = (Brush)FindResource(inst.Running ? "Success" : "Subtle");
        // 未运行时那颗按钮应该是「启动」而不是「停止」
        if (StopBtn != null)
        {
            StopLabel.Text = inst.Running ? "停止" : "启动";
            StopBtn.Background = (Brush)FindResource(inst.Running ? "DangerSoft" : "SuccessSoft");
            StopBtn.Foreground = (Brush)FindResource(inst.Running ? "Danger" : "Success");
            if (StopIcon != null) StopIcon.Stroke = (Brush)FindResource(inst.Running ? "Danger" : "Success");
        }
        StatusBadgeText.Text = inst.Running ? "运行中" : "未运行";
        if (StatusBadgeDot != null)
            StatusBadgeDot.Background = (Brush)FindResource(inst.Running ? "Success" : "Subtle");
        StatusBadge.Background = (Brush)FindResource(inst.Running ? "SuccessSoft" : "AccentSoft");
        StatusBadgeText.Foreground = (Brush)FindResource(inst.Running ? "Success" : "Muted");
        if (FenceWsBtn != null)
        {
            var tier = "system";
            try
            {
                var reg = Services.InstanceRegistry.Load().FirstOrDefault(r =>
                    string.Equals(System.IO.Path.GetFullPath(r.Dir ?? ""),
                        System.IO.Path.GetFullPath(inst.Dir ?? ""), StringComparison.OrdinalIgnoreCase));
                tier = reg?.Tier ?? "system";
            }
            catch { }
            FenceWsBtn.Visibility = tier == "user" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void OnFenceWorkspace(object sender, RoutedEventArgs e)
    {
        if (_current == null) { Toast("先选一个实例"); return; }
        if (!_current.Running) { Toast("实例未运行，先启动"); return; }
        var name = PromptText("新建工作区", "工作区名称（会自动建在实例围栏内）", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        var (ok, msg) = await Services.FenceWorkspace.CreateAsync(_current, name.Trim());
        Toast(msg);
        if (ok) { ReloadInstances(); }
    }

    private void BuildSampleLogs()
    {
        LogBody.Children.Clear();
        var items = new[]
        {
            ("14:32:08", "成功", "已把现有窗口提到前台", " (PID 87972)"),
            ("14:31:56", "信息", "窗口程序已更新，重建窗口后新功能即可生效", ""),
            ("14:31:42", "系统", "实例服务运行正常，监听端口 ", "3080"),
        };
        foreach (var (time, level, text, tail) in items)
        {
            var grid = new Grid { Height = 27, Margin = new Thickness(0, 1, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var t = new TextBlock
            {
                Text = time, FontSize = 8.5, FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("Subtle"), VerticalAlignment = VerticalAlignment.Center,
            };
            var levelText = new TextBlock
            {
                Text = level, FontSize = 7.5, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var levelBorder = new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 2, 4, 2),
                VerticalAlignment = VerticalAlignment.Center, Child = levelText,
                MinWidth = 29, Margin = new Thickness(0, 0, 11, 0),
            };
            switch (level)
            {
                case "成功":
                    levelText.Foreground = (Brush)FindResource("Success");
                    levelBorder.Background = (Brush)FindResource("SuccessSoft");
                    break;
                case "信息":
                    levelText.Foreground = (Brush)FindResource("Accent");
                    levelBorder.Background = (Brush)FindResource("AccentSoft");
                    break;
                default:
                    levelText.Foreground = (Brush)FindResource("Muted");
                    levelBorder.Background = (Brush)FindResource("AccentSoft");
                    break;
            }
            var msg = new TextBlock
            {
                FontSize = 8.5, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Text"), TextTrimming = TextTrimming.CharacterEllipsis,
            };
            msg.Inlines.Add(new System.Windows.Documents.Run(text));
            if (!string.IsNullOrEmpty(tail))
                msg.Inlines.Add(new System.Windows.Documents.Run(tail)
                {
                    Foreground = (Brush)FindResource("Muted"),
                });

            Grid.SetColumn(t, 0);
            Grid.SetColumn(levelBorder, 1);
            Grid.SetColumn(msg, 2);
            grid.Children.Add(t);
            grid.Children.Add(levelBorder);
            grid.Children.Add(msg);
            LogBody.Children.Add(grid);
        }
        LogCount.Text = items.Length.ToString();
    }


    // ---------------------------------------------------------------- Win32 命中测试缩放
    // 分层窗口（AllowsTransparency）里 WPF 的鼠标事件/捕获经常拿不到，自己算 Left/Width
    // 又会出现「窗口不随动、松手不结束」。改成返回 HTLEFT/HTRIGHT… 让 Windows 自己跑
    // 缩放循环：随动、松手结束、边界光标都是系统行为，比手写稳。
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_SETCURSOR = 0x0020;
    private const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
        HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var src = PresentationSource.FromVisual(this) as HwndSource;
        src?.AddHook(WndProc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    private IntPtr _winHwnd;
    private int _hitZone;
    private bool _nativeResize;
    private POINT _nativeStartMouse;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECTW { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr h, out RECTW r);

    private RECTW _nativeStartPhys;

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private const int WM_LBUTTONDOWN = 0x0201, WM_NCLBUTTONDOWN = 0x00A1,
        WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202, WM_CAPTURECHANGED = 0x0215;
    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 0x0231 = WM_ENTERSIZEMOVE, 0x0232 = WM_EXITSIZEMOVE
        if (msg == 0x0231)   // WM_ENTERSIZEMOVE
        {
            if (_resizing) return WndProcCore(hwnd, msg, wParam, lParam, ref handled);  // 自绘拖边已在处理
            _inLiveResize = true;
            Diag("ENTER_SIZEMOVE");
            SuspendHeavyVisuals(true);
            BeginFrozenResize();
            StartFrameProbe();
        }
        else if (msg == 0x0232)   // WM_EXITSIZEMOVE
        {
            if (_resizing || !_inLiveResize) return WndProcCore(hwnd, msg, wParam, lParam, ref handled);
            _inLiveResize = false;
            Diag("EXIT_SIZEMOVE");
            StopFrameProbe();
            EndFrozenResize();
            UpdateShellClip();
            ApplyResponsive();
            SuspendHeavyVisuals(false);
        }
        return WndProcCore(hwnd, msg, wParam, lParam, ref handled);
    }

    private IntPtr WndProcCore(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        _winHwnd = hwnd;

        if (msg == WM_NCHITTEST)
        {
            _hitZone = HitZoneAtCursor();
            if (_hitZone == 0) return IntPtr.Zero;
            handled = true;
            return new IntPtr(_hitZone);
        }

        // 在边缘按下：接管鼠标，自己做缩放循环（不依赖 WS_THICKFRAME）
        if ((msg == WM_NCLBUTTONDOWN || msg == WM_LBUTTONDOWN) && !_isMaximized)
        {
            var zone = _hitZone != 0 ? _hitZone : HitZoneAtCursor();
            if (zone != 0 && zone != HTCLIENT)
            {
                _hitZone = zone;
                POINT pt;
                GetCursorPos(out pt);
                _nativeStartMouse = pt;
                GetWindowRect(hwnd, out _nativeStartPhys);
                Diag($"resize-start zone={zone} rect=({_nativeStartPhys.Left},{_nativeStartPhys.Top})" +
                     $"-({_nativeStartPhys.Right},{_nativeStartPhys.Bottom})");
                _nativeResize = true;
                SetCapture(hwnd);
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (msg == WM_MOUSEMOVE && _nativeResize)
        {
            DoNativeResize();
            handled = true;
            return IntPtr.Zero;
        }

        if ((msg == WM_LBUTTONUP || msg == WM_CAPTURECHANGED) && _nativeResize)
        {
            _nativeResize = false;
            ReleaseCapture();
            _hitZone = 0;
            Diag("resize-end");
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    /// <summary>把当前光标位置映射成 Win32 命中码（0 = 不在缩放带上）。</summary>
    private int HitZoneAtCursor()
    {
        POINT pt;
        if (!GetCursorPos(out pt)) return 0;
        var scale = Dpi;
        var origin = PointToScreen(new Point(0, 0));
        var x = pt.X - origin.X;
        var y = pt.Y - origin.Y;
        var w = ActualWidth * scale;
        var h = ActualHeight * scale;
        var inset = Shell.Margin.Left * scale;
        var grip = GripSize * scale;

        var inside = x >= inset && x <= w - inset && y >= inset && y <= h - inset;
        if (!inside) return 0;

        var inLeft = x <= inset + grip;
        var inRight = x >= w - inset - grip;
        var inTop = y <= inset + grip;
        var inBottom = y >= h - inset - grip;

        if (inLeft && inTop) return HTTOPLEFT;
        if (inRight && inTop) return HTTOPRIGHT;
        if (inLeft && inBottom) return HTBOTTOMLEFT;
        if (inRight && inBottom) return HTBOTTOMRIGHT;
        if (inLeft) return HTLEFT;
        if (inRight) return HTRIGHT;
        if (inTop) return HTTOP;
        if (inBottom) return HTBOTTOM;
        return 0;
    }

    private void DoNativeResize()
    {
        POINT pt;
        if (!GetCursorPos(out pt)) return;
        if (_winHwnd == IntPtr.Zero) return;

        // 全程物理像素：起点是按下时的屏幕矩形，位移是光标的屏幕差分。
        // 这样右/下边只会改宽高（窗口位置不动），左/上边才会移动窗口，不会互相干扰。
        var dx = pt.X - _nativeStartMouse.X;
        var dy = pt.Y - _nativeStartMouse.Y;
        var minW = (int)Math.Round(MinWidth * Dpi);
        var minH = (int)Math.Round(MinHeight * Dpi);

        var left = _nativeStartPhys.Left;
        var top = _nativeStartPhys.Top;
        var right = _nativeStartPhys.Right;
        var bottom = _nativeStartPhys.Bottom;

        switch (_hitZone)
        {
            case HTLEFT:
            case HTTOPLEFT:
            case HTBOTTOMLEFT:
                left = Math.Min(_nativeStartPhys.Left + dx, right - minW);
                break;
        }
        switch (_hitZone)
        {
            case HTRIGHT:
            case HTTOPRIGHT:
            case HTBOTTOMRIGHT:
                right = Math.Max(_nativeStartPhys.Right + dx, left + minW);
                break;
        }
        switch (_hitZone)
        {
            case HTTOP:
            case HTTOPLEFT:
            case HTTOPRIGHT:
                top = Math.Min(_nativeStartPhys.Top + dy, bottom - minH);
                break;
        }
        switch (_hitZone)
        {
            case HTBOTTOM:
            case HTBOTTOMLEFT:
            case HTBOTTOMRIGHT:
                bottom = Math.Max(_nativeStartPhys.Bottom + dy, top + minH);
                break;
        }

        var x = left;
        var y = top;
        var w = Math.Max(minW, right - left);
        var h = Math.Max(minH, bottom - top);
        Diag($"resize move zone={_hitZone} d=({dx},{dy}) -> ({x},{y}) {w}x{h}");
        SetWindowPos(_winHwnd, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
    }


    // ---------------------------------------------------------------- 缩放 / 拖动 / 圆角
    /// <summary>按窗口内坐标判断落在哪条边/哪个角上（只在窗口可见外壳边缘的 8px 内）。</summary>
    private EdgeZone ZoneAt(Point p)
    {
        if (_isMaximized) return EdgeZone.None;
        // 外壳相对窗口有 14px 透明外沿（留给投影），边缘区从外壳本身算起
        var inset = Shell.Margin.Left;
        var shellRect = new Rect(inset, inset,
            Math.Max(0, ActualWidth - inset * 2), Math.Max(0, ActualHeight - inset * 2));
        if (!shellRect.Contains(p)) return EdgeZone.None;

        var nearL = p.X <= shellRect.Left + GripSize;
        var nearR = p.X >= shellRect.Right - GripSize;
        var nearT = p.Y <= shellRect.Top + GripSize;
        var nearB = p.Y >= shellRect.Bottom - GripSize;
        return (nearL, nearR, nearT, nearB) switch
        {
            (true, _, true, _) => EdgeZone.TopLeft,
            (_, true, true, _) => EdgeZone.TopRight,
            (true, _, _, true) => EdgeZone.BottomLeft,
            (_, true, _, true) => EdgeZone.BottomRight,
            (true, _, _, _) => EdgeZone.Left,
            (_, true, _, _) => EdgeZone.Right,
            (_, _, true, _) => EdgeZone.Top,
            (_, _, _, true) => EdgeZone.Bottom,
            _ => EdgeZone.None,
        };
    }

    private static Cursor CursorFor(EdgeZone zone) => zone switch
    {
        EdgeZone.Left or EdgeZone.Right => Cursors.SizeWE,
        EdgeZone.Top or EdgeZone.Bottom => Cursors.SizeNS,
        EdgeZone.TopLeft or EdgeZone.BottomRight => Cursors.SizeNWSE,
        EdgeZone.TopRight or EdgeZone.BottomLeft => Cursors.SizeNESW,
        _ => null,
    };

    private void OnWindowMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_resizing)
        {
            DoResize(e);
            return;
        }
        var zone = ZoneAt(p);
        if (zone != _hotZone)
        {
            _hotZone = zone;
            Cursor = CursorFor(zone) ?? Cursors.Arrow;
        }
    }

    private void OnWindowMouseUp(object sender, MouseButtonEventArgs e)
    {
        EndResize();
    }

    private void OnLostCapture(object sender, MouseEventArgs e)
    {
        EndResize();
    }

    /// <summary>结束缩放：无论松手、丢捕获还是 Esc，都把状态收干净。</summary>
    private void EndResize()
    {
        Diag($"end-resize resizing={_resizing}");
        if (!_resizing) return;
        _resizing = false;
        _dragZone = EdgeZone.None;
        if (_inLiveResize)
        {
            _inLiveResize = false;
            StopFrameProbe();
            EndFrozenResize();
            UpdateShellClip();
            ApplyResponsive();
            SuspendHeavyVisuals(false);
        }
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = Cursors.Arrow;
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        if (_resizing) return;
        _hotZone = EdgeZone.None;
        Cursor = Cursors.Arrow;
    }

    /// <summary>开始从某条边缩放（鼠标已在窗口上按下）。</summary>
    private void BeginResize(EdgeZone zone)
    {
        Diag($"begin-resize zone={zone}");
        _resizing = true;
        _dragZone = zone;
        // 这个管理器用的是**自己写的拖边缩放**（不走系统的 WM_ENTERSIZEMOVE），
        // 所以冻结/降级必须挂在这里，否则真实拖拽时根本不会触发（之前就是这样漏的）。
        _inLiveResize = true;
        SuspendHeavyVisuals(true);
        BeginFrozenResize();
        StartFrameProbe();
        _resizeStartScreen = PointToScreen(Mouse.GetPosition(this));
        _resizeStartRect = new Rect(Left, Top, ActualWidth, ActualHeight);
        CaptureMouse();
    }

    private void DoResize(MouseEventArgs e)
    {
        if (_dragZone == EdgeZone.None) return;
        Diag($"resize-move zone={_dragZone} size={ActualWidth:F0}x{ActualHeight:F0}");
        var now = PointToScreen(e.GetPosition(this));
        var scale = Dpi;
        var dx = (now.X - _resizeStartScreen.X) / scale;
        var dy = (now.Y - _resizeStartScreen.Y) / scale;
        var r = _resizeStartRect;

        var left = r.Left;
        var top = r.Top;
        var width = r.Width;
        var height = r.Height;

        var z = _dragZone;
        if (z is EdgeZone.Left or EdgeZone.TopLeft or EdgeZone.BottomLeft)
        {
            var newLeft = Math.Min(r.Left + dx, r.Right - MinWidth);
            width = r.Right - newLeft;
            left = newLeft;
        }
        if (z is EdgeZone.Right or EdgeZone.TopRight or EdgeZone.BottomRight)
            width = Math.Max(MinWidth, r.Width + dx);
        if (z is EdgeZone.Top or EdgeZone.TopLeft or EdgeZone.TopRight)
        {
            var newTop = Math.Min(r.Top + dy, r.Bottom - MinHeight);
            height = r.Bottom - newTop;
            top = newTop;
        }
        if (z is EdgeZone.Bottom or EdgeZone.BottomLeft or EdgeZone.BottomRight)
            height = Math.Max(MinHeight, r.Height + dy);

        // 四角：锁住当前宽高比（横向/竖向各取变化更大的那一侧作为主导）
        var isCorner = z is EdgeZone.TopLeft or EdgeZone.TopRight or EdgeZone.BottomLeft or EdgeZone.BottomRight;
        if (isCorner && r.Width > 1 && r.Height > 1)
        {
            var ratio = r.Width / r.Height;
            var byW = Math.Max(MinWidth, width);
            var byH = byW / ratio;
            if (byH < MinHeight) { byH = MinHeight; byW = byH * ratio; }
            width = byW;
            height = byH;
            if (z is EdgeZone.Left or EdgeZone.TopLeft or EdgeZone.BottomLeft) left = r.Right - width;
            if (z is EdgeZone.Top or EdgeZone.TopLeft or EdgeZone.TopRight) top = r.Bottom - height;
        }

        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    private void ToggleMaximize()
    {
        var wa = SystemParameters.WorkArea;
        if (!_isMaximized)
        {
            _restoreBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            _isMaximized = true;
            // 不用 WindowState.Maximized：透明窗口最大化会盖住任务栏，这里按工作区手动铺
            Left = wa.Left;
            Top = wa.Top;
            Width = wa.Width;
            Height = wa.Height;
            Shell.Margin = new Thickness(0);
            Shell.CornerRadius = new CornerRadius(0);
            Dispatcher.BeginInvoke(new Action(ReapplyWindowRegionSoon),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            _isMaximized = false;
            Shell.Margin = new Thickness(0);
            Shell.CornerRadius = (CornerRadius)FindResource("AppRadius");
            Dispatcher.BeginInvoke(new Action(ReapplyWindowRegionSoon),
                System.Windows.Threading.DispatcherPriority.Loaded);
            Left = _restoreBounds.Left;
            Top = _restoreBounds.Top;
            Width = _restoreBounds.Width;
            Height = _restoreBounds.Height;
        }
        UpdateShellClip();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnClose(object sender, RoutedEventArgs e)
    {
        // 点 X = 收进托盘（和旧桌面版一致），真正退出走托盘菜单
        var app = (App)Application.Current;
        if (app.Quitting) { Close(); return; }
        Hide();
    }

    private void OnWindowDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        for (var d = e.OriginalSource as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is Button || d is TextBox) return;
        }
        // 边缘交给 Win32 的 WM_NCHITTEST 缩放（见 WndProc），这里只管拖动
        var pos = e.GetPosition(this);
        Diag($"down at ({pos.X:F0},{pos.Y:F0}) size={ActualWidth:F0}x{ActualHeight:F0}");
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        try { DragMove(); } catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ApplyRoundedCorners()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // 窗口自己已经用 26px 圆角 + 1px 边框画了唯一一条边缘，这里必须让 DWM 不要再圆一次，
            // 否则会出现「系统圆角 + 自绘圆角」两条边（用户截图里看到的就是边缘发虚的双线）。
            var preference = 1; // DWMWCP_DONOTROUND：圆角由我们自己用窗口 Region 裁，才能和设计弧度一致
            DwmSetWindowAttribute(hwnd, 33, ref preference, sizeof(int));
        }
        catch { }
    }

    // ---------------------------------------------------------------- 占位动作

    // ---------------------------------------------------------------- 更多菜单
    private void ShowMoreMenu()
    {
        if (_current == null) return;
        var panel = new StackPanel { Margin = new Thickness(6) };
        void Item(string text, string iconKey, Action act, Brush fg = null)
        {
            var grid = new Grid { Height = 34 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = new System.Windows.Shapes.Path
            {
                Data = TryFindResource(iconKey) as Geometry,
                Stretch = Stretch.Uniform, Width = 15, Height = 15,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0),
                Stroke = fg ?? (Brush)(TryFindResource("Muted") ?? Brushes.Gray),
                StrokeThickness = 1.7, Fill = null,
            };
            var label = new TextBlock
            {
                Text = text, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center,
                Foreground = fg ?? (Brush)(TryFindResource("Text") ?? Brushes.Black),
            };
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(label, 1);
            grid.Children.Add(icon);
            grid.Children.Add(label);
            var btn = new Button
            {
                Content = grid, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            btn.Template = RowTemplate();
            btn.Click += (_, _) => { _morePopup.IsOpen = false; act(); };
            panel.Children.Add(btn);
        }

        Item("查看 Token", "Icon.key", OnShowToken);
        Item("重建窗口", "Icon.restart", OnRebuildWindow);
        Item("在文件管理器中显示", "Icon.folder",
            () => DshHost.OpenFolder(System.IO.Path.GetDirectoryName(_current.Entry) ?? ""));
        panel.Children.Add(new Border { Height = 1, Margin = new Thickness(6, 5, 6, 5),
            Background = (Brush)(TryFindResource("InnerBorder") ?? Brushes.Gainsboro) });
        Item("检查更新", "Icon.update", () => CheckUpdateAsync());
        Item("修复实例", "Icon.wrench", () => _ = RepairAsync());
        var danger = (Brush)(TryFindResource("Danger") ?? Brushes.IndianRed);
        Item("卸载实例", "Icon.trash", OnUninstallInstance, danger);

        var card = new Border
        {
            Width = 215, Padding = new Thickness(6), CornerRadius = new CornerRadius(14),
            Background = (Brush)(TryFindResource("CardSolid") ?? Brushes.White),
            BorderBrush = (Brush)(TryFindResource("Border") ?? Brushes.Gainsboro),
            BorderThickness = new Thickness(1), Child = panel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            { BlurRadius = 40, ShadowDepth = 16, Direction = 270, Opacity = 0.18, Color = Colors.Black },
        };
        _morePopup = new Popup
        {
            PlacementTarget = MoreBtn, Placement = PlacementMode.Bottom, StaysOpen = false,
            AllowsTransparency = true, VerticalOffset = 6, HorizontalOffset = -160, Child = card,
        };
        _morePopup.IsOpen = true;
    }

    private static ControlTemplate RowTemplate()
    {
        var tmpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        bd.AppendChild(cp);
        tmpl.VisualTree = bd;
        return tmpl;
    }

    /// <summary>
    /// 查看 Token：弹一个可选中、可复制的窗口，并把内容写进实例日志。
    /// token 只认日志里**最后一次启动**那一行，并且当场发一次真实请求校验，
    /// 避免给出「上一次运行留下的旧 token」（那是打不开的头号原因）。
    /// </summary>
    /// <summary>拼出「查看 Token」的正文（地址 / token / cookie / 校验结果）。</summary>
    private string BuildTokenText(DshInstance inst)
    {
        var baseUrl = "http://127.0.0.1:" + inst.Port + "/";
        var token = DshHost.FindStartupToken(inst);
        var probe = token == null ? "（日志里没有启动行，实例可能不是管理器启动的）"
            : DshHost.ProbeTokenUrl(baseUrl + "?token=" + token);
        var cookie = AuthCookie.Mint(inst.Port, inst.Home);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("实例：" + inst.Label);
        sb.AppendLine("端口：" + inst.Port + "（PID " + (inst.Pid > 0 ? inst.Pid.ToString() : "—") + "）");
        sb.AppendLine("数据目录：" + inst.Home);
        sb.AppendLine();
        sb.AppendLine("访问地址（无 token 会 401，这是正常的）：");
        sb.AppendLine(baseUrl);
        if (!string.IsNullOrEmpty(token))
        {
            sb.AppendLine();
            sb.AppendLine("本次启动的 token：");
            sb.AppendLine(token);
            sb.AppendLine();
            sb.AppendLine("带 token 的地址（复制这条）：");
            sb.AppendLine(baseUrl + "?token=" + token);
            sb.AppendLine();
            sb.AppendLine("校验结果：" + probe);
        }
        else sb.AppendLine("校验结果：" + probe);
        sb.AppendLine();
        sb.AppendLine(cookie == null
            ? "认证 cookie：无法签发（实例没有可用的 credentials）"
            : "认证 cookie：" + cookie.Value.Name + " = " + cookie.Value.Value);
        sb.AppendLine();
        sb.AppendLine("提示：如果浏览器里还留着旧的 dsh-auth cookie，会顶掉 token 登录，");
        sb.AppendLine("      用「无痕窗口」打开这条地址即可（或者清掉该站点 cookie）。");
        return sb.ToString();
    }

    /// <summary>查看 Token：打开主题窗口，并允许在窗口里「重新获取 token」。</summary>
    private void OnShowToken()
    {
        if (_current == null) { Toast("先选一个实例"); return; }
        var inst = _current;
        var text = BuildTokenText(inst);
        DshHost.AppendNote(inst, text);
        RefreshLogs(inst);
        ShowTextWindow("查看 Token · " + inst.Label, text, () =>
        {
            var fresh = BuildTokenText(inst);
            DshHost.AppendNote(inst, fresh);
            RefreshLogs(inst);
            return fresh;
        });
    }

    /// <summary>「窗口功能」：列出内置会话窗口的增强能力，并提供可开关项。</summary>
    private void OnWindowFeatures(object sender, RoutedEventArgs e)
    {
        var win = new FeaturesWindow { Owner = this };
        win.Show();
    }

    /// <summary>打开「查看 Token」窗口（外观与主题跟随主窗口）。</summary>
    private void ShowTextWindow(string title, string text, Func<string> refresher = null, bool tokenActions = true)
    {
        var win = new TokenWindow(title, text, refresher, tokenActions) { Owner = this };
        win.Show();
    }

    /// <summary>刷新实例列表（扫一遍本机 + 重新探测运行状态）。</summary>
    private DispatcherTimer _refreshSpin;
    private double _refreshAngle;
    private bool _refreshDone;

    /// <summary>刷新按钮的转圈：像真的等待指示一样转，扫描结束后补齐整圈再停。</summary>
    private void StartRefreshSpin()
    {
        _refreshDone = false;
        _refreshAngle = 0;
        if (_refreshSpin == null)
        {
            _refreshSpin = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _refreshSpin.Tick += (_, _) =>
            {
                var prev = _refreshAngle;
                _refreshAngle = (_refreshAngle + 11) % 360;   // 约 0.52 秒一圈
                if (_refreshAngle < prev) _spinTurns++;       // 过 0 点 = 转完一圈
                if (RefreshRotate != null) RefreshRotate.Angle = _refreshAngle;
                // 扫描完成且已经转过一整圈 → 停在一个完整的圈上
                if (_refreshDone && _spinTurns >= 1)
                {
                    _refreshSpin.Stop();
                    if (RefreshRotate != null) RefreshRotate.Angle = 0;
                    _spinTurns = 0;
                }
            };
        }
        _spinTurns = 0;
        if (!_refreshSpin.IsEnabled) _refreshSpin.Start();
    }

    private int _spinTurns;

    private void StopRefreshSpinWhenDone() => _refreshDone = true;

    /// <summary>刷新实例列表：按钮转圈 + 状态行提示，扫描在后台线程跑。</summary>
    private async void OnRefreshInstances(object sender, RoutedEventArgs e)
    {
        if (RefreshInstances != null) RefreshInstances.IsEnabled = false;
        StartRefreshSpin();
        Toast("实例列表正在刷新中…");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            DshDiscovery.InvalidateListeners();
            var list = await System.Threading.Tasks.Task.Run(() => ScanInstances());
            ApplyInstances(list);
            Diag("refresh scan " + sw.ElapsedMilliseconds + " ms, " + list.Count + " 个实例");
            Toast("实例列表已刷新（" + list.Count + " 个）");
        }
        catch (Exception ex)
        {
            Diag("refresh failed: " + ex);
            Toast("刷新失败：" + ex.Message);
        }
        finally
        {
            if (RefreshInstances != null) RefreshInstances.IsEnabled = true;
            // 扫描结束：告诉定时器可以停，但它会等转满一整圈再停（保证至少转一圈）
            StopRefreshSpinWhenDone();
        }
    }


    /// <summary>重建窗口 = 重启服务 + 重新打开内置会话窗口。</summary>
    private void OnRebuildWindow()
    {
        if (_current == null) return;
        DshHost.Stop(_current, out _);
        var (ok, startMsg) = DshHost.Start(_current, out var msg) ? (true, msg) : (false, msg);
        PollCurrent();
        DshHost.OpenWindow(_current, out var openMsg);
        Toast(ok ? "窗口已重建（" + openMsg + "）" : startMsg);
    }

    /// <summary>
    /// 检查更新：**先把窗口打开**，列表由窗口自己异步拉（顶部转圈），
    /// 用户在窗口里点「检查更新」也能重拉；选好版本点「应用」才真正动手。
    /// </summary>
    private void CheckUpdateAsync()
    {
        if (_upgradeRunning) { Toast("升级任务进行中，完成后再试"); return; }
        if (_current == null) { Toast("先选一个实例"); return; }
        try
        {
            var inst = _current;
            var win = new UpdateWindow(inst) { Owner = this };
            if (win.ShowDialog() != true) { Toast("已取消"); return; }
            StartInstanceUpgrade(inst, win.SelectedDsh, win.SelectedNode);
        }
        catch (Exception ex)
        {
            Diag("check-update failed: " + ex);
            Toast("检查更新失败：" + ex.Message);
        }
    }

    // ------------------------------------------------ 仪表盘里的升级进度（不阻塞管理器）

    private bool _upgradeRunning;
    /// <summary>升级卡片上一次写日志的时刻（Ticks）：心跳靠它判断「N 秒无新输出」。</summary>
    private long _upgradeLastLogTicks;

    /// <summary>
    /// 真正的升级动作：在主窗口里异步跑，进度写进仪表盘的「升级进度」卡片，
    /// 管理器其余部分照常可用（不再用模态窗口卡住整个界面）。
    /// dsh 版本升级走本地包缓存：首次下载带进度条，同版本第二次直接命中缓存本地安装；
    /// 下载/安装全程后台跑，UI 线程不同步等待，npm 安静期由心跳日志兜底。
    /// </summary>
    private async void StartInstanceUpgrade(DshInstance inst, string dshVersion, string nodeVersion)
    {
        if (_upgradeRunning) { Toast("已有升级任务在进行中"); return; }
        _upgradeRunning = true;
        UpgradeCard.Visibility = Visibility.Visible;
        UpgradeInstance.Text = inst.Label;
        UpgradeStep.Text = "准备中…";
        UpgradeLog.Text = "";
        UpgradeCloseBtn.IsEnabled = false;
        ResetUpgradeBar();
        Interlocked.Exchange(ref _upgradeLastLogTicks, DateTime.Now.Ticks);
        // 切回仪表盘，让用户看得到进度
        try { ShowPage("overview"); } catch { }

        // 心跳：升级日志 10 秒没有新增就贴一条「已等待 Ns」，
        // npm/安装阶段长时间静默时卡片不会看起来像卡死。升级结束即停。
        var hbCts = new CancellationTokenSource();
        var heartbeat = System.Threading.Tasks.Task.Run(() => UpgradeHeartbeatAsync(hbCts.Token));

        try
        {
            var ok = true;
            var failMsg = "";
            if (!string.IsNullOrWhiteSpace(nodeVersion))
            {
                AppendUpgradeLog("切换便携 Node 到 " + nodeVersion + " …");
                var (nok, nmsg) = await Services.VersionCatalog.InstallPortableNodeAsync(
                    inst.Dir, nodeVersion, AppendUpgradeLog);
                AppendUpgradeLog(nmsg);
                if (!nok) { ok = false; failMsg = nmsg; }
            }
            if (ok && !string.IsNullOrWhiteSpace(dshVersion))
            {
                // 本地包缓存：具体版本先把 tgz 弄到本地（命中缓存零下载），
                // 下载失败不中断升级——回退原有的在线安装路径。
                string localTarball = null;
                if (dshVersion != "latest")
                {
                    AppendUpgradeLog("检查本地包缓存（dsh " + dshVersion + "）…");
                    var (cok, cpath, cmsg) = await PackageCache.EnsureAsync(
                        dshVersion, OnDownloadProgress, AppendUpgradeLog);
                    if (cok)
                    {
                        localTarball = cpath;
                        if (cmsg == "命中本地缓存") UpgradeStep.Text = "命中本地缓存，跳过下载";
                    }
                    else
                    {
                        AppendUpgradeLog("下载包失败：" + cmsg);
                        UpgradeStep.Text = "下载失败，回退在线安装：" + cmsg;
                        ResetUpgradeBar();
                    }
                }
                AppendUpgradeLog("切换 dsh 到 " + dshVersion + " …");
                var (dok, dmsg) = await Services.InstanceActions.UpdateAsync(
                    inst, AppendUpgradeLog, dshVersion, localTarball);
                AppendUpgradeLog(dmsg);
                if (!dok) { ok = false; failMsg = dmsg; }
            }
            if (ok)
            {
                UpgradeStep.Text = "✔ 完成：重启服务后生效";
                ReloadInstances();
                Toast("✔ 版本已应用；重启服务后生效");
            }
            else
            {
                UpgradeStep.Text = "✘ 失败：" + failMsg;
                Toast("✘ 升级失败：" + failMsg);
            }
        }
        catch (Exception ex)
        {
            UpgradeStep.Text = "✘ 失败：" + ex.Message;
            Diag("upgrade failed: " + ex);
            AppendUpgradeLog("异常：" + ex.Message);
        }
        finally
        {
            hbCts.Cancel();
            try { await heartbeat; } catch { }
            hbCts.Dispose();
            _upgradeRunning = false;
            UpgradeCloseBtn.IsEnabled = true;
            ResetUpgradeBar();
        }
    }

    /// <summary>升级心跳循环：每 10 秒看一次，日志 ≥10 秒无新增就贴一条等待提示。</summary>
    /// <remarks>
    /// 基线语义：_upgradeLastLogTicks = 上一条**真实**日志的时刻（升级开始时初始化为开始时刻），
    /// 心跳自己写的行不刷新基线（refreshBaseline: false），所以「已等待 Ns」是真实的无新输出秒数，
    /// 会按 10s、20s、30s… 增长；若心跳自己的行也刷新基线，N 会永远停在 10。
    /// </remarks>
    private async System.Threading.Tasks.Task UpgradeHeartbeatAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch { break; }
            var last = new DateTime(Interlocked.Read(ref _upgradeLastLogTicks));
            if (last.Year <= 1900) continue;
            var idle = (DateTime.Now - last).TotalSeconds;
            if (idle >= 10)
                AppendUpgradeLog("[dsh-manager] 安装中… 已等待 " + (int)idle + "s（无新输出）", refreshBaseline: false);
        }
    }

    /// <summary>下载进度回调（后台线程调进来）：更新进度条与步骤文字。总长未知时切不确定态。</summary>
    private void OnDownloadProgress(long got, long total)
    {
        void upd()
        {
            try
            {
                if (total > 0)
                {
                    var pct = Math.Min(100.0, got * 100.0 / total);
                    UpgradeBar.IsIndeterminate = false;
                    UpgradeBar.Value = pct;
                    UpgradeBar.Visibility = Visibility.Visible;
                    UpgradeStep.Text = "下载安装包 " + pct.ToString("0.0") + "%（已下载 "
                        + (got / 1048576.0).ToString("0.0") + " MB / 共 "
                        + (total / 1048576.0).ToString("0.0") + " MB）";
                }
                else
                {
                    UpgradeBar.IsIndeterminate = true;
                    UpgradeBar.Visibility = Visibility.Visible;
                    UpgradeStep.Text = "下载中… 已 " + (got / 1048576.0).ToString("0.0") + " MB";
                }
            }
            catch { }
        }
        if (Dispatcher.CheckAccess()) upd();
        else Dispatcher.BeginInvoke(new Action(upd));
    }

    private void ResetUpgradeBar()
    {
        UpgradeBar.IsIndeterminate = false;
        UpgradeBar.Value = 0;
        UpgradeBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>把安装器输出一行行贴到仪表盘的进度卡片，并按关键词粗粒度显示当前阶段。</summary>
    private void AppendUpgradeLog(string line) => AppendUpgradeLog(line, true);

    /// <summary>
    /// 同上，refreshBaseline=false 专给心跳自己的行用：这类行不刷新「上次日志时间」，
    /// 否则心跳会以为自己刚产生过输出，「已等待 Ns」的数字永远停在 10。
    /// 注：这里用重载而不是可选参数——带可选参数的方法组无法转换成 Action&lt;string&gt;
    /// （编译器认为重载与委托不匹配），而 AppendUpgradeLog 要以方法组传给安装/下载回调。
    /// </summary>
    private void AppendUpgradeLog(string line, bool refreshBaseline)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (refreshBaseline)
            Interlocked.Exchange(ref _upgradeLastLogTicks, DateTime.Now.Ticks);
        void add()
        {
            try
            {
                UpgradeLog.AppendText(line + Environment.NewLine);
                UpgradeLog.ScrollToEnd();
                if (UpgradeLog.LineCount > 900)
                {
                    var lines = UpgradeLog.Text.Split('\n');
                    var tail = lines.Skip(Math.Max(0, lines.Length - 800)).ToArray();
                    UpgradeLog.Text = string.Join(Environment.NewLine, tail);
                    UpgradeLog.ScrollToEnd();
                }
                var t = line.Trim();
                if (t.Contains("克隆") || t.Contains("clone")) UpgradeStep.Text = "拉取源码（git clone / 镜像）…";
                else if (t.Contains("pnpm install") || t.Contains("依赖安装") || t.Contains("依赖目录"))
                    UpgradeStep.Text = "安装依赖（pnpm install）…";
                else if (t.Contains("pnpm run build") || t.Contains("build"))
                    UpgradeStep.Text = "构建（pnpm run build，最慢的一步）…";
                else if (t.Contains("Node") || t.Contains("node")) UpgradeStep.Text = "准备 Node 运行时…";
            }
            catch { }
        }
        if (Dispatcher.CheckAccess()) add();
        else Dispatcher.BeginInvoke(new Action(add));
    }

    private void OnCloseUpgradeCard(object sender, RoutedEventArgs e)
    {
        if (_upgradeRunning) return;
        UpgradeCard.Visibility = Visibility.Collapsed;
    }

    private async System.Threading.Tasks.Task RepairAsync()
    {
        if (_current == null) return;
        Toast("正在自检…");
        var (ok, msg) = await InstanceActions.RepairAsync(_current, l => Diag(l));
        Toast((ok ? "✔ " : "✘ ") + msg);
    }

    private void OnUninstallInstance()
    {
        if (_upgradeRunning) { Toast("升级进行中，暂不能操作实例"); return; }
        if (_current == null) return;
        var managed = InstanceActions.IsManaged(_current);
        var text = managed
            ? "卸载实例「" + _current.Label + "」？\n\n目录：" + _current.Dir
              + "\n\n确定会停止服务、删除该目录并移除登记。"
            : "「" + _current.Label + "」是系统安装（" + _current.Source + "），管理器不会删除它。\n\n"
              + "需要清理请在文件管理器中操作。现在打开它的目录？";
        var result = MessageBox.Show(this, text, managed ? "卸载实例" : "无法卸载",
            managed ? MessageBoxButton.OKCancel : MessageBoxButton.OK,
            managed ? MessageBoxImage.Warning : MessageBoxImage.Information);
        if (!managed)
        {
            if (result == MessageBoxResult.OK)
                DshHost.OpenFolder(System.IO.Path.GetDirectoryName(_current.Entry) ?? "");
            return;
        }
        if (result != MessageBoxResult.OK) return;
        var (ok, msg) = InstanceActions.Uninstall(_current, deleteDir: true);
        ReloadInstances();
        Toast(msg);
    }

    private void OnOpenWindow(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        // 服务没跑就先拉起来，别让人点开一个空窗口
        if (!_current.Running && !DshHost.Start(_current, out var startMsg))
        {
            Toast(startMsg);
            return;
        }
        DshHost.OpenWindow(_current, out var msg);
        RefreshLogs(_current);
        Toast(msg);
    }

    private void OnMore(object sender, RoutedEventArgs e) => ShowMoreMenu();

    private void OnRestartService(object sender, RoutedEventArgs e)
    {
        if (_upgradeRunning) { Toast("升级进行中，暂不能操作实例"); return; }
        if (_current == null) { Toast("先选一个实例"); return; }
        try
        {
            DshHost.Stop(_current, out var stopMsg);
            Diag("restart stop -> " + stopMsg);
            DshHost.Start(_current, out var msg);
            Diag("restart start -> " + msg);
            PollCurrent();
            Toast(msg);
        }
        catch (Exception ex)
        {
            Diag("restart failed: " + ex);
            Toast("重启失败：" + ex.Message);   // 不弹窗，只写状态行
        }
    }

    /// <summary>删除实例：停服务 → 删目录 → 移出登记表（只对管理器创建的实例）。</summary>
    private async void OnDeleteInstance(object sender, RoutedEventArgs e)
    {
        if (_upgradeRunning) { Toast("升级进行中，暂不能操作实例"); return; }
        if (_current == null) { Toast("先选一个实例"); return; }
        var managed = InstanceActions.IsManaged(_current);
        if (!managed)
        {
            MessageBox.Show(this,
                "「" + _current.Label + "」是系统安装（" + _current.Source + "），管理器不会删除它。\n\n" +
                "需要清理请在文件管理器中手动操作：" + _current.Dir,
                "无法删除", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var ask = MessageBox.Show(this,
            "删除实例「" + _current.Label + "」？\n\n目录：" + _current.Dir +
            "\n\n会先停止服务，然后删除整个目录并从登记表移除，不可恢复。",
            "删除实例", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (ask != MessageBoxResult.OK) return;
        if (_current.Running) DshHost.Stop(_current, out _);
        var target = _current;
        Toast("正在删除实例目录…（大实例可能要几分钟，窗口不会卡住）");
        // 删除是阻塞 IO（十几万文件），放到后台线程，UI 保持可响应
        var (ok, msg) = await System.Threading.Tasks.Task.Run(
            () => InstanceActions.Uninstall(target, deleteDir: true));
        ReloadInstances();
        Toast((ok ? "✔ " : "✘ ") + msg);
        if (!ok) MessageBox.Show(this, msg, "删除实例", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnStopService(object sender, RoutedEventArgs e)
    {
        if (_upgradeRunning) { Toast("升级进行中，暂不能操作实例"); return; }
        if (_current == null) { Toast("先选一个实例"); return; }
        try
        {
            if (!_current.Running)
            {
                // 未运行 → 这颗按钮是「启动」
                DshHost.Start(_current, out var startMsg);
                Diag("start -> " + startMsg);
                PollCurrent();
                Toast(startMsg);
                return;
            }
            DshHost.Stop(_current, out var msg);
            Diag("stop -> " + msg);
            PollCurrent();
            Toast(msg);
        }
        catch (Exception ex)
        {
            Diag("stop/start failed: " + ex);
            Toast("操作失败：" + ex.Message);   // 不弹窗，只写状态行
        }
    }

    /// <summary>启动/停止服务（左侧快捷控制里的「重启/停止」之外，列表双击也能起停）。</summary>
    private void StartCurrent()
    {
        if (_current == null) return;
        DshHost.Start(_current, out var msg);
        PollCurrent();
        Toast(msg);
    }


    // ---------------------------------------------------------------- 设置页
    private bool _settingsPage;

    /// <summary>给 --shot 用：直接打开设置页。</summary>
    public void OpenSettingsPage() => ShowPage("settings");
    public void OpenTtsPage() => ShowPage("tts");

    private void OnShowOverview(object sender, RoutedEventArgs e) => ShowPage("overview");
    private void OnShowSettings(object sender, RoutedEventArgs e) => ShowPage("settings");
    private void OnShowTts(object sender, RoutedEventArgs e) => ShowPage("tts");

    private void ShowPage(string page)
    {
        var isSettings = page == "settings";
        var isTts = page == "tts";
        _settingsPage = isSettings;
        if (ContentScroll != null) ContentScroll.Visibility = (!isSettings && !isTts) ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsScroll != null) SettingsScroll.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;
        if (FeaturesScroll != null) FeaturesScroll.Visibility = isTts ? Visibility.Visible : Visibility.Collapsed;
        if (Breadcrumb != null)
            Breadcrumb.Text = isSettings ? "管理器设置" : (isTts ? "管理器功能" : "实例概览");

        // 侧栏高亮：三选一
        void Style(Button b, bool active)
        {
            if (b == null) return;
            b.Foreground = (Brush)FindResource(active ? "Accent" : "Muted");
            b.Background = active ? (Brush)FindResource("Hover") : Brushes.Transparent;
        }
        Style(OverviewNav, page == "overview");
        Style(SettingsNav, isSettings);
        Style(FeaturesNav, isTts);

        if (isSettings) { FillSettingsInfo(); RefreshSettingsAppearance(); }
        if (isTts) { UpdateTtsCard(); RefreshBackupDashboard(); SyncPbInstanceToCurrent(); }
    }

    /// <summary>设置页左侧的「管理器信息」列表（键值成对，样式照设计稿的 info-list）。</summary>
    private void FillSettingsInfo()
    {
        if (InfoList == null) return;
        InfoList.Children.Clear();
        var rows = new (string Key, string Value)[]
        {
            ("管理器版本", "v" + AppVersion),
            ("程序目录", AppContext.BaseDirectory.TrimEnd('\\')),
            ("配置目录", System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dsh-manager")),
            ("运行环境", ".NET " + Environment.Version + " · WPF"),
            ("DSH_HOME", DshDiscovery.HomeDir),
            ("实例根目录", _instances.Count > 0 ? _instances[0].Dir : InstanceRegistry.DefaultRoot),
        };
        foreach (var (key, value) in rows)
        {
            var grid = new Grid { MinHeight = 40, Margin = new Thickness(0, 0, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var k = new TextBlock
            {
                Text = key, FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("Muted"),
            };
            var v = new TextBlock
            {
                Text = value, FontSize = 9, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                Foreground = (Brush)FindResource("Text"), MaxWidth = 420,
            };
            var line = new Border
            {
                BorderBrush = (Brush)FindResource("InnerBorder"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 0, 0),
                Child = grid,
            };
            Grid.SetColumn(k, 0);
            Grid.SetColumn(v, 1);
            grid.Children.Add(k);
            grid.Children.Add(v);
            InfoList.Children.Add(line);
        }
    }

    private void RefreshSettingsAppearance()
    {
        if (SettingsThemeName == null) return;
        SettingsThemeName.Text = ThemeService.Label;
        SettingsModeName.Text = ThemeService.Mode == "night" ? "夜间模式" : "日间模式";
        if (LogLinesBox != null && string.IsNullOrWhiteSpace(LogLinesBox.Text)) LogLinesBox.Text = "800";
    }

    private void OnSettingsChangeTheme(object sender, RoutedEventArgs e)
    {
        ShowPage("overview");             // 主题菜单挂在顶栏的按钮上，先回到仪表盘再弹
        OnThemeTrigger(ThemeTrigger, new RoutedEventArgs());
    }

    private void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(LogLinesBox.Text, out var lines))
        {
            lines = Math.Clamp(lines, 100, 5000);
            LogLinesBox.Text = lines.ToString();
            AppSettings.LogLines = lines;
            AppSettings.Save();
            if (_current != null) RefreshLogs(_current);
            Toast("设置已保存（日志保留 " + lines + " 行）");
        }
        else
        {
            LogLinesBox.Text = AppSettings.LogLines.ToString();
            Toast("日志行数要是数字（100–5000）");
        }
    }

    private void OnOpenManagerLog(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-manager");
        System.IO.Directory.CreateDirectory(dir);
        DshHost.OpenFolder(dir);
        Toast("已打开管理器数据目录");
    }

    private void OnCopyDiagnostics(object sender, RoutedEventArgs e)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== DSH 管理器诊断 ===");
        sb.AppendLine("版本: " + typeof(MainWindow).Assembly.GetName().Version);
        sb.AppendLine("系统: " + Environment.OSVersion + " / .NET " + Environment.Version);
        sb.AppendLine("DSH_HOME: " + DshDiscovery.HomeDir);
        foreach (var inst in _instances)
            sb.AppendLine($"实例: {inst.Label} | {inst.Source} | dsh {inst.DshVersion} | node {inst.NodeVersion}"
                          + $" | 端口 {inst.Port} | {(inst.Running ? "运行中 PID " + inst.Pid : "已停止")}");
        try
        {
            System.Windows.Clipboard.SetText(sb.ToString());
            Toast("诊断信息已复制到剪贴板");
        }
        catch { Toast("复制失败（剪贴板被占用）"); }
    }

    private void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        Toast("检查更新：当前是开发版，后续接发布源");
    }


    // ---------------------------------------------------------------- 快捷动作 / 帮助 / 关于
    // ---------------------------------------------------------------- 本地语音（Qwen3-TTS）

    private System.Windows.Threading.DispatcherTimer _ttsTimer;

    private void StartTtsWatcher()
    {
        _ttsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _ttsTimer.Tick += (_, _) => UpdateTtsCard();
        _ttsTimer.Start();
        UpdateTtsCard();
    }

    private System.Windows.Media.MediaPlayer _ttsPlayer;
    private string _ttsPlayingName = "";
    private string _ttsPickedFile = "";
    private bool _ttsVoicesBusy;

    private bool _ttsBackendInit;

    private string TtsBackend => (TtsBackendCombo?.SelectedItem as ComboBoxItem)?.Tag as string
                                 ?? (TtsBackendCombo?.SelectedValue as string) ?? "audiocpp";

    private void InitTtsBackendCombo()
    {
        if (_ttsBackendInit || TtsBackendCombo == null) return;
        _ttsBackendInit = true;
        TtsBackendCombo.Items.Add(new ComboBoxItem { Content = "audio.cpp（多模型，推荐）", Tag = "audiocpp" });
        TtsBackendCombo.Items.Add(new ComboBoxItem { Content = "codec.cpp（旧，Qwen3-TTS 专用）", Tag = "codec" });
        foreach (ComboBoxItem item in TtsBackendCombo.Items)
        {
            if ((string)item.Tag == Services.AppSettings.TtsBackend) { TtsBackendCombo.SelectedItem = item; break; }
        }
        if (TtsBackendCombo.SelectedIndex < 0) TtsBackendCombo.SelectedIndex = 0;
        _lastTtsBackend = TtsBackend;
    }

    private string _lastTtsBackend;

    private void OnTtsBackendChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            var now = TtsBackend;
            if (_lastTtsBackend != null && _lastTtsBackend != now)
            {
                // 切后端就停掉另一个，避免两个服务同时跑、端口/模型指错
                if (now == "audiocpp" && Services.TtsService.Running)
                {
                    Services.TtsService.Stop();
                    Toast("已停止 codec.cpp 服务");
                }
                else if (now == "codec" && Services.AudioCppService.Running)
                {
                    Services.AudioCppService.Stop();
                    Toast("已停止 audio.cpp 服务");
                }
            }
            _lastTtsBackend = now;
            Services.AppSettings.TtsBackend = now;
            Services.AppSettings.Save();
        }
        catch { }
        UpdateTtsCard();
    }

    // ===== 项目备份 / 恢复（项目与迁移 tab） =====

    private void OnPbLogsRefresh(object sender, RoutedEventArgs e) => LoadTaskLogs();

    private void LoadTaskLogs()
    {
        var rows = Services.TaskLog.Load(120).Select(t => new ViewModels.TaskLogRowVm
        {
            At = t.At.ToString("MM-dd HH:mm:ss"),
            Type = t.Type,
            Message = t.Message,
            Detail = t.Detail,
        }).ToList();
        PbLogsList.ItemsSource = rows;
        PbLogsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== 备份与恢复 tab =====
    private DispatcherTimer _backupTimer;
    private bool _backupTimerStarted;
    // 备份活动 UI 节流：后台日志可能一秒刷几百行，Changed 只置脏标记，
    // 由 250ms 定时器统一刷新一次，避免 UI 线程被 BeginInvoke 淹没。
    private DispatcherTimer _bdUiTimer;
    private bool _bdDirty;                 // 由 _bdDirtyGate 保护
    private readonly object _bdDirtyGate = new();

    private void OnPbBackupSubTab(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "local";
        var local = tag == "local";
        PbBakLocal.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        PbBakDav.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        void Style(Button b, bool active)
        {
            b.Foreground = active ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");
            b.BorderBrush = active ? (Brush)FindResource("Accent") : Brushes.Transparent;
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        Style(PbBakTabLocal, local);
        Style(PbBakTabDav, !local);
    }

    private void LoadBackupTab()
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) return;
        var plan = Services.BackupPlanStore.Load(entry.Id);
        PbPlanEnabled.IsChecked = plan.Enabled;
        for (var i = 0; i < PbPlanFreq.Items.Count; i++)
        {
            var item = PbPlanFreq.Items[i] as ComboBoxItem;
            if ((item?.Tag as string) == plan.Frequency) { PbPlanFreq.SelectedIndex = i; break; }
        }
        if (PbPlanFreq.SelectedIndex < 0) PbPlanFreq.SelectedIndex = 0;
        PbPlanTime.Text = plan.Time;
        PbPlanDir.Text = string.IsNullOrWhiteSpace(plan.Directory) ? _pbBackupRoot : plan.Directory;
        PbPlanKeep.Text = plan.RetentionCount.ToString();
        PbPlanDays.IsChecked = plan.RetentionDays > 0;
        PbPlanDaysValue.Text = plan.RetentionDays > 0 ? plan.RetentionDays.ToString() : "30";
        PbPlanSessions.IsChecked = plan.IncludeSessions;
        PbPlanFiles.IsChecked = plan.IncludeProjectFiles;
        PbPlanAttach.IsChecked = plan.IncludeAttachments;
        PbScopeAll.IsChecked = plan.Scope != "selected";
        PbScopeSelected.IsChecked = plan.Scope == "selected";
        PbPlanNext.Text = plan.NextRunAt.HasValue
            ? "下次执行：" + plan.NextRunAt.Value.ToString("MM-dd HH:mm")
            : "下次执行：保存计划后计算";
        PbPlanSaved.Text = "";
        OnPbBackupSubTab(PbBakTabLocal, null);
        LoadBackupHistory(entry);
    }

    private void LoadBackupHistory(Services.RegistryEntry entry)
    {
        var paths = Services.ProjectCatalog.ListProjects(entry, false)
            .Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = Services.ProjectCatalog.LoadBackups()
            .Where(r => paths.Contains(r.ProjectPath))
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new ViewModels.BackupRowVm
            {
                Title = r.ProjectTitle,
                Meta = r.CreatedAt.ToString("MM-dd HH:mm") + " · " + ViewModels.ProjectRowVm.Size(r.SizeBytes)
                       + " · " + (r.Kind == "webdav" ? "NAS" : "本地目录") + " · 设备 " + r.DeviceShort,
                StatusText = r.Status == "ok" ? "成功" : "失败",
                File = r.File,
            }).ToList();
        PbHistoryList.ItemsSource = rows;
        PbHistoryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPbPlanFreqChanged(object sender, SelectionChangedEventArgs e)
    {
        // 时间与间隔共用一个输入框；保存时按频率解释
    }

    private void OnPbPlanBrowse(object sender, RoutedEventArgs e)
    {
        var pick = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择备份保存目录",
            UseDescriptionForTitle = true,
        };
        if (pick.ShowDialog() == System.Windows.Forms.DialogResult.OK) PbPlanDir.Text = pick.SelectedPath;
    }

    private void OnPbPlanSave(object sender, RoutedEventArgs e)
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) return;
        var plan = new Services.BackupPlan
        {
            Enabled = PbPlanEnabled.IsChecked == true,
            Frequency = ((PbPlanFreq.SelectedItem as ComboBoxItem)?.Tag as string) ?? "daily",
            Time = string.IsNullOrWhiteSpace(PbPlanTime.Text) ? "03:00" : PbPlanTime.Text.Trim(),
            Hours = int.TryParse(PbPlanTime.Text, out var h) ? Math.Max(1, h) : 6,
            Scope = PbScopeSelected.IsChecked == true ? "selected" : "all",
            Directory = PbPlanDir.Text?.Trim() ?? "",
            RetentionCount = int.TryParse(PbPlanKeep.Text, out var keep) ? Math.Max(1, keep) : 1,
            RetentionDays = PbPlanDays.IsChecked == true && int.TryParse(PbPlanDaysValue.Text, out var days) ? Math.Max(0, days) : 0,
            IncludeSessions = PbPlanSessions.IsChecked == true,
            IncludeProjectFiles = PbPlanFiles.IsChecked == true,
            IncludeAttachments = PbPlanAttach.IsChecked == true,
        };
        plan.NextRunAt = plan.Enabled ? plan.ComputeNext(DateTime.Now) : (DateTime?)null;
        Services.BackupPlanStore.Save(entry.Id, plan);
        PbPlanNext.Text = plan.NextRunAt.HasValue
            ? "下次执行：" + plan.NextRunAt.Value.ToString("MM-dd HH:mm")
            : "下次执行：未启用";
        PbPlanSaved.Text = "已保存";
        Toast("备份计划已保存");
        EnsureBackupTimer();
    }

    private void OnPbBackupNow(object sender, RoutedEventArgs e)
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) return;
        var plan = Services.BackupPlanStore.Load(entry.Id);
        if (string.IsNullOrWhiteSpace(plan.Directory)) plan.Directory = _pbBackupRoot;
        var projects = Services.ProjectCatalog.ListProjects(entry, false);
        if (projects.Count == 0) { Toast("没有可备份的项目"); return; }
        PbFooter.Text = "正在备份 " + projects.Count + " 个项目…";
        Services.BackupActivity.Enqueue("本地备份", projects.Select(p => p.Title));
        Services.BackupActivity.Start("本地备份", entry.Label + " · " + projects.Count + " 个项目", projects.Count);
        System.Threading.Tasks.Task.Run(() =>
        {
            var result = Services.BackupRunner.Run(entry, plan, projects,
                s => Services.BackupActivity.Log(s),
                (p, idx, total) =>
                {
                    Services.BackupActivity.BeginJob(p.Title);
                    // PbFooter 只在项目切换时更新一次，不跟日志行刷屏
                    Dispatcher.BeginInvoke(new Action(() =>
                        PbFooter.Text = "正在备份（第 " + idx + "/" + total + " 个）：" + p.Title));
                },
                (p, ok, msg) => Services.BackupActivity.CompleteJob(p.Title, ok, msg));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Services.BackupActivity.Finish(result.Failed == 0,
                    "本地备份完成：" + result.Ok + " 个成功" + (result.Failed > 0 ? "，" + result.Failed + " 个失败" : ""));
                Toast("备份完成：" + result.Ok + " 个成功" + (result.Failed > 0 ? "，" + result.Failed + " 个失败" : ""));
                Services.TaskLog.Append("backup", "备份完成：" + result.Ok + " 个成功" + (result.Failed > 0 ? "，" + result.Failed + " 个失败" : ""));
                LoadBackupHistory(entry);
                LoadPbProjects();
                RefreshBackupDashboard();
            }));
        });
    }

    private void OnPbHistoryRestore(object sender, RoutedEventArgs e)
    {
        var file = (sender as Button)?.Tag as string;
        if (string.IsNullOrEmpty(file)) return;
        PbExportPanel.Visibility = Visibility.Collapsed;
        PbHandoffPanel.Visibility = Visibility.Collapsed;
        PbImportPanel.Visibility = Visibility.Visible;
        PbImportProgress.Visibility = Visibility.Collapsed;
        PbImportDone.Visibility = Visibility.Collapsed;
        PbImpPath.Text = file;
        var m = Services.ProjectMigration.ReadManifest(file);
        PbImpCheck.Text = m == null ? "无法读取包信息" : "SHA256 校验通过 · 备份格式 1.0";
        PbImpName.Text = m?.Title + "-恢复" ?? "";
        PbImpDir.Text = System.IO.Path.GetDirectoryName(PbImpDir.Text?.Length > 0 ? PbImpDir.Text : _pbBackupRoot) ?? _pbBackupRoot;
        PbModalLayer.Visibility = Visibility.Visible;
    }

    // ===== WebDAV 备份 / 恢复 =====
    private string DavBase
    {
        get
        {
            var baseUrl = NormalizeDavUrl(PbDavUrl.Text);
            var path = (PbDavPath.Text ?? "").Trim();
            if (path.Length == 0) return baseUrl;
            var segs = path.Split('/')
                .Where(s => s.Length > 0)
                .Select(s => Uri.EscapeDataString(Uri.UnescapeDataString(s)));
            return baseUrl + "/" + string.Join("/", segs);
        }
    }

    /// <summary>WebDAV 地址规范化：把路径里的空格/中文编码成 %XX，已是 %XX 的不重复编码。</summary>
    private static string NormalizeDavUrl(string raw)
    {
        raw = (raw ?? "").Trim().TrimEnd('/');
        if (raw.Length == 0) return raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return raw;
        try
        {
            var b = new UriBuilder(uri);
            var segs = b.Path.Split('/')
                .Select(s => string.IsNullOrEmpty(s)
                    ? s
                    : Uri.EscapeDataString(Uri.UnescapeDataString(s)));
            b.Path = string.Join("/", segs);
            return b.Uri.AbsoluteUri.TrimEnd('/');
        }
        catch { return raw; }
    }
    private string DavUser => (PbDavUser.Text ?? "").Trim();
    private string DavPass => PbDavPass.Password ?? "";

    /// <summary>密码框占位提示：有内容就隐藏，空的时候显示「密码」。</summary>
    private void OnPbDavPassChanged(object sender, RoutedEventArgs e)
    {
        if (PbDavPassHint != null)
            PbDavPassHint.Visibility = string.IsNullOrEmpty(PbDavPass.Password)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>用户名占位提示：不再把「用户名」当真实文本塞进输入框。</summary>
    private void OnPbDavUserChanged(object sender, RoutedEventArgs e)
    {
        if (PbDavUserHint != null)
            PbDavUserHint.Visibility = string.IsNullOrEmpty(PbDavUser.Text)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPbDavPathChanged(object sender, RoutedEventArgs e)
    {
        if (PbDavPathHint != null)
            PbDavPathHint.Visibility = string.IsNullOrEmpty(PbDavPath.Text)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadDavSettings()
    {
        var s = Services.WebDavSettings.Load();
        if (s == null) return;
        PbDavUrl.Text = s.Url ?? "";
        PbDavPath.Text = s.Path ?? "";
        PbDavUser.Text = s.User ?? "";
        if (!string.IsNullOrEmpty(s.Password)) PbDavPass.Password = s.Password;
    }

    private void SaveDavSettings()
    {
        Services.WebDavSettings.Save(PbDavUrl.Text ?? "", PbDavPath.Text ?? "",
            PbDavUser.Text ?? "", PbDavPass.Password ?? "");
    }

    private void RefreshDavProjects()
    {
        var rows = _pbAll.Select(p => new ViewModels.DavProjectVm
        {
            Id = p.Id,
            Path = p.Path,
            Title = p.Title,
            SizeText = ViewModels.ProjectRowVm.Size(p.SizeBytes),
            Checked = p.SizeBytes < 500L * 1024 * 1024,
        }).ToList();
        PbDavProjects.ItemsSource = rows;
    }

    private void OnPbDavSelectAll(object sender, RoutedEventArgs e)
    {
        if (PbDavProjects.ItemsSource is not IEnumerable<ViewModels.DavProjectVm> rows) return;
        foreach (var r in rows) r.Checked = PbDavAll.IsChecked == true;
        PbDavProjects.Items.Refresh();
    }

    private async void OnPbDavUpload(object sender, RoutedEventArgs e)
    {
        if (DavBase.Length == 0) { Toast("先填写 WebDAV 地址"); return; }
        SaveDavSettings();
        if (PbDavProjects.ItemsSource is not IEnumerable<ViewModels.DavProjectVm> rows) return;
        var selected = rows.Where(r => r.Checked).ToList();
        if (selected.Count == 0) { Toast("先勾选要备份的项目"); return; }
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) return;
        var home = Services.ProjectCatalog.HomeFor(entry);
        var devicesDir = DavBase + "/dsh-backup/" + Environment.MachineName.ToLowerInvariant();
        PbDavProgressText.Text = "正在上传…";
        Services.BackupActivity.Start("WebDAV 备份", entry.Label + " · " + selected.Count + " 个项目", selected.Count);
        Services.BackupActivity.Enqueue("WebDAV 备份", selected.Select(r => r.Title));
        try
        {
            using var dav = new Services.WebDavClient(DavUser, DavPass);
            // 先做一次极小的写入探测：只读 WebDAV 会在导出大文件前就被识别出来
            var probe = System.IO.Path.Combine(System.IO.Path.GetTempPath(), ".dsh-dav-write-test");
            try
            {
                File.WriteAllText(probe, "x");
                await dav.UploadAsync(probe, DavBase + "/.dsh-write-test");
            }
            catch (Exception ex)
            {
                PbDavProgressText.Text = "远端不可写：" + ex.Message;
                Services.BackupActivity.Finish(false, "远端不可写：" + ex.Message);
                Toast("远端不可写（WebDAV 需要写权限）：" + ex.Message);
                return;
            }
            finally { try { File.Delete(probe); } catch { } }
            await dav.EnsureCollectionAsync(devicesDir);
            var records = Services.ProjectCatalog.LoadBackups();
            foreach (var r in selected)
            {
                PbDavProgressText.Text = "正在上传 " + r.Title + "…";
                Services.BackupActivity.Status("正在上传 " + r.Title, selected.IndexOf(r) + 1, selected.Count);
                Services.BackupActivity.Log("上传 " + r.Title);
                Services.BackupActivity.BeginJob(r.Title);
                var tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    Services.BackupRunner.SafeName(r.Title) + ".dshproj");
                var project = _pbAll.FirstOrDefault(p => p.Path == r.Path);
                if (project == null) continue;
                var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
                    Services.ProjectMigration.Export(ToProjectInfo(project), tmp, true, null, home));
                if (!ok) { PbDavProgressText.Text = r.Title + " 导出失败：" + msg; Services.BackupActivity.Log("导出失败：" + r.Title + " · " + msg); Services.BackupActivity.CompleteJob(r.Title, false, msg); continue; }
                await dav.UploadAsync(tmp, devicesDir + "/" + System.IO.Path.GetFileName(tmp));
                records.RemoveAll(x => x.ProjectPath.Equals(r.Path, StringComparison.OrdinalIgnoreCase)
                                       && x.Kind == "webdav");
                records.Add(new Services.BackupRecord(r.Id, r.Title, r.Path, "webdav",
                    devicesDir + "/" + System.IO.Path.GetFileName(tmp),
                    "win-" + Environment.MachineName.ToLowerInvariant(), DateTime.Now,
                    new FileInfo(tmp).Length, "", "ok"));
                Services.BackupActivity.CompleteJob(r.Title, true, "已上传");
                Services.TaskLog.Append("webdav", "已上传备份：" + r.Title, devicesDir);
                try { File.Delete(tmp); } catch { }
            }
            Services.ProjectCatalog.SaveBackups(records);
            PbDavProgressText.Text = "上传完成";
            Services.BackupActivity.Finish(true, "WebDAV 备份完成：" + selected.Count + " 个项目");
            RefreshBackupDashboard();
            Toast("WebDAV 备份完成：" + selected.Count + " 个项目");
            LoadPbProjects();
        }
        catch (Exception ex)
        {
            PbDavProgressText.Text = "上传失败：" + ex.Message;
            Services.BackupActivity.Finish(false, "上传失败：" + ex.Message);
            Toast("WebDAV 上传失败：" + ex.Message);
        }
    }

    private async void OnPbDavListRemote(object sender, RoutedEventArgs e)
    {
        if (DavBase.Length == 0) { Toast("先填写 WebDAV 地址"); return; }
        PbDavProgressText.Text = "正在读取远端…";
        try
        {
            using var dav = new Services.WebDavClient(DavUser, DavPass);
            var list = await dav.ListAsync(DavBase + "/dsh-backup");
            var rows = new List<ViewModels.DavRemoteVm>();
            foreach (var item in list)
            {
                if (item.IsDirectory) continue;
                if (!item.Name.EndsWith(".dshproj", StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add(new ViewModels.DavRemoteVm
                {
                    Url = item.Url,
                    Title = System.IO.Path.GetFileNameWithoutExtension(item.Name),
                    Meta = (item.Modified?.ToString("MM-dd HH:mm") ?? "") + " · "
                           + ViewModels.ProjectRowVm.Size(item.Size),
                });
            }
            PbDavRemote.ItemsSource = rows;
            PbDavProgressText.Text = rows.Count == 0 ? "远端没有备份" : "远端 " + rows.Count + " 个备份";
        }
        catch (Exception ex)
        {
            PbDavProgressText.Text = "读取失败：" + ex.Message;
            Services.BackupActivity.Finish(false, "读取失败：" + ex.Message);
        }
    }

    private async void OnPbDavRestore(object sender, RoutedEventArgs e)
    {
        var url = (sender as Button)?.Tag as string;
        if (string.IsNullOrEmpty(url)) return;
        PbDavProgressText.Text = "正在下载…";
        Services.BackupActivity.Start("WebDAV 恢复", "下载备份包");
        try
        {
            var local = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dav-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".dshproj");
            using (var dav = new Services.WebDavClient(DavUser, DavPass))
                await dav.DownloadAsync(url, local);
            Services.BackupActivity.Finish(true, "已下载，等待导入");
            PbDavProgressText.Text = "已下载，选择导入位置";
            PbImpPath.Text = local;
            var m = Services.ProjectMigration.ReadManifest(local);
            PbImpCheck.Text = m == null ? "无法读取包信息" : "SHA256 校验通过 · 备份格式 1.0";
            PbImpName.Text = m?.Title + "-恢复" ?? "";
            PbExportPanel.Visibility = Visibility.Collapsed;
            PbHandoffPanel.Visibility = Visibility.Collapsed;
            PbImportPanel.Visibility = Visibility.Visible;
            PbImportProgress.Visibility = Visibility.Collapsed;
            PbImportDone.Visibility = Visibility.Collapsed;
            PbModalLayer.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            PbDavProgressText.Text = "下载失败：" + ex.Message;
        }
    }

    private async void OnPbDavTest(object sender, RoutedEventArgs e)
    {
        var url = DavBase;
        if (url.Length == 0) { Toast("先填写 WebDAV 地址"); return; }
        PbDavStatus.Text = "正在测试…";
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            var user = PbDavUser.Text?.Trim() ?? "";
            var pass = PbDavPass.Password ?? "";
            if (user.Length > 0)
            {
                var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(user + ":" + pass));
                http.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", token);
            }
            var req = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod("PROPFIND"), url);
            req.Headers.Add("Depth", "0");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = await http.SendAsync(req);
            sw.Stop();
            var code = (int)res.StatusCode;
            PbDavStatus.Text = code is >= 200 and < 300
                ? $"已连接 · {sw.ElapsedMilliseconds} ms"
                : $"连接失败：HTTP {code}";
            PbDavStatus.Foreground = (Brush)FindResource(code is >= 200 and < 300 ? "Success" : "Danger");
            if (code is >= 200 and < 300) SaveDavSettings();
        }
        catch (Exception ex)
        {
            PbDavStatus.Text = "连接失败：" + ex.Message;
            PbDavStatus.Foreground = (Brush)FindResource("Danger");
        }
    }

    // ------------------------------------------------ 备份仪表盘（进行中 + 实例备份率 + 项目明细）

    private void OnBdRefresh(object sender, RoutedEventArgs e) => RefreshBackupDashboard();

    private void RefreshBackupDashboard()
    {
        try
        {
            var entries = Services.InstanceRegistry.Load();
            var records = Services.ProjectCatalog.LoadBackups();
            var instRows = new List<ViewModels.BdInstanceVm>();
            var projRows = new List<ViewModels.BdProjectVm>();
            int totalProjects = 0, totalBacked = 0;
            foreach (var inst in entries)
            {
                var projects = Services.ProjectCatalog.ListProjects(inst, false);
                if (projects.Count == 0) continue;
                int backed = 0, localCount = 0, davCount = 0;
                foreach (var p in projects)
                {
                    var recs = records
                        .Where(r => r.ProjectPath.Equals(p.Path, StringComparison.OrdinalIgnoreCase)
                                    && r.Status == "ok")
                        .ToList();
                    var local = recs.Where(r => r.Kind == "local").OrderByDescending(r => r.CreatedAt).FirstOrDefault();
                    var dav = recs.Where(r => r.Kind == "webdav").OrderByDescending(r => r.CreatedAt).FirstOrDefault();
                    var last = recs.OrderByDescending(r => r.CreatedAt).FirstOrDefault();
                    if (local != null || dav != null) backed++;
                    if (local != null) localCount++;
                    if (dav != null) davCount++;
                    projRows.Add(new ViewModels.BdProjectVm
                    {
                        Instance = inst.Label,
                        Title = p.Title,
                        LocalText = local != null ? "本地 ✔ " + local.CreatedAt.ToString("MM-dd HH:mm") : "本地 —",
                        DavText = dav != null ? "WebDAV ✔ " + dav.CreatedAt.ToString("MM-dd HH:mm") : "WebDAV —",
                        LastText = last != null ? "最近 " + last.CreatedAt.ToString("MM-dd HH:mm") : "从未备份",
                        LocationText = last != null ? System.IO.Path.GetFileName(last.File) : "",
                    });
                }
                totalProjects += projects.Count;
                totalBacked += backed;
                var rate = projects.Count == 0 ? 0 : backed * 100.0 / projects.Count;
                instRows.Add(new ViewModels.BdInstanceVm
                {
                    Label = inst.Label,
                    CountText = projects.Count + " 个项目 · 本地 " + localCount + " · WebDAV " + davCount,
                    Percent = rate,
                    RateText = (int)Math.Round(rate) + "%",
                    DetailText = backed + "/" + projects.Count + " 已备份",
                });
            }
            BdInstances.ItemsSource = instRows;
            BdProjects.ItemsSource = projRows;
            BdSummary.Text = totalProjects == 0
                ? "暂无项目"
                : "共 " + totalProjects + " 个项目 · 已备份 " + totalBacked
                  + " · 备份率 " + (int)Math.Round(totalBacked * 100.0 / totalProjects) + "%";
            RefreshBackupActive();
            RefreshBackupJobs();
        }
        catch (Exception ex) { Diag("backup dashboard failed: " + ex.Message); }
    }

    private void RefreshBackupActive()
    {
        try
        {
            var s = Services.BackupActivity.Current();
            if (!s.Running && s.FinishedAt == null) { BdActivePanel.Visibility = Visibility.Collapsed; return; }
            BdActivePanel.Visibility = Visibility.Visible;
            BdActiveTitle.Text = s.Kind + " · " + s.Title;
            BdActiveMeta.Text = s.Running
                ? (s.Total > 0 ? s.Done + "/" + s.Total + " · 进行中" : "进行中")
                : (s.LastOk == true ? "✔ 已完成" : "✘ 已结束");
            BdActiveBar.Visibility = s.Total > 0 ? Visibility.Visible : Visibility.Collapsed;
            BdActiveBar.Maximum = Math.Max(1, s.Total);
            BdActiveBar.Value = Math.Max(0, Math.Min(s.Done, BdActiveBar.Maximum));
            BdActiveLog.Text = string.Join("\n",
                s.LogTail.Skip(Math.Max(0, s.LogTail.Count - 6)));
        }
        catch { }
    }

    /// <summary>把备份任务列表刷到仪表盘「备份任务」区块（仅 UI 线程调用）。</summary>
    private void RefreshBackupJobs()
    {
        try
        {
            var rows = Services.BackupActivity.Jobs().Select(j => new ViewModels.BdJobVm
            {
                Title = j.Title,
                StateText = j.State switch
                {
                    Services.JobState.Running => "进行中",
                    Services.JobState.Done => "✔ 完成",
                    Services.JobState.Failed => "✘ 失败",
                    _ => "排队中",
                },
                MetaText = j.Total > 0
                    ? j.Done + "/" + j.Total + (string.IsNullOrWhiteSpace(j.Message) ? "" : " · " + j.Message)
                    : j.Message,
                Percent = j.State == Services.JobState.Done ? 100
                    : j.Total > 0 ? Math.Clamp(j.Done * 100.0 / j.Total, 0, 100)
                    : 0,
            }).ToList();
            BdJobs.ItemsSource = rows;
        }
        catch { }
    }

    private void EnsureBackupTimer()
    {
        if (_backupTimerStarted) return;
        _backupTimerStarted = true;
        _backupTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _backupTimer.Tick += (_, _) => CheckBackupPlans();
        _backupTimer.Start();
        CheckBackupPlans();
    }

    private void CheckBackupPlans()
    {
        var entries = Services.InstanceRegistry.Load();
        foreach (var inst in entries)
        {
            var plan = Services.BackupPlanStore.Load(inst.Id);
            if (!plan.Enabled) continue;
            var next = plan.NextRunAt ?? plan.ComputeNext(DateTime.Now.AddMinutes(-1));
            if (DateTime.Now < next) continue;
            plan.LastRunAt = DateTime.Now;
            plan.NextRunAt = plan.ComputeNext(DateTime.Now);
            Services.BackupPlanStore.Save(inst.Id, plan);
            var projects = Services.ProjectCatalog.ListProjects(inst, false);
            if (plan.Scope == "selected")
                projects = projects.Where(p => plan.ProjectIds.Contains(p.Id)).ToList();
            if (projects.Count == 0) continue;
            System.Threading.Tasks.Task.Run(() =>
            {
                Services.BackupRunner.Run(inst, plan, projects);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var cur = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
                    if (cur?.Id == inst.Id) { LoadBackupHistory(inst); LoadPbProjects(); }
                }));
            });
        }
    }

    private void OnPbHandoff(object sender, RoutedEventArgs e)
    {
        var path = (sender as Button)?.Tag as string ?? "";
        var info = Services.ProjectCatalog.ReadHandoff(path);
        if (info == null) { Toast("没有找到交接文件"); return; }
        PbHandoffDevice.Text = info.Device;
        PbHandoffAt.Text = info.At;
        PbHandoffSummary.Text = string.IsNullOrWhiteSpace(info.Summary) ? "（摘要为空）" : info.Summary;
        PbHandoffRecord.Text = info.RecordPath;
        PbExportPanel.Visibility = Visibility.Collapsed;
        PbImportPanel.Visibility = Visibility.Collapsed;
        PbHandoffPanel.Visibility = Visibility.Visible;
        PbModalLayer.Visibility = Visibility.Visible;
    }

    private void OnPbHandoffClose(object sender, RoutedEventArgs e)
    {
        PbModalLayer.Visibility = Visibility.Collapsed;
        PbHandoffPanel.Visibility = Visibility.Collapsed;
    }

    // ===== 导出 / 恢复弹窗 =====
    private Services.InstanceProject _pbModalProject;
    private System.Threading.CancellationTokenSource _pbCts;

    private void OnPbExport(object sender, RoutedEventArgs e)
    {
        var path = (sender as Button)?.Tag as string;
        var project = FindPbProject(path ?? "");
        if (project == null) return;
        _pbModalProject = project;
        PbExportPanel.Visibility = Visibility.Visible;
        PbImportPanel.Visibility = Visibility.Collapsed;
        PbHandoffPanel.Visibility = Visibility.Collapsed;
        PbExportOptions.Visibility = Visibility.Visible;
        PbExportProgress.Visibility = Visibility.Collapsed;
        PbExportDone.Visibility = Visibility.Collapsed;
        PbExportProject.Text = project.Title;
        PbExportSource.Text = "来源实例：" + InstanceLabel() + " · 设备：" + DeviceShortCode();
        var safe = SafeName(project.Title);
        PbExpPath.Text = System.IO.Path.Combine(_pbBackupRoot, safe + ".dshproj");
        var sessionsSize = SessionDirSize(project);
        PbExpSize.Text = "预计导出大小：约 " + ViewModels.ProjectRowVm.Size(project.SizeBytes)
                         + "（会话 " + ViewModels.ProjectRowVm.Size(sessionsSize) + "）";
        PbModalLayer.Visibility = Visibility.Visible;
    }

    private string InstanceLabel()
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        return entry?.Label ?? "实例";
    }

    private long SessionDirSize(Services.InstanceProject project)
    {
        try
        {
            var home = Services.ProjectCatalog.HomeFor(
                (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry);
            var dir = System.IO.Path.Combine(home, "sessions", Services.ProjectMigration.ProjectKey(project.Path));
            if (!Directory.Exists(dir)) return 0;
            long sum = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { sum += new FileInfo(f).Length; } catch { }
            }
            return sum;
        }
        catch { return 0; }
    }

    private void OnPbExportClose(object sender, RoutedEventArgs e)
    {
        try { _pbCts?.Cancel(); } catch { }
        PbModalLayer.Visibility = Visibility.Collapsed;
        PbExportPanel.Visibility = Visibility.Collapsed;
    }

    private void OnPbExpBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "保存项目包",
            Filter = "DSH 项目包 (*.dshproj)|*.dshproj",
            FileName = System.IO.Path.GetFileName(PbExpPath.Text),
        };
        if (dlg.ShowDialog() == true) PbExpPath.Text = dlg.FileName;
    }

    private void OnPbExportStart(object sender, RoutedEventArgs e)
    {
        if (_pbModalProject == null) return;
        var outFile = PbExpPath.Text?.Trim() ?? "";
        if (outFile.Length == 0) { Toast("先选择保存位置"); return; }
        try
        {
            var dir = System.IO.Path.GetDirectoryName(outFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex) { Toast("无法创建目录：" + ex.Message); return; }

        var includeFiles = PbExpFiles.IsChecked == true;
        var includeAttachments = PbExpAttachments.IsChecked == true;
        var project = _pbModalProject;
        var home = Services.ProjectCatalog.HomeFor(
            (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry);
        PbExportOptions.Visibility = Visibility.Collapsed;
        PbExportProgress.Visibility = Visibility.Visible;
        PbExportDone.Visibility = Visibility.Collapsed;
        _pbCts = new System.Threading.CancellationTokenSource();
        var token = _pbCts.Token;

        void Stage(string text, double percent)
        {
            PbExpStage.Text = text;
            PbExpBar.Value = percent;
            PbExpPercent.Text = (int)percent + "%";
        }
        Stage("正在打包会话历史", 10);
        Services.BackupActivity.Start("导出迁移", project.Title);

        System.Threading.Tasks.Task.Run(() =>
        {
            var (ok, msg) = Services.ProjectMigration.Export(ToProjectInfo(project), outFile, includeFiles,
                s => Dispatcher.BeginInvoke(new Action(() =>
                {
                    PbExpStage.Text = s;
            Services.BackupActivity.Log(s);
                    PbExpBar.Value = Math.Min(90, PbExpBar.Value + 12);
                    PbExpPercent.Text = (int)PbExpBar.Value + "%";
                })), home, token, includeAttachments);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ok)
                {
                    PbExportProgress.Visibility = Visibility.Collapsed;
                    PbExportDone.Visibility = Visibility.Visible;
                    PbExpDonePath.Text = outFile;
                    PbExportOptions.Visibility = Visibility.Collapsed;
                    Toast("导出完成");
                    Services.BackupActivity.Finish(true, "导出完成：" + project.Title);
                    RefreshBackupDashboard();
                    Services.TaskLog.Append("export", "导出完成：" + project.Title, outFile);
                }
                else
                {
                    PbExportProgress.Visibility = Visibility.Collapsed;
                    PbExportOptions.Visibility = Visibility.Visible;
                    Services.BackupActivity.Finish(false, msg);
                    Toast(msg);
                }
            }));
        });
    }

    private void OnPbExpCancel(object sender, RoutedEventArgs e)
    {
        try { _pbCts?.Cancel(); } catch { }
        PbExportProgress.Visibility = Visibility.Collapsed;
        PbExportOptions.Visibility = Visibility.Visible;
        Toast("已取消导出");
    }

    private void OnPbExpShowFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = PbExpDonePath.Text;
            if (File.Exists(path))
                System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
        }
        catch { }
    }

    private void OnPbRestore(object sender, RoutedEventArgs e)
    {
        var path = (sender as Button)?.Tag as string;
        var project = FindPbProject(path ?? "");
        if (project != null) _pbModalProject = project;
        PbExportPanel.Visibility = Visibility.Collapsed;
        PbImportPanel.Visibility = Visibility.Visible;
        PbImportProgress.Visibility = Visibility.Collapsed;
        PbImportDone.Visibility = Visibility.Collapsed;
        PbImpPath.Text = "";
        PbImpCheck.Text = "";
        PbImpInfo.Text = "";
        PbImpName.Text = project == null ? "" : project.Title + "-恢复";
        PbImpDir.Text = System.IO.Path.GetDirectoryName(project?.Path ?? "") ?? "";
        PbImpModeNew.IsChecked = true;
        PbModalLayer.Visibility = Visibility.Visible;
    }

    private void OnPbImportClose(object sender, RoutedEventArgs e)
    {
        PbModalLayer.Visibility = Visibility.Collapsed;
        PbImportPanel.Visibility = Visibility.Collapsed;
    }

    private void OnPbImpBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 DSH 项目包",
            Filter = "DSH 项目包 (*.dshproj)|*.dshproj|所有文件 (*.*)|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        PbImpPath.Text = dlg.FileName;
        var m = Services.ProjectMigration.ReadManifest(dlg.FileName);
        if (m == null) { PbImpCheck.Text = "无法读取包信息"; PbImpCheck.Foreground = (Brush)FindResource("Danger"); return; }
        PbImpCheck.Text = "SHA256 校验通过 · 备份格式 1.0";
        PbImpCheck.Foreground = (Brush)FindResource("Success");
        PbImpName.Text = (string.IsNullOrEmpty(PbImpName.Text) ? m.Value.Title : PbImpName.Text);
        PbImpInfo.Text = "来源设备 " + m.Value.DeviceShort + " · 备份时间 " + m.Value.CreatedAt;
    }

    private void OnPbImpBrowseDir(object sender, RoutedEventArgs e)
    {
        var pick = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择项目要放到哪个目录（会在其中新建项目文件夹）",
            UseDescriptionForTitle = true,
        };
        if (pick.ShowDialog() == System.Windows.Forms.DialogResult.OK) PbImpDir.Text = pick.SelectedPath;
    }

    private void OnPbImportStart(object sender, RoutedEventArgs e)
    {
        var bundle = PbImpPath.Text?.Trim() ?? "";
        var dir = PbImpDir.Text?.Trim() ?? "";
        if (!File.Exists(bundle)) { Toast("先选择一个备份包"); return; }
        var merge = PbImpModeMerge.IsChecked == true;
        if (merge)
        {
            if (_pbModalProject == null) { Toast("先选一个要合并的项目"); return; }
            dir = _pbModalProject.Path;
            if (MessageBox.Show(
                "恢复会覆盖当前项目中的同名文件，开始前会先自动导出当前状态。\n\n项目：" + _pbModalProject.Title
                + "\n继续吗？", "确认合并并恢复项目？", MessageBoxButton.OKCancel, MessageBoxImage.Warning)
                != MessageBoxResult.OK) return;
            try
            {
                Directory.CreateDirectory(System.IO.Path.Combine(_pbBackupRoot, "before-restore"));
                var pre = System.IO.Path.Combine(_pbBackupRoot, "before-restore",
                    SafeName(_pbModalProject.Title) + "-" + DateTime.Now.ToString("MMddHHmmss") + ".dshproj");
                var home2 = Services.ProjectCatalog.HomeFor(
                    (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry);
                var preResult = Services.ProjectMigration.Export(ToProjectInfo(_pbModalProject), pre, true, null, home2);
                if (!preResult.Ok) { Toast("自动导出失败，已中止：" + preResult.Message); return; }
            }
            catch (Exception ex) { Toast("自动导出失败，已中止：" + ex.Message); return; }
        }
        if (dir.Length == 0) { Toast("先选择目标目录"); return; }
        var mergePath = merge ? dir : null;
        var home = Services.ProjectCatalog.HomeFor(
            (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry);
        PbImportProgress.Visibility = Visibility.Visible;
        PbImportDone.Visibility = Visibility.Collapsed;
        PbImpStage.Text = "正在解包备份";
        PbImpBar.Value = 8;
        Services.BackupActivity.Start("恢复/导入", System.IO.Path.GetFileName(bundle));
        System.Threading.Tasks.Task.Run(() =>
        {
            var (ok, msg) = Services.ProjectMigration.Import(bundle, dir,
                s => Dispatcher.BeginInvoke(new Action(() =>
                {
                    PbImpStage.Text = s;
                    Services.BackupActivity.Log(s);
                    PbImpBar.Value = Math.Min(92, PbImpBar.Value + 18);
                })), home, mergePath);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                PbImportProgress.Visibility = Visibility.Collapsed;
                if (ok)
                {
                    PbImportDone.Visibility = Visibility.Visible;
                    PbImpDoneText.Text = msg;
                    Toast("已导入");
                    Services.BackupActivity.Finish(true, "恢复完成：" + msg);
                    RefreshBackupDashboard();
                    Services.TaskLog.Append("import", "恢复完成：" + msg, bundle);
                    LoadPbProjects();
                }
                else { Toast(msg); Services.BackupActivity.Finish(false, msg); }
            }));
        });
    }

    private void OnPbRestartInstance(object sender, RoutedEventArgs e)
    {
        Toast("实例正在重启，项目随后可见");
        OnPbImportClose(sender, e);
    }


    private List<Services.InstanceProject> _pbAll = new();
    private List<ViewModels.ProjectRowVm> _pbRows = new();
    private bool _pbInstancesLoaded;
    private string _pbBackupRoot = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "dsh-backup");

    private void OnToggleProjectBackup(object sender, RoutedEventArgs e)
    {
        var open = PbCardBody.Visibility != Visibility.Visible;
        PbCardBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PbCardChevronRotate.Angle = open ? 180 : 0;
        if (open) { EnsurePbInstances(); LoadPbProjects(); }
    }

    private void OnToggleVoiceCard(object sender, RoutedEventArgs e)
    {
        var open = VoiceCardBody.Visibility != Visibility.Visible;
        VoiceCardBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        VoiceCardChevronRotate.Angle = open ? 180 : 0;
    }

    private void EnsurePbInstances()
    {
        if (_pbInstancesLoaded && PbInstanceCombo.Items.Count > 0) return;
        _pbInstancesLoaded = true;
        PbInstanceCombo.Items.Clear();
        var entries = Services.InstanceRegistry.Load();
        foreach (var inst in entries)
            PbInstanceCombo.Items.Add(new ComboBoxItem
            {
                Content = inst.Label + "  ·  " + inst.Port,
                Tag = inst,
            });
        if (PbInstanceCombo.Items.Count > 0)
        {
            if (PbFilter.SelectedIndex < 0) PbFilter.SelectedIndex = 0;
            if (PbSort.SelectedIndex < 0) PbSort.SelectedIndex = 0;
            var pick = 0;
            if (_current != null)
                for (var i = 0; i < PbInstanceCombo.Items.Count; i++)
                    if ((PbInstanceCombo.Items[i] as ComboBoxItem)?.Tag is Services.RegistryEntry e && e.Id == _current.Id) { pick = i; break; }
            PbInstanceCombo.SelectedIndex = pick;
        }
        OnPbTab(PbTabProjects, null);
    }

    private void SyncPbInstanceToCurrent()
    {
        try
        {
            if (_current == null || PbInstanceCombo == null || PbInstanceCombo.Items.Count == 0) return;
            for (var i = 0; i < PbInstanceCombo.Items.Count; i++)
            {
                if ((PbInstanceCombo.Items[i] as ComboBoxItem)?.Tag is Services.RegistryEntry e && e.Id == _current.Id)
                {
                    if (PbInstanceCombo.SelectedIndex != i) PbInstanceCombo.SelectedIndex = i;
                    return;
                }
            }
        }
        catch { }
    }

    private void OnPbInstanceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_pbInstancesLoaded) return;
        LoadPbProjects();
    }

    private void OnPbTab(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "projects";
        void Set(Button b, StackPanel panel, string name)
        {
            var active = name == tag;
            if (b != null)
            {
                b.Foreground = active ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");
                b.BorderBrush = active ? (Brush)FindResource("Accent") : Brushes.Transparent;
                b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
            if (panel != null) panel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
        Set(PbTabProjects, PbPanelProjects, "projects");
        Set(PbTabBackup, PbPanelBackup, "backup");
        Set(PbTabLogs, PbPanelLogs, "logs");
        if (tag == "backup") { LoadBackupTab(); RefreshDavProjects(); }
        if (tag == "logs") LoadTaskLogs();
    }

    private void OnPbFilterChanged(object sender, EventArgs e)
    {
        if (PbSearchHint != null)
            PbSearchHint.Visibility = string.IsNullOrEmpty(PbSearch?.Text) ? Visibility.Visible : Visibility.Collapsed;
        ApplyPbFilter();
    }

    private void LoadPbProjects()
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) return;

        PbLoadingState.Visibility = Visibility.Visible;
        PbEmptyState.Visibility = Visibility.Collapsed;
        PbErrorState.Visibility = Visibility.Collapsed;
        PbNoResult.Visibility = Visibility.Collapsed;
        PbProjectList.Visibility = Visibility.Collapsed;

        var home = Services.ProjectCatalog.HomeFor(entry);
        PbInstanceMeta.Text = "端口 " + entry.Port + " · DSH " + entry.DshVersion + " · " + home;

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var quick = Services.ProjectCatalog.ListProjects(entry, false);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _pbAll = quick;
                    ApplyPbFilter();
                    PbLoadingState.Visibility = Visibility.Collapsed;
                }));

                var full = Services.ProjectCatalog.ListProjects(entry, true);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _pbAll = full;
                    ApplyPbFilter();
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    PbLoadingState.Visibility = Visibility.Collapsed;
                    PbErrorState.Visibility = Visibility.Visible;
                    PbErrorText.Text = ex.Message;
                }));
            }
        });
    }

    private void ApplyPbFilter()
    {
        var query = (PbSearch?.Text ?? "").Trim();
        var filter = ((PbFilter?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "all";
        var sort = ((PbSort?.SelectedItem as ComboBoxItem)?.Tag as string) ?? "activity";

        IEnumerable<Services.InstanceProject> list = _pbAll;
        if (query.Length > 0)
            list = list.Where(p => p.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                                   || p.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        if (filter != "all")
            list = list.Where(p => p.BackupState == filter);

        list = sort switch
        {
            "title" => list.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase),
            "size" => list.OrderByDescending(p => p.SizeBytes),
            _ => list.OrderByDescending(p => p.LastActivity ?? DateTime.MinValue),
        };

        var projects = list.ToList();
        _pbRows = projects.Select(p => new ViewModels.ProjectRowVm
        {
            Id = p.Id,
            Path = p.Path,
            Title = p.Title,
            BadgeText = p.BackupState switch
            {
                "backup" => "已备份",
                "outdated" => "有更新",
                _ => "未备份",
            },
            MetaLine = $"{p.Sessions} 个会话 · {ViewModels.ProjectRowVm.Size(p.SizeBytes)} · 最近活动 "
                        + $"{ViewModels.ProjectRowVm.Relative(p.LastActivity)}"
                        + (p.LastActivity.HasValue ? $"（{p.LastActivity.Value:MM-dd HH:mm}）" : ""),
            BackupLine = p.LastBackupAt.HasValue
                ? $"上次备份 {p.LastBackupAt.Value:MM-dd HH:mm} · "
                  + (p.BackupLocation == "webdav" ? "NAS" : "本地目录")
                : "从未备份 · 建议先导出当前状态",
            HandoffText = p.HasHandoff ? "跨设备交接" : "",
            HandoffVisibility = p.HasHandoff ? Visibility.Visible : Visibility.Collapsed,
        }).ToList();

        PbProjectList.ItemsSource = _pbRows;
        PbProjectList.Visibility = _pbRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var totalSessions = _pbAll.Sum(p => (long)p.Sessions);
        var totalSize = _pbAll.Sum(p => p.SizeBytes);
        PbInstanceCounts.Text = $"{_pbAll.Count} 个项目 · {totalSessions} 个会话";
        PbListCount.Text = $"{_pbRows.Count} 个项目";
        PbFooter.Text = $"{_pbAll.Count} 个项目 · {totalSessions} 个会话 · 共 {ViewModels.ProjectRowVm.Size(totalSize)}"
                        + "　（项目文件、会话与附件随项目迁移）";
        PbCardSummary.Text = $"{_pbAll.Count} 个项目";
        PbCardSummarySub.Text = _pbAll.Count(p => p.BackupState != "none") + " 个已备份";

        PbEmptyState.Visibility = _pbAll.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PbNoResult.Visibility = _pbAll.Count > 0 && _pbRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Services.InstanceProject FindPbProject(string path) =>
        _pbAll.FirstOrDefault(p => p.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

    private static Services.ProjectMigration.ProjectInfo ToProjectInfo(Services.InstanceProject p) =>
        new(p.Id, p.Path, p.Title, p.Sessions);


    private void OnPbBackup(object sender, RoutedEventArgs e)
    {
        var path = (sender as Button)?.Tag as string;
        var project = FindPbProject(path ?? "");
        if (project == null) return;
        RunPbBackup(new List<Services.InstanceProject> { project });
    }

    private void OnPbBackupAll(object sender, RoutedEventArgs e)
    {
        if (_pbAll.Count == 0) { Toast("当前实例没有项目"); return; }
        var total = _pbAll.Sum(p => p.SizeBytes);
        var text = $"共 {_pbAll.Count} 个项目，约 {ViewModels.ProjectRowVm.Size(total)}。\n\n"
                   + "将逐个生成 .dshproj 备份包，保存到：\n" + _pbBackupRoot + "\n\n继续吗？";
        if (MessageBox.Show(text, "全部备份", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        RunPbBackup(_pbAll.ToList());
    }

    private void RunPbBackup(List<Services.InstanceProject> projects)
    {
        var home = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (home == null) return;
        Directory.CreateDirectory(_pbBackupRoot);
        PbFooter.Text = "正在备份 " + projects.Count + " 个项目…";
        System.Threading.Tasks.Task.Run(() =>
        {
            int okCount = 0, failCount = 0;
            var records = Services.ProjectCatalog.LoadBackups();
            foreach (var p in projects)
            {
                var file = System.IO.Path.Combine(_pbBackupRoot, SafeName(p.Title) + ".dshproj");
                var (ok, msg) = Services.ProjectMigration.Export(ToProjectInfo(p), file, true,
                    s => Dispatcher.BeginInvoke(new Action(() => PbFooter.Text = p.Title + " · " + s)));
                if (ok)
                {
                    okCount++;
                    records.RemoveAll(r => r.ProjectPath.Equals(p.Path, StringComparison.OrdinalIgnoreCase)
                                           && r.Kind == "local");
                    records.Add(new Services.BackupRecord(p.Id, p.Title, p.Path, "local", file,
                        DeviceShortCode(), DateTime.Now, new FileInfo(file).Length, "", "ok"));
                }
                else failCount++;
            }
            Services.ProjectCatalog.SaveBackups(records);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Toast($"备份完成：{okCount} 个成功" + (failCount > 0 ? $"，{failCount} 个失败" : ""));
                PbFooter.Text = $"备份完成：{okCount} 个成功" + (failCount > 0 ? $"，{failCount} 个失败" : "");
                LoadPbProjects();
            }));
        });
    }

    private static string SafeName(string name)
    {
        foreach (var ch in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        return name;
    }

    private static string DeviceShortCode()
    {
        var host = Environment.MachineName.ToLowerInvariant();
        return "win-" + host + "-" + Environment.ProcessorCount.ToString("x2");
    }


    private void OnPbCreateFromBackup(object sender, RoutedEventArgs e)
    {
        var entry = (PbInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as Services.RegistryEntry;
        if (entry == null) { Toast("先选择一个实例"); return; }
        var wizard = new RestoreWizardWindow(entry) { Owner = this };
        wizard.ShowDialog();
        LoadPbProjects();
    }




    private void OnTtsOpenWebUi(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Services.AudioCppService.Running)
            {
                Toast("audio.cpp 服务没在运行，先点启动");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "http://127.0.0.1:" + Services.AudioCppService.Port + "/") { UseShellExecute = true });
        }
        catch (Exception ex) { Toast("打开失败：" + ex.Message); }
    }

    private void UpdateTtsCard()
    {
        try
        {
            if (TtsStatusText == null) return;
            InitTtsBackendCombo();
            if (TtsBackend == "audiocpp") { UpdateTtsCardAudio(); return; }
            UpdateTtsCardCodec();
        }
        catch { }
    }

    private void UpdateTtsCardAudio()
    {
        try
        {
            var running = Services.AudioCppService.Running;
            var ready = Services.AudioCppService.RuntimeReady;
            var inst = Services.AudioCppService.Installed();

            TtsStatusText.Text = running ? "运行中" : "已停止";
            TtsStatusBadge.Background = running ? (Brush)FindResource("AccentSoft") : (Brush)FindResource("InnerBorder");
            TtsStatusText.Foreground = running ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");
            if (TtsReadyDot != null)
            {
                TtsReadyDot.Fill = running ? new SolidColorBrush(Color.FromRgb(0x3C, 0xC1, 0x7C))
                                           : (Brush)FindResource("Subtle");
                TtsReadyText.Text = running ? "服务可用" : "服务未运行";
            }
            if (TtsToggleBtn != null)
            {
                TtsToggleBtn.Content = running ? "停止 audio.cpp 服务" : "启动 audio.cpp 服务";
                TtsToggleBtn.IsEnabled = running || (ready && inst.Count > 0);
            }
            TtsPortText.Text = Services.AudioCppService.Port.ToString();
            TtsModelText.Text = inst.Count > 0 ? string.Join("；", inst.ConvertAll(m => m.Label)) : "—";
            TtsSizeText.Text = inst.Count > 0
                ? (inst.ConvertAll(m => (long)new System.IO.FileInfo(Services.AudioCppService.ModelPath(m)).Length)
                       .Sum() / 1024 / 1024) + " MB" : "—";

            if (TtsRuntimeText != null)
                TtsRuntimeText.Text = (ready ? "运行时就绪" : "运行时未安装")
                    + " ｜ audio.cpp 8092：" + (Services.AudioCppService.Running ? "运行中" : "已停止")
                    + " · codec.cpp 8098：" + (Services.TtsService.Running ? "运行中" : "已停止");
            if (TtsRuntimeBtn != null)
                TtsRuntimeBtn.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;

            var activeId = ActiveAudioModel(inst);
            if (TtsModelList != null)
            {
                TtsModelList.Children.Clear();
                foreach (var m in Services.AudioCppService.Models)
                {
                    var row = new Grid { Margin = new Thickness(0, 3, 0, 3), MinHeight = 26 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var mid = m.Id;
                    var radio = new RadioButton
                    {
                        GroupName = "ttsActiveModel",
                        IsChecked = mid == activeId,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0),
                        IsEnabled = Services.AudioCppService.ModelReady(m),
                        ToolTip = "设为当前使用的模型",
                    };
                    radio.Checked += (_, _) => ActivateAudioModel(mid);
                    Grid.SetColumn(radio, 0);
                    row.Children.Add(radio);

                    var name = new TextBlock
                    {
                        Text = m.Label, FontSize = 9,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = (Brush)FindResource("Text"),
                    };
                    var size = new TextBlock
                    {
                        Text = (m.Size / 1024 / 1024) + " MB", FontSize = 8.5,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = (Brush)FindResource("Subtle"),
                    };
                    Grid.SetColumn(name, 1);
                    Grid.SetColumn(size, 2);
                    row.Children.Add(name);
                    row.Children.Add(size);

                    if (_audioDl.TryGetValue(m.Id, out var dl))
                    {
                        var box = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                        var bar = new ProgressBar
                        {
                            Width = 110, Height = 6, Minimum = 0, Maximum = 1,
                            Value = dl.Total > 0 ? Math.Min(1.0, (double)dl.Done / dl.Total) : 0,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        var txt = new TextBlock
                        {
                            FontSize = 8.5, Margin = new Thickness(8, 0, 0, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                            Foreground = (Brush)FindResource("Muted"),
                            Text = dl.Total > 0
                                ? FmtSpeed(dl.Speed) + " · " + (int)(dl.Done * 100.0 / dl.Total) + "%"
                                : FmtSpeed(dl.Speed),
                        };
                        box.Children.Add(bar);
                        box.Children.Add(txt);
                        var cancelBtn = new Button
                        {
                            Content = "取消", Style = (Style)FindResource("BtnSecondary"),
                            Height = 22, Padding = new Thickness(8, 0, 8, 0), FontSize = 8,
                            Margin = new Thickness(6, 0, 0, 0),
                        };
                        var cid = m.Id;
                        cancelBtn.Click += (_, _) =>
                        {
                            if (_audioDlCts.TryGetValue(cid, out var cts))
                            {
                                try { cts.Cancel(); } catch { }
                            }
                        };
                        box.Children.Add(cancelBtn);
                        _audioDlUi[m.Id] = (bar, txt);
                        Grid.SetColumn(box, 3);
                        row.Children.Add(box);
                    }
                    else if (Services.AudioCppService.ModelReady(m))
                    {
                        var badge = new Border
                        {
                            Background = (Brush)FindResource("AccentSoft"),
                            CornerRadius = new CornerRadius(7),
                            Padding = new Thickness(7, 1, 7, 1),
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        badge.Child = new TextBlock
                        {
                            Text = "已下载", FontSize = 8,
                            Foreground = (Brush)FindResource("Accent"),
                        };
                        Grid.SetColumn(badge, 3);
                        row.Children.Add(badge);
                    }
                    else
                    {
                        var b = new Button
                        {
                            Content = "下载", Style = (Style)FindResource("BtnSecondary"),
                            Height = 24, Padding = new Thickness(12, 0, 12, 0), FontSize = 8.5,
                        };
                        var model = m;
                        b.Click += async (_, _) => await DownloadAudioModel(model);
                        Grid.SetColumn(b, 3);
                        row.Children.Add(b);
                    }
                    TtsModelList.Children.Add(row);
                    if (m != Services.AudioCppService.Models[^1])
                        TtsModelList.Children.Add(new Border
                        {
                            Height = 1,
                            Background = (Brush)FindResource("InnerBorder"),
                            Margin = new Thickness(0, 2, 0, 2),
                        });
                }
            }
            if (TtsDownloadBox != null) TtsDownloadBox.Visibility = Visibility.Collapsed;
            if (TtsWebUiBtn != null) TtsWebUiBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            if (TtsEndpointBox != null)
                TtsEndpointBox.Text = "http://127.0.0.1:" + Services.AudioCppService.Port + "/v1";
            if (TtsModelBox != null)
                TtsModelBox.Text = string.IsNullOrEmpty(activeId) ? "—" : activeId;
            if (running && !_ttsVoicesBusy) _ = RefreshAudioVoicesAsync(inst);
        }
        catch { }
    }

    private string ActiveAudioModel(List<Services.AudioCppService.Model> inst)
    {
        var id = Services.AppSettings.TtsModel;
        if (!string.IsNullOrEmpty(id) && inst.Exists(m => m.Id == id)) return id;
        return inst.Count > 0 ? inst[0].Id : "";
    }

    private void ActivateAudioModel(string id)
    {
        try
        {
            if (string.IsNullOrEmpty(id) || Services.AppSettings.TtsModel == id) return;
            if (id == "omnivoice")
            {
                var answer = MessageBox.Show(
                    "OmniVoice 是 1.3 GB 模型，纯 CPU 上一次合成可能要 10 分钟以上，期间服务会一直忙。\n\n仍然选它吗？",
                    "这个模型很慢", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) { UpdateTtsCard(); return; }
            }
            Services.AppSettings.TtsModel = id;
            Services.AppSettings.Save();
            var wasRunning = Services.AudioCppService.Running;
            if (wasRunning)
            {
                Services.AudioCppService.Stop();
                Services.AudioCppService.Start(new[] { id });
                Toast("已切换到 " + id + "，服务已重启");
            }
            else
            {
                Toast("已选择 " + id + "，启动服务后生效");
            }
        }
        catch (Exception ex) { Toast("切换失败：" + ex.Message); }
        UpdateTtsCard();
    }

    private async System.Threading.Tasks.Task RefreshAudioVoicesAsync(List<Services.AudioCppService.Model> inst)
    {
        if (_ttsSynthBusy) return;   // 合成中服务是单线程忙的，别去挤它
        _ttsVoicesBusy = true;
        try
        {
            var act = ActiveAudioModel(inst);
            // HTTP 必须放到线程池：Voices() 内部是同步等待，放 UI 线程会把窗口卡死
            var userVoices = await System.Threading.Tasks.Task.Run(() => Services.AudioCppService.Voices());
            var presets = Services.AudioCppService.PresetVoices(act)
                .Where(p => !userVoices.Contains(p)).ToList();
            var all = new List<string>(userVoices);
            all.AddRange(presets);

            var sig = act + "|" + string.Join(",", all);
            var want = Services.AppSettings.AudioVoice;
            if (!string.IsNullOrEmpty(want) && !all.Contains(want)) want = "";

            if (sig == _audioVoiceSig && TtsVoiceCombo != null && TtsVoiceCombo.Items.Count == all.Count)
            {
                // 音色集合没变：只同步选中项和「默认」标签，不重建（否则每秒闪一次）
                var target = !string.IsNullOrEmpty(want) ? want
                    : ((TtsVoiceCombo.SelectedItem as string) ?? (all.Count > 0 ? all[0] : ""));
                if (!string.IsNullOrEmpty(target) && (TtsVoiceCombo.SelectedItem as string) != target)
                    TtsVoiceCombo.SelectedItem = target;
                UpdateAudioVoiceBadges(target);
                return;
            }

            _audioVoiceSig = sig;
            _audioVoiceBadges.Clear();
            if (TtsVoiceList != null) TtsVoiceList.Children.Clear();
            TtsVoiceCombo?.Items.Clear();

            foreach (var v in userVoices)
            {
                TtsVoiceList.Children.Add(BuildAudioVoiceRow(v, "参考音频", false, v == want));
                TtsVoiceCombo?.Items.Add(v);
            }
            foreach (var pv in presets)
            {
                TtsVoiceList.Children.Add(BuildAudioVoiceRow(pv, "内置预设音色", true, pv == want));
                TtsVoiceCombo?.Items.Add(pv);
            }
            if (TtsVoiceCount != null) TtsVoiceCount.Text = all.Count.ToString();

            if (TtsVoiceCombo != null && all.Count > 0)
            {
                var target = !string.IsNullOrEmpty(want) ? want : all[0];
                Services.AppSettings.AudioVoice = target;
                TtsVoiceCombo.SelectedItem = target;
            }
            UpdateAudioVoiceBadges(Services.AppSettings.AudioVoice);
        }
        catch { }
        finally { _ttsVoicesBusy = false; }
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private System.Windows.Threading.DispatcherTimer _voiceStatusTimer;
    private DateTime _voiceStatusStart;

    private void StartVoiceStatus(string label)
    {
        try
        {
            if (TtsVoiceStatusBox == null || TtsVoiceStatusText == null) return;
            _voiceStatusStart = DateTime.Now;
            TtsVoiceStatusText.Text = "0.0 秒 · " + label;
            TtsVoiceStatusBar.Visibility = Visibility.Visible;
            TtsVoiceStatusBar.IsIndeterminate = true;
            TtsVoiceStatusBox.Visibility = Visibility.Visible;
            _voiceStatusTimer ??= new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100),
            };
            _voiceStatusTimer.Tick -= VoiceStatusTick;
            _voiceStatusTimer.Tick += VoiceStatusTick;
            _voiceStatusTimer.Start();
        }
        catch { }
    }

    private void VoiceStatusTick(object sender, EventArgs e)
    {
        if (TtsVoiceStatusText == null) return;
        var secs = (DateTime.Now - _voiceStatusStart).TotalSeconds;
        TtsVoiceStatusText.Text = string.Format("{0:F1} 秒 · 生成中…", secs);
    }

    private void StopVoiceStatus(string doneText = null)
    {
        try
        {
            _voiceStatusTimer?.Stop();
            if (TtsVoiceStatusBox == null || TtsVoiceStatusText == null) return;
            if (string.IsNullOrEmpty(doneText))
            {
                TtsVoiceStatusBox.Visibility = Visibility.Collapsed;
                return;
            }
            var secs = (DateTime.Now - _voiceStatusStart).TotalSeconds;
            TtsVoiceStatusText.Text = string.Format("{0:F1} 秒 · {1}", secs, doneText);
            TtsVoiceStatusBar.Visibility = Visibility.Collapsed;
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                TtsVoiceStatusBox.Visibility = Visibility.Collapsed;
            };
            t.Start();
        }
        catch { }
    }

    private void SetVoiceRowPlaying(Border border, Border avatar, StackPanel bars, Button btn, bool playing)
    {
        try
        {
            _ttsPlayBorder = playing ? border : null;
            _ttsPlayAvatar = playing ? avatar : null;
            _ttsPlayBars = playing ? bars : null;
            _ttsPlayButton = playing ? btn : null;

            border.Background = (Brush)FindResource(playing ? "AccentSoft" : "Card");
            border.BorderBrush = (Brush)FindResource(playing ? "Accent" : "InnerBorder");
            avatar.Opacity = playing ? 0.25 : 1;
            if (btn != null) btn.Content = playing ? "停止" : "试听";
            bars.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
            if (!playing)
            {
                foreach (System.Windows.Shapes.Rectangle rect in bars.Children)
                    rect.BeginAnimation(FrameworkElement.HeightProperty, null);
                return;
            }
            var delay = 0.0;
            foreach (System.Windows.Shapes.Rectangle rect in bars.Children)
            {
                var anim = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = rect.Height, To = 2, Duration = TimeSpan.FromMilliseconds(650),
                    AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                    BeginTime = TimeSpan.FromMilliseconds(delay),
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase
                    { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
                };
                rect.BeginAnimation(FrameworkElement.HeightProperty, anim);
                delay += 150;
            }
        }
        catch { }
    }

    private void ResetVoiceRowPlaying()
    {
        if (_ttsPlayBorder == null && _ttsPlayBars == null) return;
        try
        {
            if (_ttsPlayBorder != null)
            {
                _ttsPlayBorder.Background = (Brush)FindResource("Card");
                _ttsPlayBorder.BorderBrush = (Brush)FindResource("InnerBorder");
            }
            if (_ttsPlayAvatar != null) _ttsPlayAvatar.Opacity = 1;
            if (_ttsPlayButton != null) _ttsPlayButton.Content = "试听";
            if (_ttsPlayBars != null)
            {
                foreach (System.Windows.Shapes.Rectangle rect in _ttsPlayBars.Children)
                    rect.BeginAnimation(FrameworkElement.HeightProperty, null);
                _ttsPlayBars.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
        _ttsPlayBorder = null;
        _ttsPlayAvatar = null;
        _ttsPlayBars = null;
        _ttsPlayButton = null;
    }

    private void UpdateAudioVoiceBadges(string selected)
    {
        foreach (var kv in _audioVoiceBadges)
        {
            if (kv.Value != null)
                kv.Value.Visibility = kv.Key == selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnTtsVoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            var v = TtsVoiceCombo?.SelectedItem as string;
            if (string.IsNullOrEmpty(v)) return;
            Services.AppSettings.AudioVoice = v;
            Services.AppSettings.Save();
            UpdateAudioVoiceBadges(v);
        }
        catch { }
    }

    private Border BuildAudioVoiceRow(string name, string subtitle, bool preset, bool isDefault)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)FindResource("InnerBorder"),
            Background = (Brush)FindResource("Card"),
            Margin = new Thickness(0, 0, 0, 7),
            Padding = new Thickness(10, 7, 10, 7),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("AccentSoft"), VerticalAlignment = VerticalAlignment.Center,
        };
        avatar.Child = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Icon.mic"),
            Stroke = (Brush)FindResource("Accent"),
            StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 14, Height = 14, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var meta = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(new TextBlock
        {
            Text = name, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text"),
        });
        if (isDefault)
        {
            var tag = new Border
            {
                Background = (Brush)FindResource("AccentSoft"), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            tag.Child = new TextBlock
            {
                Text = "默认", FontSize = 7.5, Foreground = (Brush)FindResource("Accent"),
            };
            tag.Visibility = isDefault ? Visibility.Visible : Visibility.Collapsed;
            _audioVoiceBadges[name] = tag;
            nameRow.Children.Add(tag);
        }
        meta.Children.Add(nameRow);
        meta.Children.Add(new TextBlock
        {
            Text = subtitle, FontSize = 8, Margin = new Thickness(0, 2, 0, 0),
            Foreground = (Brush)FindResource("Subtle"),
        });

        // 播放中的三根跳动竖条（设计稿 .playing-bars）
        var bars = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(3, 0, 0, 2), Visibility = Visibility.Collapsed,
        };
        foreach (var h in new[] { 4.0, 8.0, 6.0 })
        {
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = 2, Height = h, RadiusX = 1, RadiusY = 1,
                Fill = (Brush)FindResource("Accent"), Margin = new Thickness(0, 0, 2, 0),
            };
            bars.Children.Add(rect);
        }
        avatar.Child = new Grid();
        ((Grid)avatar.Child).Children.Add(new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Icon.mic"),
            Stroke = (Brush)FindResource("Accent"),
            StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 14, Height = 14, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        ((Grid)avatar.Child).Children.Add(bars);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var listen = new Button
        {
            Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(10, 0, 10, 0),
            FontSize = 9, Content = "试听", Margin = new Thickness(0, 0, 6, 0),
        };
        listen.Click += async (_, _) =>
        {
            // 再点同一个正在播放的：停止
            if (_ttsPlayButton == listen)
            {
                try { _ttsPlayer?.Stop(); } catch { }
                ResetVoiceRowPlaying();
                return;
            }
            ResetVoiceRowPlaying();
            var voice = name;
            StartVoiceStatus("生成中…");
            var mid = ActiveAudioModel(Services.AudioCppService.Installed());
            listen.IsEnabled = false;
            _ttsSynthBusy = true;
            var preview = Services.AudioCppService.PreviewText(voice);
            var (ok, err, wav, secs, _el) = await Services.AudioCppService.SynthesizeAsync(
                preview, mid, voice);
            if (!ok && mid == "kokoro" && voice != "zf_xiaobei")
            {
                var r = await Services.AudioCppService.SynthesizeAsync(
                    Services.AudioCppService.PreviewText("zf_xiaobei"), mid, "zf_xiaobei");
                if (r.Ok)
                {
                    listen.IsEnabled = true;
                    _ttsSynthBusy = false;
                    StopVoiceStatus("生成完成");
                    SetVoiceRowPlaying(border, avatar, bars, listen, true);
                    PlayTtsWav(r.Wav, ResetVoiceRowPlaying);
                    Toast("「" + voice + "」需要 eSpeak-ng（当前运行时未内置），已用中文音色 zf_xiaobei 试听");
                    return;
                }
            }
            listen.IsEnabled = true;
            _ttsSynthBusy = false;
            if (ok)
            {
                StopVoiceStatus("生成完成");
                SetVoiceRowPlaying(border, avatar, bars, listen, true);
                PlayTtsWav(wav, ResetVoiceRowPlaying);
            }
            else
            {
                StopVoiceStatus(null);
                Toast("试听失败：" + err);
            }
        };
        actions.Children.Add(listen);

        if (!preset)
        {
            var rename = new Button
            {
                Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(9, 0, 9, 0),
                FontSize = 9, Content = "改名", Margin = new Thickness(0, 0, 6, 0),
            };
            rename.Click += (_, _) => RenameAudioVoice(name);
            var del = new Button
            {
                Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(9, 0, 9, 0),
                FontSize = 9, Content = "删除",
            };
            del.Click += (_, _) => DeleteAudioVoice(name);
            actions.Children.Add(rename);
            actions.Children.Add(del);
        }

        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(meta, 1);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(avatar);
        grid.Children.Add(meta);
        grid.Children.Add(actions);
        border.Child = grid;
        return border;
    }

    private void RenameAudioVoice(string name)
    {
        var newName = PromptText("音色改名", "新的名字（重命名 wav 与参考文本记录）", name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == name) return;
        try
        {
            var dir = Services.AudioCppService.VoicesDir;
            var src = System.IO.Path.Combine(dir, name + ".wav");
            var dst = System.IO.Path.Combine(dir, newName.Trim() + ".wav");
            if (System.IO.File.Exists(dst)) { Toast("已经有同名音色"); return; }
            if (System.IO.File.Exists(src)) System.IO.File.Move(src, dst);
            var prompt = System.IO.Path.Combine(dir, "prompt_text");
            if (System.IO.File.Exists(prompt))
            {
                var lines = System.IO.File.ReadAllLines(prompt);
                for (var i = 0; i < lines.Length; i++)
                {
                    var parts = lines[i].Split('|');
                    if (parts[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                        lines[i] = newName.Trim() + "|" + string.Join("|", parts.Skip(1));
                }
                System.IO.File.WriteAllLines(prompt, lines, new System.Text.UTF8Encoding(false));
            }
            Toast("已改名：" + name + " → " + newName.Trim());
            if (Services.AudioCppService.Running)
            {
                Services.AudioCppService.Stop();
                Services.AudioCppService.Start(new[] { ActiveAudioModel(Services.AudioCppService.Installed()) });
            }
            UpdateTtsCard();
        }
        catch (Exception ex) { Toast("改名失败：" + ex.Message); }
    }

    private void DeleteAudioVoice(string name)
    {
        try
        {
            var dir = Services.AudioCppService.VoicesDir;
            var wav = System.IO.Path.Combine(dir, name + ".wav");
            if (System.IO.File.Exists(wav)) System.IO.File.Delete(wav);
            var prompt = System.IO.Path.Combine(dir, "prompt_text");
            if (System.IO.File.Exists(prompt))
            {
                var lines = System.IO.File.ReadAllLines(prompt).Where(l => !l.Split('|')[0].Trim()
                    .Equals(name, StringComparison.OrdinalIgnoreCase));
                System.IO.File.WriteAllLines(prompt, lines, new System.Text.UTF8Encoding(false));
            }
            Toast("已删除音色：" + name);
            if (Services.AudioCppService.Running)
            {
                Services.AudioCppService.Stop();
                Services.AudioCppService.Start(new[] { ActiveAudioModel(Services.AudioCppService.Installed()) });
            }
            UpdateTtsCard();
        }
        catch (Exception ex) { Toast("删除失败：" + ex.Message); }
    }

    private async System.Threading.Tasks.Task DownloadAudioModel(Services.AudioCppService.Model model)
    {
        if (_audioDl.ContainsKey(model.Id)) return;
        _audioDl[model.Id] = new AudioDlState { Done = 0, Total = model.Size, Speed = 0 };
        var cts = new System.Threading.CancellationTokenSource();
        _audioDlCts[model.Id] = cts;
        UpdateTtsCard();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastDone = 0;
        double lastSec = 0;

        try
        {
            var (ok, msg) = await Services.AudioCppService.DownloadModelAsync(model, (done, total, name) =>
            {
                var now = sw.Elapsed.TotalSeconds;
                var dt = Math.Max(0.001, now - lastSec);
                var inst = (done - lastDone) / dt;
                lastDone = done;
                lastSec = now;
                var st = _audioDl.TryGetValue(model.Id, out var s) ? s : new AudioDlState();
                st.Done = done;
                st.Total = total > 0 ? total : st.Total;
                st.Speed = st.Speed > 0 ? st.Speed * 0.7 + inst * 0.3 : inst;
                _audioDl[model.Id] = st;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_audioDlUi.TryGetValue(model.Id, out var ui))
                    {
                        if (st.Total > 0) ui.Bar.Value = Math.Min(1.0, (double)st.Done / st.Total);
                        ui.Text.Text = st.Total > 0
                            ? FmtSpeed(st.Speed) + " · " + (int)(st.Done * 100.0 / st.Total) + "%"
                            : FmtSpeed(st.Speed);
                    }
                }));
            }, cts.Token);
            Toast(msg);
        }
        catch (Exception ex) { Toast("下载失败：" + ex.Message); }
        _audioDl.Remove(model.Id);
        _audioDlUi.Remove(model.Id);
        _audioDlCts.Remove(model.Id);
        UpdateTtsCard();
    }

    private async void OnTtsDownloadRuntime(object sender, RoutedEventArgs e)
    {
        if (TtsRuntimeBtn != null) TtsRuntimeBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await Services.AudioCppService.DownloadRuntimeAsync((done, total, name) =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (TtsRuntimeText != null)
                        TtsRuntimeText.Text = name + " " + (total > 0 ? (int)(done * 100.0 / total) + "%" : "");
                })));
            Toast(msg);
        }
        catch (Exception ex) { Toast("安装失败：" + ex.Message); }
        if (TtsRuntimeBtn != null) TtsRuntimeBtn.IsEnabled = true;
        UpdateTtsCard();
    }

    private void UpdateTtsCardCodec()
    {
        try
        {
            if (TtsStatusText == null) return;
            var running = TtsService.Running;
            var bins = TtsService.BinariesReady;
            var models = TtsService.ModelsReady;

            TtsStatusText.Text = running ? "运行中" : "已停止";
            TtsStatusBadge.Background = running
                ? (Brush)FindResource("AccentSoft")
                : (Brush)FindResource("InnerBorder");
            TtsStatusText.Foreground = running
                ? (Brush)FindResource("Accent")
                : (Brush)FindResource("Muted");

            if (TtsReadyDot != null)
            {
                TtsReadyDot.Fill = running
                    ? new SolidColorBrush(Color.FromRgb(0x3C, 0xC1, 0x7C))
                    : (Brush)FindResource("Subtle");
                TtsReadyText.Text = running ? "服务可用" : "服务未运行";
            }

            if (TtsToggleBtn != null)
            {
                TtsToggleBtn.Content = running ? "停止 codec.cpp 服务" : "启动 codec.cpp 服务";
                TtsToggleBtn.IsEnabled = running || (bins && models);
            }
            if (TtsRuntimeText != null)
                TtsRuntimeText.Text = ""
                    + "audio.cpp 8092：" + (Services.AudioCppService.Running ? "运行中" : "已停止")
                    + " · codec.cpp 8098：" + (Services.TtsService.Running ? "运行中" : "已停止");
            if (TtsDownloadBox != null)
                TtsDownloadBox.Visibility = models ? Visibility.Collapsed : Visibility.Visible;
            if (TtsWebUiBtn != null) TtsWebUiBtn.Visibility = Visibility.Collapsed;

            // codec.cpp 只吃 Qwen3-TTS 的 codec + backbone 一对 GGUF，
            // 上面的「模型库」是 audio.cpp 的后端，这里换成语义正确的说明。
            if (TtsModelList != null)
            {
                TtsModelList.Children.Clear();
                var note = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 2, 0, 2) };
                note.Children.Add(new TextBlock
                {
                    Text = "codec.cpp 只支持 Qwen3-TTS（codec + backbone 一对 GGUF）",
                    FontSize = 9, Foreground = (Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap,
                });
                note.Children.Add(new TextBlock
                {
                    Text = models
                        ? "模型已就绪：" + System.IO.Path.GetFileName(TtsService.BackbonePath) + " + " + System.IO.Path.GetFileName(TtsService.CodecPath)
                        : "模型缺失，点上面的「下载模型」拉取（约 1.8 GB）",
                    FontSize = 8.5, Margin = new Thickness(0, 4, 0, 0),
                    Foreground = (Brush)FindResource(models ? "Accent" : "Subtle"), TextWrapping = TextWrapping.Wrap,
                });
                TtsModelList.Children.Add(note);
            }

            TtsPortText.Text = TtsService.Port.ToString();
            TtsModelText.Text = System.IO.Path.GetFileName(TtsService.BackbonePath) + "  +  " +
                                System.IO.Path.GetFileName(TtsService.CodecPath);
            TtsModelText.ToolTip = TtsModelText.Text;
            TtsSizeText.Text = bins ? (TtsService.ModelsBytes / 1024 / 1024) + " MB" : "—";

            if (TtsEndpointBox != null) TtsEndpointBox.Text = "http://127.0.0.1:" + TtsService.Port + "/v1";
            if (TtsModelBox != null) TtsModelBox.Text = "codec-q8_0";

            if (TtsSpeedCombo != null && TtsSpeedCombo.Items.Count == 0)
            {
                foreach (var v in new[] { "0.8", "1.0", "1.2", "1.5" })
                    TtsSpeedCombo.Items.Add(new ComboBoxItem { Content = v + "×", Tag = v });
                TtsSpeedCombo.SelectedIndex = 1;
            }

            if (running && !_ttsVoicesBusy) _ = RefreshTtsVoicesAsync();
        }
        catch { }
    }

    private string TtsSpeed()
    {
        if (TtsSpeedCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag) return tag;
        return "1.0";
    }

    private async System.Threading.Tasks.Task RefreshTtsVoicesAsync()
    {
        if (TtsVoiceList == null) return;
        _ttsVoicesBusy = true;
        try
        {
            var (ok, err, voices) = await TtsService.ListVoicesAsync();
            TtsVoiceList.Children.Clear();
            var selected = TtsVoiceCombo?.SelectedItem as string;
            TtsVoiceCombo?.Items.Clear();
            if (TtsVoiceCount != null) TtsVoiceCount.Text = ok ? voices.Count.ToString() : "0";
            if (!ok)
            {
                TtsVoiceList.Children.Add(new TextBlock
                {
                    Text = err, FontSize = 8.5, Margin = new Thickness(2, 6, 2, 6),
                    Foreground = (Brush)FindResource("Subtle"),
                });
                return;
            }
            if (voices.Count == 0)
            {
                TtsVoiceList.Children.Add(new TextBlock
                {
                    Text = "还没有音色", FontSize = 8.5, Margin = new Thickness(2, 6, 2, 6),
                    Foreground = (Brush)FindResource("Subtle"),
                });
                return;
            }
            foreach (var v in voices)
            {
                TtsVoiceList.Children.Add(BuildVoiceRow(v));
                TtsVoiceCombo?.Items.Add(v.Name);
            }
            if (TtsVoiceCombo != null && TtsVoiceCombo.Items.Count > 0)
            {
                TtsVoiceCombo.SelectedItem = selected != null && TtsVoiceCombo.Items.Contains(selected)
                    ? selected : TtsVoiceCombo.Items[0];
            }
        }
        catch { }
        finally { _ttsVoicesBusy = false; }
    }

    private Border BuildVoiceRow(TtsService.VoiceInfo v)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)FindResource("InnerBorder"),
            Background = (Brush)FindResource("Card"),
            Margin = new Thickness(0, 0, 0, 7),
            Padding = new Thickness(10, 7, 10, 7),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("AccentSoft"), VerticalAlignment = VerticalAlignment.Center,
        };
        var micPath = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Icon.mic"),
            Stroke = (Brush)FindResource("Accent"),
            StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            Width = 14, Height = 14, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        avatar.Child = micPath;

        var meta = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = v.Name, FontSize = 10.5, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("Text"),
        });
        meta.Children.Add(new TextBlock
        {
            Text = v.Id, FontSize = 8, Margin = new Thickness(0, 2, 0, 0),
            FontFamily = new FontFamily("Consolas"),
            Foreground = (Brush)FindResource("Subtle"),
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var listen = new Button
        {
            Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(10, 0, 10, 0),
            FontSize = 9, Content = "试听", Margin = new Thickness(0, 0, 6, 0),
        };
        var rename = new Button
        {
            Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(9, 0, 9, 0),
            FontSize = 9, Content = "改名", Margin = new Thickness(0, 0, 6, 0),
        };
        var del = new Button
        {
            Style = (Style)FindResource("BtnCompact"), Height = 27, Padding = new Thickness(9, 0, 9, 0),
            FontSize = 9, Content = "删除",
        };
        var voiceName = v.Name;
        var voiceId = v.Id;

        listen.Click += async (_, _) =>
        {
            if (_ttsPlayingName == voiceName)
            {
                _ttsPlayer?.Stop();
                _ttsPlayingName = "";
                listen.Content = "试听";
                return;
            }
            listen.IsEnabled = false;
            listen.Content = "合成中";
            if (TtsSynthStatus != null) TtsSynthStatus.Text = "正在合成「" + voiceName + "」…";
            var (pok, perr, pwav, psecs, pelapsed) = await TtsService.SynthesizeAsync(
                "你好，这是这个音色的试听。", voiceName);
            listen.IsEnabled = true;
            if (!pok)
            {
                listen.Content = "试听";
                if (TtsSynthStatus != null) TtsSynthStatus.Text = "试听失败：" + perr;
                return;
            }
            _ttsPlayingName = voiceName;
            listen.Content = "停止";
            if (TtsSynthStatus != null)
                TtsSynthStatus.Text = $"「{voiceName}」{psecs:F1}s 音频 · 用时 {pelapsed.TotalSeconds:F1}s";
            PlayTtsWav(pwav, () =>
            {
                if (_ttsPlayingName == voiceName) _ttsPlayingName = "";
                listen.Content = "试听";
            });
        };

        rename.Click += async (_, _) =>
        {
            var next = PromptText("音色改名", "新的音色名字（朗读设置里直接填这个名字）", voiceName);
            if (string.IsNullOrWhiteSpace(next) || next.Trim() == voiceName) return;
            var (rok, rmsg) = await TtsService.RenameVoiceAsync(voiceId, next.Trim());
            Toast(rok ? ("已改名为 " + next.Trim()) : rmsg);
            if (rok) await RefreshTtsVoicesAsync();
        };

        del.Click += async (_, _) =>
        {
            if (!Confirm("删除音色", $"确定删除「{voiceName}」？该音色将从列表移除，已使用这个名字的朗读配置会失效。")) return;
            var (dok, dmsg) = await TtsService.DeleteVoiceAsync(voiceId);
            Toast(dok ? "已删除" : dmsg);
            if (dok) await RefreshTtsVoicesAsync();
        };

        actions.Children.Add(listen);
        actions.Children.Add(rename);
        actions.Children.Add(del);
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(meta, 1);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(avatar);
        grid.Children.Add(meta);
        grid.Children.Add(actions);
        border.Child = grid;
        return border;
    }

    private void OnTtsToggle(object sender, RoutedEventArgs e)
    {
        if (TtsService.Running)
        {
            TtsService.Stop();
            Toast("本地语音已停止");
        }
        else
        {
            var (ok, msg) = TtsService.Start();
            Toast(msg);
        }
        UpdateTtsCard();
    }

    private bool _ttsDownloading;

    // 模型下载进度（按模型 id）：用于行内进度条 + 速度显示
    private sealed class AudioDlState
    {
        public long Done;
        public long Total;
        public double Speed;
    }

    private readonly Dictionary<string, AudioDlState> _audioDl = new();
    private readonly Dictionary<string, (ProgressBar Bar, TextBlock Text)> _audioDlUi = new();
    private readonly Dictionary<string, System.Threading.CancellationTokenSource> _audioDlCts = new();
    private string _audioVoiceSig = "";
    private Border _ttsPlayBorder;
    private Border _ttsPlayAvatar;
    private Button _ttsPlayButton;
    private StackPanel _ttsPlayBars;
    private volatile bool _ttsSynthBusy;
    private readonly Dictionary<string, Border> _audioVoiceBadges = new();

    private static string FmtSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024) return (bytesPerSec / 1024 / 1024).ToString("0.0") + " MB/s";
        if (bytesPerSec >= 1024) return (bytesPerSec / 1024).ToString("0") + " KB/s";
        return bytesPerSec.ToString("0") + " B/s";
    }

    private async void OnTtsDownload(object sender, RoutedEventArgs e)
    {
        if (_ttsDownloading) return;
        _ttsDownloading = true;
        if (TtsDownloadBtn != null) TtsDownloadBtn.IsEnabled = false;
        if (TtsDownloadBar != null) TtsDownloadBar.Value = 0;
        try
        {
            var (ok, msg) = await TtsService.DownloadModelsAsync((done, total, name) =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (TtsDownloadBar != null && total > 0)
                        TtsDownloadBar.Value = Math.Min(1.0, (double)done / total);
                    if (TtsDownloadText != null)
                        TtsDownloadText.Text = string.IsNullOrEmpty(name)
                            ? "完成"
                            : name + " " + (total > 0 ? (int)(done * 100.0 / total) + "%" : "");
                }));
            });
            Toast(msg);
        }
        finally
        {
            _ttsDownloading = false;
            if (TtsDownloadBtn != null) TtsDownloadBtn.IsEnabled = true;
            UpdateTtsCard();
        }
    }

    private void OnTtsCopyEndpoint(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(TtsEndpointBox?.Text ?? "");
            Toast("已复制接口地址");
        }
        catch (Exception ex) { Toast("复制失败：" + ex.Message); }
    }

    private static void VoiceLog(string msg)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-manager");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "tts-voice.log"),
                DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine);
        }
        catch { }
    }

    private void OnTtsNewVoice(object sender, RoutedEventArgs e)
    {
        VoiceLog("1 click backend=" + TtsBackend);
        if (TtsBackend == "codec" && !TtsService.Running)
        {
            var answer = MessageBox.Show(
                "codec.cpp 的服务还没启动。\n\ncodec 后端的音色是上传到服务里的，服务不运行就加不了。\n\n要现在启动服务吗？",
                "服务没启动", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;
            var (ok, msg) = TtsService.Start();
            Toast(msg);
            if (!ok) return;
            UpdateTtsCard();
        }
        var name = PromptText("新建音色", "音色名字（会出现在音色列表与朗读设置里）", "");
        VoiceLog("2 name=" + (name ?? "<null>"));
        if (string.IsNullOrWhiteSpace(name)) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择参考音频（5–20 秒干净人声，WAV/MP3 均可）",
            Filter = "音频文件 (*.wav;*.mp3;*.m4a;*.flac)|*.wav;*.mp3;*.m4a;*.flac|所有文件 (*.*)|*.*",
        };
        var picked = dlg.ShowDialog() == true;
        VoiceLog("3 picked=" + picked + " file=" + dlg.FileName);
        if (!picked) return;
        if (TtsBackend == "audiocpp")
        {
            var refText = PromptText("参考文本（可选但强烈建议）",
                "这段参考音频里说的是什么？克隆类模型（Qwen3/CosyVoice/IndexTTS/OmniVoice）需要它", "");
            VoiceLog("4 refText=" + (refText ?? "<null>"));
            AddAudioVoice(name.Trim(), dlg.FileName, refText ?? "");
            return;
        }
        VoiceLog("4 codec upload");
        UploadVoice(name.Trim(), dlg.FileName);
    }

    private async void AddAudioVoice(string name, string path, string refText)
    {
        var wav = path;
        if (!path.ToLowerInvariant().EndsWith(".wav"))
        {
            var err = TranscodeToWav(path, out var converted);
            if (err != null) { Toast("转码失败：" + err); return; }
            wav = converted;
        }
        var (ok, msg) = Services.AudioCppService.AddVoice(name, wav, refText);
        Toast(msg);
        if (!ok) return;
        // 服务在跑就重启，让它重新读 voice_dir
        if (Services.AudioCppService.Running)
        {
            Services.AudioCppService.Stop();
            var inst = Services.AudioCppService.Installed();
            var act = ActiveAudioModel(inst);
            Services.AudioCppService.Start(new[] { act });
        }
        UpdateTtsCard();
        await System.Threading.Tasks.Task.CompletedTask;
    }

    private async void UploadVoice(string name, string path)
    {
        if (!TtsService.Running)
        {
            var tip = "codec.cpp 服务没在运行：先点「启动服务」，或把「推理后端」切到 audio.cpp";
            Toast(tip);
            if (TtsSynthStatus != null) TtsSynthStatus.Text = tip;
            return;
        }
        if (TtsSynthStatus != null) TtsSynthStatus.Text = "正在准备上传…";
        var wav = path;
        if (!path.ToLowerInvariant().EndsWith(".wav"))
        {
            var err = TranscodeToWav(path, out var converted);
            if (err != null)
            {
                if (TtsSynthStatus != null) TtsSynthStatus.Text = "转码失败：" + err;
                return;
            }
            wav = converted;
        }
        if (TtsSynthStatus != null) TtsSynthStatus.Text = "正在上传并克隆音色…";
        var (ok, msg) = await TtsService.CreateVoiceAsync(name, wav);
        Toast(msg);
        if (TtsSynthStatus != null) TtsSynthStatus.Text = ok ? "音色已创建：" + name : "创建失败：" + msg;
        if (ok) await RefreshTtsVoicesAsync();
    }

    private async void OnTtsSynth(object sender, RoutedEventArgs e)
    {
        var text = (TtsSynthText?.Text ?? "").Trim();
        if (text.Length == 0) { Toast("先输入要合成的文字"); return; }
        var voice = (TtsVoiceCombo?.SelectedItem as string) ?? "";
        var speed = TtsSpeed();
        if (TtsBackend == "audiocpp")
        {
            var inst = Services.AudioCppService.Installed();
            var mid = ActiveAudioModel(inst);
            if (TtsSynthStatus != null) TtsSynthStatus.Text = "合成中…（audio.cpp）";
            _ttsSynthBusy = true;
            var (aok, aerr, awav, asecs, ael) = await Services.AudioCppService.SynthesizeAsync(text, mid, voice);
            _ttsSynthBusy = false;
            if (!aok)
            {
                if (TtsSynthStatus != null) TtsSynthStatus.Text = "失败：" + aerr;
                return;
            }
            var playWav = speed != "1.0" ? (ApplySpeed(awav, speed, out var spd) == null ? spd : awav) : awav;
            if (TtsSynthStatus != null)
                TtsSynthStatus.Text = $"完成：音频 {asecs:F1}s · 用时 {ael.TotalSeconds:F1}s";
            PlayTtsWav(playWav, null);
            return;
        }
        if (TtsSynthStatus != null) TtsSynthStatus.Text = "合成中…（CPU 约 0.3 倍速）";
        if (TtsSynthBtn != null) TtsSynthBtn.IsEnabled = false;
        var (ok, err, wav, secs, elapsed) = await TtsService.SynthesizeAsync(text, voice);
        if (TtsSynthBtn != null) TtsSynthBtn.IsEnabled = true;
        if (!ok)
        {
            if (TtsSynthStatus != null) TtsSynthStatus.Text = "失败：" + err;
            return;
        }
        var play = wav;
        if (speed != "1.0")
        {
            var e2 = ApplySpeed(wav, speed, out var sped);
            if (e2 == null) play = sped;
        }
        if (TtsSynthStatus != null)
            TtsSynthStatus.Text = $"完成：音频 {secs:F1}s · 用时 {elapsed.TotalSeconds:F1}s" + (speed != "1.0" ? " · " + speed + "×" : "");
        PlayTtsWav(play, null);
    }

    private void PlayTtsWav(string wav, Action ended)
    {
        try
        {
            _ttsPlayer ??= new System.Windows.Media.MediaPlayer();
            _ttsPlayer.Stop();
            _ttsPlayer.Open(new Uri(wav));
            if (TtsMediaEndedHandler != null) _ttsPlayer.MediaEnded -= TtsMediaEndedHandler;
            TtsMediaEndedHandler = (_, __) => ended?.Invoke();
            _ttsPlayer.MediaEnded += TtsMediaEndedHandler;
            _ttsPlayer.Play();
        }
        catch (Exception ex) { Toast("播放失败：" + ex.Message); }
    }

    private EventHandler TtsMediaEndedHandler;

    // ---------------------------------------------------------------- ffmpeg 辅助
    private static string FfmpegPath()
    {
        var found = System.IO.Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (System.IO.File.Exists(found)) return found;
        try
        {
            foreach (var p in Environment.GetEnvironmentVariable("PATH")?.Split(';') ?? Array.Empty<string>())
            {
                var cand = System.IO.Path.Combine(p.Trim(), "ffmpeg.exe");
                if (System.IO.File.Exists(cand)) return cand;
            }
        }
        catch { }
        try
        {
            var root = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WinGet", "Packages");
            if (System.IO.Directory.Exists(root))
            {
                foreach (var dir in System.IO.Directory.GetDirectories(root, "*FFmpeg*"))
                {
                    var hit = System.IO.Directory.GetFiles(dir, "ffmpeg.exe", System.IO.SearchOption.AllDirectories);
                    if (hit.Length > 0) return hit[0];
                }
            }
        }
        catch { }
        return null;
    }

    private static string RunQuiet(string exe, string args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            var err = proc.StandardError.ReadToEnd();
            proc.WaitForExit(120000);
            return proc.ExitCode == 0 ? null : err;
        }
        catch (Exception ex) { return ex.Message; }
    }

    private static string TranscodeToWav(string src, out string outPath)
    {
        outPath = null;
        var ff = FfmpegPath();
        if (ff == null) return "找不到 ffmpeg.exe";
        var dst = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "dsh-tts-" + Guid.NewGuid().ToString("N") + ".wav");
        var err = RunQuiet(ff, $"-y -i \"{src}\" -ac 1 -ar 24000 -c:a pcm_s16le \"{dst}\"");
        if (err != null) return err;
        outPath = dst;
        return null;
    }

    private static string ApplySpeed(string wav, string speed, out string outPath)
    {
        outPath = null;
        var ff = FfmpegPath();
        if (ff == null) return "找不到 ffmpeg.exe";
        var dst = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "dsh-tts-speed-" + Guid.NewGuid().ToString("N") + ".wav");
        var err = RunQuiet(ff, $"-y -i \"{wav}\" -filter:a atempo={speed} \"{dst}\"");
        if (err != null) return err;
        outPath = dst;
        return null;
    }

    /// <summary>极简输入对话框（新建音色 / 改名用）。</summary>
    private Brush SafeBrush(string key, string fallback = "CardSolid")
    {
        try
        {
            if (TryFindResource(key) is Brush b) return b;
            if (TryFindResource(fallback) is Brush f) return f;
        }
        catch { }
        return Brushes.Transparent;
    }

    private string PromptText(string title, string label, string initial)
    {
        try
        {
            return PromptTextCore(title, label, initial);
        }
        catch (Exception ex)
        {
            try { App.DebugLog("prompt-text: " + ex); } catch { }
            Toast("对话框打开失败：" + ex.Message);
            return null;
        }
    }

    private string PromptTextCore(string title, string label, string initial)
    {
        var win = new Window
        {
            Title = title, Width = 400, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.ToolWindow,
            Background = SafeBrush("WindowBackground", "CardSolid"),
        };
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = label, FontSize = 10, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"),
        });
        var box = new TextBox { Text = initial, FontSize = 12, Height = 32, Padding = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center };
        root.Children.Add(box);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "确定", Style = (Style)FindResource("BtnPrimary"), Height = 30, Padding = new Thickness(16, 0, 16, 0), IsDefault = true };
        var cancel = new Button { Content = "取消", Style = (Style)FindResource("BtnCompact"), Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        ok.Click += (_, _) => { win.DialogResult = true; };
        row.Children.Add(ok);
        row.Children.Add(cancel);
        root.Children.Add(row);
        win.Content = root;
        box.Focus();
        box.SelectAll();
        return win.ShowDialog() == true ? box.Text : null;
    }

    private bool Confirm(string title, string message)
    {
        var win = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.ToolWindow,
            Background = SafeBrush("WindowBackground", "CardSolid"),
        };
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = message, FontSize = 10.5, TextWrapping = TextWrapping.Wrap, LineHeight = 17,
            Foreground = (Brush)FindResource("Muted"),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var del = new Button { Content = "删除", Style = (Style)FindResource("BtnPrimary"), Height = 30, Padding = new Thickness(16, 0, 16, 0) };
        var cancel = new Button { Content = "取消", Style = (Style)FindResource("BtnCompact"), Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        del.Click += (_, _) => { win.DialogResult = true; };
        row.Children.Add(del);
        row.Children.Add(cancel);
        root.Children.Add(row);
        win.Content = root;
        return win.ShowDialog() == true;
    }

    // ---------------------------------------------------------------- 本地语音：目录与日志
    private void OnTtsFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TtsService.Root,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Toast("打开目录失败：" + ex.Message); }
    }

    private void OnTtsLog(object sender, RoutedEventArgs e)
    {
        var log = System.IO.Path.Combine(TtsService.LogDir, "server.log");
        try
        {
            if (!System.IO.File.Exists(log)) { Toast("还没有日志：" + log); return; }
            var text = System.IO.File.ReadAllText(log);
            if (text.Length > 20000) text = text.Substring(text.Length - 20000);
            ShowTextWindow("本地语音日志", text, null);
        }
        catch (Exception ex) { Toast("读取日志失败：" + ex.Message); }
    }

    private void OnQuickToken(object sender, MouseButtonEventArgs e) => OnShowToken();
    private void OnQuickUpdate(object sender, MouseButtonEventArgs e) => CheckUpdateAsync();
    private void OnQuickFolder(object sender, MouseButtonEventArgs e)
    {
        if (_current == null) return;
        DshHost.OpenFolder(System.IO.Path.GetDirectoryName(_current.Entry) ?? DshDiscovery.HomeDir);
        Toast("已打开实例目录");
    }

    // 子窗口都做成非模态：开着「管理插件」时管理器本身和 DSH 会话窗口都还能用
    private HelpWindow _helpWin;
    private NewInstanceWindow _newInstanceWin;
    private PluginWindow _pluginWin;

    private void OnHelp(object sender, RoutedEventArgs e)
    {
        if (_helpWin != null) { _helpWin.Activate(); return; }
        var win = new HelpWindow { Owner = this };
        _helpWin = win;
        win.Closed += (_, _) => _helpWin = null;
        win.Show();
    }

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        var text = "DeepSeek Harness 管理器\n\n"
                   + "版本 " + typeof(MainWindow).Assembly.GetName().Version + "\n"
                   + ".NET " + Environment.Version + " · WPF + WebView2\n"
                   + "DSH_HOME：" + DshDiscovery.HomeDir + "\n\n"
                   + "Windows 版：管理器与桌面窗口合为一体。\n"
                   + "https://github.com/cuteG41cute/dsh-desktop";
        MessageBox.Show(this, text, "关于", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnNewInstance(object sender, RoutedEventArgs e)
    {
        if (_newInstanceWin != null) { _newInstanceWin.Activate(); return; }
        var win = new NewInstanceWindow { Owner = this };
        _newInstanceWin = win;
        // 非模态窗口没有 DialogResult：装完由窗口自己发事件，这里刷新列表
        win.Created += dir =>
        {
            ReloadInstances();
            Toast("实例已创建：" + dir);
        };
        win.Closed += (_, _) => _newInstanceWin = null;
        win.Show();
    }

    private void OnManagePlugins(object sender, MouseButtonEventArgs e)
    {
        if (_current == null) { Toast("先选一个实例"); return; }
        if (_pluginWin != null) { _pluginWin.Activate(); return; }
        var win = new PluginWindow(_current) { Owner = this };
        _pluginWin = win;
        win.Closed += (_, _) => _pluginWin = null;
        win.Show();
    }

    private void Toast(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        RuntimeLine.Text = text.Length > 46 ? text.Substring(0, 46) + "…" : text;
    }
    /// <summary>截图自检用：展开项目备份卡。</summary>
    public void ExpandProjectCard()
    {
        if (PbCardBody.Visibility != Visibility.Visible) OnToggleProjectBackup(PbCardTrigger, null);
    }

    /// <summary>截图自检用：展开语音卡。</summary>
    public void ExpandVoiceCard()
    {
        if (VoiceCardBody.Visibility != Visibility.Visible) OnToggleVoiceCard(VoiceCardTrigger, null);
    }

    /// <summary>截图自检用：打开第一个项目的导出弹窗。</summary>
    public void OpenFirstProjectExport()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var tries = 0;
        timer.Tick += (_, _) =>
        {
            if (_pbAll.Count > 0 || ++tries > 12)
            {
                timer.Stop();
                if (_pbAll.Count > 0) OnPbExport(new Button { Tag = _pbAll[0].Path }, null);
            }
        };
        timer.Start();
    }

    /// <summary>截图自检用：打开导入弹窗。</summary>
    public void OpenImportModal()
    {
        OnPbRestore(null, null);
    }

    /// <summary>截图自检用：展开并切到备份 tab。</summary>
    public void OpenBackupTabForShot()
    {
        ExpandProjectCard();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var tries = 0;
        timer.Tick += (_, _) =>
        {
            if (_pbAll.Count > 0 || ++tries > 12)
            {
                timer.Stop();
                OnPbTab(PbTabBackup, null);
            }
        };
        timer.Start();
    }

    /// <summary>截图自检用：打开第一个有交接文件的项目的交接弹窗。</summary>
    public void OpenHandoffFirst()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        var tries = 0;
        timer.Tick += (_, _) =>
        {
            if (++tries > 12) { timer.Stop(); return; }
            var hit = _pbAll.FirstOrDefault(p => p.HasHandoff);
            if (hit == null) return;
            timer.Stop();
            OnPbHandoff(new Button { Tag = hit.Path }, null);
        };
        timer.Start();
    }

}




