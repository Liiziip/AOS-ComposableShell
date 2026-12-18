using System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 应用（所有应用列表）右键上下文菜单。
    /// 只有行悬停变亮这一种反馈（和尺寸菜单一致），不参与 Reveal 高光。
    /// Pin to Start 会触发 <see cref="PinRequested"/>；Settings / Rate 已接入功能，Share 仍为占位。
    /// </summary>
    public sealed partial class AppContextMenu : UserControl
    {
        private const string TagPin = "Pin";
        private const string TagSettings = "Settings";
        private const string TagRate = "Rate";
        private const string TagShare = "Share";
        private const string TagRemoveRecent = "RemoveRecent";
        private const string TagClearRecent = "ClearRecent";
        private const string TagUninstall = "Uninstall";

        private readonly Brush _hoverBrush;
        private readonly Brush _pressBrush;
        private readonly Brush _clearBrush;

        public AppContextMenu()
        {
            this.InitializeComponent();

            _hoverBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x40, 0x40, 0x40));
            _pressBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x4A, 0x4A, 0x4A));
            _clearBrush = new SolidColorBrush(Colors.Transparent);
        }

        /// <summary>点了 Pin to Start。Tag 上挂着对应的应用（AppListEntry 包装）。</summary>
        public event EventHandler PinRequested;

        /// <summary>点了 Unpin from Start（该应用已经在磁贴页上时，同一行变成这一项）。</summary>
        public event EventHandler UnpinRequested;

        private bool _isPinned;

        /// <summary>
        /// 该应用是否已经固定到磁贴页。
        /// true → 第一行显示 "Unpin from Start" + 取消固定图标；false → "Pin to Start" + 图钉图标。
        /// </summary>
        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                _isPinned = value;
                if (PinIcon != null)
                {
                    PinIcon.Text = value ? "\uE77A" : "\uE718";
                }

                if (PinLabel != null)
                {
                    PinLabel.Text = value ? "Unpin from Start" : "Pin to Start";
                }
            }
        }

        /// <summary>App settings（唤起系统设置）。</summary>
        public event EventHandler SettingsRequested;

        /// <summary>Rate and review（直接唤起 Microsoft Store）。</summary>
        public event EventHandler RateRequested;

        /// <summary>占位：Share。</summary>
        public event EventHandler ShareRequested;

        /// <summary>从“最近添加”里移除当前项。</summary>
        public event EventHandler RemoveRecentRequested;

        /// <summary>清空整个“最近添加”列表。</summary>
        public event EventHandler ClearRecentRequested;

        /// <summary>卸载这个应用（和磁贴右键菜单里的 Uninstall 同一个动作）。</summary>
        public event EventHandler UninstallRequested;

        /// <summary>
        /// 是否显示“最近添加”专用的两项（Remove from recently added / Clear recently added list）。
        /// 只有右键的是最近添加分组里的项时才打开。
        /// </summary>
        public bool ShowRecentActions
        {
            get => RowRemoveRecent.Visibility == Visibility.Visible;
            set
            {
                var v = value ? Visibility.Visible : Visibility.Collapsed;
                RecentSeparator.Visibility = v;
                RowRemoveRecent.Visibility = v;
                RowClearRecent.Visibility = v;
            }
        }

        private void Row_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            var bg = GetRowBackground(sender as FrameworkElement);
            if (bg != null)
            {
                bg.Background = _hoverBrush;
            }
        }

        private void Row_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            var bg = GetRowBackground(sender as FrameworkElement);
            if (bg != null)
            {
                bg.Background = _clearBrush;
            }
        }

        private void Row_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var bg = GetRowBackground(sender as FrameworkElement);
            if (bg != null)
            {
                bg.Background = _pressBrush;
            }
        }

        private void Row_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            var bg = GetRowBackground(sender as FrameworkElement);
            if (bg != null)
            {
                bg.Background = _hoverBrush;
            }
        }

        private void Row_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var row = sender as FrameworkElement;
            if (row == null)
            {
                return;
            }

            switch (row.Tag as string)
            {
                case TagPin:
                    if (_isPinned)
                    {
                        UnpinRequested?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        PinRequested?.Invoke(this, EventArgs.Empty);
                    }

                    break;
                case TagSettings:
                    SettingsRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case TagRate:
                    RateRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case TagShare:
                    ShareRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case TagRemoveRecent:
                    RemoveRecentRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case TagClearRecent:
                    ClearRecentRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case TagUninstall:
                    UninstallRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }

            e.Handled = true;
        }

        private Border GetRowBackground(FrameworkElement row)
        {
            if (row == null)
            {
                return null;
            }

            switch (row.Tag as string)
            {
                case TagPin: return BgPin;
                case TagSettings: return BgSettings;
                case TagRate: return BgRate;
                case TagShare: return BgShare;
                case TagRemoveRecent: return BgRemoveRecent;
                case TagClearRecent: return BgClearRecent;
                case TagUninstall: return BgUninstall;
                default: return null;
            }
        }
    }
}
