using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Foundation;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
using Windows.Security.Credentials;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace ComposableShell
{
    // 控制中心（Andromeda 的 Action Center / Control Center）：视觉与交互的布局部分。
    // 版式来源见 MainPage.xaml 里 ControlCenterLayer 的注释；本文件只负责开关动画、瓦片开关状态、
    // 两条滑块的值与指针拖动。真正的系统功能（Wi-Fi/蓝牙/亮度等）后面再补。
    public sealed partial class MainPage
    {
        // 强调蓝（实机开启瓦片/滑块填充/旋钮采到的颜色 (0,120,217)）
        private static readonly Color CcAccentColor = Color.FromArgb(0xFF, 0x00, 0x78, 0xD7);

        // 关闭瓦片底色：白 14%（实机 (171,172,167) 压在 (157,158,153) 面板上）
        private static readonly Color CcTileOffColor = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);

        private bool _ccOpen;
        private bool _ccAnimating;

        // Action Center（控制中心）pane 的设计宽度 x = 380，对应 MainPage.xaml 里
        // ControlCenterContent.Width="380"（117.xaml: ControlCenterMaxWidth=380）。
        private const double ActionCenterPaneWidth = 380.0;

        // 抓手拖动状态
        private bool _ccDragging;
        private double _ccDragStartY;
        private double _ccDragBaseY;

        // 两条滑块的值（0..1）。初值照实机截图：亮度约 50%，音量在最左
        private double _ccBrightness = 0.50;
        private double _ccVolume = 0.0;

        // 当前正在拖的滑块（null / CcBrightnessSlider / CcVolumeSlider）
        private Grid _ccDraggingSlider;

        // ---- Wi-Fi 瓦片（真开关 + 图标/文字变形动画） ----
        private Radio _ccWifiRadio;
        private bool _ccWifiOn;
        private bool _ccWifiConnecting;
        private bool _ccWifiInitialized;
        private Storyboard _ccWifiStoryboard;
        // 每次开 Wi-Fi 都领一个号；旧的“等连上”循环发现号变了就自己退出
        private int _ccWifiConnectPollToken;

        // ---- 蓝牙瓦片（真开关，无过渡动画） ----
        private Radio _ccBtRadio;
        private bool _ccBtOn;
        private bool _ccBtInitialized;

        // ==================== 开关 ====================

        private void StatusBar_Tapped(object sender, TappedRoutedEventArgs e)
        {
            ToggleControlCenter();
            e.Handled = true;
        }

        private void ToggleControlCenter()
        {
            if (_ccOpen)
            {
                CloseControlCenter();
            }
            else
            {
                OpenControlCenter();
            }
        }

        private void OpenControlCenter()
        {
            if (_ccOpen || _ccAnimating)
            {
                return;
            }

            // 三个面板互斥
            if (_paneOpen)
            {
                ClosePane();
            }

            if (_notifOpen)
            {
                CloseNotifications();
            }

            CloseMenu();

            // 面板宽度 = 窗口右半屏（实机 Andromeda 就是右半屏 542 DIP / 1084 DIP）
            UpdateControlCenterPaneWidth();

            _ccOpen = true;
            ControlCenterLayer.Visibility = Visibility.Visible;
            // 展开时对一下热点真实状态（系统里别处改过热点时跟上）
            SyncHotspotState();
            // 展开时读一次系统主音量，让滑块和真实音量一致
            _ = SyncSystemVolumeAsync();
            // 展开时读一次系统亮度（读不到就不动滑块，兜底）
            _ = SyncSystemBrightnessAsync();
            // 右上角状态区切成详细信息（sim / 网络 / 电量百分比 / 日期）
            SetStatusDetailVisible(true);

            double h = GetControlCenterHeight();

            ControlCenterSlide.Y = -h;
            ControlCenterScrim.Opacity = 0;

            AnimateControlCenter(true);
        }

        private void CloseControlCenter()
        {
            if (!_ccOpen || _ccAnimating)
            {
                return;
            }

            CloseWifiPage();
            CloseFocusPage();
            _ccOpen = false;
            AnimateControlCenter(false);
        }

        private void AnimateControlCenter(bool open)
        {
            _ccAnimating = true;

            double h = GetControlCenterHeight();

            var duration = open ? 250 : 180;
            var ease = new ExponentialEase
            {
                Exponent = open ? 4 : 6,
                EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn
            };

            var slide = new DoubleAnimation
            {
                To = open ? 0 : -h,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(slide, ControlCenterSlide);
            Storyboard.SetTargetProperty(slide, "Y");

            var fade = new DoubleAnimation
            {
                To = open ? 1 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, ControlCenterScrim);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(slide);
            sb.Children.Add(fade);

            sb.Completed += (s, e) =>
            {
                _ccAnimating = false;

                if (!open)
                {
                    ControlCenterLayer.Visibility = Visibility.Collapsed;
                    ControlCenterSlide.Y = -h;
                    ControlCenterScrim.Opacity = 0;
                    SetStatusDetailVisible(false);
                }
            };

            sb.Begin();
        }

        private double GetControlCenterHeight()
        {
            double h = ControlCenterPane.ActualHeight;
            if (h <= 0)
            {
                h = PageRoot.ActualHeight;
            }
            if (h <= 0)
            {
                h = Window.Current.Bounds.Height;
            }
            return h;
        }

        // ==================== 抓手拖动 ====================

        // 按住底部抓手往上拖，面板跟着上移；松手时面板抬过一半高度就直接收回去，
        // 没到一半就弹回原位（遮罩透明度跟着拖动距离淡出/淡入）。
        private void ControlCenterGripper_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!_ccOpen || _ccAnimating)
            {
                return;
            }

            _ccDragging = true;
            // 用没被 Transform 的 ControlCenterLayer 当参考系；拿 ControlCenterPane 自己的坐标会随面板一起动，
            // 拖动时就会和面板位移互相追着跑，表现成上下抖动
            _ccDragStartY = e.GetCurrentPoint(ControlCenterLayer).Position.Y;
            _ccDragBaseY = ControlCenterSlide.Y;
            ControlCenterGripper.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void ControlCenterGripper_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_ccDragging)
            {
                return;
            }

            double h = GetControlCenterHeight();
            double y = _ccDragBaseY + (e.GetCurrentPoint(ControlCenterLayer).Position.Y - _ccDragStartY);

            // 只能往上抬，最多抬出整个面板高度
            y = Math.Max(-h, Math.Min(0, y));
            ControlCenterSlide.Y = y;
            ControlCenterScrim.Opacity = Math.Max(0, 1 + y / h);

            e.Handled = true;
        }

        private void ControlCenterGripper_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_ccDragging)
            {
                return;
            }

            _ccDragging = false;
            ControlCenterGripper.ReleasePointerCapture(e.Pointer);
            FinishControlCenterDrag();
            e.Handled = true;
        }

        private void ControlCenterGripper_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!_ccDragging)
            {
                return;
            }

            _ccDragging = false;
            FinishControlCenterDrag();
        }

        private void FinishControlCenterDrag()
        {
            double h = GetControlCenterHeight();

            if (h > 0 && -ControlCenterSlide.Y >= h / 2.0)
            {
                // 到了屏幕上方 1/2 处：顺势收回去
                _ccOpen = false;
                AnimateControlCenter(false);
            }
            else
            {
                SnapBackControlCenter();
            }
        }

        // 没到一半：弹回原位（Y=0、遮罩恢复不透明）
        private void SnapBackControlCenter()
        {
            _ccAnimating = true;

            var ease = new ExponentialEase
            {
                Exponent = 4,
                EasingMode = EasingMode.EaseOut
            };
            var duration = new Duration(TimeSpan.FromMilliseconds(220));

            var slide = new DoubleAnimation
            {
                To = 0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(slide, ControlCenterSlide);
            Storyboard.SetTargetProperty(slide, "Y");

            var fade = new DoubleAnimation
            {
                To = 1,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, ControlCenterScrim);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(slide);
            sb.Children.Add(fade);

            sb.Completed += (s, e) =>
            {
                _ccAnimating = false;
                ControlCenterSlide.Y = 0;
                ControlCenterScrim.Opacity = 1;
            };

            sb.Begin();
        }

        private void ControlCenterScrim_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_ccOpen)
            {
                CloseControlCenter();
                e.Handled = true;
            }
        }

        // 面板宽度跟着窗口走：窗口宽度 ≤ x 时占满整个应用窗口，更宽时保持右半屏；
        // 半屏或全屏后面板比 380 窄时，由 XAML 里的 Viewbox 把内容等比缩小。
        private void UpdateControlCenterPaneWidth()
        {
            double w = PageRoot.ActualWidth;
            if (w <= 0)
            {
                w = Window.Current.Bounds.Width;
            }

            if (w <= 0)
            {
                ControlCenterPane.Width = ActionCenterPaneWidth;
            }
            else if (w <= ActionCenterPaneWidth)
            {
                ControlCenterPane.Width = w;
            }
            else
            {
                ControlCenterPane.Width = w / 2.0;
            }
        }

        // ==================== 瓦片 ====================

        // 开关类瓦片：点一下在「强调蓝（开）/ 白 14%（关）」之间切。
        private void CcToggleTile_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null)
            {
                return;
            }

            if (ReferenceEquals(btn, CcFocusTile))
            {
                // 专注助手是三态（Off / Priority only / Alarms only），图标点击按 0→1→2→0 循环
                CycleFocusAssist();
                return;
            }

            bool on = (btn.Tag as string) == "1";
            SetCcToggleState(btn, !on);
        }

        private static void SetCcToggleState(Button btn, bool on)
        {
            btn.Tag = on ? "1" : "0";
            btn.Background = new SolidColorBrush(on ? CcAccentColor : CcTileOffColor);
        }

        // 启动器类瓦片（VPN/屏幕裁剪/所有设置/相机/连接）：按瓦片分派到对应系统应用/URI
        private async void CcLaunchTile_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null)
            {
                return;
            }

            try
            {
                if (btn == CcSettingsTile)
                {
                    // 所有设置：直接唤起系统设置首页
                    await TryLaunchUriAsync("ms-settings:");
                }
                else if (btn == CcCameraTile)
                {
                    // 相机：直接启动相机应用（不是调用 API）
                    await TryLaunchUriAsync("microsoft.windows.camera:");
                }
                else if (btn == CcScreenClipTile)
                {
                    // 屏幕裁剪：系统截图浮层
                    await TryLaunchUriAsync("ms-screenclip:");
                }
                else if (btn == CcVpnTile)
                {
                    // VPN：打开系统设置的 VPN 页
                    await TryLaunchUriAsync("ms-settings:network-vpn");
                }
                else if (btn == CcConnectTile)
                {
                    // 投影（Connect）：先 Andromeda 的 Connect 应用，再本机 Win11 的「无线显示器」
                    await LaunchConnectAppAsync();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("CcLaunchTile_Click", ex);
            }
        }

        // ==================== 投影（Connect）瓦片 ====================
        // Andromeda 的 Connect 应用 = Microsoft.Windows.DevicesFlowHost_cw5n1h2txyewy（显示名 "Connect"，
        // 注册协议 ms-settings-connectabledevices: / ms-settings-displays-topology:）。
        // 本机 Win11 没有这个应用，退而启动本机「无线显示器」= Microsoft.PPIProjection（协议 ms-projection:）。
        // 两个都没有就什么都不做。

        private async Task LaunchConnectAppAsync()
        {
            if (IsPackageInstalled("Microsoft.Windows.DevicesFlowHost_cw5n1h2txyewy"))
            {
                if (await TryLaunchUriAsync("ms-settings-connectabledevices:"))
                {
                    Diag.Log("Connect: Andromeda Connect app launched");
                    return;
                }

                if (await TryLaunchUriAsync("ms-settings-displays-topology:projection"))
                {
                    Diag.Log("Connect: Andromeda Connect app launched (topology)");
                    return;
                }
            }

            if (IsPackageInstalled("Microsoft.PPIProjection_cw5n1h2txyewy"))
            {
                if (await TryLaunchUriAsync("ms-projection:"))
                {
                    Diag.Log("Connect: Win11 Wireless Display launched");
                    return;
                }
            }

            Diag.Log("Connect: no handler");
        }

        private static bool IsPackageInstalled(string packageFamilyName)
        {
            try
            {
                var pm = new Windows.Management.Deployment.PackageManager();
                foreach (var p in pm.FindPackagesForUser(string.Empty, packageFamilyName))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("IsPackageInstalled " + packageFamilyName, ex);
            }

            return false;
        }

        // ==================== 蜂窝瓦片 ====================
        // 走系统蜂窝无线电（RadioKind.MobileBroadband）的真开关；没有蜂窝硬件时点了不动（不做假开关）。

        private Radio _ccCellularRadio;
        private bool _ccCellularOn;
        private bool _ccCellularInitialized;

        private async Task InitCellularAsync()
        {
            if (_ccCellularInitialized)
            {
                return;
            }
            _ccCellularInitialized = true;

            try
            {
                RadioAccessStatus access = await Radio.RequestAccessAsync();
                if (access != RadioAccessStatus.Allowed)
                {
                    Diag.Log("Cellular: RequestAccessAsync=" + access);
                    return;
                }

                var radios = await Radio.GetRadiosAsync();
                foreach (var r in radios)
                {
                    if (r.Kind == RadioKind.MobileBroadband)
                    {
                        _ccCellularRadio = r;
                        break;
                    }
                }

                if (_ccCellularRadio == null)
                {
                    Diag.Log("Cellular: no mobile broadband radio");
                    return;
                }

                _ccCellularRadio.StateChanged += CellularRadio_StateChanged;
                _ccCellularOn = _ccCellularRadio.State == RadioState.On;
                ApplyCellularVisual(_ccCellularOn);
                Diag.Log("Cellular: init on=" + _ccCellularOn);
            }
            catch (Exception ex)
            {
                Diag.LogException("InitCellularAsync", ex);
            }
        }

        private async void CellularRadio_StateChanged(Radio sender, object args)
        {
            try
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    bool on = sender.State == RadioState.On;
                    if (on == _ccCellularOn)
                    {
                        return;
                    }

                    _ccCellularOn = on;
                    ApplyCellularVisual(on);
                });
            }
            catch (Exception ex)
            {
                Diag.LogException("CellularRadio_StateChanged", ex);
            }
        }

        private async void CcCellularTile_Click(object sender, RoutedEventArgs e)
        {
            if (_ccCellularRadio == null)
            {
                Diag.Log("Cellular: click ignored (no radio)");
                return;
            }

            bool target = !_ccCellularOn;

            try
            {
                RadioAccessStatus status = await _ccCellularRadio.SetStateAsync(
                    target ? RadioState.On : RadioState.Off);
                Diag.Log("Cellular: SetState " + (target ? "On" : "Off") + " -> " + status);

                _ccCellularOn = status == RadioAccessStatus.Allowed
                    ? target
                    : _ccCellularRadio.State == RadioState.On;
                ApplyCellularVisual(_ccCellularOn);
            }
            catch (Exception ex)
            {
                Diag.LogException("CcCellularTile_Click", ex);
                _ccCellularOn = _ccCellularRadio.State == RadioState.On;
                ApplyCellularVisual(_ccCellularOn);
            }
        }

        private void ApplyCellularVisual(bool on)
        {
            CcCellularTile.Tag = on ? "1" : "0";
            CcCellularTile.Background = new SolidColorBrush(on ? CcAccentColor : CcTileOffColor);
        }

        // ==================== 移动热点瓦片 ====================
        // 走系统共享 API（NetworkOperatorTetheringManager），需要 manifest 的 wiFiControl 能力（已有）。

        private NetworkOperatorTetheringManager _ccTethering;
        private bool _ccHotspotOn;
        private bool _ccHotspotBusy;

        private void InitHotspot()
        {
            // 启动时可能还没有联网、或网卡尚未就绪：这里只做一次尽力同步。
            // 真正的“能不能用”在每次展开控制中心和点击瓦片时都会重新判断，
            // 不会把启动时的“没有网络”永久记成“不可用”。
            SyncHotspotState();
        }

        // 按当前网络重新解析一个热点管理器。无网络/无能力/异常时返回 false，
        // 并把瓦片置为关闭。不缓存 profile：Wi-Fi 与以太网切换后，旧的 profile
        // 已经不再代表当前可用的互联网链路。
        private bool EnsureHotspotManager()
        {
            try
            {
                ConnectionProfile profile = NetworkInformation.GetInternetConnectionProfile();
                if (profile == null)
                {
                    _ccTethering = null;
                    _ccHotspotOn = false;
                    ApplyHotspotVisual(false);
                    Diag.Log("Hotspot: no internet connection profile");
                    return false;
                }

                TetheringCapability cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
                if (cap != TetheringCapability.Enabled)
                {
                    _ccTethering = null;
                    _ccHotspotOn = false;
                    ApplyHotspotVisual(false);
                    Diag.Log("Hotspot: capability=" + cap);
                    return false;
                }

                _ccTethering = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                return true;
            }
            catch (Exception ex)
            {
                _ccTethering = null;
                _ccHotspotOn = false;
                ApplyHotspotVisual(false);
                Diag.LogException("EnsureHotspotManager", ex);
                return false;
            }
        }

        // 每次展开控制中心时对一下热点的真实状态（TetheringOperationalStateChanged 事件不存在，只能这样同步）
        private void SyncHotspotState()
        {
            if (_ccHotspotBusy)
            {
                return;
            }

            try
            {
                if (!EnsureHotspotManager())
                {
                    return;
                }

                bool on = _ccTethering.TetheringOperationalState == TetheringOperationalState.On;
                _ccHotspotOn = on;
                ApplyHotspotVisual(on);
                Diag.Log("Hotspot: sync on=" + on);
            }
            catch (Exception ex)
            {
                // 状态读取失败也不能把异常抛回 OpenControlCenter，否则控制中心不会展开。
                _ccTethering = null;
                _ccHotspotOn = false;
                ApplyHotspotVisual(false);
                Diag.LogException("SyncHotspotState", ex);
            }
        }

        private async void CcHotspotTile_Click(object sender, RoutedEventArgs e)
        {
            if (_ccHotspotBusy)
            {
                return;
            }

            if (!EnsureHotspotManager())
            {
                Diag.Log("Hotspot: click ignored (no tethering manager)");
                return;
            }

            var manager = _ccTethering;
            bool target = !_ccHotspotOn;
            _ccHotspotBusy = true;

            try
            {
                NetworkOperatorTetheringOperationResult result = target
                    ? await manager.StartTetheringAsync()
                    : await manager.StopTetheringAsync();
                Diag.Log("Hotspot: " + (target ? "Start" : "Stop") + " -> " + result.Status
                    + " " + result.AdditionalErrorMessage);

                _ccHotspotOn = manager.TetheringOperationalState == TetheringOperationalState.On;
                ApplyHotspotVisual(_ccHotspotOn);
            }
            catch (Exception ex)
            {
                Diag.LogException("CcHotspotTile_Click", ex);
                try
                {
                    _ccHotspotOn = manager.TetheringOperationalState == TetheringOperationalState.On;
                }
                catch (Exception readEx)
                {
                    Diag.LogException("CcHotspotTile_Click.ReadState", readEx);
                    _ccHotspotOn = false;
                }
                ApplyHotspotVisual(_ccHotspotOn);
            }
            finally
            {
                _ccHotspotBusy = false;
            }
        }

        private void ApplyHotspotVisual(bool on)
        {
            CcHotspotTile.Tag = on ? "1" : "0";
            CcHotspotTile.Background = new SolidColorBrush(on ? CcAccentColor : CcTileOffColor);
        }

        // SplitButtons 的文字区：点文字等于点它左边那个开关瓦片（高级页面以后再做）
        private async void CcWifiText_Click(object sender, RoutedEventArgs e)
        {
            await OpenWifiPageAsync();
        }

        // ==================== Wi-Fi 瓦片 ====================
        // 行为照 Andromeda 实机：
        //  - 开但没连上 → 状态字 "Available"；连上 → 显示 SSID；关 → "Off"；正在连 → "Connecting"
        //  - 点一下：底色立刻在蓝/灰之间切；瓦片里的图标先隐去、渐变成 On/Off 文字、1.5 秒后再变回图标
        //    （关键帧来自 QuickActions/QuickToggleButton.xaml 的 Check/UncheckStoryboard，总时长 2 秒）
        //  - 真开关用 Windows.Devices.Radios.Radio（manifest 里声明了 radios 能力）

        private async Task InitWifiAsync()
        {
            if (_ccWifiInitialized)
            {
                return;
            }
            _ccWifiInitialized = true;

            try
            {
                // 首次会弹系统授权框（允许此应用控制无线收发器）
                RadioAccessStatus access = await Radio.RequestAccessAsync();
                Diag.Log("Wifi: RequestAccessAsync=" + access);

                if (access != RadioAccessStatus.Allowed)
                {
                    return;
                }

                var radios = await Radio.GetRadiosAsync();
                foreach (var r in radios)
                {
                    if (r.Kind == RadioKind.WiFi)
                    {
                        _ccWifiRadio = r;
                        break;
                    }
                }

                if (_ccWifiRadio == null)
                {
                    Diag.Log("Wifi: no WiFi radio found");
                    return;
                }

                _ccWifiRadio.StateChanged += WifiRadio_StateChanged;
                NetworkInformation.NetworkStatusChanged += NetworkInformation_NetworkStatusChanged;

                _ccWifiOn = _ccWifiRadio.State == RadioState.On;
                ApplyWifiVisual(_ccWifiOn, false);
                Diag.Log("Wifi: init on=" + _ccWifiOn + " status=" + GetWifiStatusText());
            }
            catch (Exception ex)
            {
                Diag.LogException("InitWifiAsync", ex);
            }
        }

        // 别处（设置应用、硬件开关）改了无线网卡状态时跟着同步
        private async void WifiRadio_StateChanged(Radio sender, object args)
        {
            try
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    bool on = sender.State == RadioState.On;
                    if (on == _ccWifiOn)
                    {
                        return;
                    }

                    _ccWifiOn = on;
                    _ccWifiConnecting = false;
                    ApplyWifiVisual(on, false);

                    if (_ccWifiPageOpen)
                    {
                        _ = RefreshWifiListAsync();
                    }
                });
            }
            catch (Exception ex)
            {
                Diag.LogException("WifiRadio_StateChanged", ex);
            }
        }

        private async void NetworkInformation_NetworkStatusChanged(object sender)
        {
            try
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (!_ccWifiConnecting)
                    {
                        UpdateWifiStatusText();
                    }
                });
            }
            catch (Exception ex)
            {
                Diag.LogException("NetworkStatusChanged", ex);
            }
        }

        private async void CcWifiTile_Click(object sender, RoutedEventArgs e)
        {
            await ToggleWifiAsync();
        }

        private async Task ToggleWifiAsync()
        {
            bool target = !_ccWifiOn;

            // 视觉先动（实机就是点下去立刻切色 + 跑变形动画）
            _ccWifiOn = target;
            _ccWifiConnecting = target;
            ApplyWifiVisual(target, true);

            if (_ccWifiRadio == null)
            {
                _ccWifiConnecting = false;
                UpdateWifiStatusText();
                return;
            }

            try
            {
                RadioAccessStatus status = await _ccWifiRadio.SetStateAsync(
                    target ? RadioState.On : RadioState.Off);
                Diag.Log("Wifi: SetState " + (target ? "On" : "Off") + " -> " + status);

                if (_ccWifiPageOpen)
                {
                    _ = RefreshWifiListAsync();
                }

                if (status != RadioAccessStatus.Allowed)
                {
                    // 没权限：退回原状态
                    _ccWifiOn = !target;
                    _ccWifiConnecting = false;
                    ApplyWifiVisual(_ccWifiOn, false);
                    return;
                }

                if (target)
                {
                    // 打开后等它连上（最多约 12 秒），期间显示 Connecting
                    _ = WaitWifiConnectedAsync();
                }
                else
                {
                    _ccWifiConnecting = false;
                    UpdateWifiStatusText();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("ToggleWifiAsync", ex);
                _ccWifiOn = !target;
                _ccWifiConnecting = false;
                ApplyWifiVisual(_ccWifiOn, false);
            }
        }

        private async Task WaitWifiConnectedAsync()
        {
            int token = ++_ccWifiConnectPollToken;

            try
            {
                for (int i = 0; i < 24; i++)
                {
                    await Task.Delay(500);

                    if (token != _ccWifiConnectPollToken || !_ccWifiOn)
                    {
                        return;
                    }

                    if (GetConnectedWlanProfile() != null)
                    {
                        break;
                    }
                }

                if (token == _ccWifiConnectPollToken && _ccWifiOn)
                {
                    _ccWifiConnecting = false;
                    UpdateWifiStatusText();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("WaitWifiConnectedAsync", ex);
            }
        }

        // 底色 + 动画 + 状态字一起刷
        private void ApplyWifiVisual(bool on, bool animate)
        {
            CcWifiTile.Tag = on ? "1" : "0";
            CcWifiTile.Background = new SolidColorBrush(on ? CcAccentColor : CcTileOffColor);

            if (animate)
            {
                PlayWifiMorphAnimation(on);
            }
            else
            {
                StopWifiMorphAnimation();
            }

            UpdateWifiStatusText();
            SyncWifiToggle();
        }

        private void UpdateWifiStatusText()
        {
            if (CcWifiStatusText == null)
            {
                return;
            }

            CcWifiStatusText.Text = GetWifiStatusText();
        }

        private string GetWifiStatusText()
        {
            if (!_ccWifiOn)
            {
                return "Off";
            }

            if (_ccWifiConnecting)
            {
                return "Connecting";
            }

            ConnectionProfile profile = GetConnectedWlanProfile();
            if (profile != null)
            {
                // 已连接但没有互联网（实机 ss4：No Internet, secured）→ 瓦片上写 "No Internet"
                if (profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.InternetAccess)
                {
                    return "No Internet";
                }

                string ssid = null;
                try
                {
                    if (profile.WlanConnectionProfileDetails != null)
                    {
                        ssid = profile.WlanConnectionProfileDetails.GetConnectedSsid();
                    }
                }
                catch (Exception ex)
                {
                    Diag.LogException("GetConnectedSsid", ex);
                }

                if (string.IsNullOrEmpty(ssid))
                {
                    ssid = profile.ProfileName;
                }

                return string.IsNullOrEmpty(ssid) ? "Connected" : ssid;
            }

            return "Available";
        }

        private static ConnectionProfile GetConnectedWlanProfile()
        {
            try
            {
                var profiles = NetworkInformation.GetConnectionProfiles();
                foreach (var p in profiles)
                {
                    if (p.IsWlanConnectionProfile &&
                        p.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None)
                    {
                        return p;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("GetConnectedWlanProfile", ex);
            }

            return null;
        }

        // 图标 → On/Off 文字 → 图标，关键帧照 QuickToggleButton.xaml
        private void PlayWifiMorphAnimation(bool toOn)
        {
            StopWifiMorphAnimation();

            var sb = new Storyboard();

            var icon = new DoubleAnimationUsingKeyFrames();
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = 0
            });
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.833)),
                Value = 0
            });
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2)),
                Value = 1
            });
            Storyboard.SetTarget(icon, CcWifiIcon);
            Storyboard.SetTargetProperty(icon, "Opacity");
            sb.Children.Add(icon);

            var text = new DoubleAnimationUsingKeyFrames();
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = 0
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.083)),
                Value = 1
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.5)),
                Value = 1
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.833)),
                Value = 0
            });
            Storyboard.SetTarget(text, toOn ? CcWifiOnText : CcWifiOffText);
            Storyboard.SetTargetProperty(text, "Opacity");
            sb.Children.Add(text);

            // 另一个文字保持隐藏
            (toOn ? CcWifiOffText : CcWifiOnText).Opacity = 0;

            sb.Completed += (s, e) =>
            {
                if (_ccWifiStoryboard == sb)
                {
                    _ccWifiStoryboard = null;
                }
                CcWifiIcon.Opacity = 1;
                CcWifiOnText.Opacity = 0;
                CcWifiOffText.Opacity = 0;
            };

            _ccWifiStoryboard = sb;
            sb.Begin();
        }

        private void StopWifiMorphAnimation()
        {
            if (_ccWifiStoryboard != null)
            {
                _ccWifiStoryboard.Stop();
                _ccWifiStoryboard = null;
            }

            CcWifiIcon.Opacity = 1;
            CcWifiOnText.Opacity = 0;
            CcWifiOffText.Opacity = 0;
        }

        // ==================== 蓝牙瓦片 ====================
        // 只做真开关：点一下调系统蓝牙无线电的 On/Off，底色跟着切（实机蓝牙瓦片没有变形动画）

        private async Task InitBluetoothAsync()
        {
            if (_ccBtInitialized)
            {
                return;
            }
            _ccBtInitialized = true;

            try
            {
                RadioAccessStatus access = await Radio.RequestAccessAsync();
                Diag.Log("Bt: RequestAccessAsync=" + access);

                if (access != RadioAccessStatus.Allowed)
                {
                    return;
                }

                var radios = await Radio.GetRadiosAsync();
                foreach (var r in radios)
                {
                    if (r.Kind == RadioKind.Bluetooth)
                    {
                        _ccBtRadio = r;
                        break;
                    }
                }

                if (_ccBtRadio == null)
                {
                    Diag.Log("Bt: no Bluetooth radio found");
                    return;
                }

                _ccBtRadio.StateChanged += BluetoothRadio_StateChanged;

                _ccBtOn = _ccBtRadio.State == RadioState.On;
                ApplyBluetoothVisual(_ccBtOn);
                Diag.Log("Bt: init on=" + _ccBtOn);
            }
            catch (Exception ex)
            {
                Diag.LogException("InitBluetoothAsync", ex);
            }
        }

        // 别处（设置应用、硬件开关）改了蓝牙状态时跟着同步
        private async void BluetoothRadio_StateChanged(Radio sender, object args)
        {
            try
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    bool on = sender.State == RadioState.On;
                    if (on == _ccBtOn)
                    {
                        return;
                    }

                    _ccBtOn = on;
                    ApplyBluetoothVisual(on);
                });
            }
            catch (Exception ex)
            {
                Diag.LogException("BluetoothRadio_StateChanged", ex);
            }
        }

        private async void CcBluetoothTile_Click(object sender, RoutedEventArgs e)
        {
            await ToggleBluetoothAsync();
        }

        private async Task ToggleBluetoothAsync()
        {
            bool target = !_ccBtOn;

            // 底色先跟着点下去切
            _ccBtOn = target;
            ApplyBluetoothVisual(target);

            if (_ccBtRadio == null)
            {
                return;
            }

            try
            {
                RadioAccessStatus status = await _ccBtRadio.SetStateAsync(
                    target ? RadioState.On : RadioState.Off);
                Diag.Log("Bt: SetState " + (target ? "On" : "Off") + " -> " + status);

                if (status != RadioAccessStatus.Allowed)
                {
                    // 没权限：退回原状态
                    _ccBtOn = !target;
                    ApplyBluetoothVisual(_ccBtOn);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("ToggleBluetoothAsync", ex);
                _ccBtOn = !target;
                ApplyBluetoothVisual(_ccBtOn);
            }
        }

        private void ApplyBluetoothVisual(bool on)
        {
            CcBluetoothTile.Tag = on ? "1" : "0";
            CcBluetoothTile.Background = new SolidColorBrush(on ? CcAccentColor : CcTileOffColor);
        }

        private void CcFocusText_Click(object sender, RoutedEventArgs e)
        {
            OpenFocusPage();
        }

        // ==================== Play on（音频输出设备下拉） ====================

        // 列出可用的声音播放设备（Windows 10 Mobile 的 "Play on: ∨" 下拉）。
        // UWP 没有切换系统默认输出设备的 API，所以这里只列出设备，不打勾、点选也不切换。
        private async void CcPlayOn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var devices = await DeviceInformation.FindAllAsync(DeviceClass.AudioRender);

                var flyout = new MenuFlyout();

                // 深色菜单（控制中心是深色面板；系统若是浅色主题，菜单会变白）
                var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
                presenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, ElementTheme.Dark));
                flyout.MenuFlyoutPresenterStyle = presenterStyle;

                foreach (var d in devices)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = string.IsNullOrEmpty(d.Name) ? d.Id : d.Name
                    };

                    flyout.Items.Add(item);
                }

                if (flyout.Items.Count == 0)
                {
                    flyout.Items.Add(new MenuFlyoutItem
                    {
                        Text = "No audio devices",
                        IsEnabled = false
                    });
                }

                flyout.ShowAt(CcPlayOnButton);
            }
            catch (Exception ex)
            {
                Diag.LogException("CcPlayOn_Click", ex);
            }
        }

        // ==================== 滑块 ====================

        private void CcSlider_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            LayoutCcSliders();
        }

        private void LayoutCcSliders()
        {
            LayoutCcSlider(CcBrightnessSlider, CcBrightnessFill, CcBrightnessKnobX, _ccBrightness);
            LayoutCcSlider(CcVolumeSlider, CcVolumeFill, CcVolumeKnobX, _ccVolume);
        }

        private static void LayoutCcSlider(Grid track, Border fill, TranslateTransform knobX, double value)
        {
            if (track == null || fill == null || knobX == null)
            {
                return;
            }

            double w = track.ActualWidth;
            if (w <= 0)
            {
                return;
            }

            double v = Math.Max(0.0, Math.Min(1.0, value));
            double pos = v * w;

            fill.Width = pos;
            knobX.X = pos - 4.0; // 旋钮 8 宽，让它中心落在 pos 上
        }

        private void CcSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var slider = sender as Grid;
            if (slider == null)
            {
                return;
            }

            _ccDraggingSlider = slider;
            slider.CapturePointer(e.Pointer);
            UpdateCcSliderFromPointer(slider, e);
            e.Handled = true;
        }

        private void CcSlider_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            var slider = sender as Grid;
            if (slider == null || !ReferenceEquals(_ccDraggingSlider, slider))
            {
                return;
            }

            UpdateCcSliderFromPointer(slider, e);
            e.Handled = true;
        }

        private void CcSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            var slider = sender as Grid;
            if (slider == null)
            {
                return;
            }

            slider.ReleasePointerCapture(e.Pointer);
            _ccDraggingSlider = null;
            if (ReferenceEquals(slider, CcBrightnessSlider))
            {
                _ = SystemBrightness.CommitAsync();
            }

            e.Handled = true;
        }

        private void CcSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (ReferenceEquals(_ccDraggingSlider, sender as Grid))
            {
                _ccDraggingSlider = null;
            }
        }

        private void UpdateCcSliderFromPointer(Grid slider, PointerRoutedEventArgs e)
        {
            double w = slider.ActualWidth;
            if (w <= 0)
            {
                return;
            }

            Point p = e.GetCurrentPoint(slider).Position;
            double v = Math.Max(0.0, Math.Min(1.0, p.X / w));

            if (ReferenceEquals(slider, CcBrightnessSlider))
            {
                _ccBrightness = v;
                SystemBrightness.SetLevel(v);
            }
            else
            {
                _ccVolume = v;
                QueueSystemVolume(v);
            }

            LayoutCcSliders();
        }

        // ---- 系统主音量（ActivateAudioInterfaceAsync → IAudioEndpointVolume，见 SystemVolume.cs） ----

        private bool _ccSysVolumeInit;
        private bool _ccVolumeApplying;
        private double _ccVolumePending;
        private bool _ccMuted;
        private bool _ccMuteApplying;

        // 静音状态 → 喇叭图标：正常 E767，静音 E74F（用户指定）
        private void ApplyVolumeMuteVisual()
        {
            if (CcVolumeIcon != null)
            {
                CcVolumeIcon.Text = _ccMuted ? "\uE74F" : "\uE767";
            }
        }

        // 点喇叭图标：切换系统静音（系统静音 + 图标换成 E74F；再点恢复 E767）
        private void CcVolumeIcon_Tapped(object sender, TappedRoutedEventArgs e)
        {
            _ = ToggleMuteAsync();
        }

        private async Task ToggleMuteAsync()
        {
            if (_ccMuteApplying)
            {
                return;
            }

            _ccMuteApplying = true;
            try
            {
                bool target = !_ccMuted;
                await SystemVolume.SetMuteAsync(target);
                _ccMuted = target;
                ApplyVolumeMuteVisual();
            }
            catch (Exception ex)
            {
                Diag.LogException("ToggleMuteAsync", ex);
            }
            finally
            {
                _ccMuteApplying = false;
            }
        }

        // 展开控制中心时：注册外部音量变化回调 + 读一次真实音量/静音状态
        private async Task SyncSystemVolumeAsync()
        {
            try
            {
                if (!_ccSysVolumeInit)
                {
                    _ccSysVolumeInit = true;
                    await SystemVolume.SubscribeAsync(OnSystemVolumeChanged);
                }

                double v = await SystemVolume.GetVolumeAsync();
                bool m = await SystemVolume.GetMuteAsync();
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    _ccMuted = m;
                    ApplyVolumeMuteVisual();
                    if (!ReferenceEquals(_ccDraggingSlider, CcVolumeSlider))
                    {
                        _ccVolume = v;
                        LayoutCcSliders();
                    }
                });
            }
            catch (Exception ex)
            {
                _ccSysVolumeInit = false;
                SystemVolume.Reset();
                Diag.LogException("SyncSystemVolumeAsync", ex);
            }
        }

        // 展开控制中心时：读一次系统亮度（公开 API 读不到就保持滑块原值，兜底不做任何事）
        private Task SyncSystemBrightnessAsync()
        {
            try
            {
                SystemBrightness.Initialize();
                double b = SystemBrightness.TryGetCurrentLevel();
                Diag.Log("Brightness: current=" + b.ToString("0.###"));
                if (b >= 0.0 && !ReferenceEquals(_ccDraggingSlider, CcBrightnessSlider))
                {
                    _ccBrightness = b;
                    LayoutCcSliders();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("SyncSystemBrightnessAsync", ex);
            }

            return Task.CompletedTask;
        }

        // 音量/静音被外部改动（音量键、其他应用、系统 UI）时回调；回调在后台线程
        private void OnSystemVolumeChanged()
        {
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    bool m = await SystemVolume.GetMuteAsync();
                    _ccMuted = m;
                    ApplyVolumeMuteVisual();

                    if (ReferenceEquals(_ccDraggingSlider, CcVolumeSlider))
                    {
                        return;
                    }

                    double v = await SystemVolume.GetVolumeAsync();
                    _ccVolume = v;
                    LayoutCcSliders();
                }
                catch (Exception ex)
                {
                    Diag.LogException("OnSystemVolumeChanged", ex);
                }
            });
        }

        // 拖动时把值写进系统主音量：串行化，保证最后写入的是最新值
        private void QueueSystemVolume(double v)
        {
            _ccVolumePending = v;
            if (_ccVolumeApplying)
            {
                return;
            }

            _ccVolumeApplying = true;
            _ = FlushSystemVolumeAsync();
        }

        private async Task FlushSystemVolumeAsync()
        {
            try
            {
                while (true)
                {
                    double v = _ccVolumePending;
                    await SystemVolume.SetVolumeAsync(v);
                    if (Math.Abs(_ccVolumePending - v) < 0.0001)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("FlushSystemVolumeAsync", ex);
            }
            finally
            {
                _ccVolumeApplying = false;
            }
        }

        // ==================== Wi-Fi 列表页 ====================
        // 082.xaml ControlCenterWiFiL2Page 的简化复刻（实机截图 others\wifi2\ss1..ss5，4 px/DIP）：
        //   - 头部：返回箭头 + "Wi-Fi" 标题 + 开关（普通 ToggleSwitch，Toggled 走 ToggleWifiAsync）
        //   - 列表：Windows.Devices.WiFi.WiFiAdapter 扫描到的网络；已连接的排最前，其余按信号
        //   - 未选中：图标 + 名称 + 副标题（"Secured" / "Open" / "Connected, secured" / "No Internet, secured"）
        //   - 选中：整块变蓝（强调蓝 60% = #990078D7，保留亚克力透底），展开区按状态切换：
        //       Select    → "Connect automatically" 复选框 + "Connect" 按钮
        //       Password  → "Enter the network security key" + 白底密码框 + Next / Cancel（ss1/ss2）
        //       Checking  → ProgressRing + "Checking network requirements" + Cancel（ss3）
        //       Connected → "Properties" 链接 + "Disconnect" 按钮（ss4/ss5）
        //   实机 360 DIP 宽：选中块左右各 42、块内左 48 / 右 10 / 底 14；按钮高 32、直角、白 20% 底。
        // 注意：WiFiAdapter 需要 manifest 里的 wiFiControl 受限能力（已加）。

        private static readonly Color CcWifiSelectedColor = Color.FromArgb(0x99, 0x00, 0x78, 0xD7);   // 强调蓝 60%
        private static readonly Color CcWifiButtonOverlay = Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);  // 白 20%
        private static readonly Color CcWifiSubtleColor = Color.FromArgb(0xFF, 0xB9, 0xB9, 0xB9);
        private static readonly Color CcWifiSubtleOnBlue = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);   // 蓝块上的副标题：白 60%

        private enum CcWifiState
        {
            Select,
            Password,
            Checking,
            Connected
        }

        private bool _ccWifiPageOpen;
        private WiFiAdapter _ccWifiAdapter;
        private bool _ccWifiScanning;
        private string _ccWifiSelectedSsid;
        private readonly List<CcWifiItem> _ccWifiItems = new List<CcWifiItem>();

        private sealed class CcWifiItem
        {
            public WiFiAvailableNetwork Network;
            public string Ssid;
            public StackPanel Container;    // 整块（选中变蓝）
            public Button RowButton;        // 头部行（图标 + 名称 + 副标题），点它选中/取消
            public StackPanel Expand;       // 展开区
            public TextBlock Subtitle;
            public CheckBox AutoConnect;
            public Button Connect;
            public PasswordBox PasswordBox;
            public TextBlock PasswordHint;
            public Button NextButton;
            public Button CancelButton;
            public Button CheckingCancelButton;
            public Button DisconnectButton;
            public ProgressBar Progress;
            public TextBlock SelectHint;
            public StackPanel SelectPanel;
            public StackPanel PasswordPanel;
            public StackPanel CheckingPanel;
            public StackPanel ConnectedPanel;
            public CcWifiState State = CcWifiState.Select;
            public bool Connected;
            public bool HasInternet;
            public bool Busy;
            public bool Cancelled;
            public string Error;
        }

        private async Task OpenWifiPageAsync()
        {
            if (_ccWifiPageOpen)
            {
                return;
            }

            CloseFocusPage();   // 二级页互斥

            _ccWifiPageOpen = true;
            ControlCenterContent.Visibility = Visibility.Collapsed;
            ControlCenterWifiPage.Visibility = Visibility.Visible;

            SyncWifiToggle();
            await RefreshWifiListAsync();
        }

        private void CcWifiBack_Click(object sender, RoutedEventArgs e)
        {
            CloseWifiPage();
            UpdateWifiStatusText();
        }

        private void CloseWifiPage()
        {
            if (!_ccWifiPageOpen)
            {
                return;
            }

            _ccWifiPageOpen = false;
            _ccWifiSelectedSsid = null;
            _ccWifiItems.Clear();
            CcWifiListPanel.Children.Clear();
            ControlCenterWifiPage.Visibility = Visibility.Collapsed;
            ControlCenterContent.Visibility = Visibility.Visible;
        }

        private void CcWifiToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_ccWifiPageOpen)
            {
                return;
            }

            // 程序里 SyncWifiToggle() 改 IsOn 时也会触发 Toggled，这里用 _ccWifiOn 挡住
            if (CcWifiToggle.IsOn == _ccWifiOn)
            {
                return;
            }

            _ = ToggleWifiAsync();
        }

        private void SyncWifiToggle()
        {
            if (CcWifiToggle == null)
            {
                return;
            }

            if (CcWifiToggle.IsOn != _ccWifiOn)
            {
                CcWifiToggle.IsOn = _ccWifiOn;
            }
        }

        private async Task RefreshWifiListAsync()
        {
            if (_ccWifiScanning)
            {
                return;
            }

            _ccWifiScanning = true;

            try
            {
                CcWifiListPanel.Children.Clear();
                _ccWifiItems.Clear();
                _ccWifiSelectedSsid = null;

                if (!_ccWifiOn)
                {
                    CcWifiListPanel.Children.Add(MakeWifiListMessage("Wi-Fi is off"));
                    return;
                }

                WiFiAccessStatus access = await WiFiAdapter.RequestAccessAsync();
                Diag.Log("WifiList: RequestAccessAsync=" + access);
                if (access != WiFiAccessStatus.Allowed)
                {
                    CcWifiListPanel.Children.Add(MakeWifiListMessage("No access to Wi-Fi"));
                    return;
                }

                var adapters = await WiFiAdapter.FindAllAdaptersAsync();
                if (adapters == null || adapters.Count == 0)
                {
                    Diag.Log("WifiList: no adapter");
                    CcWifiListPanel.Children.Add(MakeWifiListMessage("No Wi-Fi adapter"));
                    return;
                }

                _ccWifiAdapter = adapters[0];

                try
                {
                    await _ccWifiAdapter.ScanAsync();
                }
                catch (Exception ex)
                {
                    Diag.LogException("WifiList.ScanAsync", ex);
                }

                WiFiNetworkReport report = _ccWifiAdapter.NetworkReport;
                // 同一个 SSID 可能有多个 BSSID（2.4G/5G、多台 AP），AvailableNetworks 会各给一条；
                // 列表里只留信号最强的那条，否则连上之后同一个名字会显示两遍
                var bySsid = new Dictionary<string, WiFiAvailableNetwork>(StringComparer.OrdinalIgnoreCase);
                if (report != null && report.AvailableNetworks != null)
                {
                    foreach (WiFiAvailableNetwork n in report.AvailableNetworks)
                    {
                        if (n == null || string.IsNullOrEmpty(n.Ssid))
                        {
                            continue;
                        }

                        WiFiAvailableNetwork existing;
                        if (!bySsid.TryGetValue(n.Ssid, out existing) ||
                            n.NetworkRssiInDecibelMilliwatts > existing.NetworkRssiInDecibelMilliwatts)
                        {
                            bySsid[n.Ssid] = n;
                        }
                    }
                }

                var nets = new List<WiFiAvailableNetwork>(bySsid.Values);

                // 已连接的排最前，其余按信号强度（实机列表里已连的 TP-LINK_6DFB 就在第一行）
                string connectedSsid = GetConnectedWifiSsid();
                bool hasInternet = IsWifiInternetAvailable();
                nets.Sort((a, b) =>
                {
                    bool ac = connectedSsid != null && a.Ssid == connectedSsid;
                    bool bc = connectedSsid != null && b.Ssid == connectedSsid;
                    if (ac != bc)
                    {
                        return ac ? -1 : 1;
                    }

                    return b.NetworkRssiInDecibelMilliwatts.CompareTo(a.NetworkRssiInDecibelMilliwatts);
                });

                Diag.Log("WifiList: networks=" + nets.Count + " connected=" + (connectedSsid ?? "-") + " internet=" + hasInternet);

                if (nets.Count == 0)
                {
                    CcWifiListPanel.Children.Add(MakeWifiListMessage("No networks found"));
                    return;
                }

                foreach (WiFiAvailableNetwork n in nets)
                {
                    bool connected = connectedSsid != null && n.Ssid == connectedSsid;
                    CcWifiItem item = BuildWifiItem(n, connected, connected && hasInternet);
                    CcWifiListPanel.Children.Add(item.Container);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("RefreshWifiListAsync", ex);
            }
            finally
            {
                _ccWifiScanning = false;
            }
        }

        private TextBlock MakeWifiListMessage(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 15,
                Foreground = new SolidColorBrush(CcWifiSubtleColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 24, 0, 0)
            };
        }

        private CcWifiItem BuildWifiItem(WiFiAvailableNetwork net, bool connected, bool hasInternet)
        {
            var item = new CcWifiItem
            {
                Network = net,
                Ssid = net.Ssid,
                Connected = connected,
                HasInternet = hasInternet,
                State = CcWifiState.Select
            };

            // 整块容器：选中时整块（含展开区）变蓝
            var container = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Background = new SolidColorBrush(Colors.Transparent),
                Margin = new Thickness(30, 0, 30, 2)
            };
            item.Container = container;

            // 头部行（可点选）
            var rowButton = new Button
            {
                Style = (Style)Resources["CcTextButtonStyle"],
                Padding = new Thickness(0),
                Height = 64,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Colors.Transparent),
                Tag = item
            };
            rowButton.Click += CcWifiItem_Click;

            var row = new Grid
            {
                Height = 64
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new TextBlock
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 24,
                Foreground = new SolidColorBrush(Colors.White),
                Text = "\uE701",
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var texts = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };
            texts.Children.Add(new TextBlock
            {
                Text = net.Ssid,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            var subtitle = new TextBlock
            {
                Text = GetWifiSubtitle(item),
                FontSize = 13,
                Foreground = new SolidColorBrush(CcWifiSubtleColor),
                Margin = new Thickness(0, 2, 0, 0)
            };
            texts.Children.Add(subtitle);
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);

            rowButton.Content = row;
            container.Children.Add(rowButton);

            // 展开区（内容由 SetWifiItemState 按状态填）
            var expand = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(48, 4, 10, 14)
            };
            container.Children.Add(expand);

            item.RowButton = rowButton;
            item.Expand = expand;
            item.Subtitle = subtitle;

            // 展开区里的控件（跨状态复用，复选框勾选状态不丢）
            item.AutoConnect = new CheckBox
            {
                Content = "Connect automatically",
                IsChecked = true,
                RequestedTheme = ElementTheme.Dark,
                Foreground = new SolidColorBrush(Colors.White),
                FontSize = 15,
                MinWidth = 0,
                Padding = new Thickness(8, 0, 0, 0),
                Margin = new Thickness(0, 2, 0, 0)
            };

            item.Connect = MakeWifiActionButton("Connect", item, CcWifiConnect_Click);
            item.Connect.HorizontalAlignment = HorizontalAlignment.Right;
            item.Connect.Width = 129;
            item.Connect.Margin = new Thickness(0, 10, 0, 0);

            item.PasswordBox = new PasswordBox
            {
                Height = 33,
                MinHeight = 33,
                RequestedTheme = ElementTheme.Light,
                Background = new SolidColorBrush(Colors.White),
                Foreground = new SolidColorBrush(Colors.Black),
                BorderBrush = new SolidColorBrush(CcAccentColor),
                BorderThickness = new Thickness(2),
                FontSize = 15,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0, 5, 0, 0),
                PasswordRevealMode = PasswordRevealMode.Hidden,
                Tag = item,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            item.PasswordBox.PasswordChanged += CcWifiPassword_Changed;

            item.NextButton = MakeWifiActionButton("Next", item, CcWifiNext_Click);
            item.NextButton.IsEnabled = false;

            item.CancelButton = MakeWifiActionButton("Cancel", item, CcWifiCancel_Click);

            item.CheckingCancelButton = MakeWifiActionButton("Cancel", item, CcWifiCancel_Click);

            item.DisconnectButton = MakeWifiActionButton("Disconnect", item, CcWifiDisconnect_Click);

            // 实机 082.xaml 用的是 <ProgressBar IsIndeterminate="True" />（横排 5 个点，
            // 就是 Win8 以来那个加载动画），不是 ProgressRing。
            item.Progress = new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                MinHeight = 4,
                Foreground = new SolidColorBrush(Colors.White),
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 2, 0, 0),
                IsTabStop = false
            };

            _ccWifiItems.Add(item);
            return item;
        }

        private Button MakeWifiActionButton(string text, CcWifiItem item, RoutedEventHandler click)
        {
            var b = new Button
            {
                Content = text,
                Style = (Style)Resources["CcWifiActionButtonStyle"],
                Tag = item
            };

            if (click != null)
            {
                b.Click += click;
            }

            return b;
        }

        // 一行按钮：左 Next、右 Cancel / Disconnect，两列平分（中间 4 DIP 间隔）；
        // 只有右边按钮时它仍占右半列（和密码态的 Cancel 同宽，实机也是这个宽度）
        private static Grid MakeWifiButtonRow(Button left, Button right)
        {
            var row = new Grid
            {
                Margin = new Thickness(0, 12, 0, 0)
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (left != null)
            {
                Grid.SetColumn(left, 0);
                row.Children.Add(left);
            }

            if (right != null)
            {
                Grid.SetColumn(right, 2);
                row.Children.Add(right);
            }

            return row;
        }

        private static string GetWifiSubtitle(CcWifiItem item)
        {
            bool open = IsOpenNetwork(item.Network);

            if (item.Connected)
            {
                return (item.HasInternet ? "Connected" : "No Internet") + (open ? ", open" : ", secured");
            }

            return open ? "Open" : "Secured";
        }

        private static void UpdateWifiItemSubtitle(CcWifiItem item)
        {
            if (item?.Subtitle != null)
            {
                item.Subtitle.Text = GetWifiSubtitle(item);
            }
        }

        private void CcWifiItem_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as Button)?.Tag as CcWifiItem;
            if (item == null)
            {
                return;
            }

            SelectWifiItem(_ccWifiSelectedSsid == item.Ssid ? null : item);
        }

        private void SelectWifiItem(CcWifiItem target)
        {
            _ccWifiSelectedSsid = target?.Ssid;

            foreach (CcWifiItem it in _ccWifiItems)
            {
                bool selected = ReferenceEquals(it, target);
                it.Container.Background = new SolidColorBrush(selected ? CcWifiSelectedColor : Colors.Transparent);
                it.Expand.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                it.Subtitle.Foreground = new SolidColorBrush(selected ? CcWifiSubtleOnBlue : CcWifiSubtleColor);

                if (!selected)
                {
                    it.State = CcWifiState.Select;
                    it.Error = null;
                    it.Expand.Children.Clear();
                }
            }

            if (target != null)
            {
                target.Error = null;
                SetWifiItemState(target, target.Connected ? CcWifiState.Connected : CcWifiState.Select);
            }
        }

        private void SetWifiItemState(CcWifiItem item, CcWifiState state)
        {
            if (item == null)
            {
                return;
            }

            item.State = state;
            item.Expand.Children.Clear();
            item.Expand.Children.Add(GetWifiStateContent(item, state));

            if (state == CcWifiState.Password)
            {
                item.PasswordBox.Focus(FocusState.Programmatic);
            }
        }

        private StackPanel GetWifiStateContent(CcWifiItem item, CcWifiState state)
        {
            switch (state)
            {
                case CcWifiState.Password:
                    if (item.PasswordPanel == null)
                    {
                        var p = new StackPanel { Orientation = Orientation.Vertical };
                        item.PasswordHint = new TextBlock
                        {
                            FontSize = 15,
                            Foreground = new SolidColorBrush(Colors.White),
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 4, 0, 0)
                        };
                        p.Children.Add(item.PasswordHint);
                        p.Children.Add(item.PasswordBox);
                        p.Children.Add(MakeWifiButtonRow(item.NextButton, item.CancelButton));
                        item.PasswordPanel = p;
                    }

                    item.PasswordHint.Text = string.IsNullOrEmpty(item.Error)
                        ? "Enter the network security key"
                        : item.Error;
                    item.PasswordBox.Password = string.Empty;
                    item.NextButton.IsEnabled = false;
                    return item.PasswordPanel;

                case CcWifiState.Checking:
                    if (item.CheckingPanel == null)
                    {
                        var p = new StackPanel { Orientation = Orientation.Vertical };
                        p.Children.Add(item.Progress);
                        p.Children.Add(new TextBlock
                        {
                            Text = "Checking network requirements",
                            FontSize = 15,
                            Foreground = new SolidColorBrush(Colors.White),
                            Margin = new Thickness(0, 4, 0, 0)
                        });
                        p.Children.Add(MakeWifiButtonRow(null, item.CheckingCancelButton));
                        item.CheckingPanel = p;
                    }

                    item.Progress.IsIndeterminate = true;
                    return item.CheckingPanel;

                case CcWifiState.Connected:
                    if (item.ConnectedPanel == null)
                    {
                        var p = new StackPanel { Orientation = Orientation.Vertical };
                        p.Children.Add(MakeWifiPropertiesLink());
                        p.Children.Add(MakeWifiButtonRow(null, item.DisconnectButton));
                        item.ConnectedPanel = p;
                    }

                    return item.ConnectedPanel;

                default:
                    if (item.SelectPanel == null)
                    {
                        var p = new StackPanel { Orientation = Orientation.Vertical };
                        item.SelectHint = new TextBlock
                        {
                            FontSize = 15,
                            Foreground = new SolidColorBrush(Colors.White),
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, 4, 0, 0),
                            Visibility = Visibility.Collapsed
                        };
                        p.Children.Add(item.SelectHint);
                        p.Children.Add(item.AutoConnect);
                        p.Children.Add(item.Connect);
                        item.SelectPanel = p;
                    }

                    item.SelectHint.Text = item.Error ?? string.Empty;
                    item.SelectHint.Visibility = string.IsNullOrEmpty(item.Error)
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                    return item.SelectPanel;
            }
        }

        private FrameworkElement MakeWifiPropertiesLink()
        {
            var link = new TextBlock
            {
                Text = "Properties",
                FontSize = 15,
                Foreground = new SolidColorBrush(CcWifiSubtleOnBlue),
                TextDecorations = TextDecorations.Underline,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 透明底 Border 包一层，保证整块文字都能接收指针；鼠标悬停时文字变白高亮
            var host = new Border
            {
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 6, 0, 0),
                Child = link
            };
            host.PointerEntered += (s, e) => link.Foreground = new SolidColorBrush(Colors.White);
            host.PointerExited += (s, e) => link.Foreground = new SolidColorBrush(CcWifiSubtleOnBlue);
            host.Tapped += CcWifiProperties_Tapped;
            return host;
        }

        private async void CcWifiProperties_Tapped(object sender, TappedRoutedEventArgs e)
        {
            try
            {
                await Launcher.LaunchUriAsync(new Uri("ms-settings:network-wifi"));
            }
            catch (Exception ex)
            {
                Diag.LogException("CcWifiProperties_Tapped", ex);
            }
        }

        private void CcWifiPassword_Changed(object sender, RoutedEventArgs e)
        {
            var box = sender as PasswordBox;
            var item = box?.Tag as CcWifiItem;
            if (item?.NextButton == null)
            {
                return;
            }

            item.NextButton.IsEnabled = !string.IsNullOrEmpty(box.Password);
        }

        private async void CcWifiConnect_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as Button)?.Tag as CcWifiItem;
            if (item == null || _ccWifiAdapter == null || item.Busy)
            {
                return;
            }

            item.Error = null;

            if (!IsOpenNetwork(item.Network))
            {
                // 加密网络：先输入密码（实机 ss1/ss2）
                SetWifiItemState(item, CcWifiState.Password);
                return;
            }

            await ConnectWifiAsync(item, null);
        }

        private async void CcWifiNext_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as Button)?.Tag as CcWifiItem;
            if (item == null || _ccWifiAdapter == null || item.Busy)
            {
                return;
            }

            string password = item.PasswordBox?.Password ?? string.Empty;
            if (password.Length == 0)
            {
                return;
            }

            item.Error = null;
            await ConnectWifiAsync(item, password);
        }

        private void CcWifiCancel_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as Button)?.Tag as CcWifiItem;
            if (item == null)
            {
                return;
            }

            item.Cancelled = true;
            item.Error = null;
            SetWifiItemState(item, CcWifiState.Select);
        }

        private void CcWifiDisconnect_Click(object sender, RoutedEventArgs e)
        {
            var item = (sender as Button)?.Tag as CcWifiItem;
            if (item == null || _ccWifiAdapter == null)
            {
                return;
            }

            try
            {
                _ccWifiAdapter.Disconnect();
                Diag.Log("WifiList: Disconnect " + item.Ssid);
            }
            catch (Exception ex)
            {
                Diag.LogException("CcWifiDisconnect_Click", ex);
            }

            item.Connected = false;
            item.HasInternet = false;
            item.Error = null;
            UpdateWifiItemSubtitle(item);
            SetWifiItemState(item, CcWifiState.Select);
            UpdateWifiStatusText();
        }

        private async Task ConnectWifiAsync(CcWifiItem item, string password)
        {
            if (item == null || _ccWifiAdapter == null)
            {
                return;
            }

            item.Busy = true;
            item.Cancelled = false;
            SetWifiItemState(item, CcWifiState.Checking);

            try
            {
                bool auto = item.AutoConnect == null || item.AutoConnect.IsChecked == true;
                WiFiReconnectionKind kind = auto ? WiFiReconnectionKind.Automatic : WiFiReconnectionKind.Manual;

                WiFiConnectionResult result;
                if (password == null)
                {
                    result = await _ccWifiAdapter.ConnectAsync(item.Network, kind);
                }
                else
                {
                    result = await _ccWifiAdapter.ConnectAsync(
                        item.Network,
                        kind,
                        new PasswordCredential { Password = password });
                }

                Diag.Log("WifiList: ConnectAsync " + item.Ssid + " -> " + result.ConnectionStatus + " (pwd=" + (password != null) + ")");

                if (item.Cancelled)
                {
                    return;
                }

                if (result.ConnectionStatus == WiFiConnectionStatus.Success)
                {
                    item.Connected = true;
                    item.Error = null;
                    item.HasInternet = IsWifiInternetAvailable();

                    UpdateWifiItemSubtitle(item);
                    MoveWifiItemToTop(item);
                    UpdateWifiStatusText();
                    SetWifiItemState(item, CcWifiState.Connected);

                    if (!item.HasInternet)
                    {
                        // 刚连上时 DHCP 可能还没完成，后台再看几秒；拿到互联网就改成 "Connected, secured"
                        _ = UpgradeWifiInternetAsync(item);
                    }
                }
                else
                {
                    item.Connected = false;
                    item.Error = GetWifiConnectError(result.ConnectionStatus);
                    Diag.Log("WifiList: connect failed " + result.ConnectionStatus + " -> " + item.Error);
                    SetWifiItemState(item, password != null ? CcWifiState.Password : CcWifiState.Select);
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("ConnectWifiAsync", ex);
                item.Connected = false;
                item.Error = "Can't connect to this network.";

                if (!item.Cancelled)
                {
                    SetWifiItemState(item, password != null ? CcWifiState.Password : CcWifiState.Select);
                }
            }
            finally
            {
                item.Busy = false;
            }
        }

        private static string GetWifiConnectError(WiFiConnectionStatus status)
        {
            switch (status)
            {
                case WiFiConnectionStatus.InvalidCredential:
                    return "The network security key isn't correct. Try again.";
                case WiFiConnectionStatus.UnsupportedAuthenticationProtocol:
                    return "This network uses an unsupported authentication protocol.";
                case WiFiConnectionStatus.NetworkNotAvailable:
                case WiFiConnectionStatus.Timeout:
                    return "Can't connect to this network. Try again.";
                default:
                    return "Can't connect to this network.";
            }
        }

        private async Task UpgradeWifiInternetAsync(CcWifiItem item)
        {
            try
            {
                for (int i = 0; i < 15; i++)
                {
                    await Task.Delay(200);

                    if (!item.Connected)
                    {
                        return;
                    }

                    if (IsWifiInternetAvailable())
                    {
                        item.HasInternet = true;
                        UpdateWifiItemSubtitle(item);
                        UpdateWifiStatusText();
                        Diag.Log("WifiList: internet available for " + item.Ssid);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("UpgradeWifiInternetAsync", ex);
            }
        }

        private void MoveWifiItemToTop(CcWifiItem item)
        {
            if (item?.Container == null)
            {
                return;
            }

            int idx = CcWifiListPanel.Children.IndexOf(item.Container);
            if (idx > 0)
            {
                CcWifiListPanel.Children.Remove(item.Container);
                CcWifiListPanel.Children.Insert(0, item.Container);
            }

            if (idx >= 0 && _ccWifiItems.Remove(item))
            {
                _ccWifiItems.Insert(0, item);
            }
        }

        private static bool IsWifiInternetAvailable()
        {
            try
            {
                var profiles = NetworkInformation.GetConnectionProfiles();
                foreach (ConnectionProfile p in profiles)
                {
                    if (p.IsWlanConnectionProfile &&
                        p.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess)
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("IsWifiInternetAvailable", ex);
            }

            return false;
        }

        private static string GetConnectedWifiSsid()
        {
            try
            {
                var profiles = NetworkInformation.GetConnectionProfiles();
                foreach (ConnectionProfile p in profiles)
                {
                    if (!p.IsWlanConnectionProfile ||
                        p.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.None)
                    {
                        continue;
                    }

                    try
                    {
                        if (p.WlanConnectionProfileDetails != null)
                        {
                            string ssid = p.WlanConnectionProfileDetails.GetConnectedSsid();
                            if (!string.IsNullOrEmpty(ssid))
                            {
                                return ssid;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("GetConnectedSsid", ex);
                    }

                    if (!string.IsNullOrEmpty(p.ProfileName))
                    {
                        return p.ProfileName;
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("GetConnectedWifiSsid", ex);
            }

            return null;
        }

        private static bool IsOpenNetwork(WiFiAvailableNetwork net)
        {
            try
            {
                if (net.SecuritySettings == null)
                {
                    return true;
                }

                return net.SecuritySettings.NetworkAuthenticationType == NetworkAuthenticationType.Open80211;
            }
            catch
            {
                return false;
            }
        }

        // ==================== 专注助手页（Focus assist） ====================
        // 参考 Andromeda Focus assist 页：三个单选（Off / Priority only / Alarms only），
        // 选哪个就把 SplitButtons 里专注助手瓦片的底色和副标题同步过去。
        // 注意：UWP 没有公开的专注助手（QuietHours）API，所以这里只是视觉状态，不真的改系统专注设置。

        private bool _ccFocusPageOpen;
        private int _ccFocusMode;          // 0 = Off，1 = Priority only，2 = Alarms only
        private Storyboard _ccFocusStoryboard;

        private void OpenFocusPage()
        {
            if (_ccFocusPageOpen)
            {
                return;
            }

            CloseWifiPage();   // 二级页互斥

            _ccFocusPageOpen = true;
            ControlCenterContent.Visibility = Visibility.Collapsed;
            ControlCenterFocusPage.Visibility = Visibility.Visible;

            SyncFocusAssistUi(false);
        }

        private void CcFocusBack_Click(object sender, RoutedEventArgs e)
        {
            CloseFocusPage();
        }

        private void CloseFocusPage()
        {
            if (!_ccFocusPageOpen)
            {
                return;
            }

            _ccFocusPageOpen = false;
            ControlCenterFocusPage.Visibility = Visibility.Collapsed;
            ControlCenterContent.Visibility = Visibility.Visible;
        }

        private void CcFocusOption_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            if (grid == null)
            {
                return;
            }

            int mode;
            if (!int.TryParse(grid.Tag as string, out mode))
            {
                return;
            }

            SetFocusAssistMode(mode);
        }

        private void SetFocusAssistMode(int mode)
        {
            ApplyFocusAssistMode(mode, false);
        }

        // 图标瓦片的点击循环（用户要求）：
        //   Off(灰底月亮) --1--> Priority only(蓝底，"On" 渐变动画)
        //   Priority only --2--> Alarms only(保持蓝底，不放任何动画)
        //   Alarms only --3--> Off(灰底，"Off" 渐变动画后回到月亮)
        private void CycleFocusAssist()
        {
            int next = (_ccFocusMode + 1) % 3;
            bool animate = next != 2;   // 只有 0→1 和 2→0 播动画

            ApplyFocusAssistMode(next, animate);
        }

        private void ApplyFocusAssistMode(int mode, bool animate)
        {
            if (mode < 0 || mode > 2)
            {
                return;
            }

            _ccFocusMode = mode;
            SyncFocusAssistUi(animate);
        }

        private void SyncFocusAssistUi(bool animate)
        {
            CcFocusRadio0.IsChecked = _ccFocusMode == 0;
            CcFocusRadio1.IsChecked = _ccFocusMode == 1;
            CcFocusRadio2.IsChecked = _ccFocusMode == 2;

            // 瓦片：Off 时是白 14% 底，其他模式用强调蓝；副标题显示模式名
            SetCcToggleState(CcFocusTile, _ccFocusMode != 0);

            // 状态栏：只有 Alarms only 才显示月亮（不受控制中心开关影响，关掉面板也留着）
            if (StatusFocusMoonIcon != null)
            {
                StatusFocusMoonIcon.Visibility = _ccFocusMode == 2 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (CcFocusStatusText != null)
            {
                CcFocusStatusText.Text = GetFocusModeText(_ccFocusMode);
            }

            if (animate)
            {
                PlayFocusMorphAnimation(_ccFocusMode != 0);
            }
            else
            {
                StopFocusMorphAnimation();
            }
        }

        // 图标 → On/Off 文字 → 图标：关键帧和 Wi-Fi 瓦片完全一致（QuickToggleButton.xaml）
        private void PlayFocusMorphAnimation(bool toOn)
        {
            StopFocusMorphAnimation();

            var sb = new Storyboard();

            var icon = new DoubleAnimationUsingKeyFrames();
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = 0
            });
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.833)),
                Value = 0
            });
            icon.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2)),
                Value = 1
            });
            Storyboard.SetTarget(icon, CcFocusIcon);
            Storyboard.SetTargetProperty(icon, "Opacity");
            sb.Children.Add(icon);

            var text = new DoubleAnimationUsingKeyFrames();
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = 0
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.083)),
                Value = 1
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.5)),
                Value = 1
            });
            text.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.833)),
                Value = 0
            });
            Storyboard.SetTarget(text, toOn ? CcFocusOnText : CcFocusOffText);
            Storyboard.SetTargetProperty(text, "Opacity");
            sb.Children.Add(text);

            (toOn ? CcFocusOffText : CcFocusOnText).Opacity = 0;

            sb.Completed += (s, e) =>
            {
                if (_ccFocusStoryboard == sb)
                {
                    _ccFocusStoryboard = null;
                }

                CcFocusIcon.Opacity = 1;
                CcFocusOnText.Opacity = 0;
                CcFocusOffText.Opacity = 0;
            };

            _ccFocusStoryboard = sb;
            sb.Begin();
        }

        private void StopFocusMorphAnimation()
        {
            if (_ccFocusStoryboard != null)
            {
                _ccFocusStoryboard.Stop();
                _ccFocusStoryboard = null;
            }

            CcFocusIcon.Opacity = 1;
            CcFocusOnText.Opacity = 0;
            CcFocusOffText.Opacity = 0;
        }

        private static string GetFocusModeText(int mode)
        {
            switch (mode)
            {
                case 1:
                    return "Priority only";
                case 2:
                    return "Alarms only";
                default:
                    return "Off";
            }
        }
    }
}
