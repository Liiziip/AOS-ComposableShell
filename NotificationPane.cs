using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Foundation.Metadata;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;
using Windows.UI.Xaml.Shapes;

namespace ComposableShell
{
    /// <summary>
    /// 通知中心（右侧滑入的那个 pane）——MainPage 的另一半 partial。
    ///
    /// 版式与数值来自实机截图 + 反编译出来的主题字典：
    ///   · 宽度统一为 300 DIP（XAML 的 NotificationPane 与代码里的滑入/滑出行程共用这个值）
    ///   · 背景亚克力、左边一条 1px 高光边
    ///   · 顶部正中是小娜（Cortana）的双环 beacon：待机时呼吸，来通知时脉冲 + 扩散光环
    ///   · 其下是通知列表：按来源应用分组，每组一个「logo + 应用名」的标题行，
    ///     同一应用的多条通知都归在同一个标题下面（实机就是这样）
    ///   · 底部是 Clear all
    /// </summary>
    public sealed partial class MainPage
    {
        // 通知面板宽度：必须与 MainPage.xaml 里 NotificationPane.Width / NotificationSlide.X 保持一致。
        private const double NotificationPaneWidth = 300.0;

        private bool _notifOpen;
        private bool _notifLoaded;
        private bool _notifDemoSeeded;
        private Storyboard _notifBeaconIdle;
        private Storyboard _notifBtnBeaconIdle;

        // 面板开/关和加载是异步的：用递增版本作废过期的加载结果和旧动画回调。
        private int _notifOpenVersion;
        private int _notifAnimationVersion;
        private Storyboard _notifStoryboard;

        // 权限请求和通知拉取都只允许一个在途（single-flight），事件刷新合并排队。
        private Task<bool> _notifListenerInitTask;
        private bool _notifRefreshRunning;
        private bool _notifRefreshRequested;
        private bool _notifRefreshInitialPending;
        private Task _notifRefreshTask = Task.FromResult(0);
        private bool _notifRefreshAfterClear;

        /// <summary>上一次渲染出来的通知 id：用来判断哪些是“新来的”（要滑入）。</summary>
        private readonly HashSet<uint> _shownNotifIds = new HashSet<uint>();

        /// <summary>
        /// 用户已经在面板里点掉的通知 id：我们在 UWP 里删不掉系统的这条通知，
        /// 下次从监听器拉取时还会回来，所以在本进程内记住“已忽略”，别让它重新出现。
        /// （系统里这条真正消失后，这个 id 会从集合里清掉。）
        /// </summary>
        private readonly HashSet<uint> _dismissedNotifIds = new HashSet<uint>();

        /// <summary>当前列表里的卡片（不含分组标题），Clear all 时统一做滑出动画。</summary>
        private readonly List<FrameworkElement> _notifCardViews = new List<FrameworkElement>();

        /// <summary>通知条目 → 卡片元素：点卡片本体删单条时要找到对应元素做滑出动画。</summary>
        private readonly Dictionary<NotifEntry, FrameworkElement> _cardByEntry =
            new Dictionary<NotifEntry, FrameworkElement>();

        /// <summary>分组键 → 分组标题元素：某组被删空了，标题行也要一起移除。</summary>
        private readonly Dictionary<string, FrameworkElement> _headerByKey =
            new Dictionary<string, FrameworkElement>();

        /// <summary>正在播放 Clear all 的滑出动画：期间忽略监听回调，避免动画被打断。</summary>
        private bool _notifClearing;
        private bool _suppressCardAnim;

        private UserNotificationListener _notifListener;
        private readonly List<NotifEntry> _notifEntries = new List<NotifEntry>();

        /// <summary>应用 logo 缓存：同一个应用的多条通知只抓一次图。</summary>
        private readonly Dictionary<string, ImageSource> _appLogoCache = new Dictionary<string, ImageSource>();

        /// <summary>
        /// 列表为空时显示的那句占位文字。Andromeda 的 Action Center 资源里正好有三句
        /// （E:\Windows\SystemResources\Windows.UI.ShellCommon\Windows.UI.ShellCommon.pri）：
        ///   AC_NotificationCenter_NoNotificationGretting1 = You’re all caught up
        ///   AC_NotificationCenter_NoNotificationGretting2 = Nothing new, but I’ll keep you posted
        ///   AC_NotificationCenter_NoNotificationGretting3 = Nothing to see here
        /// 资源名里的 “Gretting” 是原文拼写（不是 Greeting）；弯引号 U+2019 也是原文，句尾没有句号。
        /// 每次打开面板随机挑一句（Windows.UI.ActionCenter.dll 里就是这个逻辑：
        /// 同一个 NoNotificationsTextBlock 按 NoNotificationsTextBlockVisible/Hidden 两个视觉状态切）。
        /// 旧版桌面的 “No new notifications”（AC_NotificationCenter_EmptyText）在这个组件里没有被引用，
        /// 所以不做兜底使用。
        /// </summary>
        private static readonly string[] EmptyStateGreetings =
        {
            "You\u2019re all caught up",
            "Nothing new, but I\u2019ll keep you posted",
            "Nothing to see here"
        };

        private static readonly Random EmptyStateRandom = new Random();

        /// <summary>一条通知在 UI 上的状态（正文折叠与否也在这里）。</summary>
        private sealed class NotifEntry
        {
            /// <summary>分组键：优先 AUMID，拿不到就用应用名。</summary>
            public string AppKey;

            public string AppName;

            /// <summary>分组标题上显示的应用 logo，拿不到就是 null（用首字母兜底）。</summary>
            public ImageSource Logo;

            public string Title;
            public string Body;
            public string TimeText;
            public uint Id;
        }

        // ==================== 生命周期 ====================

        private void Page_Loaded(object sender, RoutedEventArgs e)
        {
            StartBeaconIdleAnimation();
            Diag.Log("NotificationPane: Loaded, beacon idle started");
            _ = WarmUpNotificationListenerAsync();
        }

        /// <summary>
        /// pane 顶部 beacon 的待机呼吸（1.0 ↔ 1.055）。
        /// 右下角按钮的呼吸不在这里：没通知时按钮必须完全静止，由 UpdateBtnBeaconState 控制。
        /// </summary>
        private void StartBeaconIdleAnimation()
        {
            if (_notifBeaconIdle != null)
            {
                _notifBeaconIdle.Begin();
                return;
            }

            var sb = new Storyboard
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            };

            NotifAddBreath(sb, BeaconIdleScale, 1.055, 1800);

            _notifBeaconIdle = sb;
            sb.Begin();
        }

        /// <summary>
        /// 右下角按钮的待机呼吸：只有存在未读通知时才播放；
        /// 没有通知时完全静止（实机就是这个行为，用户也专门提了）。
        /// </summary>
        private void StartBtnBeaconIdle()
        {
            if (_notifBtnBeaconIdle == null)
            {
                var sb = new Storyboard
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };

                NotifAddBreath(sb, BtnBeaconIdleScale, 1.06, 1600);
                _notifBtnBeaconIdle = sb;
            }

            _notifBtnBeaconIdle.Begin();
        }

        /// <summary>没通知时把按钮呼吸停掉，并归位到 1.0（否则会停在动画中间某一帧）。</summary>
        private void StopBtnBeaconIdle()
        {
            if (_notifBtnBeaconIdle != null)
            {
                _notifBtnBeaconIdle.Stop();
            }

            if (BtnBeaconIdleScale != null)
            {
                BtnBeaconIdleScale.ScaleX = 1.0;
                BtnBeaconIdleScale.ScaleY = 1.0;
            }
        }

        private static void NotifAddBreath(Storyboard sb, ScaleTransform target, double to, double ms)
        {
            foreach (var property in new[] { "ScaleX", "ScaleY" })
            {
                var animation = new DoubleAnimation
                {
                    From = 1.0,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                };

                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                sb.Children.Add(animation);
            }
        }

        // ==================== 开关 ====================

        private void ToggleNotifications()
        {
            if (_notifOpen)
            {
                CloseNotifications();
            }
            else
            {
                _ = OpenNotificationsAsync();
            }
        }

        private async Task OpenNotificationsAsync()
        {
            if (_notifOpen)
            {
                return;
            }

            // 先占住“目标状态=打开”，这样加载期间再点按钮能走关闭并作废这次打开。
            _notifOpen = true;
            var openVersion = ++_notifOpenVersion;
            StopNotificationAnimation();

            // 两个面板不能同时开着
            if (_paneOpen)
            {
                ClosePane();
            }

            if (_ccOpen)
            {
                CloseControlCenter();
            }

            CloseMenu();

            NotificationLayer.Visibility = Visibility.Visible;
            NotificationSlide.X = NotificationPaneWidth;
            NotificationScrim.Opacity = 0;

            // 每次打开面板都换一句空状态占位文字（和实机一样是随机挑的）
            PickEmptyStateGreeting();

            // 打开 pane 时整块面板本来就会滑进来，卡片不再逐个滑入，否则动画叠在一起
            _suppressCardAnim = true;

            try
            {
                if (!_notifLoaded)
                {
                    _notifLoaded = true;
                    await LoadNotificationsAsync();
                }
                else
                {
                    // 每次打开都刷一次，避免显示过期条目
                    await RefreshNotificationsAsync();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("Notification.Open", ex);
            }
            finally
            {
                // 只有当前这次打开还生效时才清标记；被关闭/重新打开后由新的打开负责。
                if (openVersion == _notifOpenVersion)
                {
                    _suppressCardAnim = false;
                }
            }

            // 加载期间被关闭、又被重新打开：这次结果已过期，绝不能把面板重新打开。
            if (openVersion != _notifOpenVersion || !_notifOpen)
            {
                return;
            }

            AnimateNotifications(true);
        }

        private void CloseNotifications()
        {
            if (!_notifOpen)
            {
                return;
            }

            _notifOpen = false;
            _notifOpenVersion++;
            AnimateNotifications(false);
        }

        /// <summary>停掉正在播的开关动画；它的 Completed 会因为版本号变化而被忽略。</summary>
        private void StopNotificationAnimation()
        {
            var running = _notifStoryboard;
            if (running == null)
            {
                return;
            }

            _notifAnimationVersion++;
            _notifStoryboard = null;
            try
            {
                running.Stop();
            }
            catch (Exception)
            {
                // 动画对象可能已经被系统清理；停不下也不影响后续新动画。
            }
        }

        private void AnimateNotifications(bool open)
        {
            // 连续点按钮时允许新的动画直接接管：先停旧动画，再用版本号隔离迟到的 Completed。
            StopNotificationAnimation();
            var animationVersion = ++_notifAnimationVersion;

            var duration = open ? 250 : 180;
            var ease = new ExponentialEase
            {
                Exponent = open ? 4 : 6,
                EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn
            };

            var slide = new DoubleAnimation
            {
                To = open ? 0 : NotificationPaneWidth,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(slide, NotificationSlide);
            Storyboard.SetTargetProperty(slide, "X");

            var fade = new DoubleAnimation
            {
                To = open ? 1 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, NotificationScrim);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(slide);
            sb.Children.Add(fade);
            _notifStoryboard = sb;

            sb.Completed += (s, e) =>
            {
                // 旧动画的 Completed 不能覆盖新动画的状态，也不能把重新打开的面板折叠掉。
                if (animationVersion != _notifAnimationVersion || !ReferenceEquals(_notifStoryboard, sb))
                {
                    return;
                }

                _notifStoryboard = null;

                if (!open)
                {
                    NotificationLayer.Visibility = Visibility.Collapsed;
                    NotificationSlide.X = NotificationPaneWidth;
                    NotificationScrim.Opacity = 0;
                }
            };

            sb.Begin();
        }

        private void NotificationScrim_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_notifOpen)
            {
                CloseNotifications();
                e.Handled = true;
            }
        }

        // ==================== 来通知时的提醒动画 ====================

        /// <summary>
        /// 面板上的 beacon 弹一下 + 光环扩散；右下角按钮同样闪一下。
        /// 用外层 BeaconPulseScale / BtnBeaconPulseScale 做脉冲，和待机呼吸的内层缩放互不打架。
        /// </summary>
        private void PulseBeacon()
        {
            var sb = new Storyboard();

            NotifAddPulse(sb, BeaconPulseScale, 1.22, 90);
            NotifAddPulse(sb, BtnBeaconPulseScale, 1.28, 90);

            NotifAddRipple(sb, BeaconRipple, BeaconRippleScale, 2.4, 760, 2);
            NotifAddRipple(sb, BtnBeaconRipple, BtnBeaconRippleScale, 2.2, 700, 2);

            sb.Begin();
        }

        private static void NotifAddPulse(Storyboard sb, ScaleTransform target, double peak, double upMs)
        {
            foreach (var property in new[] { "ScaleX", "ScaleY" })
            {
                var animation = new DoubleAnimationUsingKeyFrames();

                animation.KeyFrames.Add(new LinearDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = 1.0
                });

                animation.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(upMs)),
                    Value = peak,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });

                // 回落的慢一点，像被“弹”回来
                animation.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(upMs * 3 + 260)),
                    Value = 1.0,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                });

                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                sb.Children.Add(animation);
            }
        }

        private static void NotifAddRipple(
            Storyboard sb,
            Ellipse ring,
            ScaleTransform scale,
            double spread,
            double cycleMs,
            int cycles)
        {
            var opacity = new DoubleAnimationUsingKeyFrames();
            opacity.KeyFrames.Add(new LinearDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = 0.0
            });

            foreach (var property in new[] { "ScaleX", "ScaleY" })
            {
                var grow = new DoubleAnimationUsingKeyFrames();
                grow.KeyFrames.Add(new LinearDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = 1.0
                });

                for (var i = 0; i < cycles; i++)
                {
                    var start = cycleMs * 0.18 + cycleMs * i;
                    var end = cycleMs * (i + 1);

                    opacity.KeyFrames.Add(new EasingDoubleKeyFrame
                    {
                        KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(start)),
                        Value = 0.85,
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                    opacity.KeyFrames.Add(new EasingDoubleKeyFrame
                    {
                        KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(end)),
                        Value = 0.0,
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                    });

                    grow.KeyFrames.Add(new EasingDoubleKeyFrame
                    {
                        KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(end)),
                        Value = spread,
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });

                    if (i < cycles - 1)
                    {
                        // 下一轮重新从 1 开始（瞬间归位，透明度此时已经是 0，看不见跳变）
                        var reset = TimeSpan.FromMilliseconds(end + 20);
                        grow.KeyFrames.Add(new LinearDoubleKeyFrame
                        {
                            KeyTime = KeyTime.FromTimeSpan(reset),
                            Value = 1.0
                        });
                    }
                }

                Storyboard.SetTarget(grow, scale);
                Storyboard.SetTargetProperty(grow, property);
                sb.Children.Add(grow);
            }

            opacity.KeyFrames.Add(new LinearDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(cycleMs * cycles + 40)),
                Value = 0.0
            });

            Storyboard.SetTarget(opacity, ring);
            Storyboard.SetTargetProperty(opacity, "Opacity");
            sb.Children.Add(opacity);
        }

        // ==================== 数据 ====================

        private async Task WarmUpNotificationListenerAsync()
        {
            // 提前拿权限并订阅：这样 pane 没开的时候来通知也能闪按钮
            await EnsureListenerAsync();
        }

        private Task<bool> EnsureListenerAsync()
        {
            if (_notifListener != null)
            {
                return Task.FromResult(true);
            }

            // 启动预热和第一次打开面板可能同时走到这里：共用同一个授权/订阅任务。
            // 任务完成但没成功（例如用户拒绝权限）时下次调用会重新尝试，不把失败永久缓存。
            if (_notifListenerInitTask == null || _notifListenerInitTask.IsCompleted)
            {
                _notifListenerInitTask = EnsureListenerCoreAsync();
            }

            return _notifListenerInitTask;
        }

        private async Task<bool> EnsureListenerCoreAsync()
        {
            try
            {
                if (!ApiInformation.IsTypePresent(
                        "Windows.UI.Notifications.Management.UserNotificationListener"))
                {
                    Diag.Log("NotificationListener: 系统没有 UserNotificationListener");
                    return false;
                }

                var listener = UserNotificationListener.Current;
                var access = await listener.RequestAccessAsync();
                Diag.Log("NotificationListener: access=" + access);

                if (access != UserNotificationListenerAccessStatus.Allowed)
                {
                    return false;
                }

                _notifListener = listener;
                _notifListener.NotificationChanged += OnNotificationChanged;
                return true;
            }
            catch (Exception ex)
            {
                Diag.LogException("NotificationListener.Ensure", ex);
                return false;
            }
        }

        private void OnNotificationChanged(
            UserNotificationListener sender,
            UserNotificationChangedEventArgs args)
        {
            // 这个回调来自后台线程，所有 UI 操作都要转回 UI 线程
            var ignore = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    // Clear all 的滑出动画正在播放：先记下来，等清空完成后再补一次刷新。
                    if (_notifClearing)
                    {
                        _notifRefreshAfterClear = true;
                        return;
                    }

                    Diag.Log("NotificationListener: changed");

                    if (!_notifOpen)
                    {
                        PulseBeacon();
                    }

                    await RefreshNotificationsAsync();
                }
                catch (Exception ex)
                {
                    Diag.LogException("NotificationListener.Changed", ex);
                }
            });
        }

        private Task LoadNotificationsAsync()
        {
            return QueueNotificationsRefreshAsync(true);
        }

        private Task RefreshNotificationsAsync()
        {
            return QueueNotificationsRefreshAsync(false);
        }

        /// <summary>
        /// 通知拉取只允许一个在途：关闭动画/加载/通知事件/清空同时来时会合并到串行循环，
        /// 后来的请求只会置一个“再刷一次”标记，不会并发清空同一个列表。
        /// 所有调用都发生在 UI 线程（事件回调已通过 Dispatcher 转回 UI）。
        /// </summary>
        private Task QueueNotificationsRefreshAsync(bool initialLoad)
        {
            _notifRefreshRequested = true;
            if (initialLoad)
            {
                _notifRefreshInitialPending = true;
            }

            if (_notifRefreshRunning)
            {
                return _notifRefreshTask;
            }

            _notifRefreshRunning = true;
            _notifRefreshTask = RunNotificationsRefreshLoopAsync();
            return _notifRefreshTask;
        }

        private async Task RunNotificationsRefreshLoopAsync()
        {
            try
            {
                while (_notifRefreshRequested)
                {
                    _notifRefreshRequested = false;
                    var initialLoad = _notifRefreshInitialPending;
                    _notifRefreshInitialPending = false;

                    try
                    {
                        await RefreshNotificationsCoreAsync(initialLoad);
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("Notification.Refresh", ex);
                    }
                }
            }
            finally
            {
                _notifRefreshRunning = false;
            }
        }

        private async Task RefreshNotificationsCoreAsync(bool initialLoad)
        {
            var previous = new HashSet<uint>(_shownNotifIds);
            if (initialLoad)
            {
                _notifEntries.Clear();
            }

            var ok = await EnsureListenerAsync();

            if (!ok)
            {
                // 没有权限/系统不支持时，每次进程只播种一次演示通知；
                // 之后用户点掉的示例不会被下一次打开重新加回来。
                if (!_notifDemoSeeded)
                {
                    _notifEntries.Clear();
                    SeedDemoNotifications();
                    _notifDemoSeeded = true;
                }

                RenderNotifications(initialLoad ? null : previous);
                return;
            }

            _notifDemoSeeded = false;
            var fresh = await PullFromListenerAsync();
            if (fresh == null)
            {
                // 拉取失败时保留旧列表；首次打开还没有旧列表就渲染空态。
                if (initialLoad && _notifEntries.Count == 0)
                {
                    RenderNotifications();
                }
                return;
            }

            _notifEntries.Clear();
            foreach (var entry in fresh)
            {
                if (entry == null)
                {
                    continue;
                }

                // 拉取期间用户可能刚点掉了某条：落地前再按“已忽略”过滤一次。
                if (entry.Id != 0 && _dismissedNotifIds.Contains(entry.Id))
                {
                    continue;
                }

                _notifEntries.Add(entry);
            }

            RenderNotifications(initialLoad ? null : previous);
        }

        private async Task<List<NotifEntry>> PullFromListenerAsync()
        {
            var fresh = new List<NotifEntry>();
            try
            {
                var list = await _notifListener.GetNotificationsAsync(NotificationKinds.Toast);
                Diag.Log("NotificationListener: toasts=" + (list == null ? -1 : list.Count));

                if (list == null)
                {
                    return fresh;
                }

                // 系统里已经不存在的 id 就不用再记“已忽略”了（不然集合只增不减）
                if (_dismissedNotifIds.Count > 0)
                {
                    var presentIds = new HashSet<uint>();
                    foreach (var userNotification in list)
                    {
                        presentIds.Add(userNotification.Id);
                    }

                    _dismissedNotifIds.RemoveWhere(id => !presentIds.Contains(id));
                }

                foreach (var userNotification in list)
                {
                    // 面板里点掉过的条目：系统那边还在（UWP 删不掉别的应用的），这里跳过
                    if (_dismissedNotifIds.Contains(userNotification.Id))
                    {
                        continue;
                    }

                    var entry = await ToEntryAsync(userNotification);
                    if (entry != null)
                    {
                        fresh.Add(entry);
                    }
                }

                return fresh;
            }
            catch (Exception ex)
            {
                Diag.LogException("NotificationListener.Pull", ex);
                return null;
            }
        }

        private async Task<NotifEntry> ToEntryAsync(UserNotification userNotification)
        {
            try
            {
                var entry = new NotifEntry
                {
                    Id = userNotification.Id,
                    TimeText = userNotification.CreationTime.LocalDateTime.ToString("HH:mm")
                };

                try
                {
                    var info = userNotification.AppInfo;
                    if (info != null)
                    {
                        entry.AppKey = info.AppUserModelId;

                        if (info.DisplayInfo != null)
                        {
                            entry.AppName = info.DisplayInfo.DisplayName;

                            var cacheKey = entry.AppKey ?? entry.AppName;
                            if (!string.IsNullOrEmpty(cacheKey) && _appLogoCache.TryGetValue(cacheKey, out var cachedLogo))
                            {
                                entry.Logo = cachedLogo;
                            }
                            else
                            {
                                entry.Logo = await LoadAppLogoAsync(info.DisplayInfo);

                                if (!string.IsNullOrEmpty(cacheKey) && entry.Logo != null)
                                {
                                    _appLogoCache[cacheKey] = entry.Logo;
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // AppInfo 拿不到就算了，不影响显示
                }

                var visual = userNotification.Notification == null
                    ? null
                    : userNotification.Notification.Visual;

                var binding = visual == null
                    ? null
                    : visual.GetBinding(KnownNotificationBindings.ToastGeneric);

                var texts = binding == null ? null : binding.GetTextElements();

                if (texts != null && texts.Count > 0)
                {
                    entry.Title = texts[0] == null ? "" : (texts[0].Text ?? "");

                    if (texts.Count > 1)
                    {
                        var body = "";
                        for (var i = 1; i < texts.Count; i++)
                        {
                            var text = texts[i] == null ? null : texts[i].Text;
                            if (string.IsNullOrEmpty(text))
                            {
                                continue;
                            }

                            if (body.Length > 0)
                            {
                                body += "\n";
                            }

                            body += text;
                        }

                        entry.Body = body;
                    }
                }

                if (string.IsNullOrEmpty(entry.Title) && string.IsNullOrEmpty(entry.Body))
                {
                    entry.Title = string.IsNullOrEmpty(entry.AppName) ? "Notification" : entry.AppName;
                }

                if (entry.Title != null && entry.Title.Length > 96)
                {
                    entry.Title = entry.Title.Substring(0, 96) + "…";
                }

                return entry;
            }
            catch (Exception ex)
            {
                Diag.LogException("NotificationListener.Entry", ex);
                return null;
            }
        }

        /// <summary>
        /// 抓通知来源应用的 logo（实机分组标题上那个小图标）。
        ///
        /// 注意：不少应用（尤其是桌面应用转制的）logo 资源四周留了大片透明边，
        /// 原样塞进 Image 会显得小了一圈。所以这里把像素取出来，量出不透明区域的
        /// 包围盒再裁掉多余的透明边，让图形本身撑满显示的方框。
        /// </summary>
        private static async Task<ImageSource> LoadAppLogoAsync(AppDisplayInfo displayInfo)
        {
            try
            {
                if (displayInfo == null)
                {
                    return null;
                }

                // 有些来源（尤其桌面应用转制的通知）AppDisplayInfo 拿得到但 GetLogo 返回 null，
                // 直接 .OpenReadAsync() 会 NRE（用户报的 NotificationPane.cs:732）
                var logo = displayInfo.GetLogo(new Size(64, 64));
                if (logo == null)
                {
                    return null;
                }

                var stream = await logo.OpenReadAsync();
                if (stream == null)
                {
                    return null;
                }

                var decoder = await BitmapDecoder.CreateAsync(stream);

                var pixels = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                var data = pixels.DetachPixelData();
                var width = (int)decoder.PixelWidth;
                var height = (int)decoder.PixelHeight;

                var minX = width;
                var minY = height;
                var maxX = -1;
                var maxY = -1;

                for (var y = 0; y < height; y++)
                {
                    var row = y * width * 4;

                    for (var x = 0; x < width; x++)
                    {
                        if (data[row + x * 4 + 3] > 8)
                        {
                            if (x < minX) { minX = x; }
                            if (x > maxX) { maxX = x; }
                            if (y < minY) { minY = y; }
                            if (y > maxY) { maxY = y; }
                        }
                    }
                }

                if (maxX < minX || maxY < minY)
                {
                    // 整张图都是透明的，交给首字母兜底
                    return null;
                }

                var cropWidth = maxX - minX + 1;
                var cropHeight = maxY - minY + 1;

                if (cropWidth == width && cropHeight == height)
                {
                    // 本来就没有透明边，省掉重建
                    var direct = new BitmapImage();
                    await direct.SetSourceAsync(stream);
                    return direct;
                }

                var cropped = new byte[cropWidth * cropHeight * 4];

                for (var y = 0; y < cropHeight; y++)
                {
                    System.Buffer.BlockCopy(
                        data,
                        ((minY + y) * width + minX) * 4,
                        cropped,
                        y * cropWidth * 4,
                        cropWidth * 4);
                }

                var bitmap = new WriteableBitmap(cropWidth, cropHeight);

                using (var target = bitmap.PixelBuffer.AsStream())
                {
                    target.Write(cropped, 0, cropped.Length);
                }

                bitmap.Invalidate();
                return bitmap;
            }
            catch (Exception ex)
            {
                Diag.LogException("NotificationListener.Logo", ex);
                return null;
            }
        }

        /// <summary>拿不到通知权限时的兜底，版式按实机截图来（Repairing your maps 那张卡）。</summary>
        private void SeedDemoNotifications()
        {
            _notifEntries.Add(new NotifEntry
            {
                AppName = "Maps",
                Title = "Repairing your maps",
                Body = "Something went wrong, but we'll have them working again soon.",
                TimeText = "11:08"
            });

            _notifEntries.Add(new NotifEntry
            {
                AppName = "Cortana",
                Title = "Good morning",
                Body = "Here's your day at a glance.",
                TimeText = "08:12"
            });
        }

        // ==================== 渲染 ====================

        /// <param name="previousIds">
        /// 上一次渲染时显示过的通知 id。传了就只给“新来的”那张卡片做从右侧滑入的动画
        /// （分组标题不动，用户明确说过 logo 和名字不用加动画）；传 null 表示整体重排，不做动画。
        /// </param>
        private void RenderNotifications(HashSet<uint> previousIds = null)
        {
            NotificationItems.Children.Clear();
            _notifCardViews.Clear();
            _cardByEntry.Clear();
            _headerByKey.Clear();

            var newCards = previousIds == null ? null : new List<FrameworkElement>();

            // 按来源应用归类：同一个应用的条目顺序保持不变，组的顺序按首次出现的顺序
            var order = new List<string>();
            var groups = new Dictionary<string, List<NotifEntry>>();

            foreach (var entry in _notifEntries)
            {
                var key = GroupKey(entry);

                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<NotifEntry>();
                    groups[key] = list;
                    order.Add(key);
                }

                list.Add(entry);
            }

            var first = true;

            foreach (var key in order)
            {
                var items = groups[key];

                var header = BuildGroupHeader(items[0], first);
                _headerByKey[key] = header;
                NotificationItems.Children.Add(header);
                first = false;

                foreach (var entry in items)
                {
                    var card = BuildNotificationCard(entry);
                    _notifCardViews.Add(card);
                    _cardByEntry[entry] = card;
                    NotificationItems.Children.Add(card);

                    if (newCards != null && !previousIds.Contains(entry.Id))
                    {
                        newCards.Add(card);
                    }
                }
            }

            _shownNotifIds.Clear();
            foreach (var entry in _notifEntries)
            {
                _shownNotifIds.Add(entry.Id);
            }

            var empty = _notifEntries.Count == 0;
            NotificationEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            NotificationScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            NotificationClearAllBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

            UpdateBtnBeaconState(!empty);

            if (newCards != null && newCards.Count > 0 && !_suppressCardAnim)
            {
                PlayCardSlideIn(newCards);
            }
        }

        /// <summary>
        /// 新通知的卡片从 pane 右侧外面滑进来（只有卡片本体动，标题行不动）。
        /// 卡片是被 ScrollViewer 裁掉的，所以起始位置直接放到 pane 宽度之外也看不见。
        /// </summary>
        private void PlayCardSlideIn(List<FrameworkElement> cards)
        {
            if (!_notifOpen)
            {
                return;
            }

            var sb = new Storyboard();

            for (var i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                var transform = new TranslateTransform { X = NotificationPaneWidth };
                card.RenderTransform = transform;
                card.Opacity = 0;

                // 多张一起进来时错开一点，像一串卡片依次滑入
                var begin = TimeSpan.FromMilliseconds(i * 45);

                var move = new DoubleAnimation
                {
                    From = NotificationPaneWidth,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(320)),
                    BeginTime = begin,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                Storyboard.SetTarget(move, transform);
                Storyboard.SetTargetProperty(move, "X");
                sb.Children.Add(move);

                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    BeginTime = begin,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                Storyboard.SetTarget(fade, card);
                Storyboard.SetTargetProperty(fade, "Opacity");
                sb.Children.Add(fade);
            }

            sb.Begin();
        }

        /// <summary>Clear all：所有卡片一起向右滑出 pane 并淡掉，播完再真正清空数据。</summary>
        private async Task SlideOutCardsAsync()
        {
            if (_notifCardViews.Count == 0)
            {
                return;
            }

            var sb = new Storyboard();
            var totalMs = 240;

            for (var i = 0; i < _notifCardViews.Count; i++)
            {
                var card = _notifCardViews[i];
                var transform = card.RenderTransform as TranslateTransform;
                if (transform == null)
                {
                    transform = new TranslateTransform();
                    card.RenderTransform = transform;
                }

                var begin = TimeSpan.FromMilliseconds(i * 30);
                totalMs = Math.Max(totalMs, i * 30 + 260);

                var move = new DoubleAnimation
                {
                    To = NotificationPaneWidth,
                    Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                    BeginTime = begin,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };

                Storyboard.SetTarget(move, transform);
                Storyboard.SetTargetProperty(move, "X");
                sb.Children.Add(move);

                var fade = new DoubleAnimation
                {
                    To = 0.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    BeginTime = begin,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };

                Storyboard.SetTarget(fade, card);
                Storyboard.SetTargetProperty(fade, "Opacity");
                sb.Children.Add(fade);
            }

            sb.Begin();
            await Task.Delay(totalMs + 40);
        }

        /// <summary>
        /// 点「logo + 应用名」那一行 → 唤起这条通知的来源应用（和系统里点通知来源的行为一致，
        /// 但不会移除这条通知）。只认 AUMID：分组键可能是应用名（拿不到 AUMID 时的兜底），
        /// 那种情况没有可启动的入口，直接忽略。
        /// </summary>
        private async Task LaunchNotificationSourceAsync(string aumid)
        {
            if (string.IsNullOrEmpty(aumid))
            {
                return;
            }

            try
            {
                var appEntry = await FindAppListEntryAsync(aumid);
                if (appEntry == null)
                {
                    Diag.Log("NotifLaunch: entry not found " + aumid);
                    return;
                }

                var ok = await appEntry.LaunchAsync();
                Diag.Log("NotifLaunch " + aumid + " ok=" + ok);
            }
            catch (Exception ex)
            {
                Diag.LogException("NotifLaunch " + aumid, ex);
            }
        }

        /// <summary>
        /// 点通知本体 → 把这一条从面板里移除（向右滑出 + 淡出，和 Clear all 同款动画），
        /// 这一组删空了连标题行一起移除，然后重算空列表状态。
        ///
        /// 注意：UWP 删不掉“别的应用”的系统通知——ToastNotificationHistory.Remove 的
        /// applicationId 要求是本包（“This app must be part of the same app package as the
        /// app making this remove request”），所以只处理面板里的这一份。
        /// </summary>
        private async Task RemoveNotificationAsync(NotifEntry entry, FrameworkElement card)
        {
            if (entry == null || card == null || _notifClearing)
            {
                return;
            }

            if (!_notifEntries.Remove(entry))
            {
                return;
            }

            var key = GroupKey(entry);
            _cardByEntry.Remove(entry);
            _notifCardViews.Remove(card);
            _shownNotifIds.Remove(entry.Id);

            // demo 条目的 Id 是 0，没有系统通知可对应，不记进“已忽略”
            if (entry.Id != 0)
            {
                _dismissedNotifIds.Add(entry.Id);
            }

            // 先播滑出动画，播完再把元素从视觉树里摘掉
            await SlideOutCardAsync(card);
            NotificationItems.Children.Remove(card);

            // 这一组还有没有别的条目？没有就顺手把「logo + 应用名」标题行也淡掉
            var groupStillHasItems = false;
            foreach (var other in _notifEntries)
            {
                if (GroupKey(other) == key)
                {
                    groupStillHasItems = true;
                    break;
                }
            }

            if (!groupStillHasItems && _headerByKey.TryGetValue(key, out var header))
            {
                _headerByKey.Remove(key);
                AnimateOpacity(header, 0.0, 140);
                await Task.Delay(170);
                NotificationItems.Children.Remove(header);
            }

            UpdateEmptyState();
        }

        /// <summary>单张卡片向右滑出并淡掉（Clear all 动画的单条版本）。</summary>
        private async Task SlideOutCardAsync(FrameworkElement card)
        {
            var transform = card.RenderTransform as TranslateTransform;
            if (transform == null)
            {
                transform = new TranslateTransform();
                card.RenderTransform = transform;
            }

            var sb = new Storyboard();

            var move = new DoubleAnimation
            {
                To = NotificationPaneWidth,
                Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(move, transform);
            Storyboard.SetTargetProperty(move, "X");
            sb.Children.Add(move);

            var fade = new DoubleAnimation
            {
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            Storyboard.SetTarget(fade, card);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);

            sb.Begin();
            await Task.Delay(270);
        }

        /// <summary>按当前列表重算「空列表提示 / 列表 / Clear all」的可见性，并更新按钮环状态。</summary>
        private void UpdateEmptyState()
        {
            var empty = _notifEntries.Count == 0;
            NotificationEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            NotificationScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            NotificationClearAllBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            UpdateBtnBeaconState(!empty);
        }

        /// <summary>从三句占位文字里随机挑一句换上（每次打开面板调一次）。</summary>
        private void PickEmptyStateGreeting()
        {
            NotificationEmptyText.Text = EmptyStateGreetings[EmptyStateRandom.Next(EmptyStateGreetings.Length)];
        }

        private static string GroupKey(NotifEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.AppKey))
            {
                return entry.AppKey;
            }

            if (!string.IsNullOrEmpty(entry.AppName))
            {
                return entry.AppName;
            }

            return "notification";
        }

        /// <summary>
        /// 分组标题：应用 logo + 应用名，标明下面这些通知来自哪个应用（实机截图里
        /// “Screenshots / Cellular” 那两行就是它，不是固定按钮）。
        /// </summary>
        private FrameworkElement BuildGroupHeader(NotifEntry sample, bool first)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                // 实机里这行是水平居中的（和上面的 beacon 对齐）
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, first ? 0 : 24, 0, 10)
            };

            // 图标和旁边的应用名一样高（字号 15），所以给 16 DIP 的方框；
            // logo 已经裁过透明边，图形会撑满这个方框。
            const double IconSize = 16.0;

            if (sample.Logo != null)
            {
                panel.Children.Add(new Image
                {
                    Source = sample.Logo,
                    Width = IconSize,
                    Height = IconSize,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            // 兜底：logo 解析失败就干脆不显示图标，只留应用名（不留占位、不画假图标）

            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(sample.AppName) ? "Notification" : sample.AppName,
                FontSize = 15,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 250, 250, 250)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            });

            // 整行可点（透明背景才吃得到命中测试）：hover 给一层很淡的白，
            // 单击唤起这条通知的来源应用。
            panel.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            panel.PointerEntered += (s, e) =>
                panel.Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
            panel.PointerExited += (s, e) =>
                panel.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

            var aumid = sample.AppKey;
            panel.Tapped += (s, e) =>
            {
                e.Handled = true;
                _ = LaunchNotificationSourceAsync(aumid);
            };

            return panel;
        }

        /// <summary>
        /// 右下角按钮的两种状态（和实机一致）：
        /// 没有未读通知 = 细灰黑环；有未读通知 = 蓝色环 + 脉冲/涟漪（脉冲由 PulseBeacon 触发）。
        /// 两个环叠在一起做 200ms 交叉淡入淡出，避免直接改 Stroke 造成闪烁。
        /// </summary>
        private void UpdateBtnBeaconState(bool hasUnread)
        {
            AnimateOpacity(BtnBeaconRingIdle, hasUnread ? 0.0 : 1.0);
            AnimateOpacity(BtnBeaconRingActive, hasUnread ? 1.0 : 0.0);

            // 没有通知时按钮保持静止（不呼吸）
            if (hasUnread)
            {
                StartBtnBeaconIdle();
            }
            else
            {
                StopBtnBeaconIdle();
            }
        }

        private static void AnimateOpacity(UIElement target, double to)
        {
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };

            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(animation);
            sb.Begin();
        }

        private FrameworkElement BuildNotificationCard(NotifEntry entry)
        {
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 57, 57, 57)),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 2)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });

            var texts = new StackPanel();

            var title = new TextBlock
            {
                Text = entry.Title ?? "",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                TextWrapping = TextWrapping.Wrap
            };
            texts.Children.Add(title);

            var body = new TextBlock
            {
                Text = entry.Body ?? "",
                FontSize = 15,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 230, 230, 230)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                MaxLines = 2,
                Visibility = string.IsNullOrEmpty(entry.Body)
                    ? Visibility.Collapsed
                    : Visibility.Visible
            };
            texts.Children.Add(body);

            var time = new TextBlock
            {
                Text = entry.TimeText ?? "",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)),
                Margin = new Thickness(0, 6, 0, 0)
            };
            texts.Children.Add(time);

            Grid.SetColumn(texts, 0);
            grid.Children.Add(texts);

            border.Child = grid;

            // 点正文 = 把这条通知从面板里移除（系统里点 toast 是唤起应用 +
            // 该通知从操作中心消失；UWP 删不掉别人包的通知，这里只做面板内移除）
            border.Tapped += (s, e) =>
            {
                e.Handled = true;
                _ = RemoveNotificationAsync(entry, border);
            };

            return border;
        }

        // ==================== 按钮 ====================

        private async void NotificationClearAll_Click(object sender, RoutedEventArgs e)
        {
            if (_notifClearing)
            {
                return;
            }

            _notifClearing = true;

            try
            {
                // 先让卡片向右滑出，动画播完再真正清空
                await SlideOutCardsAsync();

                if (_notifListener != null)
                {
                    // 注意：这个 API 是同步的 void，不是 Async 版本
                    _notifListener.ClearNotifications();

                    // 清空后立刻再拉一次，把系统里还在的条目（比如刚又来的）显示出来
                    await RefreshNotificationsAsync();
                }
                else
                {
                    _notifEntries.Clear();
                    RenderNotifications();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("NotificationClearAll", ex);
                _notifEntries.Clear();
                RenderNotifications();
            }
            finally
            {
                _notifClearing = false;
                // ClearNotifications() 触发的 changed 事件可能在滑出动画期间到达并被暂存，
                // 这里补一次刷新，避免清空后列表一直显示旧条目。
                if (_notifRefreshAfterClear)
                {
                    _notifRefreshAfterClear = false;
                    _ = RefreshNotificationsAsync();
                }
            }
        }

    }
}
