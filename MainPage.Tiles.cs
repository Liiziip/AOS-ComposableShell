using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;
using ComposableShell.Controls;

namespace ComposableShell
{
    /// <summary>
    /// 开始菜单磁贴板：6 列小格网格 + 分组（对应 Win10 / Andromeda 开始屏幕）。
    ///
    /// 网格：小=1x1、中=2x2、宽=4x2、大=4x4；列宽 47、缝 2、节距 49，左右各留 12。
    /// 每个磁贴按 (分组, 列, 行) 自由摆放，允许空洞。
    /// 分组：标题（可改名）、悬停抓手、整条标题可拖动换序、右键 Unpin group from Start。
    /// 磁贴拖动：自由落位；落点被占时把被压住的磁贴挤到最近空位；拖到组间/最后一组下方新建分组。
    /// </summary>
    public sealed partial class MainPage
    {
        // ---------------- 版式常量（实机 19041 量得） ----------------

        private const double TileTopPadding = 0;             // 画布顶 → 第一组标题块顶（第一组命名框贴 pane 顶部）
        private const double GroupHeaderHeight = 32;         // 分组标题块高
        private const double GroupGap = 2;                   // 上一组磁贴底 → 下一组标题块顶
        private const double GroupTilesOffset = 37.2;        // 标题块顶 → 组内磁贴顶
        private const double TileBottomPadding = 24;         // 最后一组磁贴底 → 画布底

        private const double GroupTitleFontSize = 12.5;
        private const double GroupTitleRightReserve = 34;    // 标题右侧给抓手留的余量

        // 分组拖动视觉
        private const double GroupGhostHeight = 31;          // 占位条 / 拖影高度
        private const double GroupDimOpacity = 0.5;          // 其它组磁贴压暗
        private const double GroupInset = 2.2;               // 其它组磁贴每边内缩
        private const double GroupPlaceholderOpacity = 0.52; // 占位条不透明度
        private const double GroupGhostOpacity = 0.8;        // 拖影不透明度
        private const double GroupGhostTextLeft = 7.7;       // 拖影内标题左内边距
        private const double GroupPlaceholderOffset = 6.6;   // 边界 → 占位条顶

        // 悬停抓手：2 条 15.4×1.1 白条，间距 2.2，右缘距内容右 14.9
        private const double GripperWidth = 15.4;
        private const double GripperBarHeight = 1.1;
        private const double GripperBarGap = 2.2;
        private const double GripperRightMargin = 14.9;
        private const double GripperTop = 16.0;

        private const string GroupNamePlaceholder = "Name group";
        private const string UnpinGroupText = "Unpin group from Start";

        private static readonly Color GroupAccent = Color.FromArgb(0xFF, 0x00, 0x78, 0xD4);

        // ---------------- 数据模型 ----------------

        private sealed class TileSlot
        {
            public StartTile Tile;
            public string Aumid;
            public TileGroup Group;
            public int Col;
            public int Row;
        }

        private sealed class TileGroup
        {
            public string Name = string.Empty;
            public readonly List<TileSlot> Items = new List<TileSlot>();
            public Grid Header;
            public TextBlock Title;
            public Canvas Gripper;

            // 最近一次布局算出的位置（画布坐标）
            public double Top;
            public double TilesTop;
            public double Bottom;
        }

        private sealed class TileDropTarget
        {
            public int GroupIndex = -1;     // 落在已有分组
            public int NewGroupIndex = -1;  // >=0：在 _groups 该下标处新建分组
            public int Col;
            public int Row;
        }

        private readonly List<TileGroup> _groups = new List<TileGroup>();
        private readonly Dictionary<StartTile, TileSlot> _slotOf = new Dictionary<StartTile, TileSlot>();

        // 分组拖动
        private TileGroup _dragGroup;
        private Point _groupDragStartPointer;
        private double _groupGrabOffsetY;
        private bool _groupDragMoved;
        private bool _headerTapBlocked;
        private Border _groupGhost;
        private Border _groupPlaceholder;
        private int _groupDropIndex;

        // 分组改名
        private TileGroup _renamingGroup;
        private TextBox _renameBox;
        private PointerEventHandler _pageRootPointerHandler;

        // 分组右键菜单
        private Border _groupMenu;
        private TileGroup _groupMenuTarget;

        // ---------------- 分组元素 ----------------

        private static string DisplayGroupName(TileGroup g)
        {
            return g == null || g.Name == null ? string.Empty : g.Name.Trim();
        }

        private void UpdateGroupTitle(TileGroup g)
        {
            if (g == null || g.Title == null)
            {
                return;
            }

            // 未命名分组不显示占位文字，标题留空
            g.Title.Text = DisplayGroupName(g);
            g.Title.Foreground = new SolidColorBrush(Colors.White);
        }

        private static TileGroup GroupOf(object sender)
        {
            var fe = sender as FrameworkElement;
            return fe == null ? null : fe.Tag as TileGroup;
        }

        private TileGroup CreateGroup(string name)
        {
            var g = new TileGroup { Name = (name ?? string.Empty).Trim() };

            var header = new Grid
            {
                Width = TileMetrics.ContentWidth,
                Height = GroupHeaderHeight,
                Background = new SolidColorBrush(Colors.Transparent),
                Tag = g
            };

            var title = new TextBlock
            {
                FontSize = GroupTitleFontSize,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                MaxWidth = TileMetrics.ContentWidth - GroupTitleRightReserve,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };

            var gripper = new Canvas
            {
                Width = GripperWidth,
                Height = GripperBarHeight * 2 + GripperBarGap,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, GripperTop, GripperRightMargin, 0),
                Opacity = 0,
                IsHitTestVisible = false
            };

            var white = new SolidColorBrush(Colors.White);
            var bar1 = new Rectangle
            {
                Width = GripperWidth,
                Height = GripperBarHeight,
                Fill = white,
                RadiusX = GripperBarHeight / 2.0,
                RadiusY = GripperBarHeight / 2.0
            };
            var bar2 = new Rectangle
            {
                Width = GripperWidth,
                Height = GripperBarHeight,
                Fill = white,
                RadiusX = GripperBarHeight / 2.0,
                RadiusY = GripperBarHeight / 2.0
            };
            Canvas.SetTop(bar1, 0);
            Canvas.SetTop(bar2, GripperBarHeight + GripperBarGap);
            gripper.Children.Add(bar1);
            gripper.Children.Add(bar2);

            header.Children.Add(title);
            header.Children.Add(gripper);

            g.Header = header;
            g.Title = title;
            g.Gripper = gripper;
            UpdateGroupTitle(g);

            header.PointerEntered += GroupHeader_PointerEntered;
            header.PointerExited += GroupHeader_PointerExited;
            header.PointerPressed += GroupHeader_PointerPressed;
            header.PointerMoved += GroupHeader_PointerMoved;
            header.PointerReleased += GroupHeader_PointerReleased;
            header.PointerCaptureLost += GroupHeader_PointerCaptureLost;
            header.Tapped += GroupHeader_Tapped;
            header.RightTapped += GroupHeader_RightTapped;

            Canvas.SetZIndex(header, 10);
            Canvas.SetLeft(header, TileMetrics.GridPadding);
            Canvas.SetTop(header, TileTopPadding);
            TileCanvas.Children.Add(header);
            return g;
        }

        private void RemoveGroupVisual(TileGroup g)
        {
            if (g == null)
            {
                return;
            }

            if (g.Header != null)
            {
                TileCanvas.Children.Remove(g.Header);
            }

            g.Header = null;
            g.Title = null;
            g.Gripper = null;
        }

        private void ClearBoard()
        {
            foreach (var g in _groups)
            {
                foreach (var s in g.Items)
                {
                    _slotOf.Remove(s.Tile);
                    _pinAumidOf.Remove(s.Tile);
                    _tiles.Remove(s.Tile);
                    TileCanvas.Children.Remove(s.Tile);
                }

                g.Items.Clear();
                RemoveGroupVisual(g);
            }

            _groups.Clear();
            _slotOf.Clear();
            _pinAumidOf.Clear();
            _tiles.Clear();
        }

        private TileSlot GetSlot(StartTile tile)
        {
            if (tile == null)
            {
                return null;
            }

            TileSlot slot;
            return _slotOf.TryGetValue(tile, out slot) ? slot : null;
        }

        private void DetachTile(StartTile tile)
        {
            if (tile == null)
            {
                return;
            }

            var slot = GetSlot(tile);
            if (slot != null)
            {
                if (slot.Group != null)
                {
                    slot.Group.Items.Remove(slot);
                }

                _slotOf.Remove(tile);
            }

            _pinAumidOf.Remove(tile);
            _tiles.Remove(tile);
            TileCanvas.Children.Remove(tile);
        }

        private void PruneEmptyGroups()
        {
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                if (_groups[i].Items.Count == 0)
                {
                    RemoveGroupVisual(_groups[i]);
                    _groups.RemoveAt(i);
                }
            }
        }

        // ---------------- 布局 ----------------

        private void LayoutTiles(int ms)
        {
            double y = TileTopPadding;
            double maxBottom = 0;

            for (int gi = 0; gi < _groups.Count; gi++)
            {
                var g = _groups[gi];
                double headerTop = y;
                double tilesTop = headerTop + GroupTilesOffset;

                int maxRowEnd = 0;
                foreach (var s in g.Items)
                {
                    int w, h;
                    PinStore.SpanOf(s.Tile.TileSize, out w, out h);
                    if (s.Row + h > maxRowEnd)
                    {
                        maxRowEnd = s.Row + h;
                    }
                }

                double bottom;
                if (g.Items.Count == 0)
                {
                    bottom = headerTop + GroupHeaderHeight;
                }
                else
                {
                    bottom = tilesTop + maxRowEnd * TileMetrics.Pitch - TileMetrics.Gutter;
                }

                g.Top = headerTop;
                g.TilesTop = tilesTop;
                g.Bottom = bottom;

                if (g.Header != null)
                {
                    AnimElementTo(g.Header, TileMetrics.GridPadding, headerTop, ms);
                }

                double inset = _dragFrame ? DragInset : 0.0;
                foreach (var s in g.Items)
                {
                    var t = s.Tile;
                    var size = TileMetrics.SizeOf(t.TileSize);
                    double left = TileMetrics.GridPadding + s.Col * TileMetrics.Pitch;
                    double top = tilesTop + s.Row * TileMetrics.Pitch;

                    t.AnimateToPixelSize(size.Width - 2 * inset, size.Height - 2 * inset, ms);
                    if (!ReferenceEquals(t, _dragTile))
                    {
                        AnimTileTo(t, left + inset, top + inset, ms);
                    }
                }

                y = bottom + GroupGap;
                if (bottom > maxBottom)
                {
                    maxBottom = bottom;
                }
            }

            TileCanvas.Height = maxBottom > 0 ? maxBottom + TileBottomPadding : TileBottomPadding;
        }

        private void AnimTileTo(StartTile tile, double left, double top, int ms)
        {
            AnimElementTo(tile, left, top, ms);
        }

        private void AnimElementTo(FrameworkElement el, double left, double top, int ms)
        {
            if (el == null)
            {
                return;
            }

            double cl = Canvas.GetLeft(el);
            double ct = Canvas.GetTop(el);
            if (double.IsNaN(cl)) cl = left;
            if (double.IsNaN(ct)) ct = top;

            Canvas.SetLeft(el, left);
            Canvas.SetTop(el, top);

            var tt = el.RenderTransform as TranslateTransform;
            if (tt == null)
            {
                tt = new TranslateTransform();
                el.RenderTransform = tt;
            }

            tt.X = cl - left;
            tt.Y = ct - top;

            if (ms <= 0)
            {
                tt.X = 0;
                tt.Y = 0;
                return;
            }

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();
            AddAnim(sb, tt, "X", tt.X, 0, ms, ease);
            AddAnim(sb, tt, "Y", tt.Y, 0, ms, ease);
            sb.Begin();
        }

        private static void AddAnim(Storyboard sb, DependencyObject target, string prop,
            double from, double to, int ms, EasingFunctionBase ease)
        {
            var a = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EnableDependentAnimation = true,
                EasingFunction = ease
            };
            Storyboard.SetTarget(a, target);
            Storyboard.SetTargetProperty(a, prop);
            sb.Children.Add(a);
        }

        private void AnimateOpacity(FrameworkElement el, double to, int ms)
        {
            if (el == null)
            {
                return;
            }

            double from = el.Opacity;
            var sb = new Storyboard();
            AddAnim(sb, el, "Opacity", from, to, ms, new CubicEase { EasingMode = EasingMode.EaseOut });
            sb.Begin();
        }

        // ---------------- 分组标题：悬停抓手 / 点击改名 / 拖动换序 ----------------

        private void GroupHeader_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g != null && g.Gripper != null && _dragGroup == null && !ReferenceEquals(_renamingGroup, g))
            {
                g.Gripper.Opacity = 1;
            }
        }

        private void GroupHeader_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g != null && g.Gripper != null && _dragGroup == null)
            {
                g.Gripper.Opacity = 0;
            }
        }

        private void GroupHeader_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g == null || g.Header == null)
            {
                return;
            }

            if (ReferenceEquals(_renamingGroup, g))
            {
                // 正在改本组名时按到标题框外：本次点击只提交命名，不重新进入改名
                _headerTapBlocked = true;
                return;
            }

            if (_renamingGroup != null)
            {
                // 按到另一组标题：先提交当前命名，再开始拖这一组
                CommitGroupRename();
            }

            var pt = e.GetCurrentPoint(TileCanvas);
            _dragGroup = g;
            _groupDragStartPointer = pt.Position;
            _groupDragMoved = false;
            _headerTapBlocked = false;

            double top = Canvas.GetTop(g.Header);
            if (double.IsNaN(top))
            {
                top = g.Top;
            }

            _groupGrabOffsetY = pt.Position.Y - top;
            if (g.Gripper != null)
            {
                g.Gripper.Opacity = 1;
            }

            g.Header.CapturePointer(e.Pointer);
        }

        private void GroupHeader_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g == null || !ReferenceEquals(g, _dragGroup))
            {
                return;
            }

            var p = e.GetCurrentPoint(TileCanvas).Position;
            if (!_groupDragMoved)
            {
                if (Math.Abs(p.X - _groupDragStartPointer.X) + Math.Abs(p.Y - _groupDragStartPointer.Y) < 8)
                {
                    return;
                }

                _groupDragMoved = true;
                BeginGroupDrag(g);
            }

            UpdateGroupDrag(p);
        }

        private void GroupHeader_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g == null || !ReferenceEquals(g, _dragGroup))
            {
                return;
            }

            bool moved = _groupDragMoved;
            _dragGroup = null;
            _groupDragMoved = false;
            g.Header.ReleasePointerCapture(e.Pointer);

            if (!moved)
            {
                if (g.Gripper != null)
                {
                    g.Gripper.Opacity = 0;
                }

                return;
            }

            _headerTapBlocked = true;
            FinishGroupDrag(g, _groupDropIndex);
        }

        private void GroupHeader_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (_headerTapBlocked)
            {
                _headerTapBlocked = false;
                return;
            }

            var g = GroupOf(sender);
            if (g == null || _dragGroup != null || _renamingGroup != null)
            {
                return;
            }

            e.Handled = true;
            BeginGroupRename(g);
        }

        private void GroupHeader_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g == null || !ReferenceEquals(g, _dragGroup))
            {
                return;
            }

            bool moved = _groupDragMoved;
            _dragGroup = null;
            _groupDragMoved = false;

            if (moved)
            {
                CancelGroupDrag(g);
            }
            else if (g.Gripper != null)
            {
                g.Gripper.Opacity = 0;
            }
        }

        private void GroupHeader_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var g = GroupOf(sender);
            if (g == null)
            {
                return;
            }

            e.Handled = true;
            ShowGroupMenu(g, e.GetPosition(PageRoot));
        }

        private void BeginGroupDrag(TileGroup g)
        {
            if (_renamingGroup != null)
            {
                CommitGroupRename();
            }

            CloseMenu();
            _dragFrame = false;

            foreach (var s in g.Items)
            {
                s.Tile.Visibility = Visibility.Collapsed;
            }

            // 不用 Collapsed：被捕获指针的元素一旦 Collapsed 会丢捕获，拖动会立刻被取消
            g.Header.Opacity = 0;

            _groupPlaceholder = new Border
            {
                Width = TileMetrics.ContentWidth,
                Height = GroupGhostHeight,
                Background = new SolidColorBrush(GroupAccent),
                Opacity = GroupPlaceholderOpacity,
                IsHitTestVisible = false,
                CornerRadius = new CornerRadius(0)
            };
            Canvas.SetZIndex(_groupPlaceholder, 900);
            Canvas.SetLeft(_groupPlaceholder, TileMetrics.GridPadding);
            Canvas.SetTop(_groupPlaceholder, g.Top);
            TileCanvas.Children.Add(_groupPlaceholder);

            var ghostText = new TextBlock
            {
                Text = DisplayGroupName(g),
                FontSize = GroupTitleFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(GroupGhostTextLeft, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _groupGhost = new Border
            {
                Width = TileMetrics.ContentWidth,
                Height = GroupGhostHeight,
                Background = new SolidColorBrush(GroupAccent),
                Opacity = GroupGhostOpacity,
                IsHitTestVisible = false,
                CornerRadius = new CornerRadius(0),
                Child = ghostText
            };
            Canvas.SetZIndex(_groupGhost, 1200);
            Canvas.SetLeft(_groupGhost, TileMetrics.GridPadding);
            Canvas.SetTop(_groupGhost, g.Top);
            TileCanvas.Children.Add(_groupGhost);

            // 其它分组的磁贴压暗 + 每边内缩；标题与背景不暗
            foreach (var og in _groups)
            {
                if (ReferenceEquals(og, g))
                {
                    continue;
                }

                foreach (var s in og.Items)
                {
                    s.Tile.Opacity = GroupDimOpacity;
                    var size = TileMetrics.SizeOf(s.Tile.TileSize);
                    s.Tile.AnimateToPixelSize(size.Width - 2 * GroupInset, size.Height - 2 * GroupInset, 120);
                    AnimTileTo(s.Tile,
                        TileMetrics.GridPadding + s.Col * TileMetrics.Pitch + GroupInset,
                        og.TilesTop + s.Row * TileMetrics.Pitch + GroupInset, 120);
                }
            }
        }

        private void UpdateGroupDrag(Point p)
        {
            if (_groupGhost == null || _groupPlaceholder == null || _dragGroup == null)
            {
                return;
            }

            Canvas.SetTop(_groupGhost, Math.Max(0, p.Y - _groupGrabOffsetY));

            var remaining = new List<TileGroup>();
            foreach (var g in _groups)
            {
                if (!ReferenceEquals(g, _dragGroup))
                {
                    remaining.Add(g);
                }
            }

            int idx = remaining.Count;
            for (int i = 0; i < remaining.Count; i++)
            {
                var rg = remaining[i];
                double mid = (rg.Top + rg.Bottom) / 2.0;
                if (p.Y < mid)
                {
                    idx = i;
                    break;
                }
            }

            _groupDropIndex = idx;

            double boundary;
            if (idx <= 0)
            {
                boundary = TileTopPadding - GroupGap;
            }
            else
            {
                boundary = remaining[idx - 1].Bottom;
            }

            Canvas.SetTop(_groupPlaceholder, boundary + GroupPlaceholderOffset);
        }

        private void RestoreAfterGroupDrag(TileGroup g)
        {
            RemoveGroupDragVisuals();

            if (g != null && g.Header != null)
            {
                g.Header.Opacity = 1.0;
            }

            if (g != null && g.Gripper != null)
            {
                g.Gripper.Opacity = 0;
            }

            foreach (var og in _groups)
            {
                foreach (var s in og.Items)
                {
                    s.Tile.Opacity = 1.0;
                }
            }

            if (g != null)
            {
                foreach (var s in g.Items)
                {
                    s.Tile.Visibility = Visibility.Visible;
                }
            }
        }

        private void FinishGroupDrag(TileGroup g, int dropIndex)
        {
            RestoreAfterGroupDrag(g);

            _groups.Remove(g);
            int idx = Math.Max(0, Math.Min(dropIndex, _groups.Count));
            _groups.Insert(idx, g);

            _dragFrame = false;
            LayoutTiles(180);
            _ = SavePinsFromTilesAsync();
            Diag.Log("GroupDrag: moved to " + idx + " of " + _groups.Count);
        }

        private void CancelGroupDrag(TileGroup g)
        {
            RestoreAfterGroupDrag(g);
            _dragFrame = false;
            LayoutTiles(0);
        }

        private void RemoveGroupDragVisuals()
        {
            if (_groupGhost != null)
            {
                TileCanvas.Children.Remove(_groupGhost);
                _groupGhost = null;
            }

            if (_groupPlaceholder != null)
            {
                TileCanvas.Children.Remove(_groupPlaceholder);
                _groupPlaceholder = null;
            }
        }

        // ---------------- 分组改名 ----------------

        private void BeginGroupRename(TileGroup g)
        {
            if (g == null || g.Header == null || g.Title == null)
            {
                return;
            }

            if (ReferenceEquals(_renamingGroup, g))
            {
                return;
            }

            if (_renamingGroup != null)
            {
                CommitGroupRename();
            }

            // 恢复原始样式：用 UWP 默认 TextBox 模板（浅色主题：白底黑字、右侧清除按钮、自带占位文字）
            var box = new TextBox
            {
                Text = g.Name ?? string.Empty,
                PlaceholderText = GroupNamePlaceholder,
                FontSize = GroupTitleFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Height = 30,
                Width = 240,
                MaxLength = 500,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                AcceptsReturn = false,
                RequestedTheme = ElementTheme.Light,
                Tag = g
            };

            double lineHeight = GroupTitleFontSize * 1.33;
            double topPadding = Math.Max(0, (30 - lineHeight) / 2);
            box.Padding = new Thickness(0, topPadding, 0, 0);

            box.KeyDown += RenameBox_KeyDown;
            box.LostFocus += RenameBox_LostFocus;

            g.Title.Visibility = Visibility.Collapsed;
            if (g.Gripper != null)
            {
                g.Gripper.Opacity = 0;
            }

            g.Header.Children.Add(box);
            _renamingGroup = g;
            _renameBox = box;

            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        }

        private void RenameBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!ReferenceEquals(sender, _renameBox))
            {
                return;
            }

            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                CommitGroupRename();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CancelGroupRename();
            }
        }

        private void RenameBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(sender, _renameBox))
            {
                // 失焦（点到其它控件/其它区域）视为完成命名并保存
                CommitGroupRename();
            }
        }

        private void CommitGroupRename()
        {
            var g = _renamingGroup;
            var box = _renameBox;
            if (g == null || box == null)
            {
                return;
            }

            _renamingGroup = null;
            _renameBox = null;
            box.KeyDown -= RenameBox_KeyDown;
            box.LostFocus -= RenameBox_LostFocus;

            var name = (box.Text ?? string.Empty).Trim();
            if (g.Header != null)
            {
                g.Header.Children.Remove(box);
            }

            g.Name = name;
            if (g.Title != null)
            {
                g.Title.Visibility = Visibility.Visible;
            }

            UpdateGroupTitle(g);
            _ = SavePinsFromTilesAsync();
        }

        private void CancelGroupRename()
        {
            var g = _renamingGroup;
            var box = _renameBox;
            if (g == null || box == null)
            {
                return;
            }

            _renamingGroup = null;
            _renameBox = null;
            box.KeyDown -= RenameBox_KeyDown;
            box.LostFocus -= RenameBox_LostFocus;

            if (g.Header != null)
            {
                g.Header.Children.Remove(box);
            }

            if (g.Title != null)
            {
                g.Title.Visibility = Visibility.Visible;
            }

            UpdateGroupTitle(g);
        }

        // 点击 pane 其它位置（标题框以外）提交命名
        private void PaneRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_renamingGroup == null)
            {
                return;
            }

            if (IsInRenameBox(e.OriginalSource))
            {
                return;
            }

            CommitGroupRename();
        }

        // PageRoot 级兜底：任何位置按下（包括 Button / 菜单等会吃掉事件的控件）都提交命名，
        // 只有按在改名框范围内才继续编辑。用 handledEventsToo 才能收到已被子控件处理的事件。
        private void HookRenameCommitOnPress()
        {
            if (_pageRootPointerHandler == null)
            {
                _pageRootPointerHandler = PageRoot_PointerPressedAny;
            }

            PageRoot.RemoveHandler(UIElement.PointerPressedEvent, _pageRootPointerHandler);
            PageRoot.AddHandler(UIElement.PointerPressedEvent, _pageRootPointerHandler, true);
        }

        private void UnhookRenameCommitOnPress()
        {
            if (_pageRootPointerHandler != null)
            {
                PageRoot.RemoveHandler(UIElement.PointerPressedEvent, _pageRootPointerHandler);
            }
        }

        private void PageRoot_PointerPressedAny(object sender, PointerRoutedEventArgs e)
        {
            if (_renamingGroup == null || _renameBox == null)
            {
                return;
            }

            if (IsInRenameBox(e.OriginalSource))
            {
                return;
            }

            // 几何兜底：点落在输入框可见范围内（含模板内部元素）不算“点击其它区域”
            try
            {
                var pt = e.GetCurrentPoint(_renameBox).Position;
                if (pt.X >= 0 && pt.Y >= 0 && pt.X <= _renameBox.ActualWidth && pt.Y <= _renameBox.ActualHeight)
                {
                    return;
                }
            }
            catch
            {
                // 忽略：取不到坐标时按 IsInRenameBox 的结果处理
            }

            CommitGroupRename();
        }

        // 应用失活（点到别的窗口 / 任务栏）也按“点击其它区域”处理：提交命名
        private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState == CoreWindowActivationState.Deactivated && _renamingGroup != null)
            {
                CommitGroupRename();
            }
        }

        private bool IsInRenameBox(object source)
        {
            if (_renameBox == null)
            {
                return false;
            }

            var d = source as DependencyObject;
            int guard = 0;
            while (d != null && guard++ < 64)
            {
                if (ReferenceEquals(d, _renameBox))
                {
                    return true;
                }

                try
                {
                    d = VisualTreeHelper.GetParent(d);
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        // ---------------- 分组右键菜单 ----------------

        private void EnsureGroupMenu()
        {
            if (_groupMenu != null)
            {
                return;
            }

            var bg = new SolidColorBrush(Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B));
            var hover = new SolidColorBrush(Color.FromArgb(0xFF, 0x40, 0x40, 0x40));
            var transparent = new SolidColorBrush(Colors.Transparent);

            var border = new Border
            {
                Width = 240,
                Background = bg,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x76, 0x76, 0x76)),
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed
            };

            var panel = new StackPanel();
            var row = new Grid { Height = 34, Background = transparent };
            var text = new TextBlock
            {
                Text = UnpinGroupText,
                FontSize = 13,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 12, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            row.Children.Add(text);
            row.PointerEntered += (s, e) => { row.Background = hover; };
            row.PointerExited += (s, e) => { row.Background = transparent; };
            row.Tapped += GroupMenuRow_Tapped;
            panel.Children.Add(row);

            border.Child = panel;
            _groupMenu = border;
            MenuHost.Children.Add(border);
        }

        private void GroupMenuRow_Tapped(object sender, TappedRoutedEventArgs e)
        {
            e.Handled = true;
            var g = _groupMenuTarget;
            CloseMenu();
            if (g != null)
            {
                UnpinGroup(g);
            }
        }

        private void ShowGroupMenu(TileGroup g, Point pagePoint)
        {
            if (g == null)
            {
                return;
            }

            EnsureGroupMenu();
            _groupMenuTarget = g;
            SizeMenu.Visibility = Visibility.Collapsed;
            AppMenu.Visibility = Visibility.Collapsed;
            _groupMenu.Visibility = Visibility.Visible;
            MenuLayer.Visibility = Visibility.Visible;
            _menuOpen = true;

            MenuLayer.UpdateLayout();
            _groupMenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = _groupMenu.DesiredSize;

            double x = pagePoint.X;
            double y = pagePoint.Y;
            double maxX = PageRoot.ActualWidth - size.Width;
            double maxY = PageRoot.ActualHeight - size.Height;
            if (x > maxX) x = maxX;
            if (y > maxY) y = maxY;
            if (x < 0) x = 0;
            if (y < 0) y = 0;

            Canvas.SetLeft(_groupMenu, x);
            Canvas.SetTop(_groupMenu, y);
        }

        private void UnpinGroup(TileGroup g)
        {
            if (g == null)
            {
                return;
            }

            if (ReferenceEquals(_renamingGroup, g))
            {
                CancelGroupRename();
            }

            var doomed = new List<StartTile>();
            foreach (var s in g.Items)
            {
                doomed.Add(s.Tile);
            }

            foreach (var t in doomed)
            {
                DetachTile(t);
            }

            _groups.Remove(g);
            RemoveGroupVisual(g);
            LayoutTiles(160);
            _ = SavePinsFromTilesAsync();
            Diag.Log("UnpinGroup: tiles=" + doomed.Count);
        }

        // ---------------- 磁贴拖动 ----------------

        private void WireDrag(StartTile tile)
        {
            if (tile == null)
            {
                return;
            }

            tile.PointerPressed += Tile_PointerPressed;
            tile.PointerMoved += Tile_PointerMoved;
            tile.PointerReleased += Tile_PointerReleased;
            tile.PointerCaptureLost += Tile_PointerReleased;
        }

        private Point PointerInCanvas(PointerRoutedEventArgs e)
        {
            return e.GetCurrentPoint(TileCanvas).Position;
        }

        private void Tile_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var tile = sender as StartTile;
            if (tile == null)
            {
                return;
            }

            if (_renamingGroup != null)
            {
                // 正在改名时点到磁贴：先提交命名，不启动磁贴
                CommitGroupRename();
                return;
            }

            var p = PointerInCanvas(e);
            _dragTile = tile;
            _dragStartPointer = p;
            _dragMoved = false;
            _dragRightButton = e.GetCurrentPoint(tile).Properties.IsRightButtonPressed;

            if (_dragSettleTimer != null)
            {
                _dragSettleTimer.Stop();
            }

            double l = Canvas.GetLeft(tile);
            double t = Canvas.GetTop(tile);
            if (double.IsNaN(l)) l = 0;
            if (double.IsNaN(t)) t = 0;

            _dragOffset = new Point(p.X - l, p.Y - t);
            _dragTarget = new Point(l, t);
            tile.CapturePointer(e.Pointer);
        }

        private void Tile_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            var tile = sender as StartTile;
            if (tile == null || !ReferenceEquals(tile, _dragTile))
            {
                return;
            }

            var p = PointerInCanvas(e);
            if (!_dragMoved)
            {
                if (Math.Abs(p.X - _dragStartPointer.X) + Math.Abs(p.Y - _dragStartPointer.Y) < 8)
                {
                    return;
                }

                _dragMoved = true;
                CloseMenu();
                Canvas.SetZIndex(tile, 1000);
                tile.Opacity = 1.0;
                tile.ResetPressScale();
                ShowDragScrim();
                _dragFrame = true;
                LayoutTiles(140);
            }

            Canvas.SetLeft(tile, p.X - _dragOffset.X);
            Canvas.SetTop(tile, p.Y - _dragOffset.Y);

            RestartDragSettle();
        }

        private void Tile_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            var tile = sender as StartTile;
            if (tile == null || !ReferenceEquals(tile, _dragTile))
            {
                return;
            }

            bool moved = _dragMoved;

            if (_dragSettleTimer != null)
            {
                _dragSettleTimer.Stop();
            }

            if (!moved)
            {
                _dragTile = null;
                _dragMoved = false;
                tile.ReleasePointerCapture(e.Pointer);
                tile.ReleasePress();

                if (_menuOpen)
                {
                    CloseMenu();
                    return;
                }

                if (!_dragRightButton)
                {
                    _ = LaunchTileAppAsync(tile);
                }

                return;
            }

            UpdateDragTarget();

            _dragTile = null;
            _dragMoved = false;
            tile.ReleasePointerCapture(e.Pointer);

            tile.ResetPressScale();
            HideDragScrim();
            Canvas.SetZIndex(tile, 0);
            tile.Opacity = 1.0;
            _dragFrame = false;
            LayoutTiles(180);
            _ = SavePinsFromTilesAsync();
        }

        private async Task LaunchTileAppAsync(StartTile tile)
        {
            string aumid;
            if (tile == null || !_pinAumidOf.TryGetValue(tile, out aumid) || string.IsNullOrEmpty(aumid))
            {
                return;
            }

            try
            {
                var entry = await FindAppListEntryAsync(aumid);
                if (entry == null)
                {
                    Diag.Log("Launch: entry not found " + aumid);
                    return;
                }

                var ok = await entry.LaunchAsync();
                Diag.Log("Launch " + aumid + " ok=" + ok);
            }
            catch (Exception ex)
            {
                Diag.LogException("Launch " + aumid, ex);
            }
        }

        private void ShowDragScrim()
        {
            if (_dragScrim == null)
            {
                _dragScrim = new Rectangle
                {
                    Fill = new SolidColorBrush(Colors.Black),
                    Opacity = 0,
                    IsHitTestVisible = false
                };
                Canvas.SetZIndex(_dragScrim, 998);
                TileCanvas.Children.Add(_dragScrim);
            }

            UpdateDragScrimGeometry();
            AnimateOpacity(_dragScrim, 0.45, 120);
        }

        private void UpdateDragScrimGeometry()
        {
            if (_dragScrim == null)
            {
                return;
            }

            double w = TileCanvas.Width;
            if (double.IsNaN(w) || w <= 0) w = TileCanvas.ActualWidth;

            double h = MenuScroll.ViewportHeight;
            if (double.IsNaN(h) || h <= 0) h = MenuScroll.ActualHeight;

            double top = MenuScroll.VerticalOffset;
            if (double.IsNaN(top) || top < 0) top = 0;

            _dragScrim.Width = w;
            _dragScrim.Height = h;
            Canvas.SetLeft(_dragScrim, 0);
            Canvas.SetTop(_dragScrim, top);
        }

        private void HideDragScrim()
        {
            if (_dragScrim != null)
            {
                AnimateOpacity(_dragScrim, 0.0, 160);
            }
        }

        private void RestartDragSettle()
        {
            if (_dragSettleTimer == null)
            {
                _dragSettleTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(200)
                };
                _dragSettleTimer.Tick += (s, e) =>
                {
                    if (_dragSettleTimer != null)
                    {
                        _dragSettleTimer.Stop();
                    }

                    UpdateDragTarget();
                };
            }

            _dragSettleTimer.Stop();
            _dragSettleTimer.Start();
        }

        private void UpdateDragTarget()
        {
            if (_dragTile == null)
            {
                return;
            }

            var slot = GetSlot(_dragTile);
            if (slot == null)
            {
                return;
            }

            var kind = _dragTile.TileSize;
            int w, h;
            PinStore.SpanOf(kind, out w, out h);
            var sz = TileMetrics.SizeOf(kind);

            double left = Canvas.GetLeft(_dragTile);
            double top = Canvas.GetTop(_dragTile);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;

            double cx = left + sz.Width / 2.0;
            double cy = top + sz.Height / 2.0;

            var target = ComputeTileTarget(cx, cy, w, h);
            if (target == null)
            {
                return;
            }

            if (target.NewGroupIndex < 0)
            {
                var tg = _groups[target.GroupIndex];
                if (ReferenceEquals(tg, slot.Group) && slot.Col == target.Col && slot.Row == target.Row)
                {
                    return;
                }
            }

            ApplyTileTarget(slot, target);
        }

        /// <summary>按拖拽磁贴中心点算落点：已有分组的 (列,行)，或新建分组的下标。</summary>
        private TileDropTarget ComputeTileTarget(double cx, double cy, int w, int h)
        {
            var target = new TileDropTarget();

            double tileW = w * TileMetrics.Cell + (w - 1) * TileMetrics.Gutter;
            int col = (int)Math.Round((cx - tileW / 2.0 - TileMetrics.GridPadding) / TileMetrics.Pitch);
            if (col < 0) col = 0;
            if (col > TileMetrics.Columns - w) col = TileMetrics.Columns - w;
            target.Col = col;

            if (_groups.Count == 0)
            {
                target.NewGroupIndex = 0;
                target.Row = 0;
                return target;
            }

            // 组间空隙 / 分组标题区域 → 新建分组
            for (int i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                double prevBottom = i == 0 ? TileTopPadding - GroupGap : _groups[i - 1].Bottom;
                double gapTop = i == 0 ? 0.0 : prevBottom + 2.0;
                double gapBottom = g.TilesTop - 6.0;
                if (cy >= gapTop && cy <= gapBottom)
                {
                    target.NewGroupIndex = i;
                    target.Row = 0;
                    return target;
                }
            }

            // 最后一组下方 → 新建分组
            if (cy > _groups[_groups.Count - 1].Bottom + 6.0)
            {
                target.NewGroupIndex = _groups.Count;
                target.Row = 0;
                return target;
            }

            // 落在某个分组的磁贴区
            int gi = -1;
            for (int i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                double top = g.TilesTop - 6.0;
                double bottom = g.Bottom + 6.0;
                if (cy >= top && cy <= bottom)
                {
                    gi = i;
                    break;
                }
            }

            if (gi < 0)
            {
                double best = double.MaxValue;
                for (int i = 0; i < _groups.Count; i++)
                {
                    var g = _groups[i];
                    double mid = (g.Top + g.Bottom) / 2.0;
                    double d = Math.Abs(mid - cy);
                    if (d < best)
                    {
                        best = d;
                        gi = i;
                    }
                }
            }

            if (gi < 0) gi = 0;
            target.GroupIndex = gi;

            var grp = _groups[gi];
            int row;
            if (cy < grp.TilesTop)
            {
                row = 0;
            }
            else
            {
                double tileH = h * TileMetrics.Cell + (h - 1) * TileMetrics.Gutter;
                row = (int)Math.Round((cy - tileH / 2.0 - grp.TilesTop) / TileMetrics.Pitch);
                if (row < 0) row = 0;
            }

            target.Row = row;
            return target;
        }

        private void ApplyTileTarget(TileSlot slot, TileDropTarget t)
        {
            if (slot == null || t == null || slot.Group == null)
            {
                return;
            }

            var oldGroup = slot.Group;
            TileGroup targetGroup = t.NewGroupIndex >= 0 ? null : _groups[t.GroupIndex];
            int insertAt = t.NewGroupIndex;

            oldGroup.Items.Remove(slot);

            if (oldGroup.Items.Count == 0 && !ReferenceEquals(oldGroup, targetGroup))
            {
                int oi = _groups.IndexOf(oldGroup);
                if (oi >= 0)
                {
                    _groups.RemoveAt(oi);
                    if (insertAt >= 0 && oi < insertAt)
                    {
                        insertAt--;
                    }
                }

                RemoveGroupVisual(oldGroup);
            }

            if (targetGroup == null)
            {
                targetGroup = CreateGroup(string.Empty);
                int idx = Math.Max(0, Math.Min(insertAt, _groups.Count));
                _groups.Insert(idx, targetGroup);

                // 让新分组标题直接从落点附近开始，不从画布顶部滑下来
                double initTop = idx == 0 ? TileTopPadding : (_groups[idx - 1].Bottom + GroupGap);
                Canvas.SetTop(targetGroup.Header, initTop);

                slot.Group = targetGroup;
                slot.Col = t.Col;
                slot.Row = 0;
                targetGroup.Items.Add(slot);
            }
            else
            {
                slot.Group = targetGroup;
                slot.Col = t.Col;
                slot.Row = t.Row;
                targetGroup.Items.Add(slot);
            }

            ResolveGroupOverlaps(targetGroup, slot);
            _dragFrame = true;
            LayoutTiles(140);
        }

        private static void MarkCells(List<bool[]> occ, int col, int row, int w, int h)
        {
            for (int r = row; r < row + h; r++)
            {
                while (occ.Count <= r)
                {
                    occ.Add(new bool[TileMetrics.Columns]);
                }

                for (int c = col; c < col + w; c++)
                {
                    if (c >= 0 && c < TileMetrics.Columns)
                    {
                        occ[r][c] = true;
                    }
                }
            }
        }

        private static bool FitsCells(List<bool[]> occ, int col, int row, int w, int h)
        {
            if (col < 0 || row < 0 || col + w > TileMetrics.Columns)
            {
                return false;
            }

            for (int r = row; r < row + h; r++)
            {
                if (r >= occ.Count)
                {
                    continue;
                }

                for (int c = col; c < col + w; c++)
                {
                    if (occ[r][c])
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool FindFirstFit(List<bool[]> occ, int w, int h, out int col, out int row)
        {
            for (int r = 0; r < 10000; r++)
            {
                for (int c = 0; c <= TileMetrics.Columns - w; c++)
                {
                    if (FitsCells(occ, c, r, w, h))
                    {
                        col = c;
                        row = r;
                        return true;
                    }
                }
            }

            col = 0;
            row = 0;
            return false;
        }

        /// <summary>锚点占住目标格，其余被压住的磁贴按阅读顺序挤到最近空位；未受影响的磁贴不动。</summary>
        private void ResolveGroupOverlaps(TileGroup g, TileSlot anchor)
        {
            if (g == null || anchor == null)
            {
                return;
            }

            int aw, ah;
            PinStore.SpanOf(anchor.Tile.TileSize, out aw, out ah);
            if (anchor.Col < 0) anchor.Col = 0;
            if (anchor.Col + aw > TileMetrics.Columns) anchor.Col = Math.Max(0, TileMetrics.Columns - aw);
            if (anchor.Row < 0) anchor.Row = 0;

            var occ = new List<bool[]>();
            MarkCells(occ, anchor.Col, anchor.Row, aw, ah);

            var others = new List<TileSlot>();
            foreach (var s in g.Items)
            {
                if (!ReferenceEquals(s, anchor))
                {
                    others.Add(s);
                }
            }

            others.Sort((a, b) =>
            {
                var c = a.Row.CompareTo(b.Row);
                return c != 0 ? c : a.Col.CompareTo(b.Col);
            });

            foreach (var s in others)
            {
                int w, h;
                PinStore.SpanOf(s.Tile.TileSize, out w, out h);
                if (FitsCells(occ, s.Col, s.Row, w, h))
                {
                    MarkCells(occ, s.Col, s.Row, w, h);
                    continue;
                }

                int nc, nr;
                if (FindFirstFit(occ, w, h, out nc, out nr))
                {
                    s.Col = nc;
                    s.Row = nr;
                    MarkCells(occ, nc, nr, w, h);
                }
            }
        }

        private bool FirstFitInGroup(TileGroup g, int w, int h, out int col, out int row)
        {
            var occ = new List<bool[]>();
            foreach (var s in g.Items)
            {
                int sw, sh;
                PinStore.SpanOf(s.Tile.TileSize, out sw, out sh);
                MarkCells(occ, s.Col, s.Row, sw, sh);
            }

            return FindFirstFit(occ, w, h, out col, out row);
        }

        private bool CanPlaceInGroup(TileGroup g, int col, int row, int w, int h)
        {
            var occ = new List<bool[]>();
            foreach (var s in g.Items)
            {
                int sw, sh;
                PinStore.SpanOf(s.Tile.TileSize, out sw, out sh);
                MarkCells(occ, s.Col, s.Row, sw, sh);
            }

            return FitsCells(occ, col, row, w, h);
        }

        // ---------------- 磁贴右键菜单 / 尺寸切换 ----------------

        private void Tile_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var tile = sender as StartTile;
            if (tile == null)
            {
                return;
            }

            _menuTarget = tile;
            SizeMenu.SetCurrentSize(tile.TileSize);
            SizeMenu.SetAvailableSizes(tile.AvailableSizesMask | (1 << (int)tile.TileSize));
            SizeMenu.Visibility = Visibility.Visible;
            MenuLayer.Visibility = Visibility.Visible;
            _menuOpen = true;

            MenuLayer.UpdateLayout();
            SizeMenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = SizeMenu.DesiredSize;

            var p = e.GetPosition(PageRoot);
            double x = p.X;
            double y = p.Y;

            double maxX = PageRoot.ActualWidth - size.Width;
            double maxY = PageRoot.ActualHeight - size.Height;
            if (x > maxX) x = maxX;
            if (y > maxY) y = maxY;
            if (x < 0) x = 0;
            if (y < 0) y = 0;

            Canvas.SetLeft(SizeMenu, x);
            Canvas.SetTop(SizeMenu, y);
            _menuAnchor = new Point(x, y);
            _hasMenuAnchor = true;
            e.Handled = true;
        }

        private void MenuBackdrop_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            CloseMenu();
        }

        private void SizeMenu_SizeSelected(object sender, TileSizeKind size)
        {
            var tile = _menuTarget;
            CloseMenu();

            if (tile == null)
            {
                return;
            }

            var oldKind = tile.TileSize;
            if (oldKind == size)
            {
                return;
            }

            // 复刻原系统：旧磁贴先 unpin（缩小→淡出消失），再以新尺寸出现。
            tile.PlayUnpinHide(() =>
            {
                tile.SetSizeWithoutAnimation(size);
                ReflowForResize(tile, oldKind, size);
                tile.AppearAtSlot(200);
                _ = SavePinsFromTilesAsync();
            });
        }

        /// <summary>
        /// 尺寸变化后的重排：<br/>
        /// · 放大 → 固定原 (列,行) 锚点（列越界则左移），把被压住的磁贴挤到最近空位；<br/>
        /// · 缩小 → 不补位：只缩小自身，留下空洞。
        /// </summary>
        private void ReflowForResize(StartTile tile, TileSizeKind oldKind, TileSizeKind newKind)
        {
            var slot = GetSlot(tile);
            if (slot == null)
            {
                LayoutTiles(0);
                return;
            }

            int ow, oh, nw, nh;
            PinStore.SpanOf(oldKind, out ow, out oh);
            PinStore.SpanOf(newKind, out nw, out nh);

            if (slot.Col + nw > TileMetrics.Columns)
            {
                slot.Col = Math.Max(0, TileMetrics.Columns - nw);
            }

            if (nw * nh <= ow * oh)
            {
                // 缩小 / 面积不变：不补位，其它磁贴完全不动
                _dragFrame = false;
                LayoutTiles(160);
                return;
            }

            // 放大：锚点固定，挤开被压住的磁贴
            ResolveGroupOverlaps(slot.Group, slot);
            _dragFrame = false;
            LayoutTiles(160);
        }

        private void SizeMenu_UnpinRequested(object sender, EventArgs e)
        {
            var tile = _menuTarget;
            CloseMenu();
            if (tile == null)
            {
                return;
            }

            string aumid;
            if (!_pinAumidOf.TryGetValue(tile, out aumid))
            {
                return;
            }

            DetachTile(tile);
            PruneEmptyGroups();
            LayoutTiles(160);
            _ = SavePinsFromTilesAsync();
        }

        private async void SizeMenu_UninstallRequested(object sender, EventArgs e)
        {
            // CloseMenu 会把 _menuTarget 清掉，先把磁贴和它的 AUMID 取出来
            var tile = _menuTarget;
            CloseMenu();
            if (tile == null)
            {
                return;
            }

            string aumid;
            if (!_pinAumidOf.TryGetValue(tile, out aumid) || string.IsNullOrEmpty(aumid))
            {
                Diag.Log("Uninstall(tile): no aumid, skip");
                return;
            }

            await ConfirmAndUninstallAsync(tile.Title, aumid);
        }

        private void CloseMenu()
        {
            if (_renamingGroup != null)
            {
                CommitGroupRename();
            }

            if (!_menuOpen)
            {
                return;
            }

            _menuOpen = false;
            _menuTarget = null;
            _appMenuEntry = null;
            _appMenuName = null;
            _appMenuGroup = null;
            AppMenu.ShowRecentActions = false;
            AppMenu.IsPinned = false;
            SizeMenu.Visibility = Visibility.Collapsed;
            AppMenu.Visibility = Visibility.Collapsed;
            if (_groupMenu != null)
            {
                _groupMenu.Visibility = Visibility.Collapsed;
            }

            _groupMenuTarget = null;
            MenuLayer.Visibility = Visibility.Collapsed;
        }
    }
}
