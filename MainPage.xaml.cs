using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.ApplicationModel;
using Windows.Data.Json;
using Windows.Devices.Input;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Management.Deployment;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;
using ComposableShell.Controls;

namespace ComposableShell
{
    /// <summary>
    /// 开始菜单演示页：开始按钮 → 从左侧滑出 pane（亚克力）→ pane 内磁贴网格可纵向滚动。
    ///
    /// 高光：鼠标位置用 CoreWindow.PointerMoved 全局采集，换算到 TileCanvas 坐标后分发给每块磁贴；
    /// TransformToVisual 会自动吃掉 ScrollViewer 的滚动偏移和偏移量，所以滚动后坐标依然正确。
    /// 但因为 RenderTransform / Composition 动画不进 XAML 变换树，pane 滑动期间高光坐标是错的，
    /// 所以滑动期间暂停上报，动画结束时用缓存的鼠标位置补算一次。
    /// </summary>
    public sealed partial class MainPage : Page
    {
        private readonly List<StartTile> _tiles = new List<StartTile>();

        // 磁贴拖动状态（分组/网格实现见 MainPage.Tiles.cs）
        private StartTile _dragTile;
        private Point _dragStartPointer;
        private Point _dragOffset;
        private bool _dragMoved;
        private bool _dragRightButton;   // 本次按下是右键：松手不当作“点击启动”
        private Point _dragTarget;
        private Windows.UI.Xaml.DispatcherTimer _dragSettleTimer;
        private Windows.UI.Xaml.Shapes.Rectangle _dragScrim;
        private StartTile _menuTarget;

        // ---- 应用列表右键菜单 / 固定磁贴 ----
        private Windows.ApplicationModel.Core.AppListEntry _appMenuEntry;
        private string _appMenuName;
        private string _appMenuGroup;
        private readonly List<PinnedTileData> _pins = new List<PinnedTileData>();
        private readonly Dictionary<StartTile, string> _pinAumidOf = new Dictionary<StartTile, string>();
        private bool _menuOpen;
        private Point _menuAnchor;       // 最近一次右键菜单弹出的位置；卸载确认面板出现在同一处
        private bool _hasMenuAnchor;

        // ---- Start 按钮长按 → 系统截屏 ----
        // UWP 的 Holding 事件只有触摸/笔会触发，鼠标（以及本机这种无触摸屏的机器）长按不会触发，
        // 所以长按识别改用指针事件 + 计时器自己实现（鼠标/触摸板/触摸/笔通用），Holding 只作为触摸下的提前识别兜底。
        // 触发时机：按住满 500ms 且未移动 → 标记“长按成立”并吞掉松手补发的 Click；等松手时才唤起 ms-screenclip:。
        private const int StartHoldMinMs = 500;          // 按住多久算长按
        private const double StartHoldMoveCancel = 12.0; // 按住期间移动超过这个距离（DIP）就取消长按

        private Windows.UI.Xaml.DispatcherTimer _startHoldTimer;
        private bool _startPointerDown;
        private uint _startPointerId;
        private Point _startPointerDownPos;
        private bool _startPointerMoved;
        private bool _startLongPressReady;      // 已按满 500ms，等待松手触发截屏
        private bool _startHoldTriggered;       // 本次按下已经触发过截屏（只触发一次）
        private bool _suppressNextStartClick;   // 吞掉长按松手后 Button 补发的 Click，避免截屏同时误开关 pane

        // ---- All apps 分组索引（JumpView） ----
        // 分组键：字母组直接用 "A".."Z"；三个特殊组用内部键，避免和真实字母冲突。
        private const string GroupRecent = "~recent";
        private const string GroupSymbols = "&";
        private const string GroupDigits = "#";
        private const string GroupOther = "~other";

        /// <summary>
        /// “最近添加”判定窗口（天）。微软没公开真实阈值，社区观察是 30 天；
        /// Win10 的最近添加同样是按安装时间取的。这里按用户要求取 3 天。
        /// </summary>
        private const int RecentDays = 3;

        /// <summary>
        /// 二级菜单每一行的高度（DIP）。按 Andromeda 的 All apps 截图量出来的比例：
        /// 列表行距 111.5px ÷ 3（该机 300% 缩放）= 37.2，面板宽 955px/3 ≈ 318，和我们的 pane 316 基本一致。
        /// </summary>
        private const double AppRowHeight = 37;

        /// <summary>列表项左侧图标槽的左边距（截图里图标左沿 36px/3 = 12）。</summary>
        private const double AppRowLeftInset = 12;

        /// <summary>列表项文字字号（截图 cap 高 27px/3 = 9 → 约 13）。</summary>
        private const double AppLabelFontSize = 13;

        /// <summary>分组标题字号（截图 cap 高 25px/3 = 8.3 → 约 12）。</summary>
        private const double AppHeaderFontSize = 12;

        /// <summary>“最近添加”默认只露出这么多项，多出来的收在 Expand 里。</summary>
        private const int RecentCollapsedMax = 3;

        /// <summary>“最近添加”的持久化文件（LocalFolder 下）：首次见到时间、被单条移除的、整表清空的时间点。</summary>
        private const string RecentStoreFile = "recent.json";

        /// <summary>索引格边长：4 列 × 74 = 296，pane 宽 316，两侧各留 10。</summary>
        private const double JumpCellSize = 74;

        private readonly Dictionary<string, FrameworkElement> _groupHeaders = new Dictionary<string, FrameworkElement>();
        private readonly Dictionary<string, TextBlock> _jumpCells = new Dictionary<string, TextBlock>();
        private readonly Dictionary<string, RevealSurface> _jumpSurfaces = new Dictionary<string, RevealSurface>();
        private readonly HashSet<string> _jumpPresent = new HashSet<string>();
        private readonly Dictionary<string, DateTimeOffset> _installedDates = new Dictionary<string, DateTimeOffset>();

        // ---- “最近添加”的持久化状态 ----
        private readonly Dictionary<string, DateTimeOffset> _firstSeen = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _recentHidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private DateTimeOffset _recentClearedAt = DateTimeOffset.MinValue;
        private DateTimeOffset _osBaseline = DateTimeOffset.MinValue;
        private bool _recentStoreLoaded;
        private bool _recentExpanded;

        // 最近添加分组里“超出前 N 项”的那些行，以及 Expand/Collapse 那一行：
        // 展开/收起只切它们的 Visibility，绝不重建列表（重建要重新解码所有图标，会卡好几秒）。
        private readonly List<FrameworkElement> _recentExtraRows = new List<FrameworkElement>();
        private FrameworkElement _recentToggleRow;
        private TextBlock _recentToggleGlyph;
        private TextBlock _recentToggleLabel;

        // 图标缓存：AUMID → 裁好留白的位图。列表重建时直接复用，避免重复解码+扫像素。
        private static readonly Dictionary<string, SoftwareBitmapSource> LogoCache =
            new Dictionary<string, SoftwareBitmapSource>(StringComparer.OrdinalIgnoreCase);

        private bool _jumpOpen;
        private bool _jumpLayoutHooked;

        private int _pointerMovedCount;

        private bool _paneOpen;
        private bool _paneAnimating;
        private Storyboard _paneStoryboard;
        private int _paneAnimationVersion;
        private bool _hasPointer;
        private Point _lastPointer;      // 鼠标在 TileCanvas 局部坐标系里的位置（给磁贴用）
        private Point _lastCorePoint;    // 鼠标在窗口客户区（DIP）里的位置（给 RevealSurface 用）

        // 需要磁贴级 Reveal 反馈的通用容器：All apps 按钮 + 各分组字母
        private readonly List<RevealSurface> _revealSurfaces = new List<RevealSurface>();

        private bool _appsOpen;
        private bool _appsAnimating;

        // 列表构建任务：非 null 表示已经建过（或正在建）。
        // 用 Task 而不是 bool，是为了让“点开始按钮时的增量扫描”能等到构建结束再比较，
        // 不会出现两个 BuildAppsListAsync 同时往里塞元素。
        private System.Threading.Tasks.Task _appsBuildTask;
        private bool _appsRefreshing;

        // 上次构建时见到的包（用 FamilyName，版本更新不算变化）
        private readonly HashSet<string> _knownPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 自绘横向分页：PagerScroll.HorizontalOffset 就是唯一状态（PaneWidth=磁贴页，0=所有应用）
        private bool _dragCandidate;      // 按下后尚未判定是否为横向拖拽
        private bool _draggingTile;       // 已判定为横向拖拽磁贴页
        private double _dragStartPointerX;
        private double _dragStartTileX;
        private int _wheelAccum;
        private readonly Windows.UI.Xaml.DispatcherTimer _wheelSnapTimer =
            new Windows.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };

        // 拖动时每边内缩 3px（相邻缝 2 + 3 + 3 = 8），松手后弹回。
        private const double DragInset = 3;
        private bool _dragFrame;

        public MainPage()
        {
            Diag.Log("MainPage ctor: begin");

            this.InitializeComponent();
            Diag.Log("MainPage ctor: InitializeComponent ok");

            // 分组索引格子是静态的，先建好，之后只更新亮/暗状态
            BuildJumpView();

            // 每帧按当前磁贴页平移量同步一次下层列表的裁剪与渐显
            CompositionTarget.Rendering += OnCompositionRendering;

            // 触控板横向手势（作为横向滚轮上报）结束后去抖翻到目标页
            _wheelSnapTimer.Tick += OnWheelSnapTimerTick;

            this.Loaded += OnPageLoaded;
            this.Unloaded += OnPageUnloaded;

            // All apps 按钮用磁贴级 Reveal 反馈
            _revealSurfaces.Add(AllAppsBtn);

            SizeMenu.SizeSelected += SizeMenu_SizeSelected;
            SizeMenu.UnpinRequested += SizeMenu_UnpinRequested;
            SizeMenu.UninstallRequested += SizeMenu_UninstallRequested;

            AppMenu.PinRequested += AppMenu_PinRequested;
            AppMenu.UnpinRequested += AppMenu_UnpinRequested;
            AppMenu.SettingsRequested += AppMenu_SettingsRequested;
            AppMenu.RateRequested += AppMenu_RateRequested;
            AppMenu.ShareRequested += AppMenu_OtherRequested;
            AppMenu.RemoveRecentRequested += AppMenu_RemoveRecentRequested;
            AppMenu.ClearRecentRequested += AppMenu_ClearRecentRequested;
            AppMenu.UninstallRequested += AppMenu_UninstallRequested;
            ConfirmPanel.Confirmed += ConfirmOk_Click;

            // Start 按钮长按 → 系统截屏：用指针事件 + 计时器识别长按（Holding 只有触摸/笔会触发，鼠标不会）；
            // handledEventsToo=true 保证 Button 自己吃掉指针事件后我们仍能收到。
            StartBtn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(StartBtn_PointerPressed), true);
            StartBtn.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(StartBtn_PointerMoved), true);
            StartBtn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(StartBtn_PointerReleased), true);
            StartBtn.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(StartBtn_PointerCanceled), true);
            StartBtn.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(StartBtn_PointerCaptureLost), true);
            _startHoldTimer = new Windows.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(StartHoldMinMs)
            };
            _startHoldTimer.Tick += StartHoldTimer_Tick;

            Diag.Log("MainPage ctor: done (SizeMenu=" + (SizeMenu != null) + ")");
        }

        private void OnPageLoaded(object sender, RoutedEventArgs e)
        {
            // 启动时若系统恢复了上次关闭时的全屏状态，这里兜底退出（OnLaunched 里已尝试一次）
            try
            {
                var appView = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
                if (appView != null && appView.IsFullScreenMode)
                {
                    appView.ExitFullScreenMode();
                    Diag.Log("MainPage Loaded: exited startup fullscreen");
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("MainPage Loaded: startup fullscreen", ex);
            }

            // 磁贴板完全由持久化布局（分组 / 列 / 行）驱动
            ClearBoard();

            // 点击 pane 其它位置提交分组改名（PageRoot 级兜底任何位置，失活也提交）
            PaneRoot.PointerPressed -= PaneRoot_PointerPressed;
            PaneRoot.PointerPressed += PaneRoot_PointerPressed;
            HookRenameCommitOnPress();
            Window.Current.Activated -= OnWindowActivated;
            Window.Current.Activated += OnWindowActivated;

            Diag.Log("MainPage Loaded: tiles=" + _tiles.Count
                + ", PageRoot=" + PageRoot.ActualWidth + "x" + PageRoot.ActualHeight
                + ", TileCanvas=" + TileCanvas.ActualWidth + "x" + TileCanvas.ActualHeight);

            // 读回上次固定的磁贴（对应 zStart 的 PinsTileDataCollection 持久化）
            LogColorLogTargetOnce();
            DumpPackageInventoryToColorLog();
            _ = LoadPinnedTilesAsync();

            // 启动就预读应用列表（pane 收起也照样构建，进“所有应用”无需等待）
            _ = EnsureAppsBuiltAsync();

            // 顶部右侧状态区（电池 + 时间）
            StartStatusBar();

            // 控制中心滑块初始值（亮度 50%、音量 0）
            LayoutCcSliders();

            // Wi-Fi 瓦片：读无线网卡当前状态（并在首次启动时请求授权）
            _ = InitWifiAsync();

            // 蓝牙瓦片：读蓝牙无线电当前状态
            _ = InitBluetoothAsync();

            // 蜂窝瓦片：读蜂窝无线电当前状态（没有蜂窝硬件就保持关闭）
            _ = InitCellularAsync();

            // 移动热点瓦片：读共享管理器当前状态
            InitHotspot();

            // 窗口尺寸变化时同步控制中心面板宽度（右半屏）
            PageRoot.SizeChanged += (s, args) =>
            {
                if (_ccOpen)
                {
                    UpdateControlCenterPaneWidth();
                }
            };

            // 初始页在 OnCompositionRendering 里等布局完成后再钉到磁贴页（见该方法）

            var core = Window.Current.CoreWindow;
            if (core != null)
            {
                core.PointerMoved += OnCorePointerMoved;
                core.PointerExited += OnCorePointerExited;
                core.PointerPressed += OnCorePointerPressed;
                core.PointerReleased += OnCorePointerReleased;
                core.PointerWheelChanged += OnCorePointerWheelChanged;
                core.KeyDown += OnCoreWindowKeyDown;
                Diag.Log("MainPage Loaded: CoreWindow pointer hooked");
            }
            else
            {
                Diag.Log("MainPage Loaded: CoreWindow is null");
            }
        }

        // ---- 临时诊断 HUD ----
        private readonly System.Collections.Generic.List<string> _hudLines = new System.Collections.Generic.List<string>();
        private bool _pagerInit;

        private void Hud(string s)
        {
            // 诊断已结束：保留空实现，调用点无需改动。
        }

        private void OnPageUnloaded(object sender, RoutedEventArgs e)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;

            StopStatusBar();

            UnhookRenameCommitOnPress();
            Window.Current.Activated -= OnWindowActivated;

            var core = Window.Current.CoreWindow;
            if (core != null)
            {
                core.PointerMoved -= OnCorePointerMoved;
                core.PointerExited -= OnCorePointerExited;
                core.PointerPressed -= OnCorePointerPressed;
                core.PointerReleased -= OnCorePointerReleased;
                core.PointerWheelChanged -= OnCorePointerWheelChanged;
                core.KeyDown -= OnCoreWindowKeyDown;
            }
        }

        // ---- 全屏切换：Ctrl+Shift+F（再按一次退出全屏） ----
        private static bool IsCoreKeyDown(CoreWindow core, Windows.System.VirtualKey key)
        {
            return (core.GetKeyState(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
        }

        private void OnCoreWindowKeyDown(CoreWindow sender, KeyEventArgs args)
        {
            if (args.VirtualKey != Windows.System.VirtualKey.F) return;
            if (args.KeyStatus.WasKeyDown) return; // 忽略按住不放产生的重复 KeyDown

            bool ctrl = IsCoreKeyDown(sender, Windows.System.VirtualKey.Control)
                || IsCoreKeyDown(sender, Windows.System.VirtualKey.LeftControl)
                || IsCoreKeyDown(sender, Windows.System.VirtualKey.RightControl);
            bool shift = IsCoreKeyDown(sender, Windows.System.VirtualKey.Shift)
                || IsCoreKeyDown(sender, Windows.System.VirtualKey.LeftShift)
                || IsCoreKeyDown(sender, Windows.System.VirtualKey.RightShift);
            if (!ctrl || !shift) return;

            args.Handled = true;
            ToggleFullScreen();
        }

        private void ToggleFullScreen()
        {
            try
            {
                var view = Windows.UI.ViewManagement.ApplicationView.GetForCurrentView();
                if (view == null) return;

                if (view.IsFullScreenMode)
                {
                    view.ExitFullScreenMode();
                    Diag.Log("FullScreen: exited");
                }
                else
                {
                    bool ok = view.TryEnterFullScreenMode();
                    Diag.Log("FullScreen: TryEnterFullScreenMode=" + ok);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("ToggleFullScreen", ex);
            }
        }

        private void OnCompositionRendering(object sender, object e)
        {
            // 等 PagerScroll 完成布局（拿到实际宽度/可滚动宽度）后，把初始偏移钉在磁贴页。
            // 放在这里而不是 Loaded，是为了避免 Loaded 时还没测量到尺寸导致 ChangeView 失效。
            if (!_pagerInit)
            {
                if (PagerScroll.ActualWidth > 1 && PagerScroll.ScrollableWidth > 1)
                {
                    PagerScroll.ChangeView(PaneWidth, null, null, true);
                    _pagerInit = true;
                    UpdatePagerFromScroll();
                }
                return;
            }

            if (!_paneOpen)
            {
                return;
            }

            UpdatePagerFromScroll();
        }

        // ---------------- 高光 ----------------

        private void OnCorePointerMoved(CoreWindow sender, PointerEventArgs args)
        {
            // 翻页交给 PagerScroll（ScrollViewer）处理触控板/触摸手势，这里只做高光

            Point p;
            try
            {
                // CoreWindow 坐标 = 窗口客户区 DIP，换算到 TileCanvas 局部坐标
                // （TransformToVisual 会包含 ScrollViewer 的滚动偏移）
                var toCanvas = TileCanvas.TransformToVisual(null).Inverse;
                p = toCanvas.TransformPoint(args.CurrentPoint.Position);
            }
            catch (Exception ex)
            {
                if (_pointerMovedCount < 3)
                {
                    _pointerMovedCount++;
                    Diag.LogException("PointerMoved.Transform", ex);
                }

                return;
            }

            _lastPointer = p;
            _lastCorePoint = args.CurrentPoint.Position;
            _hasPointer = true;

            if (_pointerMovedCount < 3)
            {
                _pointerMovedCount++;
                Diag.Log("PointerMoved: p=" + p.X + "," + p.Y + " tiles=" + _tiles.Count);
            }

            // pane 正在滑动时渲染变换不在 XAML 树里，算出来是错的，先跳过
            if (_paneAnimating)
            {
                return;
            }

            ApplyReveal(p);
            ApplyRevealSurfaces(_lastCorePoint);
        }

        private void OnCorePointerExited(CoreWindow sender, PointerEventArgs args)
        {
            foreach (var tile in _tiles)
            {
                tile.ClearGlow();
            }

            foreach (var surface in _revealSurfaces)
            {
                surface.ClearGlow();
            }
        }

        private void ApplyReveal(Point p)
        {
            foreach (var tile in _tiles)
            {
                tile.UpdateReveal(p);
            }
        }

        /// <summary>
        /// 用窗口客户区坐标驱动所有 RevealSurface（All apps 按钮、分组字母）。
        /// 每个控件自己把窗口坐标换算成局部坐标，因此靠近但未压上时也能亮起边缘。
        /// </summary>
        private void ApplyRevealSurfaces(Point corePoint)
        {
            if (!_paneOpen || _paneAnimating || !_hasPointer)
            {
                return;
            }

            foreach (var surface in _revealSurfaces)
            {
                try
                {
                    var local = surface.TransformToVisual(null).Inverse.TransformPoint(corePoint);
                    surface.UpdateReveal(local);
                }
                catch (Exception ex)
                {
                    Diag.LogException("ApplyRevealSurfaces", ex);
                }
            }
        }

        // 滚动时鼠标没动，PointerMoved 不会触发，必须靠这里重算
        private void MenuScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            // 拖拽中滚动：遮罩要跟着视口走，否则会露出没压暗的一块
            if (_dragMoved)
            {
                UpdateDragScrimGeometry();
            }

            if (_paneAnimating || !_paneOpen || !_hasPointer)
            {
                return;
            }

            ApplyReveal(_lastPointer);
            ApplyRevealSurfaces(_lastCorePoint);
        }

        // 二级列表滚动时同样需要重算（分组字母会随滚动移动）
        private void AppsScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_paneAnimating || _appsAnimating || !_appsOpen || !_hasPointer)
            {
                return;
            }

            ApplyRevealSurfaces(_lastCorePoint);
        }

        // ---------------- 开始按钮 / pane ----------------

        private double PaneWidth
        {
            get { return PaneRoot.Width > 0 ? PaneRoot.Width : 316; }
        }

        // ---------------- 横向分页（磁贴页 ↔ 所有应用） ----------------
        // 状态来自 PagerScroll 的水平偏移：offset=w → 磁贴页；offset=0 → 列表全露。
        // 列表固定在 pane 内、不参与滚动（所以不会抖），只按进度渐显。

        private void SyncFromTileX()
        {
            double w = PaneWidth;
            double off = PagerScroll != null ? PagerScroll.HorizontalOffset : w;
            if (off < 0) off = 0;
            if (off > w) off = w;

            // t: 0=磁贴页盖满，1=列表全露
            double t = w > 0 ? (w - off) / w : 1.0;
            _appsOpen = t > 0.5;

            // 渐显：越接近全露越清晰，约 87% 时基本完全显现
            double eased = Math.Min(1.0, Math.Max(0.0, t * 1.15));
            if (Math.Abs(AppsHost.Opacity - eased) > 0.003)
            {
                AppsHost.Opacity = eased;
            }
        }

        /// <summary>把磁贴页平移到指定位置（0..PaneWidth）：0=磁贴页盖满，PaneWidth=列表全露。</summary>
        private void SetTileX(double x, bool animate)
        {
            double w = PaneWidth;
            if (x < 0) x = 0;
            if (x > w) x = w;

            // 反过来换算成 ScrollViewer 的水平偏移：x=0 → offset=w（磁贴页），x=w → offset=0（列表）
            double offset = w - x;

            _appsAnimating = animate;
            PagerScroll.ChangeView(offset, null, null, !animate);

            if (!animate)
            {
                _appsAnimating = false;
                UpdatePagerFromScroll();
            }
        }

        /// <summary>
        /// 用 PagerScroll 的水平偏移驱动翻页：磁贴页由 ScrollViewer（合成层）自身滑出（平滑、无抖动），
        /// 这里只需按滚动进度更新列表透明度即可。
        /// </summary>
        private void UpdatePagerFromScroll()
        {
            if (!_pagerInit)
            {
                return;
            }

            double off = PagerScroll.HorizontalOffset;
            Hud("PAGER off=" + off.ToString("F1") + " appsA=" + AppsHost.Opacity.ToString("F2"));
            SyncFromTileX();
        }

        private void PagerScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            UpdatePagerFromScroll();

            if (!e.IsIntermediate)
            {
                _appsAnimating = false;
                TrySnapPager();
                if (_paneOpen && !_paneAnimating && _hasPointer)
                {
                    ApplyReveal(_lastPointer);
                    ApplyRevealSurfaces(_lastCorePoint);
                }
            }
        }

        /// <summary>松手后吸附到最近一页（0=列表全露，PaneWidth=磁贴页盖满）。</summary>
        private void TrySnapPager()
        {
            double w = PaneWidth;
            if (w <= 0)
            {
                return;
            }

            double off = PagerScroll.HorizontalOffset;
            double target = off >= w * 0.5 ? w : 0.0;

            // 先记录目标页状态：即使这次是用户打断上一次吸附后重新对齐，
            // 也不会因为旧的“正在吸附”标记而跳过。
            _appsOpen = target < w * 0.5;
            UpdateAllAppsChevron();

            if (Math.Abs(off - target) > 0.8)
            {
                PagerScroll.ChangeView(target, null, null, false);
            }
        }

        /// <summary>翻页落定后：补算一次高光（动画期间渲染变换不在 XAML 树里，坐标是错的）。</summary>
        private void OnPageSettled()
        {
            if (_paneOpen && !_paneAnimating && _hasPointer)
            {
                ApplyReveal(_lastPointer);
                ApplyRevealSurfaces(_lastCorePoint);
            }
        }

        private void OnCorePointerPressed(CoreWindow sender, PointerEventArgs args)
        {
            if (!_paneOpen || _paneAnimating)
            {
                return;
            }

            var pos = args.CurrentPoint.Position;
            Hud("PRESS " + args.CurrentPoint.PointerDevice.PointerDeviceType + " x=" + (int)pos.X);
            if (pos.X < 0 || pos.X > PaneWidth)
            {
                return;
            }

            _dragCandidate = true;
            _draggingTile = false;
            _dragStartPointerX = pos.X;
            _dragStartTileX = TileSlide.X;
        }

        private void OnCorePointerReleased(CoreWindow sender, PointerEventArgs args)
        {
            if (!_dragCandidate)
            {
                return;
            }

            bool wasDrag = _draggingTile;
            _dragCandidate = false;
            _draggingTile = false;
            if (!wasDrag)
            {
                return;
            }

            double w = PaneWidth;
            bool apps = TileSlide.X >= w * 0.5;
            _appsOpen = apps;

            if (apps)
            {
                foreach (var tile in _tiles)
                {
                    tile.ClearGlow();
                }

                ResetAppsHoverFills();
            }
            else
            {
                foreach (var surface in _revealSurfaces)
                {
                    surface.ClearGlow();
                }
            }

            UpdateAllAppsChevron();
            SetTileX(apps ? w : 0.0, true);
        }

        private void OnCorePointerWheelChanged(CoreWindow sender, PointerEventArgs args)
        {
            if (!_paneOpen || _paneAnimating || _appsAnimating)
            {
                return;
            }

            var props = args.CurrentPoint.Properties;
            Hud("CORE-WHEEL dev=" + args.CurrentPoint.PointerDevice.PointerDeviceType
                + " h=" + props.IsHorizontalMouseWheel + " d=" + props.MouseWheelDelta);
            int delta = props.IsHorizontalMouseWheel ? props.MouseWheelDelta : 0;
            if (delta == 0)
            {
                return; // 竖向滚轮交给列表滚动，不处理
            }

            // 只累计方向，等手势停下来再整页切换。不能每格都挪一小段：
            // 那样会立刻触发非中间的 ViewChanged，被 TrySnapPager 当成“停在半页”弹回去。
            _wheelAccum += delta;
            _wheelSnapTimer.Stop();
            _wheelSnapTimer.Start();
            args.Handled = true;
        }

        /// <summary>
        /// PagerScroll 是横向 ScrollViewer；竖向滚轮在内部列表滚到尽头（或内容不足一屏）
        /// 时会继续冒泡，被 PagerScroll 当成横向滚动而误翻页。竖向滚轮先让内部
        /// MenuScroll / AppsScroll 正常处理，冒泡到这里时截断，不让 PagerScroll 看到。
        /// 横向滚轮保持不处理，继续交给 OnCorePointerWheelChanged 的去抖翻页逻辑。
        /// </summary>
        private void PagerContent_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var props = e.GetCurrentPoint(PagerContent).Properties;
            if (!props.IsHorizontalMouseWheel)
            {
                e.Handled = true;
            }
        }

        private void OnWheelSnapTimerTick(object sender, object e)
        {
            _wheelSnapTimer.Stop();
            int delta = _wheelAccum;
            _wheelAccum = 0;

            if (delta == 0 || !_paneOpen || _paneAnimating || _appsAnimating)
            {
                return;
            }

            bool apps = delta > 0;
            double w = PaneWidth;
            double targetOffset = apps ? 0.0 : w;

            // 已经就在目标页：只校正一次状态，不启动空动画（ChangeView 到同位置
            // 不会再有 ViewChanged 回来清 _appsAnimating）。
            if (Math.Abs(PagerScroll.HorizontalOffset - targetOffset) <= 0.8)
            {
                _appsOpen = apps;
                UpdateAllAppsChevron();
                SyncFromTileX();
                return;
            }

            Diag.Log("Wheel paging: delta=" + delta + " -> apps=" + apps);
            GoToPage(apps, true);
        }

        private void MoveTileBy(double dx)
        {
            double w = PaneWidth;
            double nx = TileSlide.X + dx;
            if (nx < 0) nx = 0;
            if (nx > w) nx = w;
            TileSlide.X = nx;
            SyncFromTileX();
        }

        private void SettleTo(bool apps)
        {
            _appsOpen = apps;

            if (apps)
            {
                foreach (var tile in _tiles)
                {
                    tile.ClearGlow();
                }

                ResetAppsHoverFills();
            }
            else
            {
                foreach (var surface in _revealSurfaces)
                {
                    surface.ClearGlow();
                }
            }

            UpdateAllAppsChevron();
            SetTileX(apps ? PaneWidth : 0.0, true);
        }

        // ---- 触摸 / 触控板双指横滑：走 Manipulation（不依赖 ScrollViewer） ----

        private void Stage_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            if (!_paneOpen || _paneAnimating)
            {
                return;
            }

            _draggingTile = true;
            _dragCandidate = false;
            Hud("MANIP start");
            Diag.Log("Stage ManipStarted x=" + TileSlide.X);
            e.Handled = true;
        }

        private void Stage_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            if (!_paneOpen || _paneAnimating)
            {
                return;
            }

            MoveTileBy(e.Delta.Translation.X);
            e.Handled = true;
        }

        private void Stage_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            if (!_paneOpen || _paneAnimating)
            {
                return;
            }

            _draggingTile = false;
            double w = PaneWidth;
            double vx = e.Velocities.Linear.X;
            bool apps = Math.Abs(vx) > 0.25 ? (vx > 0) : (TileSlide.X >= w * 0.5);
            Diag.Log("Stage ManipCompleted vx=" + vx + " x=" + TileSlide.X + " apps=" + apps);
            SettleTo(apps);
            e.Handled = true;
        }

        // ---- 触控板横向滚轮（precision touchpad 的双指横滑常以 MOUSEHWHEEL 上报） ----

        private void StartBtn_Click(object sender, RoutedEventArgs e)
        {
            // 长按触发截屏后松手补发的 Click：吞掉这一次，避免截屏的同时误开关 pane
            if (_suppressNextStartClick)
            {
                _suppressNextStartClick = false;
                return;
            }

            if (_paneOpen)
            {
                ClosePane();
            }
            else
            {
                OpenPane();

                // 每次开面板都在后台扫一遍包集合：新装的应用会出现在「所有应用」和「最近添加」里。
                // 不 await，不影响开面板动画。
                _ = RefreshAppsIfChangedAsync();
            }
        }

        private void Scrim_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_paneOpen)
            {
                ClosePane();
                e.Handled = true;
            }
        }

        private void OpenPane()
        {
            if (_paneOpen)
            {
                return;
            }

            _wheelSnapTimer.Stop();
            _wheelAccum = 0;
            _paneOpen = true;
            CloseMenu();

            // 控制中心和开始菜单互斥
            if (_ccOpen)
            {
                CloseControlCenter();
            }

            PaneLayer.Visibility = Visibility.Visible;
            if (!_paneAnimating)
            {
                // 从完全关闭的状态打开：回到左侧起点。
                // 如果正在关闭途中又打开，则保留当前位置，由 AnimatePane 从那里反向。
                PaneSlide.X = -PaneWidth;
                PaneScrim.Opacity = 0;
            }

            // 每次打开都回到一级磁贴页（TileSlide.X = 0）
            _appsOpen = false;
            _appsAnimating = false;
            _dragCandidate = false;
            _draggingTile = false;
            AllAppsBtn.Visibility = Visibility.Visible;
            UpdateAllAppsChevron();
            SetTileX(0.0, false);

            AnimatePane(true);
        }

        private void ClosePane()
        {
            if (!_paneOpen)
            {
                return;
            }

            _wheelSnapTimer.Stop();
            _wheelAccum = 0;
            _paneOpen = false;
            CloseMenu();
            ResetAppsView();
            ResetJumpView();
            AnimatePane(false);
        }

        private void AnimatePane(bool open)
        {
            _paneAnimating = true;
            int version = ++_paneAnimationVersion;

            // 先记住当前实际位置，这样在打开途中点关闭、或在关闭途中再点开时，
            // 新动画能从当前位置折返，而不是瞬间跳回起点。
            double fromX = PaneSlide.X;
            double fromOpacity = PaneScrim.Opacity;

            var oldStoryboard = _paneStoryboard;
            _paneStoryboard = null;
            if (oldStoryboard != null)
            {
                try
                {
                    oldStoryboard.Stop();
                }
                catch (Exception ex)
                {
                    Diag.LogException("AnimatePane.Stop", ex);
                }
            }

            var duration = open ? 240 : 180;
            var ease = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };

            var slide = new DoubleAnimation
            {
                From = fromX,
                To = open ? 0 : -PaneWidth,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(slide, PaneSlide);
            Storyboard.SetTargetProperty(slide, "X");

            var fade = new DoubleAnimation
            {
                From = fromOpacity,
                To = open ? 1 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, PaneScrim);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(slide);
            sb.Children.Add(fade);

            sb.Completed += (s, e) =>
            {
                // 被新的开/关动画取代的旧 Storyboard 即使补发 Completed 也必须忽略，
                // 否则会把新动画的 _paneAnimating 清掉，甚至把刚打开的面板折叠起来。
                if (version != _paneAnimationVersion)
                {
                    return;
                }

                _paneAnimating = false;
                _paneStoryboard = null;

                if (open)
                {
                    PaneSlide.X = 0;
                    PaneScrim.Opacity = 1;

                    // 动画结束后补算一次，否则高光停在滑动前的位置
                    if (_hasPointer)
                    {
                        ApplyReveal(_lastPointer);
                        ApplyRevealSurfaces(_lastCorePoint);
                    }
                }
                else
                {
                    PaneLayer.Visibility = Visibility.Collapsed;
                    PaneSlide.X = -PaneWidth;
                    PaneScrim.Opacity = 0;

                    foreach (var tile in _tiles)
                    {
                        tile.ClearGlow();
                    }

                    foreach (var surface in _revealSurfaces)
                    {
                        surface.ClearGlow();
                    }
                }
            };

            _paneStoryboard = sb;
            sb.Begin();
        }

        // ---------------- 所有应用（二级列表） ----------------

        // 搜索：占位，后续接搜索框/搜索页
        private void Search_Click(object sender, RoutedEventArgs e)
        {
            Diag.Log("Search_Click (placeholder)");
        }

        // 语言 / 输入法切换：占位
        private void Lang_Click(object sender, RoutedEventArgs e)
        {
            Diag.Log("Lang_Click (placeholder)");
        }

        private void AllApps_Click(object sender, RoutedEventArgs e)
        {
            if (_appsAnimating)
            {
                return;
            }

            if (!_appsOpen)
            {
                _ = ShowAppsAsync();
            }
            else
            {
                AnimateApps(false);
            }
        }

        private async System.Threading.Tasks.Task ShowAppsAsync()
        {
            if (_appsAnimating || _appsOpen)
            {
                return;
            }

            await EnsureAppsBuiltAsync();
            AnimateApps(true);
        }

        /// <summary>
        /// 保证应用列表只构建一次；启动时和首次进入「所有应用」都会调用。
        /// </summary>
        private async System.Threading.Tasks.Task EnsureAppsBuiltAsync()
        {
            if (_appsBuildTask == null)
            {
                _appsBuildTask = BuildAppsListSafeAsync();
            }

            await _appsBuildTask;
        }

        /// <summary>构建列表的包装：吞掉异常并记录，避免留下 faulted task 让后续点“所有应用”全部失效。</summary>
        private async System.Threading.Tasks.Task BuildAppsListSafeAsync()
        {
            try
            {
                await BuildAppsListAsync();
            }
            catch (Exception ex)
            {
                Diag.LogException("BuildAppsList", ex);
            }
        }

        /// <summary>
        /// 每次点开始按钮时轻量扫一遍：只枚举包，不读图标、不读清单。
        /// 包集合没变化就直接返回（几十毫秒）；有增删才重建整份列表。
        /// </summary>
        private async System.Threading.Tasks.Task RefreshAppsIfChangedAsync()
        {
            // 首次构建自己会枚举一遍，这里不用重复
            if (_appsBuildTask == null || _appsRefreshing || !_appsBuildTask.IsCompleted)
            {
                return;
            }

            _appsRefreshing = true;
            try
            {
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var pm = new PackageManager();
                    foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                    {
                        if (pkg.IsFramework || pkg.IsResourcePackage)
                        {
                            continue;
                        }

                        ids.Add(pkg.Id.FamilyName);
                    }
                }
                catch (Exception ex)
                {
                    Diag.LogException("RefreshApps.scan", ex);
                    return;
                }

                if (ids.Count == 0 || ids.SetEquals(_knownPackageIds))
                {
                    Diag.Log("RefreshApps: no change (" + ids.Count + ")");
                    return;
                }

                Diag.Log("RefreshApps: changed " + _knownPackageIds.Count + " -> " + ids.Count);
                _appsBuildTask = BuildAppsListSafeAsync();
                await _appsBuildTask;
            }
            catch (Exception ex)
            {
                Diag.LogException("RefreshApps", ex);
            }
            finally
            {
                _appsRefreshing = false;
            }
        }

        /// <summary>翻到指定页：apps=false → 磁贴页，true → 所有应用页。</summary>
        private void GoToPage(bool apps, bool animate)
        {
            _appsOpen = apps;

            if (apps)
            {
                foreach (var tile in _tiles)
                {
                    tile.ClearGlow();
                }

                ResetAppsHoverFills();
            }
            else
            {
                foreach (var surface in _revealSurfaces)
                {
                    surface.ClearGlow();
                }
            }

            UpdateAllAppsChevron();

            // 磁贴页整页移到 PaneWidth 即露出列表；0 即盖满
            SetTileX(apps ? PaneWidth : 0.0, animate);
            if (!animate)
            {
                OnPageSettled();
            }
        }

        /// <summary>兼容旧调用点：true=进二级，false=回一级。</summary>
        private void AnimateApps(bool open)
        {
            GoToPage(open, true);
        }

        private void ResetAppsView()
        {
            _appsAnimating = false;
            _appsOpen = false;
            UpdateAllAppsChevron();
            SetTileX(0.0, false);
        }

        /// <summary>把所有列表项的平铺高亮复位（重新显示列表时用，避免残留）。</summary>
        private void ResetAppsHoverFills()
        {
            foreach (var child in AppsList.Children)
            {
                if (child is RevealSurface rs)
                {
                    rs.ResetHoverFill();
                    rs.ClearGlow();
                }
            }
        }

        private void UpdateAllAppsChevron()
        {
            // 二级菜单里不再有“返回”：点空白处关 pane、重开即回到磁贴，所以这行始终显示 “All apps”
            AllAppsText.Text = "All apps";
        }

        private sealed class AppEntry
        {
            public string Name;
            public Windows.ApplicationModel.Core.AppListEntry Entry;
        }

        /// <summary>
        /// 枚举本机已安装的 UWP 应用（不含框架包/资源包），按首字母分组显示。
        /// 用的是 PackageManager.FindPackagesForUser + Package.GetAppListEntriesAsync，
        /// 和开始菜单“所有应用”取的是同一套数据（应用清单里的可见入口）。
        /// </summary>
        private async System.Threading.Tasks.Task BuildAppsListAsync()
        {
            // 注意：这里不先清空 AppsList。整份列表先建到一个临时表里，最后一次性换上去，
            // 否则中途的 await（取图标、取安装时间）会让界面闪一帧“空列表”。
            var built = new List<FrameworkElement>();

            _groupHeaders.Clear();
            _installedDates.Clear();

            // 旧引用全部作废（重建后 CreateRecentToggleRow / 最近添加分支会重新填）
            _recentExtraRows.Clear();
            _recentToggleRow = null;
            _recentToggleGlyph = null;
            _recentToggleLabel = null;

            // 重建时清掉旧的分组字母（保留 All apps 按钮）
            _revealSurfaces.RemoveAll(s => s != AllAppsBtn);

            var items = new List<AppEntry>();

            try
            {
                var pm = new PackageManager();
                _knownPackageIds.Clear();
                foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage)
                    {
                        continue;
                    }

                    try
                    {
                        _knownPackageIds.Add(pkg.Id.FamilyName);
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("pkg.Id: " + pkg.Id.Name, ex);
                    }

                    try
                    {
                        var entries = await pkg.GetAppListEntriesAsync();
                        foreach (var entry in entries)
                        {
                            var name = entry.DisplayInfo.DisplayName;
                            if (string.IsNullOrWhiteSpace(name))
                            {
                                continue;
                            }

                            items.Add(new AppEntry { Name = name, Entry = entry });

                            // 记录安装时间，供“最近添加”分组使用（取不到就当作不新）
                            try
                            {
                                _installedDates[entry.AppUserModelId] = pkg.InstalledDate;
                            }
                            catch (Exception ex)
                            {
                                Diag.LogException("InstalledDate: " + pkg.Id.Name, ex);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("GetAppListEntries: " + pkg.Id.Name, ex);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("FindPackagesForUser", ex);
            }

            var sorted = items
                .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            Diag.Log("BuildAppsListAsync: apps=" + sorted.Count);

            // 按 Win10 的规则分组：最近添加 / &（符号）/ #（数字）/ A-Z / 其他文种
            var buckets = new Dictionary<string, List<AppEntry>>();
            foreach (var item in sorted)
            {
                var key = ClassifyGroup(item.Name);
                if (!buckets.TryGetValue(key, out var list))
                {
                    list = new List<AppEntry>();
                    buckets[key] = list;
                }

                list.Add(item);
            }

            // 最近添加：
            // 1) 有效安装时间 = min(首次见到时间, InstalledDate)，避免“应用更新刷新 InstalledDate 后重新冒出来”；
            // 2) 用本机最早的包安装时间当“系统部署基线”，比基线晚一天以内的都算预装，不进列表；
            // 3) 只取最近 RecentDays 天；被单条移除的、以及整表清空时间点之前的都不要。
            await EnsureRecentStoreLoadedAsync();
            await UpdateFirstSeenAsync(sorted);
            _osBaseline = GetInstallBaseline();

            var windowStart = DateTimeOffset.Now.AddDays(-RecentDays);
            var baselineCut = _osBaseline == DateTimeOffset.MinValue
                ? DateTimeOffset.MinValue
                : _osBaseline.AddDays(1);

            var recent = sorted
                .Where(i => !string.IsNullOrEmpty(i.Entry.AppUserModelId))
                .Where(i => !_recentHidden.Contains(i.Entry.AppUserModelId))
                .Select(i => new { Item = i, Date = EffectiveInstallDate(i.Entry.AppUserModelId) })
                .Where(x => x.Date != DateTimeOffset.MinValue)
                .Where(x => x.Date >= windowStart)
                .Where(x => x.Date >= baselineCut)
                .Where(x => x.Date >= _recentClearedAt)
                .OrderByDescending(x => x.Date)
                .Select(x => x.Item)
                .ToList();

            if (recent.Count > 0)
            {
                buckets[GroupRecent] = recent;
            }

            Diag.Log("BuildAppsListAsync: groups=" + string.Join(",", buckets.Keys)
                     + " recent=" + recent.Count
                     + " baseline=" + _osBaseline.ToString("yyyy-MM-dd HH:mm")
                     + " clearedAt=" + _recentClearedAt.ToString("yyyy-MM-dd HH:mm")
                     + " hidden=" + _recentHidden.Count);

            foreach (var key in GroupOrder(buckets.Keys))
            {
                built.Add(CreateGroupHeader(key, GroupHeaderText(key)));

                if (key == GroupRecent)
                {
                    // 所有“最近添加”行都建出来，超出的那些先藏起来；
                    // 点 Expand/Collapse 只是翻 Visibility，不重建列表。
                    int total = buckets[key].Count;
                    _recentExtraRows.Clear();

                    for (int i = 0; i < total; i++)
                    {
                        var recentRow = await CreateAppRowAsync(buckets[key][i], key);

                        if (i >= RecentCollapsedMax)
                        {
                            recentRow.Visibility = _recentExpanded ? Visibility.Visible : Visibility.Collapsed;
                            _recentExtraRows.Add(recentRow);
                        }

                        built.Add(recentRow);
                    }

                    if (total > RecentCollapsedMax)
                    {
                        built.Add(CreateRecentToggleRow());
                    }

                    continue;
                }

                foreach (var item in buckets[key])
                {
                    built.Add(await CreateAppRowAsync(item, key));
                }
            }

            // 一次性换上，避免闪空白
            AppsList.Children.Clear();
            foreach (var element in built)
            {
                AppsList.Children.Add(element);
            }

            // 分组索引的亮/暗跟着列表走
            UpdateJumpCells(buckets.Keys);
        }

        // ---------------- “最近添加”：判定、持久化、折叠 ----------------

        /// <summary>Expand / Collapse 行的 Tag（不是 AppListEntry，所以不会走“点击启动应用”那条路）。</summary>
        private const string RecentToggleTag = "~recentToggle";

        /// <summary>取“有效安装时间”：首次见到时间与 InstalledDate 取早的那个；都取不到返回 MinValue。</summary>
        private DateTimeOffset EffectiveInstallDate(string aumid)
        {
            if (string.IsNullOrEmpty(aumid) || !_installedDates.TryGetValue(aumid, out var installed))
            {
                return DateTimeOffset.MinValue;
            }

            if (_firstSeen.TryGetValue(aumid, out var seen) && seen < installed)
            {
                return seen;
            }

            return installed;
        }

        /// <summary>
        /// 系统部署基线。UWP 里读不到注册表 HKLM\...\CurrentVersion\InstallDate，
        /// 这里用“本机所有包里最早的 InstalledDate”近似——预装包的安装时间都约等于镜像部署/首次开机时间。
        /// 刷机后所有内置应用都在基线上，于是 recent 为空，和原系统一致。
        /// </summary>
        private DateTimeOffset GetInstallBaseline()
        {
            var min = DateTimeOffset.MaxValue;
            foreach (var kv in _installedDates)
            {
                if (kv.Value < min)
                {
                    min = kv.Value;
                }
            }

            return min == DateTimeOffset.MaxValue ? DateTimeOffset.MinValue : min;
        }

        /// <summary>第一次见到某个 AUMID 时记下当前时间，之后一直用它判断“是不是真的新装的”。</summary>
        private async System.Threading.Tasks.Task UpdateFirstSeenAsync(List<AppEntry> all)
        {
            bool dirty = false;
            var now = DateTimeOffset.Now;
            foreach (var item in all)
            {
                var aumid = item.Entry.AppUserModelId;
                if (string.IsNullOrEmpty(aumid) || _firstSeen.ContainsKey(aumid))
                {
                    continue;
                }

                _firstSeen[aumid] = now;
                dirty = true;
            }

            if (dirty)
            {
                await SaveRecentStoreAsync();
            }
        }

        private async System.Threading.Tasks.Task EnsureRecentStoreLoadedAsync()
        {
            if (_recentStoreLoaded)
            {
                return;
            }

            _recentStoreLoaded = true;

            try
            {
                var file = await ApplicationData.Current.LocalFolder.TryGetItemAsync(RecentStoreFile) as StorageFile;
                if (file == null)
                {
                    return;
                }

                var text = await FileIO.ReadTextAsync(file);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                var root = JsonObject.Parse(text);

                if (root.ContainsKey("clearedAt") && root["clearedAt"].ValueType == JsonValueType.String &&
                    DateTimeOffset.TryParse(root["clearedAt"].GetString(), out var cleared))
                {
                    _recentClearedAt = cleared;
                }

                if (root.ContainsKey("firstSeen") && root["firstSeen"].ValueType == JsonValueType.Object)
                {
                    foreach (var kv in root["firstSeen"].GetObject())
                    {
                        if (kv.Value.ValueType == JsonValueType.String &&
                            DateTimeOffset.TryParse(kv.Value.GetString(), out var when))
                        {
                            _firstSeen[kv.Key] = when;
                        }
                    }
                }

                if (root.ContainsKey("hidden") && root["hidden"].ValueType == JsonValueType.Array)
                {
                    foreach (var v in root["hidden"].GetArray())
                    {
                        if (v.ValueType == JsonValueType.String)
                        {
                            _recentHidden.Add(v.GetString());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("EnsureRecentStoreLoaded", ex);
            }
        }

        private async System.Threading.Tasks.Task SaveRecentStoreAsync()
        {
            try
            {
                var firstSeen = new JsonObject();
                foreach (var kv in _firstSeen)
                {
                    firstSeen[kv.Key] = JsonValue.CreateStringValue(kv.Value.ToString("o"));
                }

                var hidden = new JsonArray();
                foreach (var aumid in _recentHidden)
                {
                    hidden.Add(JsonValue.CreateStringValue(aumid));
                }

                var root = new JsonObject
                {
                    ["clearedAt"] = JsonValue.CreateStringValue(_recentClearedAt.ToString("o")),
                    ["firstSeen"] = firstSeen,
                    ["hidden"] = hidden
                };

                var file = await ApplicationData.Current.LocalFolder.CreateFileAsync(
                    RecentStoreFile, CreationCollisionOption.OpenIfExists);
                await FileIO.WriteTextAsync(file, root.Stringify());
            }
            catch (Exception ex)
            {
                Diag.LogException("SaveRecentStore", ex);
            }
        }

        /// <summary>
        /// “最近添加”列表底部的 Expand / Collapse 项。
        /// 外观与二级菜单里的普通项完全一致（同高、同字号、同样的边缘发光），只是左边换成上下箭头。
        /// </summary>
        private FrameworkElement CreateRecentToggleRow()
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Height = AppRowHeight,
                Margin = new Thickness(AppRowLeftInset, 0, 0, 0)
            };

            var glyph = new TextBlock
            {
                Text = _recentExpanded ? "\uE70E" : "\uE70D",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Colors.White),
                Width = 32,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var label = new TextBlock
            {
                Text = _recentExpanded ? "Collapse" : "Expand",
                FontSize = AppLabelFontSize,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            row.Children.Add(glyph);
            row.Children.Add(label);

            var surface = new RevealSurface
            {
                Height = AppRowHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelfDriven = true,
                EdgeOnly = true,
                HoverFillEnabled = true,
                BodyGlowEnabled = true,
                Tag = RecentToggleTag,
                InnerContent = row
            };
            surface.Tapped += RecentToggle_Click;

            // 记住这三个引用，展开/收起时就地改字和可见性，不用重建
            _recentToggleRow = surface;
            _recentToggleGlyph = glyph;
            _recentToggleLabel = label;

            return surface;
        }

        private void RecentToggle_Click(object sender, RoutedEventArgs e)
        {
            // 先把 toggle 行当前在视口里的位置记下来，切换后把滚动量补回去，让它别乱跳
            double beforeY = double.NaN;
            if (_recentToggleRow != null)
            {
                try
                {
                    beforeY = _recentToggleRow.TransformToVisual(AppsScroll).TransformPoint(new Point(0, 0)).Y;
                }
                catch (Exception ex)
                {
                    Diag.LogException("RecentToggle.measure", ex);
                }
            }

            _recentExpanded = !_recentExpanded;

            // 只翻可见性：重建列表会把每个应用的图标重新解码一遍，那才是“卡好久”的来源
            var visibility = _recentExpanded ? Visibility.Visible : Visibility.Collapsed;
            foreach (var extra in _recentExtraRows)
            {
                extra.Visibility = visibility;
            }

            if (_recentToggleGlyph != null)
            {
                _recentToggleGlyph.Text = _recentExpanded ? "\uE70E" : "\uE70D";
            }

            if (_recentToggleLabel != null)
            {
                _recentToggleLabel.Text = _recentExpanded ? "Collapse" : "Expand";
            }

            // 内容高度变了，把 toggle 行按回原来的屏幕位置
            if (!double.IsNaN(beforeY))
            {
                try
                {
                    AppsScroll.UpdateLayout();
                    double afterY = _recentToggleRow.TransformToVisual(AppsScroll).TransformPoint(new Point(0, 0)).Y;
                    double delta = afterY - beforeY;
                    if (Math.Abs(delta) > 0.5)
                    {
                        AppsScroll.ChangeView(null, AppsScroll.VerticalOffset + delta, null, true);
                    }
                }
                catch (Exception ex)
                {
                    Diag.LogException("RecentToggle.restore", ex);
                }
            }

            Diag.Log("RecentToggle: expanded=" + _recentExpanded + " extra=" + _recentExtraRows.Count);
        }

        /// <summary>把应用名归到某个分组键：拉丁字母→字母；数字→#；符号→&；其它文种→地球组。</summary>
        private static string ClassifyGroup(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return GroupOther;
            }

            char c = name[0];

            if (c >= 'a' && c <= 'z')
            {
                return ((char)(c - 32)).ToString();
            }

            if (c >= 'A' && c <= 'Z')
            {
                return c.ToString();
            }

            if (char.IsDigit(c))
            {
                return GroupDigits;
            }

            if (char.IsPunctuation(c) || char.IsSymbol(c) || char.IsSeparator(c) || char.IsWhiteSpace(c))
            {
                return GroupSymbols;
            }

            // 中日韩、西里尔、希腊、阿拉伯…… 都归到最后一个“地球”格
            return GroupOther;
        }

        /// <summary>分组显示顺序：最近添加 → & → # → A..Z → 其他。</summary>
        private static IEnumerable<string> GroupOrder(IEnumerable<string> present)
        {
            var set = new HashSet<string>(present);

            if (set.Contains(GroupRecent))
            {
                yield return GroupRecent;
            }

            if (set.Contains(GroupSymbols))
            {
                yield return GroupSymbols;
            }

            if (set.Contains(GroupDigits))
            {
                yield return GroupDigits;
            }

            for (char c = 'A'; c <= 'Z'; c++)
            {
                var k = c.ToString();
                if (set.Contains(k))
                {
                    yield return k;
                }
            }

            if (set.Contains(GroupOther))
            {
                yield return GroupOther;
            }
        }

        /// <summary>分组标题文字。</summary>
        private static string GroupHeaderText(string key)
        {
            switch (key)
            {
                case GroupRecent: return "Recently added";
                case GroupOther: return "Other";
                default: return key;
            }
        }

        private FrameworkElement CreateGroupHeader(string key, string text)
        {
            var textBlock = new TextBlock
            {
                Text = text,
                FontSize = AppHeaderFontSize,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(AppRowLeftInset, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            // 分组标题（A/B/C…）与应用行完全一致：同高、同字号/白色，且同样「只在小段边缘发光」。
            var surface = new RevealSurface
            {
                Height = AppRowHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelfDriven = true,
                EdgeOnly = true,
                HoverFillEnabled = true,
                BodyGlowEnabled = true,
                Tag = key,
                InnerContent = textBlock
            };
            surface.Tapped += GroupHeader_Click;

            _groupHeaders[key] = surface;
            return surface;
        }

        private async System.Threading.Tasks.Task<FrameworkElement> CreateAppRowAsync(AppEntry item, string groupKey)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Height = AppRowHeight,
                Margin = new Thickness(AppRowLeftInset, 0, 0, 0)
            };

            var logoHost = await CreateLogoVisualAsync(item);

            var label = new TextBlock
            {
                Text = item.Name,
                FontSize = AppLabelFontSize,
                Foreground = new SolidColorBrush(Colors.White),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            row.Children.Add(logoHost);
            row.Children.Add(label);

            // 应用行：二级菜单里所有项统一用「边缘发光」——
            // 指针真正压在本项上时，只让靠近指针的一小段边缘亮（不整条亮、不画本体柔光）；
            // 因为是自己挂事件，指针不在本项上时完全不亮，相邻项也不会受影响。
            var surface = new RevealSurface
            {
                Height = AppRowHeight,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelfDriven = true,
                EdgeOnly = true,
                HoverFillEnabled = true,
                BodyGlowEnabled = true,
                Tag = item.Entry,
                GroupKey = groupKey,
                InnerContent = row
            };
            surface.Tapped += AppRow_Click;
            surface.RightTapped += AppRow_RightTapped;
            return surface;
        }

        /// <summary>
        /// 生成应用列表左侧的图标槽。
        ///
        /// 思路（参考 Andromeda StartUI 的 LogoLoaderUTM：它也是把图标解码成位图后按内容处理）：
        /// 1. 把 Square44x44Logo 解码成像素；
        /// 2. 求 alpha 包围盒，按包围盒裁剪掉四周透明留白；
        /// 3. 把裁剪后的图以 Uniform 装进固定的 31×31 显示区（居中于 32 的槽位）。
        /// 这样不论资源画布是 32/44/66/88、留白有多大，最终每个图标的最长边都严格等于 31，大小统一。
        /// 31 这个数来自 All apps 截图：图标可见边长 95px ÷ 3 ≈ 31.7。
        /// </summary>
        private static async System.Threading.Tasks.Task<FrameworkElement> CreateLogoVisualAsync(AppEntry item)
        {
            const double Slot = 32.0;   // 槽位边长（DIP）
            const double Glyph = 31.0;  // 图标显示区边长（DIP），统一大小就靠它

            var host = new Grid
            {
                Width = Slot,
                Height = Slot,
                VerticalAlignment = VerticalAlignment.Center
            };
            host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Slot, Slot) };

            var image = new Image
            {
                Width = Glyph,
                Height = Glyph,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            host.Children.Add(image);

            // 图标缓存：同一个应用第二次建行时直接用上次裁好的位图，
            // 省掉“解码 + 扫全部像素求包围盒 + 再裁一次”这三步（每步都不便宜）。
            string cacheKey = null;
            try
            {
                cacheKey = item.Entry.AppUserModelId;
            }
            catch
            {
                // 少数条目取不到 AUMID，就当没缓存
            }

            if (!string.IsNullOrEmpty(cacheKey) && LogoCache.TryGetValue(cacheKey, out var cachedSource))
            {
                image.Source = cachedSource;
                return host;
            }

            try
            {
                // 请求较大的图，既清晰也便于准确测量包围盒
                var logo = item.Entry.DisplayInfo.GetLogo(new Size(96, 96));
                using (var stream = await logo.OpenReadAsync())
                {
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    uint w = decoder.PixelWidth;
                    uint h = decoder.PixelHeight;
                    if (w == 0 || h == 0)
                    {
                        return host;
                    }

                    // 取整幅像素，算 alpha 包围盒
                    var full = await decoder.GetPixelDataAsync();
                    byte[] px = full.DetachPixelData(); // BGRA8，预乘 alpha
                    int iw = (int)w;
                    int ih = (int)h;
                    int stride = iw * 4;
                    int minX = iw, minY = ih, maxX = -1, maxY = -1;
                    for (int y = 0; y < ih; y++)
                    {
                        int rowBase = y * stride;
                        for (int x = 0; x < iw; x++)
                        {
                            if (px[rowBase + x * 4 + 3] > 16)
                            {
                                if (x < minX) { minX = x; }
                                if (x > maxX) { maxX = x; }
                                if (y < minY) { minY = y; }
                                if (y > maxY) { maxY = y; }
                            }
                        }
                    }

                    if (maxX < 0)
                    {
                        return host; // 全透明（无图标），保持空槽
                    }

                    uint bw = (uint)(maxX - minX + 1);
                    uint bh = (uint)(maxY - minY + 1);

                    // 按包围盒再解码一次（裁掉透明留白），得到紧贴字形的位图
                    var transform = new BitmapTransform
                    {
                        Bounds = new BitmapBounds
                        {
                            X = (uint)minX,
                            Y = (uint)minY,
                            Width = bw,
                            Height = bh
                        }
                    };
                    var cropped = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        transform,
                        ExifOrientationMode.IgnoreExifOrientation,
                        ColorManagementMode.DoNotColorManage);

                    var software = SoftwareBitmap.CreateCopyFromBuffer(
                        cropped.DetachPixelData().AsBuffer(),
                        BitmapPixelFormat.Bgra8,
                        (int)bw,
                        (int)bh,
                        BitmapAlphaMode.Premultiplied);

                    var source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(software);
                    image.Source = source;

                    if (!string.IsNullOrEmpty(cacheKey))
                    {
                        LogoCache[cacheKey] = source;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("logo: " + item.Name, ex);
            }

            return host;
        }

        private async void GroupHeader_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var key = element == null ? null : element.Tag as string;
            Diag.Log("GroupHeader_Click: " + key);
            await OpenJumpViewAsync(key);
        }

        // ===================== 分组索引（JumpView） =====================

        /// <summary>索引格顺序：最近添加 → & → # → A..Z → 地球。共 30 格，按 4 列 × 8 行排。</summary>
        private static readonly string[] JumpOrder = BuildJumpOrder();

        private static string[] BuildJumpOrder()
        {
            var list = new List<string> { GroupRecent, GroupSymbols, GroupDigits };
            for (char c = 'A'; c <= 'Z'; c++)
            {
                list.Add(c.ToString());
            }

            list.Add(GroupOther);
            return list.ToArray();
        }

        /// <summary>一次性建好索引格（格子本身是静态的，只有亮/暗状态会变）。</summary>
        private void BuildJumpView()
        {
            JumpGrid.Children.Clear();
            JumpGrid.RowDefinitions.Clear();
            JumpGrid.ColumnDefinitions.Clear();
            _jumpCells.Clear();
            _jumpSurfaces.Clear();

            for (int c = 0; c < 4; c++)
            {
                JumpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(JumpCellSize) });
            }

            for (int r = 0; r < 8; r++)
            {
                JumpGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(JumpCellSize) });
            }

            for (int i = 0; i < JumpOrder.Length; i++)
            {
                string key = JumpOrder[i];
                bool glyph = key == GroupRecent || key == GroupOther;

                var text = new TextBlock
                {
                    Text = glyph ? (key == GroupRecent ? "\uE121" : "\uE774") : key,
                    FontFamily = new FontFamily(glyph ? "Segoe MDL2 Assets" : "Segoe UI"),
                    FontSize = glyph ? 28 : 40,
                    Foreground = new SolidColorBrush(DisabledGlyph),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };

                var surface = new RevealSurface
                {
                    Width = JumpCellSize,
                    Height = JumpCellSize,
                    // 索引格由 JumpViewHost 统一按鼠标位置驱动：
                    // 压在本格上 = 磁贴那种四边全亮 + 本体柔光；只是靠近 = 靠近的一小段边亮（邻格也会亮）。
                    SelfDriven = false,
                    EdgeOnly = false,
                    HoverFillEnabled = false,
                    NearRangePx = JumpNearRange,
                    NearPeakAlpha = 0.40f,
                    Tag = key,
                    InnerContent = text
                };
                surface.Tapped += JumpCell_Click;

                Grid.SetColumn(surface, i % 4);
                Grid.SetRow(surface, i / 4);
                JumpGrid.Children.Add(surface);
                _jumpCells[key] = text;
                _jumpSurfaces[key] = surface;
            }

            if (!_jumpLayoutHooked)
            {
                _jumpLayoutHooked = true;
                JumpViewHost.SizeChanged += (s, e) => LayoutJumpGrid();
            }

            LayoutJumpGrid();
            Diag.Log("BuildJumpView: cells=" + _jumpCells.Count);
        }

        /// <summary>
        /// 索引格：正方形，边长 = pane 宽/4，整块从 pane 顶端开始排（pane 尺寸变化时重算）。
        ///
        /// 高度不够时不再裁掉底部，而是让外层 Viewbox 把整块等比缩小：
        /// 这里只负责给出「逻辑尺寸」（格宽 = pane 宽/4、整块 4×8 格），
        /// 实际显示大小由 <see cref="JumpBox"/> 的 DownOnly 缩放决定，
        /// 所以字号、发光半径都会跟着一起缩，视觉比例不变。
        /// </summary>
        private void LayoutJumpGrid()
        {
            double w = JumpViewHost.ActualWidth;
            double h = JumpViewHost.ActualHeight;
            if (w <= 0 || h <= 0 || JumpGrid.ColumnDefinitions.Count == 0)
            {
                return;
            }

            double cell = w / 4.0;

            for (int c = 0; c < JumpGrid.ColumnDefinitions.Count; c++)
            {
                JumpGrid.ColumnDefinitions[c].Width = new GridLength(cell);
            }

            for (int r = 0; r < JumpGrid.RowDefinitions.Count; r++)
            {
                JumpGrid.RowDefinitions[r].Height = new GridLength(cell);
            }

            foreach (var kv in _jumpSurfaces)
            {
                kv.Value.Width = cell;
                kv.Value.Height = cell;
            }

            // Viewbox 需要子元素有确定尺寸（它在测量时给的是无限空间，Stretch 不起作用）
            double gridW = cell * 4.0;
            double gridH = cell * 8.0;
            JumpGrid.Width = gridW;
            JumpGrid.Height = gridH;

            // DownOnly：只有放不下才缩，能放下就保持 1:1
            double scale = Math.Min(1.0, Math.Min(w / gridW, h / gridH));

            Diag.Log("LayoutJumpGrid: pane=" + w.ToString("F1") + "x" + h.ToString("F1") +
                     " cell=" + cell.ToString("F1") + " grid=" + gridW.ToString("F1") + "x" + gridH.ToString("F1") +
                     " scale=" + scale.ToString("F3") +
                     " shownH=" + (gridH * scale).ToString("F1"));
        }

        private static readonly Color DisabledGlyph = Color.FromArgb(0xFF, 0x4A, 0x4A, 0x4A);

        /// <summary>按当前存在的分组更新格子亮/暗：有应用的分组白色，空分组 #4A4A4A。</summary>
        private void UpdateJumpCells(IEnumerable<string> presentKeys)
        {
            var set = new HashSet<string>(presentKeys);
            _jumpPresent.Clear();
            foreach (var key in set)
            {
                _jumpPresent.Add(key);
            }

            foreach (var kv in _jumpCells)
            {
                bool on = set.Contains(kv.Key);
                kv.Value.Foreground = new SolidColorBrush(on ? Colors.White : DisabledGlyph);
            }

            // 空分组（暗格）完全不响应鼠标：不吃 hover，也不参与“靠近亮边”。
            foreach (var kv in _jumpSurfaces)
            {
                bool on = set.Contains(kv.Key);
                kv.Value.IsHitTestVisible = on;
                if (!on)
                {
                    kv.Value.ClearGlow();
                }
            }
        }

        // ---- 索引格：由 JumpViewHost 统一按鼠标位置驱动（压上=整格亮+柔光，靠近=局部边亮） ----

        /// <summary>邻格响应的最大距离（像素，屏幕空间）。74px 格子下，压着一格时四邻格的近边都会亮。</summary>
        private const double JumpNearRange = 46;

        /// <summary>打开索引页时二级菜单缩到的比例——实测原系统：图标 160px → 81px，行距 192 → 97.5，即 0.506。</summary>
        private const double ListZoom = 0.506;

        /// <summary>
        /// 关闭索引页时索引页放大的倍数。实测原系统（点 O 的那两帧）：
        /// 字母行距 256px → 474px，字高 102px → 188px，即 1.85 倍。
        /// </summary>
        private const double IndexZoom = 1.85;

        /// <summary>“渐显/渐隐”交叉淡入淡出的时长（毫秒）。</summary>
        private const int FadeMs = 500;

        /// <summary>缩放到位后停留多久再交叉淡入淡出（毫秒）。</summary>
        private const int PauseMs = 30;

        private void JumpViewHost_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_jumpOpen || _jumpSurfaces.Count == 0)
            {
                return;
            }

            foreach (var kv in _jumpSurfaces)
            {
                var surface = kv.Value;
                if (!_jumpPresent.Contains(kv.Key))
                {
                    continue;
                }

                try
                {
                    // GetCurrentPoint(元素) 直接给出该元素局部坐标，Viewbox 的缩放也一并算好
                    var p = e.GetCurrentPoint(surface).Position;
                    double w = surface.ActualWidth;
                    double h = surface.ActualHeight;
                    if (w <= 0 || h <= 0)
                    {
                        continue;
                    }

                    double dx = p.X < 0 ? -p.X : (p.X > w ? p.X - w : 0);
                    double dy = p.Y < 0 ? -p.Y : (p.Y > h ? p.Y - h : 0);
                    double dist = Math.Sqrt((dx * dx) + (dy * dy));

                    if (dist <= JumpNearRange)
                    {
                        surface.UpdateReveal(p);
                    }
                    else
                    {
                        surface.ClearGlow();
                    }
                }
                catch (Exception ex)
                {
                    Diag.LogException("JumpViewHost_PointerMoved", ex);
                }
            }
        }

        private void JumpViewHost_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            ClearJumpGlows();
        }

        private void ClearJumpGlows()
        {
            foreach (var kv in _jumpSurfaces)
            {
                kv.Value.ClearGlow();
            }
        }

        /// <summary>
        /// 打开索引页：① 二级菜单缩小 → ② 缩小的画面停留 PauseMs → ③ 索引页渐显、二级菜单同时渐隐 → ④ 索引页完全出现。
        /// </summary>
        private async System.Threading.Tasks.Task OpenJumpViewAsync(string highlightKey)
        {
            if (_jumpOpen)
            {
                return;
            }

            _jumpOpen = true;

            AppsZoomHost.IsHitTestVisible = false;
            AppsScroll.IsHitTestVisible = false;

            // 索引页先挂上但完全透明、不可点（这样渐显时才不会“跳”出来）
            JumpViewHost.Visibility = Visibility.Visible;
            JumpViewHost.IsHitTestVisible = false;
            JumpViewHost.Opacity = 0;
            JumpZoom.ScaleX = 1.0;
            JumpZoom.ScaleY = 1.0;
            ClearJumpGlows();

            // ① 二级菜单缩小（实测原系统缩到约 0.5，围绕 pane 中心）
            AppsZoomHost.Opacity = 1;
            AppsZoom.ScaleX = ListZoom;
            AppsZoom.ScaleY = ListZoom;
            AnimateProp(AppsZoom, "ScaleX", 1.0, ListZoom, 260);
            AnimateProp(AppsZoom, "ScaleY", 1.0, ListZoom, 260);

            await System.Threading.Tasks.Task.Delay(260);
            Diag.Log("OpenJumpView shrink done: scale=" + AppsZoom.ScaleX.ToString("F3"));

            // ② 缩小的画面停留
            await System.Threading.Tasks.Task.Delay(PauseMs);

            // ③ 索引页渐显 + 二级菜单同时渐隐
            JumpViewHost.Opacity = 1;
            AnimateProp(JumpViewHost, "Opacity", 0.0, 1.0, FadeMs);

            AppsZoomHost.Opacity = 0;
            AnimateProp(AppsZoomHost, "Opacity", 1.0, 0.0, FadeMs);

            await System.Threading.Tasks.Task.Delay(FadeMs);

            // ④ 索引页完全出现：放开交互；列表复位成 1.0（看不见，不会有视觉跳变）
            JumpViewHost.IsHitTestVisible = true;
            AppsZoom.ScaleX = 1;
            AppsZoom.ScaleY = 1;

            Diag.Log("OpenJumpView: " + highlightKey);
        }

        /// <summary>
        /// 关闭索引页：① 索引页放大 → ② 放大的画面停留 PauseMs → ③ 二级菜单渐显、索引页同时渐隐 → ④ 二级菜单完全出现。
        /// </summary>
        private async System.Threading.Tasks.Task CloseJumpViewAsync(string key)
        {
            if (!_jumpOpen)
            {
                return;
            }

            _jumpOpen = false;
            ClearJumpGlows();
            JumpViewHost.IsHitTestVisible = false;

            // 二级菜单还是隐藏的（Opacety=0），趁看不见把滚动做掉并复位
            ScrollToGroup(key);
            AppsZoom.ScaleX = 1;
            AppsZoom.ScaleY = 1;
            AppsZoomHost.Opacity = 0;

            // ① 索引页放大
            JumpZoom.ScaleX = IndexZoom;
            JumpZoom.ScaleY = IndexZoom;
            AnimateProp(JumpZoom, "ScaleX", 1.0, IndexZoom, 180);
            AnimateProp(JumpZoom, "ScaleY", 1.0, IndexZoom, 180);

            await System.Threading.Tasks.Task.Delay(180);
            Diag.Log("CloseJumpView zoom done: scale=" + JumpZoom.ScaleX.ToString("F3"));

            // ② 放大的画面停留
            await System.Threading.Tasks.Task.Delay(PauseMs);

            // ③ 二级菜单渐显 + 索引页同时渐隐
            AppsZoomHost.IsHitTestVisible = true;
            AppsScroll.IsHitTestVisible = true;
            AppsZoomHost.Opacity = 1;
            AnimateProp(AppsZoomHost, "Opacity", 0.0, 1.0, FadeMs);

            JumpViewHost.Opacity = 0;
            AnimateProp(JumpViewHost, "Opacity", 1.0, 0.0, FadeMs);

            await System.Threading.Tasks.Task.Delay(FadeMs);

            // ④ 二级菜单完全出现，索引页收回去
            JumpViewHost.Visibility = Visibility.Collapsed;
            JumpZoom.ScaleX = 1;
            JumpZoom.ScaleY = 1;

            Diag.Log("CloseJumpView: " + key);
        }

        private async void JumpCell_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var key = element == null ? null : element.Tag as string;

            // 暗格（该分组没有应用）不响应
            if (key == null || !_groupHeaders.ContainsKey(key))
            {
                Diag.Log("JumpCell_Click (empty): " + key);
                return;
            }

            await CloseJumpViewAsync(key);
        }

        /// <summary>把列表滚到某个分组的标题位置。</summary>
        private void ScrollToGroup(string key)
        {
            if (key == null || !_groupHeaders.TryGetValue(key, out var header))
            {
                return;
            }

            try
            {
                var p = header.TransformToVisual(AppsList).TransformPoint(new Point(0, 0));
                double y = Math.Max(0, p.Y);
                Diag.Log("ScrollToGroup: " + key + " y=" + y.ToString("F1"));
                AppsScroll.ChangeView(null, y, null, false);
            }
            catch (Exception ex)
            {
                Diag.LogException("ScrollToGroup", ex);
            }
        }

        /// <summary>缩放 + 淡入淡出（动 RenderTransform，需要 EnableDependentAnimation）。</summary>
        /// <summary>
        /// 缩放 + 淡入淡出。注意：这里的 RenderTransform 都是 CompositeTransform，
        /// 不能写 "RenderTransform.ScaleX"（会抛 Cannot resolve TargetProperty），
        /// 必须把 ScaleX/ScaleY 直接打在 transform 对象上。
        /// </summary>
        /// <summary>
        /// 单属性 from→to 动画（FillBehavior.Stop）。
        /// 调用方必须先把该属性的基值写成 <paramref name="to"/>：
        /// 动画结束后值回到基值 = to，既不会回弹，也不会残留动画挡住后续赋值；
        /// 万一动画没跑起来（属性名写错、被裁掉），基值已经是 to，画面照样“到位”。
        /// </summary>
        private static void AnimateProp(DependencyObject target, string prop, double from, double to, int ms)
        {
            try
            {
                var sb = new Storyboard();
                var a = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                    FillBehavior = FillBehavior.Stop
                };
                Storyboard.SetTarget(a, target);
                Storyboard.SetTargetProperty(a, prop);
                sb.Children.Add(a);
                sb.Begin();
            }
            catch (Exception ex)
            {
                Diag.LogException("AnimateProp " + prop, ex);
            }
        }

        private static void AnimateZoom(FrameworkElement target, double scale, double opacity, int ms, Action completed = null)
        {
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(ms));

            void Add(DependencyObject obj, string prop, double to)
            {
                var a = new DoubleAnimation
                {
                    To = to,
                    Duration = dur,
                    EasingFunction = ease,
                    EnableDependentAnimation = true,
                    FillBehavior = FillBehavior.Stop
                };
                Storyboard.SetTarget(a, obj);
                Storyboard.SetTargetProperty(a, prop);
                sb.Children.Add(a);
            }

            var transform = target.RenderTransform as CompositeTransform;
            if (transform != null)
            {
                Add(transform, "ScaleX", scale);
                Add(transform, "ScaleY", scale);
            }
            else
            {
                var scaleTransform = target.RenderTransform as ScaleTransform;
                if (scaleTransform != null)
                {
                    Add(scaleTransform, "ScaleX", scale);
                    Add(scaleTransform, "ScaleY", scale);
                }
            }

            Add(target, "Opacity", opacity);

            sb.Completed += (s, e) =>
            {
                // FillBehavior.Stop 会把值弹回基值，这里把终值落到基值上，避免闪一下。
                if (transform != null)
                {
                    transform.ScaleX = scale;
                    transform.ScaleY = scale;
                }

                target.Opacity = opacity;
                completed?.Invoke();
            };

            try
            {
                sb.Begin();
            }
            catch (Exception ex)
            {
                Diag.LogException("AnimateZoom", ex);
                if (transform != null)
                {
                    transform.ScaleX = scale;
                    transform.ScaleY = scale;
                }

                target.Opacity = opacity;
                completed?.Invoke();
            }
        }

        /// <summary>pane 关闭/复位时把索引页收回去。</summary>
        private void ResetJumpView()
        {
            _jumpOpen = false;
            ClearJumpGlows();
            JumpViewHost.Visibility = Visibility.Collapsed;
            JumpViewHost.Opacity = 0;
            JumpViewHost.IsHitTestVisible = false;
            JumpZoom.ScaleX = 1;
            JumpZoom.ScaleY = 1;
            AppsZoom.ScaleX = 1;
            AppsZoom.ScaleY = 1;
            AppsZoomHost.Opacity = 1;
            AppsZoomHost.IsHitTestVisible = true;
            AppsScroll.IsHitTestVisible = true;
        }

        private async void AppRow_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var entry = element == null ? null : element.Tag as Windows.ApplicationModel.Core.AppListEntry;
            if (entry == null)
            {
                return;
            }

            string name = entry.DisplayInfo.DisplayName;
            try
            {
                if (_paneOpen)
                {
                    ClosePane();
                }

                bool ok = await entry.LaunchAsync();
                Diag.Log("LaunchApp: " + name + " -> " + ok);
                if (!ok)
                {
                    Diag.Log("LaunchApp returned false: " + name);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("LaunchApp: " + name, ex);
            }
        }


        // ---------------- 应用列表右键菜单 / 固定磁贴 ----------------

        private void AppRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            var entry = fe == null ? null : fe.Tag as Windows.ApplicationModel.Core.AppListEntry;
            if (entry == null)
            {
                return;
            }

            _appMenuEntry = entry;
            _appMenuName = entry.DisplayInfo.DisplayName;
            _appMenuGroup = (fe as RevealSurface)?.GroupKey;

            // 只有右键的是“最近添加”里的项，才多出那两项
            AppMenu.ShowRecentActions = _appMenuGroup == GroupRecent;

            // 已经固定到磁贴页的应用，第一行换成 Unpin from Start（无论在哪个分组里右键都一样）
            AppMenu.IsPinned = IsPinnedAumid(entry.AppUserModelId);

            SizeMenu.Visibility = Visibility.Collapsed;
            AppMenu.Visibility = Visibility.Visible;
            MenuLayer.Visibility = Visibility.Visible;
            _menuOpen = true;

            MenuLayer.UpdateLayout();
            AppMenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = AppMenu.DesiredSize;

            var p = e.GetPosition(PageRoot);
            double x = p.X;
            double y = p.Y;
            double maxX = PageRoot.ActualWidth - size.Width;
            double maxY = PageRoot.ActualHeight - size.Height;
            if (x > maxX) x = maxX;
            if (y > maxY) y = maxY;
            if (x < 0) x = 0;
            if (y < 0) y = 0;

            Canvas.SetLeft(AppMenu, x);
            Canvas.SetTop(AppMenu, y);
            _menuAnchor = new Point(x, y);
            _hasMenuAnchor = true;
            e.Handled = true;
        }

        private async void AppMenu_PinRequested(object sender, EventArgs e)
        {
            var entry = _appMenuEntry;
            var name = _appMenuName;
            CloseMenu();
            if (entry == null)
            {
                return;
            }

            await PinAppAsync(entry, name);
        }

        /// <summary>某个 AUMID 是否已经固定到磁贴页（以当前画布上的磁贴为准，而不是旧的 _pins 快照）。</summary>
        private bool IsPinnedAumid(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return false;
            }

            foreach (var kv in _pinAumidOf)
            {
                if (string.Equals(kv.Value, aumid, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>从应用列表里取消固定：把磁贴页上对应的磁贴摘掉并落盘。</summary>
        private void AppMenu_UnpinRequested(object sender, EventArgs e)
        {
            var entry = _appMenuEntry;
            CloseMenu();
            if (entry == null)
            {
                return;
            }

            var aumid = entry.AppUserModelId;
            if (string.IsNullOrEmpty(aumid))
            {
                return;
            }

            var doomed = new List<StartTile>();
            foreach (var kv in _pinAumidOf)
            {
                if (string.Equals(kv.Value, aumid, StringComparison.OrdinalIgnoreCase))
                {
                    doomed.Add(kv.Key);
                }
            }

            if (doomed.Count == 0)
            {
                return;
            }

            foreach (var tile in doomed)
            {
                DetachTile(tile);
            }

            PruneEmptyGroups();
            LayoutTiles(160);
            _ = SavePinsFromTilesAsync();
            Diag.Log("AppMenu: unpinned " + aumid + " tiles=" + doomed.Count);
        }

        private void AppMenu_OtherRequested(object sender, EventArgs e)
        {
            // 占位：Share 暂不实现（Rate 已接到 AppMenu_RateRequested，App settings 单独接到 AppMenu_SettingsRequested）
            var el = sender as FrameworkElement;
            Diag.Log("AppMenu placeholder: " + (el == null ? "?" : (el.Tag as string)));
            CloseMenu();
        }

        /// <summary>
        /// Rate and review：直接唤起 Microsoft Store。先打开商店首页，失败再试旧式协议；
        /// 都失败就静默结束（只记日志），任何异常都不向外抛，避免影响主流程。
        /// </summary>
        private async void AppMenu_RateRequested(object sender, EventArgs e)
        {
            try
            {
                CloseMenu();

                // ms-windows-store://home：Win10 1809+ 的正式写法（打开商店首页）
                if (await TryLaunchUriAsync("ms-windows-store://home"))
                {
                    Diag.Log("Rate: store opened");
                    return;
                }

                // 兜底：旧式协议
                if (await TryLaunchUriAsync("ms-windows-store:"))
                {
                    Diag.Log("Rate: store opened (legacy)");
                    return;
                }

                Diag.Log("Rate: store unavailable");
            }
            catch (Exception ex)
            {
                // TryLaunchUriAsync 内部已兜底；这里再兜一层，防止任何意外打断 UI 线程
                Diag.LogException("AppMenu_RateRequested", ex);
            }
        }

        /// <summary>App settings：唤起系统设置的“应用”列表页。</summary>
        private async void AppMenu_SettingsRequested(object sender, EventArgs e)
        {
            CloseMenu();
            await OpenAppSettingsPageAsync();
        }

        /// <summary>应用列表里点了 Uninstall。</summary>
        private async void AppMenu_UninstallRequested(object sender, EventArgs e)
        {
            var entry = _appMenuEntry;
            var name = _appMenuName;
            CloseMenu();
            if (entry == null)
            {
                return;
            }

            await ConfirmAndUninstallAsync(name, entry.AppUserModelId);
        }

        // ---------------- 卸载（磁贴右键菜单 / 应用列表右键菜单共用） ----------------

        /// <summary>AUMID 形如 "包族名!AppId"，取出前半段包族名（PackageFamilyName）。</summary>
        private static string FamilyNameOfAumid(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return null;
            }

            var i = aumid.IndexOf('!');
            return i > 0 ? aumid.Substring(0, i) : null;
        }

        /// <summary>
        /// 先弹确认框（和 Win10 一致：This app and its related info will be uninstalled.），
        /// 用户点 Uninstall 才真的卸。
        /// </summary>
        private async System.Threading.Tasks.Task ConfirmAndUninstallAsync(string name, string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return;
            }

            // 面板按实机样式只有提示文字 + Uninstall 按钮，不再显示“Uninstall xxx?”标题
            Diag.Log("Uninstall confirm: " + (name ?? "?") + " / " + aumid);
            var ok = await ShowConfirmAsync(
                "This app and its related info will be uninstalled.",
                "Uninstall");
            if (!ok)
            {
                return;
            }

            await UninstallAppAsync(aumid);
        }

        private System.Threading.Tasks.TaskCompletionSource<bool> _confirmTcs;

        private System.Threading.Tasks.Task<bool> ShowConfirmAsync(string body, string okText)
        {
            ConfirmPanel.Message = body;
            ConfirmPanel.OkText = okText;
            ConfirmPanel.Visibility = Visibility.Visible;

            _confirmTcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
            ConfirmLayer.Visibility = Visibility.Visible;
            PositionConfirmPanel();
            return _confirmTcs.Task;
        }

        /// <summary>确认面板和 AppMenu / SizeMenu 同宽（240），摆在原右键菜单的位置；没有记录时居中。</summary>
        private void PositionConfirmPanel()
        {
            ConfirmLayer.UpdateLayout();
            ConfirmPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = ConfirmPanel.DesiredSize;

            double x;
            double y;
            if (_hasMenuAnchor)
            {
                x = _menuAnchor.X;
                y = _menuAnchor.Y;
            }
            else
            {
                x = (PageRoot.ActualWidth - size.Width) / 2;
                y = (PageRoot.ActualHeight - size.Height) / 2;
            }

            double maxX = PageRoot.ActualWidth - size.Width;
            double maxY = PageRoot.ActualHeight - size.Height;
            if (x > maxX) x = maxX;
            if (y > maxY) y = maxY;
            if (x < 0) x = 0;
            if (y < 0) y = 0;

            Canvas.SetLeft(ConfirmPanel, x);
            Canvas.SetTop(ConfirmPanel, y);
        }

        private void CloseConfirm(bool result)
        {
            ConfirmLayer.Visibility = Visibility.Collapsed;
            ConfirmPanel.Visibility = Visibility.Collapsed;
            _hasMenuAnchor = false;

            var tcs = _confirmTcs;
            _confirmTcs = null;
            if (tcs != null)
            {
                tcs.TrySetResult(result);
            }
        }

        private void ConfirmOk_Click(object sender, EventArgs e)
        {
            CloseConfirm(true);
        }

        private void ConfirmCancel_Click(object sender, EventArgs e)
        {
            CloseConfirm(false);
        }

        private void ConfirmBackdrop_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            ConfirmCancel_Click(sender, EventArgs.Empty);
            e.Handled = true;
        }

        /// <summary>
        /// 真正卸载：PackageManager.RemovePackageAsync(包全名)。
        /// 卸不掉（系统预装应用受保护 / 能力不足）时，退回系统设置里该应用的应用功能页。
        /// </summary>
        private async System.Threading.Tasks.Task UninstallAppAsync(string aumid)
        {
            var pfn = FamilyNameOfAumid(aumid);
            if (string.IsNullOrEmpty(pfn))
            {
                Diag.Log("Uninstall: bad aumid " + aumid);
                return;
            }

            // 不能把外壳自己卸了
            try
            {
                if (string.Equals(pfn, Package.Current.Id.FamilyName, StringComparison.OrdinalIgnoreCase))
                {
                    Diag.Log("Uninstall: refuse to remove self (" + pfn + ")");
                    return;
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("Uninstall.self", ex);
            }

            Package target = null;
            try
            {
                var pm = new PackageManager();
                foreach (var p in pm.FindPackagesForUser(string.Empty, pfn))
                {
                    target = p;
                    break;
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("Uninstall.find " + pfn, ex);
            }

            if (target == null)
            {
                Diag.Log("Uninstall: package not found " + pfn + " -> open settings");
                await OpenAppSettingsPageAsync();
                return;
            }

            var fullName = target.Id.FullName;
            var removed = false;
            try
            {
                var pm = new PackageManager();
                var result = await pm.RemovePackageAsync(fullName);
                // UWP 的 DeploymentResult 没有 Status：成功时 ExtendedErrorCode 为空，
                // 失败时它带失败的 HRESULT，ErrorText 是对应说明。
                if (result != null && result.ExtendedErrorCode == null)
                {
                    removed = true;
                    Diag.Log("Uninstall: removed " + fullName);
                }
                else
                {
                    string extended = result == null || result.ExtendedErrorCode == null
                        ? "none"
                        : "0x" + result.ExtendedErrorCode.HResult.ToString("X8");
                    string errorText = result == null ? string.Empty : (result.ErrorText ?? string.Empty);
                    Diag.Log("Uninstall: remove failed " + fullName + " extended=" + extended
                        + " text=" + errorText);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("Uninstall.Remove " + fullName, ex);
            }

            if (!removed)
            {
                await OpenAppSettingsPageAsync();
                return;
            }

            // 收尾：摘掉磁贴、清图标缓存、重建应用列表
            RemovePinnedTilesFor(aumid);
            _entryByAumid.Remove(aumid);
            _installedDates.Remove(aumid);
            await DeleteLogoCacheAsync(aumid);

            try
            {
                _appsBuildTask = BuildAppsListSafeAsync();
                await _appsBuildTask;
            }
            catch (Exception ex)
            {
                Diag.LogException("Uninstall.rebuild", ex);
            }
        }

        /// <summary>把某个 AUMID 在磁贴页上的所有磁贴摘掉（卸载后收尾用）。</summary>
        private void RemovePinnedTilesFor(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return;
            }

            var doomed = new List<StartTile>();
            foreach (var kv in _pinAumidOf)
            {
                if (string.Equals(kv.Value, aumid, StringComparison.OrdinalIgnoreCase))
                {
                    doomed.Add(kv.Key);
                }
            }

            if (doomed.Count == 0)
            {
                return;
            }

            foreach (var tile in doomed)
            {
                DetachTile(tile);
            }

            PruneEmptyGroups();
            LayoutTiles(160);
            _ = SavePinsFromTilesAsync();
            Diag.Log("Uninstall: unpinned tiles=" + doomed.Count + " " + aumid);
        }

        /// <summary>删掉某个应用的磁贴图标缓存（s/m/w/l/f 五张）。</summary>
        private static async System.Threading.Tasks.Task DeleteLogoCacheAsync(string aumid)
        {
            try
            {
                var cache = await GetLogoCacheFolderAsync();
                if (cache == null || string.IsNullOrEmpty(aumid))
                {
                    return;
                }

                foreach (var kind in new[] { "s", "m", "w", "l", "f" })
                {
                    try
                    {
                        var item = await cache.TryGetItemAsync(CacheName(aumid, kind)) as StorageFile;
                        if (item != null)
                        {
                            await item.DeleteAsync(StorageDeleteOption.PermanentDelete);
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("DeleteLogoCache " + kind, ex);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("DeleteLogoCache", ex);
            }
        }

        /// <summary>
        /// 唤起系统设置的“应用”列表页（设置 → 应用 → 已安装的应用 / 应用和功能）。
        ///
        /// 为什么不再带包族名：`ms-settings:appsfeatures-app?&lt;PFN&gt;` 在 19041 上并不接受参数
        /// （实测落在列表页；从我们这种打包应用里调时，设置会把“当前调用者”当成目标，
        /// 结果跳到 ComposableShell 自己的页面）。Settings 的 PageID 只有 SettingsPageInstalledApps，
        /// 没有“某个应用的详情页”这种可寻址页面，所以统一开列表页。
        ///
        /// 逐级兜底，任一级成功就停；全失败静默返回（FactoryOS 这类没有 UWP 设置应用的系统上属正常）。
        /// </summary>
        private async System.Threading.Tasks.Task OpenAppSettingsPageAsync()
        {
            var targets = new List<string>
            {
                "ms-settings:appsfeatures",
                "ms-settings:appsfeatures-app",
                "ms-settings:installed-apps",
                "ms-settings:"
            };

            foreach (var target in targets)
            {
                if (await TryLaunchUriAsync(target))
                {
                    Diag.Log("OpenAppSettings: " + target + " ok=True");
                    return;
                }
            }

            Diag.Log("OpenAppSettings: all failed");
        }

        /// <summary>单次尝试启动一个 URI：协议不存在 / 没有处理程序时返回 false，不抛。</summary>
        private static async System.Threading.Tasks.Task<bool> TryLaunchUriAsync(string target)
        {
            try
            {
                return await Windows.System.Launcher.LaunchUriAsync(new Uri(target));
            }
            catch (Exception ex)
            {
                Diag.LogException("LaunchUri " + target, ex);
                return false;
            }
        }

        /// <summary>把右键的那一项从“最近添加”里摘掉（只影响这个分组，字母组里还在）。</summary>
        private async void AppMenu_RemoveRecentRequested(object sender, EventArgs e)
        {
            var entry = _appMenuEntry;
            CloseMenu();
            if (entry == null)
            {
                return;
            }

            var aumid = entry.AppUserModelId;
            if (string.IsNullOrEmpty(aumid))
            {
                return;
            }

            _recentHidden.Add(aumid);
            await SaveRecentStoreAsync();
            await BuildAppsListAsync();
            Diag.Log("RecentRemove: " + aumid);
        }

        /// <summary>清空整个“最近添加”列表：记下清空时刻，比它早装的都不再进列表，之后新装的照常出现。</summary>
        private async void AppMenu_ClearRecentRequested(object sender, EventArgs e)
        {
            CloseMenu();

            _recentClearedAt = DateTimeOffset.Now;
            _recentHidden.Clear();

            await SaveRecentStoreAsync();
            await BuildAppsListAsync();
            Diag.Log("RecentClear: " + _recentClearedAt.ToString("o"));
        }

        /// <summary>把某个应用固定成 Medium 磁贴放到磁贴页，并写入持久化存储。</summary>
        private async System.Threading.Tasks.Task PinAppAsync(Windows.ApplicationModel.Core.AppListEntry entry, string name)
        {
            try
            {
                var aumid = entry.AppUserModelId;

                // 已经固定过 → 忽略（对应 zStart 的 TileGrid_TileAlreadyPinned）
                if (!string.IsNullOrEmpty(aumid) && IsPinnedAumid(aumid))
                {
                    Diag.Log("PinApp: already pinned " + aumid);
                    return;
                }

                var displayName = string.IsNullOrEmpty(name) ? entry.DisplayInfo.DisplayName : name;

                // 颜色 / 磁贴 Logo / 已注册尺寸：全部来自 AppxManifest
                var info = await GetAppVisualInfoAsync(aumid);
                ColorLog("PinApp: " + aumid + " info=" + (info != null)
                    + " manifestColor=" + (info != null && info.Background.HasValue
                        ? ToArgb(info.Background.Value).ToString("X8") : "none"));

                var tile = new StartTile
                {
                    Title = displayName,
                    TileSize = TileSizeKind.Medium,
                    AccentColor = (info == null ? null : info.Background) ?? DefaultTileColor,
                    AvailableSizesMask = info == null ? 0xF : (info.Mask == 0 ? 0xF : info.Mask)
                };

                // 按清单登记的四种尺寸各取一张 Logo；缺失的回退到方形/GetLogo
                ImageSource logoSmall = null, logoMedium = null, logoWide = null, logoLarge = null;
                if (info != null)
                {
                    logoSmall = await CreateLogoFromFileAsync(info.FileSmall);
                    logoMedium = await CreateLogoFromFileAsync(info.FileMedium);
                    logoWide = await CreateLogoFromFileAsync(info.FileWide);
                    logoLarge = await CreateLogoFromFileAsync(info.FileLarge);
                }

                var anyManifest = logoSmall ?? logoMedium ?? logoWide ?? logoLarge;
                if (anyManifest == null)
                {
                    anyManifest = await CreateLogoImageSourceAsync(entry, 96);
                }

                tile.LogoSmall = logoSmall;
                tile.LogoMedium = logoMedium;
                tile.LogoWide = logoWide;
                tile.LogoLarge = logoLarge;
                tile.LogoSource = anyManifest;

                tile.RightTapped += Tile_RightTapped;
                WireDrag(tile);
                TileCanvas.Children.Add(tile);
                _tiles.Add(tile);

                if (!string.IsNullOrEmpty(aumid))
                {
                    _pinAumidOf[tile] = aumid;
                }

                // 新固定的应用进第一个分组：first-fit（还没有分组就新建一个未命名分组）
                if (_groups.Count == 0)
                {
                    _groups.Add(CreateGroup(string.Empty));
                }

                var group = _groups[0];
                int tw, th;
                PinStore.SpanOf(tile.TileSize, out tw, out th);
                int col, row;
                if (!FirstFitInGroup(group, tw, th, out col, out row))
                {
                    col = 0;
                    row = 0;
                }

                var slot = new TileSlot
                {
                    Tile = tile,
                    Aumid = aumid,
                    Group = group,
                    Col = col,
                    Row = row
                };
                group.Items.Add(slot);
                _slotOf[tile] = slot;

                _dragFrame = false;
                LayoutTiles(0);
                MenuScroll.ChangeView(null, 0, null, true);

                // 固定时就把磁贴要用的图一次性落盘：清单里的图直接拷文件，
                // GetLogo 兜底的图按字节写一份，下次启动磁贴只读缓存，不再枚举包/读清单。
                var cache = await GetLogoCacheFolderAsync();
                await SaveLogoCacheAsync(cache, aumid, info);
                if (logoSmall == null && logoMedium == null && logoWide == null && logoLarge == null)
                {
                    await SaveFallbackLogoAsync(entry, cache, aumid);
                }

                await SavePinsFromTilesAsync();

                Diag.Log("PinApp: " + displayName + " aumid=" + aumid + " total=" + _pinAumidOf.Count);
            }
            catch (Exception ex)
            {
                Diag.LogException("PinApp", ex);
            }
        }

        /// <summary>启动时读回固定磁贴：按分组 / 列 / 行重建，再按 AUMID 重新解析图标与清单信息。</summary>
        private async System.Threading.Tasks.Task LoadPinnedTilesAsync()
        {
            try
            {
                var layout = await PinStore.LoadAsync();
                if (layout == null || (layout.Groups.Count == 0 && layout.Tiles.Count == 0))
                {
                    return;
                }

                if (layout.Tiles.Count == 0)
                {
                    return;
                }

                var cache = await GetLogoCacheFolderAsync();

                // 只保留有磁贴的分组（空组不显示）；保留用户起的名字
                var usedGroups = new HashSet<int>();
                foreach (var d in layout.Tiles)
                {
                    usedGroups.Add(d.Group);
                }

                var groupMap = new Dictionary<int, int>();
                for (int gi = 0; gi < layout.Groups.Count; gi++)
                {
                    if (!usedGroups.Contains(gi))
                    {
                        continue;
                    }

                    groupMap[gi] = _groups.Count;
                    _groups.Add(CreateGroup(layout.Groups[gi].Name));
                }

                if (_groups.Count == 0)
                {
                    groupMap[0] = 0;
                    _groups.Add(CreateGroup(string.Empty));
                }

                var pending = new List<PendingPinTile>();
                foreach (var d in layout.Tiles.OrderBy(x => x.Order))
                {
                    var displayName = string.IsNullOrEmpty(d.DisplayName) ? "App" : d.DisplayName;
                    pending.Add(new PendingPinTile
                    {
                        Data = d,
                        Tile = new StartTile
                        {
                            Title = displayName,
                            TileSize = ParseSize(d.Size),
                            AccentColor = ColorFromInt(d.Color) ?? DefaultTileColor,
                            AvailableSizesMask = d.Mask == 0 ? 0xF : d.Mask
                        }
                    });
                }

                // Phase 1: load cached logos in parallel, then add every tile and lay out ONCE.
                await System.Threading.Tasks.Task.WhenAll(pending.Select(async p =>
                {
                    var aumid = p.Data.Aumid;
                    if (string.IsNullOrEmpty(aumid))
                    {
                        return;
                    }

                    p.Small = await TryLoadCachedLogoAsync(cache, aumid, "s");
                    p.Medium = await TryLoadCachedLogoAsync(cache, aumid, "m");
                    p.Wide = await TryLoadCachedLogoAsync(cache, aumid, "w");
                    p.Large = await TryLoadCachedLogoAsync(cache, aumid, "l");
                    p.Fallback = await TryLoadCachedLogoAsync(cache, aumid, "f");
                    p.Any = p.Small ?? p.Medium ?? p.Wide ?? p.Large ?? p.Fallback;
                }));

                foreach (var p in pending)
                {
                    var tile = p.Tile;
                    tile.LogoSmall = p.Small;
                    tile.LogoMedium = p.Medium;
                    tile.LogoWide = p.Wide;
                    tile.LogoLarge = p.Large;
                    tile.LogoSource = p.Any;

                    tile.RightTapped += Tile_RightTapped;
                    WireDrag(tile);
                    TileCanvas.Children.Add(tile);
                    _tiles.Add(tile);

                    var aumid = p.Data.Aumid;
                    if (!string.IsNullOrEmpty(aumid))
                    {
                        _pinAumidOf[tile] = aumid;
                    }

                    int gi;
                    if (!groupMap.TryGetValue(p.Data.Group, out gi))
                    {
                        gi = 0;
                    }

                    var group = _groups[gi];
                    int w, h;
                    PinStore.SpanOf(tile.TileSize, out w, out h);

                    var slot = new TileSlot
                    {
                        Tile = tile,
                        Aumid = aumid,
                        Group = group
                    };

                    // 优先按上次的 (列,行) 还原；越界或被占用时 first-fit 兜底
                    if (p.Data.Col >= 0 && p.Data.Row >= 0 &&
                        p.Data.Col + w <= TileMetrics.Columns &&
                        CanPlaceInGroup(group, p.Data.Col, p.Data.Row, w, h))
                    {
                        slot.Col = p.Data.Col;
                        slot.Row = p.Data.Row;
                    }
                    else
                    {
                        int fc, fr;
                        if (!FirstFitInGroup(group, w, h, out fc, out fr))
                        {
                            fc = 0;
                            fr = 0;
                        }

                        slot.Col = fc;
                        slot.Row = fr;
                    }

                    group.Items.Add(slot);
                    _slotOf[tile] = slot;
                }

                _dragFrame = false;
                LayoutTiles(0);
                MenuScroll.ChangeView(null, 0, null, true);
                Diag.Log("LoadPinnedTiles(phase1): " + layout.Tiles.Count + " groups=" + _groups.Count);

                // Phase 2 (background): fill missing logos / manifest color / size mask, write cache.
                var enrichTasks = pending.Select(p => EnrichPinTileAsync(p, cache)).ToArray();
                _ = FinishEnrichAsync(enrichTasks);
            }
            catch (Exception ex)
            {
                Diag.LogException("LoadPinnedTiles", ex);
            }
        }

        private sealed class PendingPinTile
        {
            public PinnedTileData Data;
            public StartTile Tile;
            public ImageSource Small;
            public ImageSource Medium;
            public ImageSource Wide;
            public ImageSource Large;
            public ImageSource Fallback;
            public ImageSource Any;
        }

        private async System.Threading.Tasks.Task<bool> EnrichPinTileAsync(PendingPinTile p, StorageFolder cache)
        {
            var changed = false;
            try
            {
                var aumid = p.Data.Aumid;
                if (string.IsNullOrEmpty(aumid))
                {
                    return false;
                }

                // 固定磁贴时已经把图标和元数据写进缓存/存储：启动阶段完全命中就直接返回，
                // 不枚举包、不读 AppxManifest。只有缓存缺东西（旧版本固定、缓存被清）才去读。
                bool needLogo = p.Any == null;
                bool needMeta = p.Data.Mask == 0 || p.Data.Color == 0;
                if (!needLogo && !needMeta)
                {
                    return false;
                }

                var info = await GetAppVisualInfoAsync(aumid);
                Windows.ApplicationModel.Core.AppListEntry entry = null;

                // 清单里声明了图标、但包路径读不到（Store 应用在 WindowsApps 下会被拒）时，
                // Mask 也是 0、所有 File* 都是 null —— 这种也要拿 AppListEntry 的兜底图标。
                if (needLogo && (info == null || info.Mask == 0))
                {
                    entry = await FindAppListEntryAsync(aumid);
                }

                if (needLogo)
                {
                    var small = p.Small;
                    var medium = p.Medium;
                    var wide = p.Wide;
                    var large = p.Large;

                    if (info != null)
                    {
                        small = await CreateLogoFromFileAsync(info.FileSmall);
                        medium = await CreateLogoFromFileAsync(info.FileMedium);
                        wide = await CreateLogoFromFileAsync(info.FileWide);
                        large = await CreateLogoFromFileAsync(info.FileLarge);
                    }

                    var any = small ?? medium ?? wide ?? large;
                    bool usedFallback = false;
                    if (any == null && entry != null)
                    {
                        any = await CreateLogoImageSourceAsync(entry, 96);
                        usedFallback = any != null;
                    }

                    p.Tile.LogoSmall = small;
                    p.Tile.LogoMedium = medium;
                    p.Tile.LogoWide = wide;
                    p.Tile.LogoLarge = large;
                    p.Tile.LogoSource = any;
                    changed = true;

                    // 图标是补出来的：顺手写回缓存，下回启动就有图可读。
                    await SaveLogoCacheAsync(cache, aumid, info);
                    if (usedFallback)
                    {
                        await SaveFallbackLogoAsync(entry, cache, aumid);
                    }
                }

                if (info != null)
                {
                    // 清单写 transparent 或干脆没有清单 -> 统一用默认蓝（真机这里填的是系统强调色）。
                    var color = info.Background ?? DefaultTileColor;
                    if (p.Tile.AccentColor != color)
                    {
                        p.Tile.AccentColor = color;
                        p.Data.Color = ToArgb(color);
                        changed = true;
                    }

                    ColorLog("  enrich apply: " + aumid
                        + " manifest=" + (info.Background.HasValue ? ToArgb(info.Background.Value).ToString("X8") : "none")
                        + " tile=" + ToArgb(p.Tile.AccentColor).ToString("X8"));

                    // 8.1 应用没有 Square310x310Logo -> 没有大磁贴；按清单实际注册的尺寸限制可选样式。
                    var mask = info.Mask == 0 ? 0xF : info.Mask;
                    p.Tile.AvailableSizesMask = mask;
                    p.Data.Mask = mask;

                    var fixedSize = PickAvailableSize(mask, p.Tile.TileSize);
                    if (fixedSize != p.Tile.TileSize)
                    {
                        p.Tile.TileSize = fixedSize;
                        changed = true;
                    }

                    changed = true;
                }
                else if (p.Tile.AccentColor != DefaultTileColor)
                {
                    p.Tile.AccentColor = DefaultTileColor;
                    p.Data.Color = ToArgb(DefaultTileColor);
                    changed = true;
                }

                Diag.Log("EnrichPinTile: " + aumid + " needLogo=" + needLogo + " info=" + (info != null)
                    + " mask=" + p.Tile.AvailableSizesMask + " size=" + p.Tile.TileSize);
            }
            catch (Exception ex)
            {
                Diag.LogException("EnrichPinTile", ex);
            }

            return changed;
        }

        /// <summary>清单只注册了部分尺寸时，把当前尺寸收敛到确实可用的那一档。</summary>
        private static TileSizeKind PickAvailableSize(int mask, TileSizeKind current)
        {
            if ((mask & (1 << (int)current)) != 0)
            {
                return current;
            }

            if ((mask & (1 << (int)TileSizeKind.Medium)) != 0)
            {
                return TileSizeKind.Medium;
            }

            for (var i = 0; i < 4; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    return (TileSizeKind)i;
                }
            }

            return TileSizeKind.Medium;
        }

        /// <summary>后台补齐结束后：图标/颜色/尺寸有变化就重排一次并落盘。</summary>
        private async System.Threading.Tasks.Task FinishEnrichAsync(System.Threading.Tasks.Task<bool>[] tasks)
        {
            try
            {
                var results = await System.Threading.Tasks.Task.WhenAll(tasks);
                if (!results.Any(r => r))
                {
                    return;
                }

                _dragFrame = false;
                LayoutTiles(0);
                await SavePinsFromTilesAsync();
                Diag.Log("FinishEnrich: relayout + save");
            }
            catch (Exception ex)
            {
                Diag.LogException("FinishEnrich", ex);
            }
        }

        private static async System.Threading.Tasks.Task<StorageFolder> GetLogoCacheFolderAsync()
        {
            try
            {
                return await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    "pinlogos", CreationCollisionOption.OpenIfExists);
            }
            catch (Exception ex)
            {
                Diag.LogException("GetLogoCacheFolder", ex);
                return null;
            }
        }

        private static string SanitizeAumid(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return "app";
            }

            var sb = new StringBuilder(aumid.Length);
            foreach (var ch in aumid)
            {
                sb.Append("\\/:*?\"<>|".IndexOf(ch) >= 0 ? '_' : ch);
            }

            return sb.ToString();
        }

        /// <summary>图标缓存版本：改了取图/解码逻辑就 +1，旧缓存自动作废。</summary>
        private const string LogoCacheVersion = "v2";

        private static string CacheName(string aumid, string kindCode)
        {
            return SanitizeAumid(aumid) + "_" + LogoCacheVersion + "_" + kindCode + ".png";
        }

        private static async System.Threading.Tasks.Task SaveLogoCacheAsync(StorageFolder cache, string aumid, AppVisualInfo info)
        {
            if (cache == null || info == null || string.IsNullOrEmpty(aumid))
            {
                return;
            }

            await TryCopyLogoAsync(info.FileSmall, cache, CacheName(aumid, "s"));
            await TryCopyLogoAsync(info.FileMedium, cache, CacheName(aumid, "m"));
            await TryCopyLogoAsync(info.FileWide, cache, CacheName(aumid, "w"));
            await TryCopyLogoAsync(info.FileLarge, cache, CacheName(aumid, "l"));
        }

        /// <summary>
        /// 把 DisplayInfo.GetLogo 兜底图按原始字节写进缓存（清单里没有磁贴图的应用走这条路）。
        /// 这样下次启动磁贴直接读缓存，不必再解析 AppListEntry。
        /// </summary>
        private static async System.Threading.Tasks.Task SaveFallbackLogoAsync(
            Windows.ApplicationModel.Core.AppListEntry entry, StorageFolder cache, string aumid)
        {
            if (entry == null || cache == null || string.IsNullOrEmpty(aumid))
            {
                return;
            }

            try
            {
                var logo = entry.DisplayInfo.GetLogo(new Size(96, 96));
                using (var stream = await logo.OpenReadAsync())
                {
                    var file = await cache.CreateFileAsync(
                        CacheName(aumid, "f"), CreationCollisionOption.ReplaceExisting);
                    using (var outStream = await file.OpenAsync(FileAccessMode.ReadWrite))
                    {
                        outStream.Size = 0;
                        await Windows.Storage.Streams.RandomAccessStream.CopyAsync(stream, outStream);
                        await outStream.FlushAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("SaveFallbackLogo", ex);
            }
        }

        private static async System.Threading.Tasks.Task TryCopyLogoAsync(StorageFile file, StorageFolder cache, string name)
        {
            if (file == null)
            {
                return;
            }

            try
            {
                await file.CopyAsync(cache, name, NameCollisionOption.ReplaceExisting);
            }
            catch (Exception ex)
            {
                Diag.LogException("TryCopyLogo", ex);
            }
        }

        private static async System.Threading.Tasks.Task<ImageSource> TryLoadCachedLogoAsync(StorageFolder cache, string aumid, string kindCode)
        {
            if (cache == null || string.IsNullOrEmpty(aumid))
            {
                return null;
            }

            try
            {
                var item = await cache.TryGetItemAsync(CacheName(aumid, kindCode));
                var file = item as StorageFile;
                if (file == null)
                {
                    return null;
                }

                return await CreateLogoFromFileAsync(file);
            }
            catch (Exception ex)
            {
                Diag.LogException("TryLoadCachedLogo", ex);
                return null;
            }
        }

        private static Windows.UI.Color? ColorFromInt(int v)
        {
            if (v == 0)
            {
                return null;
            }

            return Windows.UI.Color.FromArgb(
                (byte)((v >> 24) & 0xFF),
                (byte)((v >> 16) & 0xFF),
                (byte)((v >> 8) & 0xFF),
                (byte)(v & 0xFF));
        }

        private static int ToArgb(Windows.UI.Color c)
        {
            return (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;
        }


        /// <summary>把当前磁贴板（分组 / 列 / 行 / 尺寸）写回存储。</summary>
        private async System.Threading.Tasks.Task SavePinsFromTilesAsync()
        {
            var layout = new PinLayout();
            foreach (var g in _groups)
            {
                layout.Groups.Add(new PinnedGroupData { Name = g.Name ?? string.Empty });
            }

            var ordered = new List<PinnedTileData>();
            var i = 0;
            for (int gi = 0; gi < _groups.Count; gi++)
            {
                var g = _groups[gi];
                foreach (var s in g.Items.OrderBy(x => x.Row).ThenBy(x => x.Col))
                {
                    var t = s.Tile;
                    string aumid;
                    if (!_pinAumidOf.TryGetValue(t, out aumid))
                    {
                        continue;
                    }

                    ordered.Add(new PinnedTileData
                    {
                        Aumid = aumid,
                        DisplayName = t.Title,
                        Size = t.TileSize.ToString(),
                        Color = ToArgb(t.AccentColor),
                        Mask = t.AvailableSizesMask,
                        Order = i++,
                        Group = gi,
                        Col = s.Col,
                        Row = s.Row
                    });
                }
            }

            layout.Tiles = ordered;
            _pins.Clear();
            _pins.AddRange(ordered);
            await PinStore.SaveAsync(layout);
        }

        // AUMID → AppListEntry 缓存：枚举一次就够了，避免每次点磁贴都全盘扫包
        private static readonly Dictionary<string, Windows.ApplicationModel.Core.AppListEntry> _entryByAumid =
            new Dictionary<string, Windows.ApplicationModel.Core.AppListEntry>(StringComparer.OrdinalIgnoreCase);

        private static async System.Threading.Tasks.Task<Windows.ApplicationModel.Core.AppListEntry> FindAppListEntryAsync(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return null;
            }

            Windows.ApplicationModel.Core.AppListEntry cached;
            if (_entryByAumid.TryGetValue(aumid, out cached))
            {
                return cached;
            }

            try
            {
                var pm = new PackageManager();
                foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage)
                    {
                        continue;
                    }

                    foreach (var entry in await pkg.GetAppListEntriesAsync())
                    {
                        if (!string.IsNullOrEmpty(entry.AppUserModelId))
                        {
                            _entryByAumid[entry.AppUserModelId] = entry;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("FindAppListEntry", ex);
            }

            if (_entryByAumid.TryGetValue(aumid, out cached))
            {
                return cached;
            }

            return null;
        }

        /// <summary>取应用 Logo 并按 alpha 包围盒裁剪成统一图片（磁贴用）。</summary>
        private static async System.Threading.Tasks.Task<ImageSource> CreateLogoImageSourceAsync(
            Windows.ApplicationModel.Core.AppListEntry entry, int px)
        {
            try
            {
                var logo = entry.DisplayInfo.GetLogo(new Size(px, px));
                using (var stream = await logo.OpenReadAsync())
                {
                    // 与清单 Logo 路径保持一致：保留原图自带的留白，不做 alpha 包围盒裁剪
                    return await DecodeRawAsync(stream);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("CreateLogoImageSource", ex);
            }

            return null;
        }

        /// <summary>读 AppxManifest 的 uap:VisualElements/@BackgroundColor 作为磁贴底色。</summary>
        private static async System.Threading.Tasks.Task<Color?> GetTileColorFromManifestAsync(string aumid)
        {
            try
            {
                if (string.IsNullOrEmpty(aumid))
                {
                    return null;
                }

                var bang = aumid.IndexOf('!');
                var pfn = bang > 0 ? aumid.Substring(0, bang) : aumid;

                Package pkg = null;
                var pm = new PackageManager();
                foreach (var p in pm.FindPackagesForUser(string.Empty))
                {
                    try
                    {
                        if (string.Equals(p.Id.FamilyName, pfn, StringComparison.OrdinalIgnoreCase))
                        {
                            pkg = p;
                            break;
                        }
                    }
                    catch
                    {
                    }
                }

                if (pkg == null)
                {
                    return null;
                }

                string xml = null;
                try
                {
                    var file = await pkg.InstalledLocation.GetFileAsync("AppxManifest.xml");
                    xml = await FileIO.ReadTextAsync(file);
                }
                catch
                {
                }

                if (string.IsNullOrEmpty(xml))
                {
                    try
                    {
                        var path = pkg.InstalledPath;
                        if (!string.IsNullOrEmpty(path))
                        {
                            var f = await Windows.Storage.StorageFile.GetFileFromPathAsync(path + "\\AppxManifest.xml");
                            xml = await FileIO.ReadTextAsync(f);
                        }
                    }
                    catch
                    {
                    }
                }

                if (string.IsNullOrEmpty(xml))
                {
                    Diag.Log("Manifest unreadable for " + pfn);
                    return null;
                }

                var doc = new Windows.Data.Xml.Dom.XmlDocument();
                doc.LoadXml(xml);

                Windows.Data.Xml.Dom.IXmlNode node = null;
                var l1 = doc.GetElementsByTagName("uap:VisualElements");
                if (l1.Count > 0)
                {
                    node = l1[0];
                }

                if (node == null)
                {
                    var l2 = doc.GetElementsByTagName("VisualElements");
                    if (l2.Count > 0)
                    {
                        node = l2[0];
                    }
                }

                if (node == null || node.Attributes == null)
                {
                    return null;
                }

                var attr = node.Attributes.GetNamedItem("BackgroundColor");
                var val = attr == null ? null : attr.NodeValue as string;
                return ParseColorString(val);
            }
            catch (Exception ex)
            {
                Diag.LogException("GetTileColorFromManifest", ex);
                return null;
            }
        }

        /// <summary>
        /// 解析 "#AARRGGBB" / "#RRGGBB"。
        /// "transparent"、空值、以及格式不对的字符串一律返回 null —— 调用方会把它换成 <see cref="DefaultTileColor"/>。
        /// </summary>
        private static Color? ParseColorString(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return null;
            }

            s = s.Trim();
            if (string.Equals(s, "transparent", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var hex = s.TrimStart('#');
            try
            {
                if (hex.Length == 8)
                {
                    byte a = Convert.ToByte(hex.Substring(0, 2), 16);
                    byte r = Convert.ToByte(hex.Substring(2, 2), 16);
                    byte g = Convert.ToByte(hex.Substring(4, 2), 16);
                    byte b = Convert.ToByte(hex.Substring(6, 2), 16);
                    return Color.FromArgb(a, r, g, b);
                }

                if (hex.Length == 6)
                {
                    byte r = Convert.ToByte(hex.Substring(0, 2), 16);
                    byte g = Convert.ToByte(hex.Substring(2, 2), 16);
                    byte b = Convert.ToByte(hex.Substring(4, 2), 16);
                    return Color.FromArgb(255, r, g, b);
                }
            }
            catch
            {
            }

            return null;
        }

        /// <summary>
        /// 磁贴兜底底色。清单里没写 BackgroundColor、写成 transparent、或者根本读不到清单时，
        /// 统一用这个蓝色（取自 Andromeda 开始菜单里“无色”磁贴的实际底色 #0078D7）。
        /// </summary>
        private static readonly Color DefaultTileColor = Color.FromArgb(255, 0x00, 0x78, 0xD7);

        // ---------------- 颜色解析日志（优先写到“文档”库，失败退 LocalState） ----------------

        private static readonly System.Threading.SemaphoreSlim ColorLogSem = new System.Threading.SemaphoreSlim(1, 1);
        private static StorageFile _colorLogFile;
        private static string _colorLogTarget = "(未初始化)";

        /// <summary>日志文件句柄：优先“文档”库，其次 UserDataPaths.Documents，最后 LocalState。</summary>
        private static async System.Threading.Tasks.Task<StorageFile> EnsureColorLogFileAsync()
        {
            if (_colorLogFile != null)
            {
                return _colorLogFile;
            }

            await ColorLogSem.WaitAsync();
            try
            {
                if (_colorLogFile != null)
                {
                    return _colorLogFile;
                }

                StorageFolder folder = null;
                var trace = string.Empty;

                try
                {
                    folder = KnownFolders.DocumentsLibrary;
                    trace = "KnownFolders.DocumentsLibrary";
                }
                catch (Exception ex)
                {
                    trace = "DocumentsLibrary fail(" + ex.GetType().Name + "/0x" + ex.HResult.ToString("X8") + ")";
                }

                if (folder == null)
                {
                    try
                    {
                        var docsPath = Windows.Storage.UserDataPaths.GetDefault().Documents;
                        folder = await StorageFolder.GetFolderFromPathAsync(docsPath);
                        trace += " | UserDataPaths.Documents=" + docsPath;
                    }
                    catch (Exception ex)
                    {
                        trace += " | UserDataPaths fail(" + ex.GetType().Name + "/0x" + ex.HResult.ToString("X8") + ")";
                    }
                }

                if (folder == null)
                {
                    try
                    {
                        folder = await StorageFolder.GetFolderFromPathAsync(@"C:\Users\Public\Documents");
                        trace += " | PublicDocuments";
                    }
                    catch (Exception ex)
                    {
                        trace += " | PublicDocuments fail(" + ex.GetType().Name + "/0x" + ex.HResult.ToString("X8") + ")";
                    }
                }

                if (folder == null)
                {
                    try
                    {
                        folder = ApplicationData.Current.LocalFolder;
                        trace += " | fallback=LocalFolder";
                    }
                    catch (Exception ex)
                    {
                        trace += " | LocalFolder fail(" + ex.GetType().Name + ")";
                    }
                }

                if (folder == null)
                {
                    _colorLogTarget = "no folder: " + trace;
                    return null;
                }

                _colorLogFile = await folder.CreateFileAsync("ComposableShell-color.log", CreationCollisionOption.OpenIfExists);
                _colorLogTarget = _colorLogFile.Path + "   [" + trace + "]";

                var header = "==== ComposableShell color log  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + "\r\n==== target=" + _colorLogTarget + "\r\n";
                await FileIO.AppendTextAsync(_colorLogFile, header);
                return _colorLogFile;
            }
            catch (Exception ex)
            {
                Diag.LogException("EnsureColorLogFile", ex);
                return null;
            }
            finally
            {
                ColorLogSem.Release();
            }
        }

        /// <summary>写一行颜色解析日志（异步追加，不阻塞调用方）。</summary>
        private static void ColorLog(string msg)
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg;
            try
            {
                Diag.Log("[COLOR] " + msg);
            }
            catch
            {
            }

            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var f = await EnsureColorLogFileAsync();
                    if (f == null)
                    {
                        return;
                    }

                    await ColorLogSem.WaitAsync();
                    try
                    {
                        await FileIO.AppendTextAsync(f, line + "\r\n");
                    }
                    finally
                    {
                        ColorLogSem.Release();
                    }
                }
                catch
                {
                }
            });
        }

        private static string DescribeException(Exception ex)
        {
            return ex.GetType().Name + "/0x" + ex.HResult.ToString("X8");
        }

        /// <summary>Package.InstalledPath 在 Andromeda(WCOS) 上会抛 E_NOINTERFACE，单独包一层。</summary>
        private static string TryGetInstalledPath(Package pkg)
        {
            try
            {
                return pkg.InstalledPath;
            }
            catch (Exception ex)
            {
                ColorLog("  InstalledPath fail(" + DescribeException(ex) + ")");
                return null;
            }
        }

        /// <summary>
        /// 路径兜底（Andromeda 上没有 InstalledPath 时用）：
        ///   系统应用 C:\Windows\SystemApps\&lt;Name&gt;_&lt;PublisherId&gt;
        ///   商店应用 C:\Program Files\WindowsApps\&lt;Name&gt;_&lt;版本&gt;_&lt;架构&gt;__&lt;PublisherId&gt;
        /// </summary>
        private static async System.Threading.Tasks.Task<StorageFolder> FindPackageFolderAsync(Package pkg)
        {
            string name = null;
            string publisherId = null;

            try
            {
                name = pkg.Id.Name;
            }
            catch (Exception ex)
            {
                ColorLog("  Id.Name fail(" + DescribeException(ex) + ")");
            }

            try
            {
                publisherId = pkg.Id.PublisherId;
            }
            catch (Exception ex)
            {
                ColorLog("  Id.PublisherId fail(" + DescribeException(ex) + ")");
            }

            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(publisherId))
            {
                candidates.Add(@"C:\Windows\SystemApps\" + name + "_" + publisherId);
                candidates.Add(@"C:\Windows\SystemApps\" + name.ToLowerInvariant() + "_" + publisherId);
            }

            candidates.Add(@"C:\Program Files\WindowsApps\" + name);

            foreach (var c in candidates)
            {
                try
                {
                    var f = await StorageFolder.GetFolderFromPathAsync(c);
                    ColorLog("  path candidate hit: " + c);
                    return f;
                }
                catch (Exception ex)
                {
                    ColorLog("  path candidate miss: " + c + " (" + DescribeException(ex) + ")");
                }
            }

            // 商店应用的目录名带版本/架构，扫一层按 "<Name>_" 前缀匹配
            try
            {
                var root = await StorageFolder.GetFolderFromPathAsync(@"C:\Program Files\WindowsApps");
                var dirs = await root.GetFoldersAsync();
                foreach (var d in dirs)
                {
                    if (d.Name.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase))
                    {
                        ColorLog("  path scan hit: " + d.Path);
                        return d;
                    }
                }
            }
            catch (Exception ex)
            {
                ColorLog("  WindowsApps scan fail(" + DescribeException(ex) + ")");
            }

            return null;
        }


        /// <summary>把所有包的 PFN / 安装路径写进颜色日志，用来确认设备上 Package 枚举是否正常。</summary>
        private static void DumpPackageInventoryToColorLog()
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var sb = new System.Text.StringBuilder();
                    var count = 0;
                    foreach (var p in new PackageManager().FindPackagesForUser(string.Empty))
                    {
                        try
                        {
                            sb.Append("  pkg ").Append(p.Id.FamilyName)
                                .Append("  name=").Append(p.Id.Name)
                                .Append("  arch=").Append(p.Id.Architecture.ToString())
                                .Append("  framework=").Append(p.IsFramework);

                            // 逐项 try：Andromeda 上 InstalledPath 会抛 E_NOINTERFACE
                            try
                            {
                                sb.Append("  path=").Append(p.InstalledPath);
                            }
                            catch (Exception ex)
                            {
                                sb.Append("  path=<").Append(DescribeException(ex)).Append(">");
                            }

                            try
                            {
                                var loc = p.InstalledLocation;
                                sb.Append("  loc=").Append(loc == null ? "<null>" : loc.Path);
                            }
                            catch (Exception ex)
                            {
                                sb.Append("  loc=<").Append(DescribeException(ex)).Append(">");
                            }

                            sb.Append("\r\n");
                            count++;
                        }
                        catch (Exception ex)
                        {
                            sb.Append("  pkg <read fail ").Append(ex.GetType().Name)
                                .Append("/0x").Append(ex.HResult.ToString("X8")).Append(">\r\n");
                        }

                        if (sb.Length > 60000)
                        {
                            ColorLog("---- inventory chunk ----\r\n" + sb);
                            sb.Clear();
                        }
                    }

                    ColorLog("---- inventory end: " + count + " packages ----\r\n" + sb);
                    await System.Threading.Tasks.Task.Yield();
                }
                catch (Exception ex)
                {
                    ColorLog("inventory FAILED: " + ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message);
                }
            });
        }

        /// <summary>日志文件实际位置（写进 diag.log，方便确认到底落在哪）。</summary>
        private static void LogColorLogTargetOnce()
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                await EnsureColorLogFileAsync();
                Diag.Log("ColorLog target: " + _colorLogTarget);
            });
        }

        private static TileSizeKind ParseSize(string s)
        {
            TileSizeKind k;
            if (!string.IsNullOrEmpty(s) && Enum.TryParse(s, out k))
            {
                return k;
            }

            return TileSizeKind.Medium;
        }

        // ---------------- AppxManifest 视觉信息（颜色 / 磁贴 Logo / 已注册尺寸） ----------------

        private sealed class AppVisualInfo
        {
            public Windows.Storage.StorageFolder Folder;
            public Color? Background;
            public Windows.Storage.StorageFile FileSmall;
            public Windows.Storage.StorageFile FileMedium;
            public Windows.Storage.StorageFile FileWide;
            public Windows.Storage.StorageFile FileLarge;

            public int Mask
            {
                get
                {
                    int m = 0;
                    if (FileSmall != null) m |= 1;
                    if (FileMedium != null) m |= 2;
                    if (FileWide != null) m |= 4;
                    if (FileLarge != null) m |= 8;
                    return m;
                }
            }
        }

        private static string AttrVal(Windows.Data.Xml.Dom.IXmlNode node, string name)
        {
            if (node == null || node.Attributes == null)
            {
                return null;
            }

            var a = node.Attributes.GetNamedItem(name);
            return a == null ? null : a.NodeValue as string;
        }

        /// <summary>按 LocalName（忽略命名空间前缀）递归找第一个元素，兼容各种 schema 前缀写法。</summary>
        private static Windows.Data.Xml.Dom.IXmlNode FindByLocalName(Windows.Data.Xml.Dom.IXmlNode node, string localName)
        {
            if (node == null || node.ChildNodes == null)
            {
                return null;
            }

            foreach (var c in node.ChildNodes)
            {
                if (c.NodeType != Windows.Data.Xml.Dom.NodeType.ElementNode)
                {
                    continue;
                }

                if (string.Equals(c.LocalName as string, localName, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }

                var deep = FindByLocalName(c, localName);
                if (deep != null)
                {
                    return deep;
                }
            }

            return null;
        }

        /// <summary>读取子元素（忽略命名空间前缀）上的属性值，用于 UAP 的 DefaultTile@WideLogo。</summary>
        private static string ChildAttr(Windows.Data.Xml.Dom.IXmlNode node, string childName, string attr)
        {
            if (node == null || node.ChildNodes == null)
            {
                return null;
            }

            var name = childName.Contains(":") ? childName.Substring(childName.IndexOf(':') + 1) : childName;
            foreach (var c in node.ChildNodes)
            {
                if (c.NodeType == Windows.Data.Xml.Dom.NodeType.ElementNode
                    && string.Equals(c.LocalName as string, name, StringComparison.OrdinalIgnoreCase))
                {
                    var v = AttrVal(c, attr);
                    if (!string.IsNullOrEmpty(v))
                    {
                        return v;
                    }
                }
            }

            return null;
        }

        /// <summary>读 AppxManifest：背景色 + 四种磁贴尺寸的 Logo 资源路径 + 已注册尺寸。</summary>
        private static async System.Threading.Tasks.Task<AppVisualInfo> GetAppVisualInfoAsync(string aumid)
        {
            try
            {
                if (string.IsNullOrEmpty(aumid))
                {
                    return null;
                }

                var bang = aumid.IndexOf('!');
                var pfn = bang > 0 ? aumid.Substring(0, bang) : aumid;

                ColorLog("GetAppVisualInfo: aumid=" + aumid + " pfn=" + pfn);

                Package pkg = null;
                var pm = new PackageManager();
                var seen = 0;
                foreach (var p in pm.FindPackagesForUser(string.Empty))
                {
                    try
                    {
                        seen++;
                        if (string.Equals(p.Id.FamilyName, pfn, StringComparison.OrdinalIgnoreCase))
                        {
                            pkg = p;
                            break;
                        }
                    }
                    catch
                    {
                    }
                }

                if (pkg == null)
                {
                    ColorLog("  package NOT found: pfn=" + pfn + " enumerated=" + seen);
                    return null;
                }

                var pkgName = "<?>";
                try
                {
                    pkgName = pkg.Id.Name;
                }
                catch
                {
                }

                // Andromeda(WCOS) 上 Package.InstalledPath 会抛 E_NOINTERFACE(0x80004002)，
                // 所以每个来源单独 try，且 InstalledLocation 优先。
                StorageFolder folder = null;
                try
                {
                    folder = pkg.InstalledLocation;
                }
                catch (Exception ex)
                {
                    ColorLog("  InstalledLocation fail(" + DescribeException(ex) + ")");
                }

                ColorLog("  package ok: " + pkgName + " enumerated=" + seen
                    + " InstalledLocation=" + (folder == null ? "<null>" : folder.Path));

                string xml = null;
                var xmlSource = "-";

                if (folder != null)
                {
                    try
                    {
                        var file = await folder.GetFileAsync("AppxManifest.xml");
                        xml = await FileIO.ReadTextAsync(file);
                        xmlSource = "InstalledLocation";
                    }
                    catch (Exception ex)
                    {
                        xmlSource = "InstalledLocation fail(" + DescribeException(ex) + ")";
                    }
                }

                if (string.IsNullOrEmpty(xml))
                {
                    var installPath = TryGetInstalledPath(pkg);
                    if (!string.IsNullOrEmpty(installPath))
                    {
                        try
                        {
                            var f = await Windows.Storage.StorageFile.GetFileFromPathAsync(installPath + "\\AppxManifest.xml");
                            xml = await FileIO.ReadTextAsync(f);
                            xmlSource += " | InstalledPath ok";
                        }
                        catch (Exception ex)
                        {
                            xmlSource += " | InstalledPath fail(" + DescribeException(ex) + ")";
                        }
                    }
                    else
                    {
                        xmlSource += " | InstalledPath <unavailable>";
                    }
                }

                if (string.IsNullOrEmpty(xml))
                {
                    var found = await FindPackageFolderAsync(pkg);
                    if (found != null)
                    {
                        folder = found;
                        try
                        {
                            var file = await folder.GetFileAsync("AppxManifest.xml");
                            xml = await FileIO.ReadTextAsync(file);
                            xmlSource += " | path-scan ok " + folder.Path;
                        }
                        catch (Exception ex)
                        {
                            xmlSource += " | path-scan read fail(" + DescribeException(ex) + ")";
                        }
                    }
                }

                if (string.IsNullOrEmpty(xml))
                {
                    ColorLog("  manifest unreadable: " + pfn + " [" + xmlSource + "]");
                    Diag.Log("Manifest unreadable for " + pfn);
                    return null;
                }

                ColorLog("  manifest read: len=" + xml.Length + " via " + xmlSource);

                var doc = new Windows.Data.Xml.Dom.XmlDocument();
                doc.LoadXml(xml);

                // 找 <VisualElements>：UWP 清单是 uap:VisualElements，8.1(UAP) 清单无前缀；
                // 还有极少数清单用别的前缀，最后按 LocalName 兜底扫一遍。
                Windows.Data.Xml.Dom.IXmlNode node = null;
                var l1 = doc.GetElementsByTagName("uap:VisualElements");
                if (l1.Count > 0)
                {
                    node = l1[0];
                }

                if (node == null)
                {
                    var l2 = doc.GetElementsByTagName("VisualElements");
                    if (l2.Count > 0)
                    {
                        node = l2[0];
                    }
                }

                if (node == null)
                {
                    node = FindByLocalName(doc, "VisualElements");
                }

                if (node == null || node.Attributes == null)
                {
                    ColorLog("  VisualElements MISSING: " + pfn + " root=" + doc.DocumentElement.NodeName);
                    Diag.Log("VisualElements missing: " + pfn);
                    return null;
                }

                var rawColor = AttrVal(node, "BackgroundColor");
                var parsedColor = ParseColorString(rawColor);
                ColorLog("  VisualElements node=" + node.NodeName
                    + " BackgroundColor=\"" + (rawColor ?? "<null>") + "\""
                    + " parsed=" + (parsedColor.HasValue ? ToArgb(parsedColor.Value).ToString("X8") : "null"));

                var info = new AppVisualInfo();
                info.Folder = folder;
                info.Background = parsedColor;

                // 两套 schema 同时兼容：
                //   UWP (Win10) : Square44x44Logo / Square150x150Logo / Wide310x150Logo / Square310x310Logo
                //   8.1 (UAP)   : SmallLogo(30x30) / Logo(150x150) / DefaultTile@WideLogo(310x150)，无大磁贴
                // 8.1 的 Logo 自身带四周留白，原图铺满磁贴就是系统原生观感。
                var smallRel = AttrVal(node, "Square71x71Logo")
                    ?? AttrVal(node, "Square44x44Logo")
                    ?? AttrVal(node, "SmallLogo")
                    ?? ChildAttr(node, "uap:DefaultTile", "Square70x70Logo")
                    ?? ChildAttr(node, "DefaultTile", "Square70x70Logo");
                var mediumRel = AttrVal(node, "Square150x150Logo")
                    ?? AttrVal(node, "Logo")
                    ?? ChildAttr(node, "uap:DefaultTile", "Square150x150Logo")
                    ?? ChildAttr(node, "DefaultTile", "Square150x150Logo");
                var wideRel = AttrVal(node, "Wide310x150Logo")
                    ?? ChildAttr(node, "uap:DefaultTile", "WideLogo")
                    ?? ChildAttr(node, "DefaultTile", "WideLogo");
                var largeRel = AttrVal(node, "Square310x310Logo")
                    ?? ChildAttr(node, "uap:DefaultTile", "Square310x310Logo")
                    ?? ChildAttr(node, "DefaultTile", "Square310x310Logo");

                Diag.Log("Manifest " + pfn + " small=" + (smallRel ?? "-") + " medium=" + (mediumRel ?? "-")
                    + " wide=" + (wideRel ?? "-") + " large=" + (largeRel ?? "-"));

                info.FileSmall = await ResolveFileAsync(folder, smallRel);
                info.FileMedium = await ResolveFileAsync(folder, mediumRel);
                info.FileWide = await ResolveFileAsync(folder, wideRel);
                info.FileLarge = await ResolveFileAsync(folder, largeRel);
                return info;
            }
            catch (Exception ex)
            {
                ColorLog("  GetAppVisualInfo EXCEPTION: " + DescribeException(ex) + " " + ex.Message);
                Diag.LogException("GetAppVisualInfo", ex);
                return null;
            }
        }

        /// <summary>在包安装目录里解析相对资源路径；精确文件不存在时按 scale-/targetsize- 变体取最大。</summary>
        private static async System.Threading.Tasks.Task<Windows.Storage.StorageFile> ResolveFileAsync(
            Windows.Storage.StorageFolder root, string rel)
        {
            if (root == null || string.IsNullOrEmpty(rel))
            {
                return null;
            }

            try
            {
                var fileName = rel.Replace('/', '\\');
                try
                {
                    return await root.GetFileAsync(fileName);
                }
                catch
                {
                }

                var dirRel = string.Empty;
                var slash = fileName.LastIndexOf('\\');
                if (slash >= 0)
                {
                    dirRel = fileName.Substring(0, slash);
                    fileName = fileName.Substring(slash + 1);
                }

                var baseName = System.IO.Path.GetFileNameWithoutExtension(fileName);
                var ext = System.IO.Path.GetExtension(fileName);

                Windows.Storage.StorageFolder folder = root;
                if (dirRel.Length > 0)
                {
                    folder = await root.GetFolderAsync(dirRel.Replace('\\', '/'));
                }

                var files = await folder.GetFilesAsync();
                Windows.Storage.StorageFile best = null;
                var bestScore = -1;
                foreach (var f in files)
                {
                    var n = f.Name;
                    if (!n.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase) ||
                        !n.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var score = 0;
                    var m = System.Text.RegularExpressions.Regex.Match(n, @"(?:scale|targetsize)-(\d+)");
                    if (m.Success)
                    {
                        int.TryParse(m.Groups[1].Value, out score);
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = f;
                    }
                }

                return best;
            }
            catch (Exception ex)
            {
                Diag.LogException("ResolveFile", ex);
                return null;
            }
        }

        /// <summary>读指定 StorageFile 图片并按 alpha 包围盒裁剪成统一图片。</summary>
        private static async System.Threading.Tasks.Task<ImageSource> CreateLogoFromFileAsync(Windows.Storage.StorageFile file)
        {
            if (file == null)
            {
                return null;
            }

            try
            {
                using (var stream = await file.OpenReadAsync())
                {
                    return await DecodeRawAsync(stream);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("CreateLogoFromFile", ex);
            }

            return null;
        }

        /// <summary>解码任意图片流，按 alpha 包围盒裁剪，返回 SoftwareBitmapSource。</summary>
        private static async System.Threading.Tasks.Task<ImageSource> DecodeRawAsync(Windows.Storage.Streams.IRandomAccessStream stream)
        {
            try
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var data = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                var software = SoftwareBitmap.CreateCopyFromBuffer(
                    data.DetachPixelData().AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    (int)decoder.PixelWidth,
                    (int)decoder.PixelHeight,
                    BitmapAlphaMode.Premultiplied);
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(software);
                return source;
            }
            catch (Exception ex)
            {
                Diag.LogException("DecodeRaw", ex);
                return null;
            }
        }

        private static async System.Threading.Tasks.Task<ImageSource> DecodeCroppedAsync(Windows.Storage.Streams.IRandomAccessStream stream)
        {
            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint w = decoder.PixelWidth;
            uint h = decoder.PixelHeight;
            if (w == 0 || h == 0)
            {
                return null;
            }

            var full = await decoder.GetPixelDataAsync();
            byte[] pxData = full.DetachPixelData();
            int iw = (int)w;
            int ih = (int)h;
            int stride = iw * 4;
            int minX = iw, minY = ih, maxX = -1, maxY = -1;
            for (int y = 0; y < ih; y++)
            {
                int rowBase = y * stride;
                for (int x = 0; x < iw; x++)
                {
                    if (pxData[rowBase + x * 4 + 3] > 16)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (maxX < 0)
            {
                return null;
            }

            uint bw = (uint)(maxX - minX + 1);
            uint bh = (uint)(maxY - minY + 1);

            var transform = new BitmapTransform
            {
                Bounds = new BitmapBounds
                {
                    X = (uint)minX,
                    Y = (uint)minY,
                    Width = bw,
                    Height = bh
                }
            };

            var cropped = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var software = SoftwareBitmap.CreateCopyFromBuffer(
                cropped.DetachPixelData().AsBuffer(),
                BitmapPixelFormat.Bgra8,
                (int)bw,
                (int)bh,
                BitmapAlphaMode.Premultiplied);

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(software);
            return source;
        }

        // ================= 顶部右侧状态区（电池 + 时间） =================
        // 实机 Andromeda 状态栏只有电池和「小时:分钟」，白色压壁纸，没有网络/SIM 图标。
        // 电池贴图已经把阴影烘进去了；时间文字用两层错位半透明文字近似柔光。

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;        // 0 = 电池供电, 1 = 交流电, 255 = 未知
            public byte BatteryFlag;         // bit3 = 正在充电, bit7 = 无电池
            public byte BatteryLifePercent;  // 0..100, 255 = 未知
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        private readonly DispatcherTimer _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private static readonly Dictionary<string, BitmapImage> StatusIconCache = new Dictionary<string, BitmapImage>();
        private int _statusBatteryTick;
        private string _statusTimeShown;
        private string _statusBatteryShown;
        private bool? _statusUse24Hour;

        // 控制中心展开时右上角才显示的详细信息（sim / 网络 / 电量百分比 / 日期）
        private bool _statusDetailVisible;
        private int? _statusPercent;
        private string _statusPercentShown;
        private string _statusDateShown;
        private string _statusNetShown;
        private string _statusSimShown;

        private void StartStatusBar()
        {
            if (StatusLayer == null) return;
            StatusLayer.Visibility = Visibility.Visible;

            // 专注助手 = Alarms only 时状态栏最左侧的月亮（贴图已烘阴影，随 DPI 分档）
            if (StatusFocusMoonIcon != null && StatusFocusMoonIcon.Source == null)
            {
                try
                {
                    StatusFocusMoonIcon.Source = LoadStatusIcon("ui_focus_moon");
                }
                catch (Exception ex)
                {
                    Diag.LogException("LoadStatusIcon(moon)", ex);
                }
            }
            _statusTimeShown = null;
            _statusBatteryShown = null;
            _statusPercentShown = null;
            _statusDateShown = null;
            _statusNetShown = null;
            _statusSimShown = null;
            UpdateStatusTime();
            UpdateStatusBattery();
            if (_statusDetailVisible) UpdateStatusDetailText();
            if (!_statusTimer.IsEnabled)
            {
                _statusTimer.Tick += StatusTimer_Tick;
                _statusTimer.Start();
            }
            Diag.Log("StatusBar: started");
        }

        private void StopStatusBar()
        {
            if (_statusTimer.IsEnabled)
            {
                _statusTimer.Stop();
                _statusTimer.Tick -= StatusTimer_Tick;
            }
        }

        private void StatusTimer_Tick(object sender, object e)
        {
            UpdateStatusTime();
            if (_statusDetailVisible) UpdateStatusDetailText();
            // 电池没必要每秒读，10 秒一次足够
            if (++_statusBatteryTick >= 10)
            {
                _statusBatteryTick = 0;
                UpdateStatusBattery();
            }
        }

        private void UpdateStatusTime()
        {
            if (StatusTimeText == null) return;
            string text;
            try
            {
                var now = DateTime.Now;
                text = Use24HourClock()
                    ? now.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : now.ToString("h:mm", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                Diag.LogException("UpdateStatusTime", ex);
                return;
            }
            if (text == _statusTimeShown) return;
            _statusTimeShown = text;
            StatusTimeText.Text = text;
            if (StatusTimeShadow1 != null) StatusTimeShadow1.Text = text;
            if (StatusTimeShadow2 != null) StatusTimeShadow2.Text = text;
        }

        private bool Use24HourClock()
        {
            if (_statusUse24Hour.HasValue) return _statusUse24Hour.Value;
            bool use24;
            try
            {
                // 系统设置里 12/24 小时制就对应 GlobalizationPreferences.Clocks 里的 "12" / "24"
                var clocks = Windows.System.UserProfile.GlobalizationPreferences.Clocks;
                bool has24 = clocks.Contains("24");
                bool has12 = clocks.Contains("12");
                if (has24 && !has12) use24 = true;
                else if (has12 && !has24) use24 = false;
                else use24 = !CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("h");
            }
            catch (Exception ex)
            {
                Diag.LogException("Use24HourClock", ex);
                use24 = true;
            }
            _statusUse24Hour = use24;
            return use24;
        }

        private void UpdateStatusBattery()
        {
            if (StatusBatteryImage == null) return;

            bool visible = true;
            string icon = "ui_batt_unknown";
            _statusPercent = null;
            try
            {
                var battery = Windows.Devices.Power.Battery.AggregateBattery;
                var report = battery == null ? null : battery.GetReport();

                if (report == null || report.Status == Windows.System.Power.BatteryStatus.NotPresent)
                {
                    visible = false;
                }
                else
                {
                    int? percent = null;
                    int? full = report.FullChargeCapacityInMilliwattHours;
                    int? remaining = report.RemainingCapacityInMilliwattHours;
                    if (full.HasValue && remaining.HasValue && full.Value > 0 && remaining.Value >= 0)
                    {
                        percent = (int)Math.Round(remaining.Value * 100.0 / full.Value, MidpointRounding.AwayFromZero);
                        if (percent < 0) percent = 0;
                        if (percent > 100) percent = 100;
                        _statusPercent = percent;
                    }

                    // 交流电/充电位（UWP 的 BatteryReport 在插电但已充满时可能只报 Idle，需要交叉确认）
                    byte acLine = 255;
                    byte batteryFlag = 0;
                    try
                    {
                        SystemPowerStatus sps;
                        if (GetSystemPowerStatus(out sps))
                        {
                            acLine = sps.ACLineStatus;
                            batteryFlag = sps.BatteryFlag;
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("GetSystemPowerStatus", ex);
                    }

                    if (!percent.HasValue)
                    {
                        icon = "ui_batt_unknown";
                    }
                    else
                    {
                        int level = (int)Math.Round(percent.Value / 10.0, MidpointRounding.AwayFromZero);
                        if (level < 0) level = 0;
                        if (level > 10) level = 10;
                        var status = report.Status;
                        bool charging = status == Windows.System.Power.BatteryStatus.Charging
                            || (batteryFlag & 0x08) != 0
                            || (acLine == 1 && status == Windows.System.Power.BatteryStatus.Idle);
                        icon = charging ? "ui_batt_charge_" + level : "ui_batt_" + level;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("UpdateStatusBattery", ex);
                icon = "ui_batt_unknown";
            }

            StatusBatteryImage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (_statusDetailVisible) UpdateStatusDetailText();
            if (!visible) return;
            if (icon == _statusBatteryShown) return;

            _statusBatteryShown = icon;
            try
            {
                StatusBatteryImage.Source = LoadStatusIcon(icon);
            }
            catch (Exception ex)
            {
                Diag.LogException("LoadStatusIcon", ex);
            }
        }

        private static BitmapImage LoadStatusIcon(string name)
        {
            string file = StatusIconFolder() + "/" + name + ".png";
            BitmapImage cached;
            if (StatusIconCache.TryGetValue(file, out cached)) return cached;
            var bmp = new BitmapImage(new Uri("ms-appx:///Assets/Status/" + file));
            StatusIconCache[file] = bmp;
            return bmp;
        }

        // sim / 网络 图标是 1024px 原图（没有 DPI 套图，直接放 Assets/Status 根目录）
        private static BitmapImage LoadStatusRawIcon(string fileName)
        {
            string key = "raw/" + fileName;
            BitmapImage cached;
            if (StatusIconCache.TryGetValue(key, out cached)) return cached;
            var bmp = new BitmapImage
            {
                UriSource = new Uri("ms-appx:///Assets/Status/" + fileName),
                DecodePixelWidth = 96
            };
            StatusIconCache[key] = bmp;
            return bmp;
        }

        // ==================== 控制中心展开时的状态区详细信息 ====================

        // 主页面只显示「电池 + 时间」；控制中心展开时把 sim / 网络 / 电量百分比 / 日期 也显示出来
        private void SetStatusDetailVisible(bool visible)
        {
            if (_statusDetailVisible == visible) return;
            _statusDetailVisible = visible;

            if (StatusDetailRow != null)
            {
                StatusDetailRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }

            if (StatusSimImage != null)
            {
                StatusSimImage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }

            if (StatusNetImage != null)
            {
                StatusNetImage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }

            if (visible)
            {
                UpdateStatusSimAndNet();
                UpdateStatusDetailText();
            }
        }

        // 电量百分比 + 日期（右边缘与时间对齐）
        private void UpdateStatusDetailText()
        {
            if (StatusPercentText == null || StatusDateText == null) return;

            string percent = _statusPercent.HasValue ? _statusPercent.Value + "%" : "--";
            if (percent != _statusPercentShown)
            {
                _statusPercentShown = percent;
                StatusPercentText.Text = percent;
                if (StatusPercentShadow1 != null) StatusPercentShadow1.Text = percent;
                if (StatusPercentShadow2 != null) StatusPercentShadow2.Text = percent;
            }

            string date;
            try
            {
                date = DateTime.Now.ToString("M/d", CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                Diag.LogException("UpdateStatusDetailText", ex);
                return;
            }

            if (date != _statusDateShown)
            {
                _statusDateShown = date;
                StatusDateText.Text = date;
                if (StatusDateShadow1 != null) StatusDateShadow1.Text = date;
                if (StatusDateShadow2 != null) StatusDateShadow2.Text = date;
            }
        }

        // SIM / 网络图标识别照搬工作区里的 LockScreenPlaceholder10 项目：
        //   SIM：有 WWAN 连接配置 = 有蜂窝卡（不显示图标），否则显示「无 SIM」图标
        //   网络：没连上 → 地球+斜杠；否则按网卡类型 71(Wi-Fi) / 其他(以太网)
        private void UpdateStatusSimAndNet()
        {
            if (StatusSimImage == null || StatusNetImage == null) return;

            bool hasSim = false;
            try
            {
                var profiles = Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles();
                foreach (var p in profiles)
                {
                    if (p != null && p.IsWwanConnectionProfile)
                    {
                        hasSim = true;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("UpdateStatusSim", ex);
            }

            StatusSimImage.Visibility = hasSim ? Visibility.Collapsed : Visibility.Visible;
            if (!hasSim && _statusSimShown != "sim_missing")
            {
                _statusSimShown = "sim_missing";
                try
                {
                    StatusSimImage.Source = LoadStatusRawIcon("sim_missing.png");
                }
                catch (Exception ex)
                {
                    Diag.LogException("LoadStatusSimIcon", ex);
                }
            }

            string net = "net_offline.png";
            // 三张网络图的内容留白不一样（wifi 只有 768/1024），显示框按内容对齐到 16 DIP
            double netSize = 16.0;
            try
            {
                var profile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
                if (profile != null
                    && profile.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None)
                {
                    uint ifType = profile.NetworkAdapter == null ? 0u : profile.NetworkAdapter.IanaInterfaceType;
                    if (ifType == 71)
                    {
                        net = "net_wifi.png";
                        netSize = 21.3;
                    }
                    else
                    {
                        net = "net_ethernet.png";
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("UpdateStatusNet", ex);
            }

            if (net != _statusNetShown)
            {
                _statusNetShown = net;
                try
                {
                    StatusNetImage.Source = LoadStatusRawIcon(net);
                    StatusNetImage.Width = netSize;
                    StatusNetImage.Height = netSize;
                }
                catch (Exception ex)
                {
                    Diag.LogException("LoadStatusNetIcon", ex);
                }
            }
        }

        // 状态图标按 DPI 分 100/200/400 三套（脚本 others\make_status_icons.py 生成）
        private static string StatusIconFolder()
        {
            double scale = 1.0;
            try
            {
                scale = Windows.Graphics.Display.DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            }
            catch
            {
                scale = 1.0;
            }
            if (scale >= 3.5) return "400";
            if (scale >= 1.5) return "200";
            return "100";
        }

        private void NotificationCenterBtn_Click(object sender, RoutedEventArgs e)
        {
            // 实现在 NotificationPane.cs（同一个 MainPage 的另一半 partial）
            ToggleNotifications();
        }

        /// <summary>Start 按钮按下：记录按下位置，启动长按计时器；并清掉上一次长按遗留的“吞 Click”标记。</summary>
        private void StartBtn_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(StartBtn);

            // 只处理左键 / 触摸 / 笔；右键不参与长按
            if (pt.PointerDevice.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Mouse
                && !pt.Properties.IsLeftButtonPressed)
            {
                return;
            }

            _suppressNextStartClick = false;
            _startHoldTriggered = false;
            _startLongPressReady = false;
            _startPointerMoved = false;
            _startPointerDown = true;
            _startPointerId = e.Pointer.PointerId;
            _startPointerDownPos = pt.Position;

            if (_startHoldTimer != null)
            {
                _startHoldTimer.Stop();
                _startHoldTimer.Start();
            }
        }

        /// <summary>按住期间明显移动：取消本次长按（避免拖动误触发截屏），松手时按普通点击处理。</summary>
        private void StartBtn_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_startPointerDown || e.Pointer.PointerId != _startPointerId)
            {
                return;
            }

            var p = e.GetCurrentPoint(StartBtn).Position;
            double dx = p.X - _startPointerDownPos.X;
            double dy = p.Y - _startPointerDownPos.Y;
            if (dx * dx + dy * dy > StartHoldMoveCancel * StartHoldMoveCancel)
            {
                _startPointerMoved = true;
                _startLongPressReady = false;
                _suppressNextStartClick = false;
                if (_startHoldTimer != null)
                {
                    _startHoldTimer.Stop();
                }
            }
        }

        /// <summary>松手：若按住已满 500ms 且未移动，就在此刻触发系统截屏；否则按普通点击处理。</summary>
        private void StartBtn_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (e.Pointer.PointerId == _startPointerId)
            {
                bool ready = _startLongPressReady && !_startPointerMoved;
                EndStartHoldPress();
                if (ready)
                {
                    TriggerStartHoldScreenshot();
                }
            }
        }

        private void StartBtn_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (e.Pointer.PointerId == _startPointerId)
            {
                _startLongPressReady = false;
                _suppressNextStartClick = false;
                EndStartHoldPress();
            }
        }

        /// <summary>
        /// 指针捕获丢失：Button 在松手时可能先释放捕获（PointerCaptureLost 可能先于/代替 PointerReleased 到达），
        /// 这里做一次兜底；只有长按已成立才触发截屏（_startHoldTriggered 防重入）。
        /// </summary>
        private void StartBtn_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            bool ready = _startPointerDown && _startLongPressReady && !_startPointerMoved;
            EndStartHoldPress();
            if (ready)
            {
                TriggerStartHoldScreenshot();
            }
        }

        private void EndStartHoldPress()
        {
            _startPointerDown = false;
            _startLongPressReady = false;
            if (_startHoldTimer != null)
            {
                _startHoldTimer.Stop();
            }
        }

        /// <summary>按住满 500ms 且没怎么移动：标记“长按成立”，等松手时再触发截屏（不立即截）。</summary>
        private void StartHoldTimer_Tick(object sender, object e)
        {
            if (_startHoldTimer != null)
            {
                _startHoldTimer.Stop();
            }

            if (!_startPointerDown || _startPointerMoved || _startLongPressReady || _startHoldTriggered)
            {
                return;
            }

            _startLongPressReady = true;
            // 先置“吞 Click”：Button 可能在 PointerReleased 路由到我们的处理器之前就先补发 Click。
            _suppressNextStartClick = true;
            Diag.Log("StartBtn hold: long press ready (waiting for release)");
        }

        /// <summary>只触发一次系统截屏，并继续保持吞掉松手补发的 Click。</summary>
        private void TriggerStartHoldScreenshot()
        {
            if (_startHoldTriggered)
            {
                return;
            }

            _startHoldTriggered = true;
            _startLongPressReady = false;
            _suppressNextStartClick = true;
            if (_startHoldTimer != null)
            {
                _startHoldTimer.Stop();
            }

            Diag.Log("StartBtn hold: launching screen clip");
            _ = LaunchScreenshotSafeAsync();
        }

        /// <summary>
        /// 触摸/笔的 Holding 事件（鼠标不触发）：若系统比我们的计时器更早识别为长按，就提前标记“长按成立”；
        /// 与计时器一样，等松手时才触发截屏，不在这里立即触发。
        /// </summary>
        private void StartBtn_Holding(object sender, HoldingRoutedEventArgs e)
        {
            try
            {
                // Holding 成对触发：只在首次被识别为长按（Started）时处理
                if (e.HoldingState != Windows.UI.Input.HoldingState.Started)
                {
                    return;
                }

                e.Handled = true;
                if (_startHoldTriggered || _startLongPressReady || _startPointerMoved)
                {
                    return;
                }

                _startLongPressReady = true;
                _suppressNextStartClick = true;
                if (_startHoldTimer != null)
                {
                    _startHoldTimer.Stop();
                }

                Diag.Log("StartBtn hold: long press ready (Holding, waiting for release)");
            }
            catch (Exception ex)
            {
                Diag.LogException("StartBtn_Holding", ex);
            }
        }

        /// <summary>安全唤起系统截屏：失败静默（TryLaunchUriAsync 已吞异常，这里再包一层）。</summary>
        private async System.Threading.Tasks.Task LaunchScreenshotSafeAsync()
        {
            try
            {
                if (!await TryLaunchUriAsync("ms-screenclip:"))
                {
                    Diag.Log("StartHolding: screen clip unavailable");
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("LaunchScreenshotSafeAsync", ex);
            }
        }
    }
}
