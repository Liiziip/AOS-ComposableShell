using System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 磁贴右键菜单（尺寸 Small/Medium/Wide/Large + Unpin / Uninstall）。
    ///
    /// 只有视觉：不参与磁贴的 Reveal 高光，行悬停只把背景换成 #404040，
    /// 按下时稍微再亮一点点（#4A4A4A）。
    /// </summary>
    public sealed partial class TileSizeMenu : UserControl
    {
        private const string TagSmall = "Small";
        private const string TagMedium = "Medium";
        private const string TagWide = "Wide";
        private const string TagLarge = "Large";
        private const string TagUnpin = "Unpin";
        private const string TagUninstall = "Uninstall";

        private readonly Brush _hoverBrush;
        private readonly Brush _pressBrush;
        private readonly Brush _clearBrush;

        public TileSizeMenu()
        {
            this.InitializeComponent();

            _hoverBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x40, 0x40, 0x40));
            _pressBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x4A, 0x4A, 0x4A));
            _clearBrush = new SolidColorBrush(Colors.Transparent);
        }

        /// <summary>用户选了某个尺寸。</summary>
        public event EventHandler<TileSizeKind> SizeSelected;

        /// <summary>用户点了 Unpin from Start。</summary>
        public event EventHandler UnpinRequested;

        /// <summary>用户点了 Uninstall。</summary>
        public event EventHandler UninstallRequested;

        /// <summary>把当前尺寸那一行打上勾。</summary>
        public void SetCurrentSize(TileSizeKind size)
        {
            CheckSmall.Visibility = size == TileSizeKind.Small ? Visibility.Visible : Visibility.Collapsed;
            CheckMedium.Visibility = size == TileSizeKind.Medium ? Visibility.Visible : Visibility.Collapsed;
            CheckWide.Visibility = size == TileSizeKind.Wide ? Visibility.Visible : Visibility.Collapsed;
            CheckLarge.Visibility = size == TileSizeKind.Large ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>按应用清单登记的磁贴尺寸显示/隐藏行。mask: 1=Small,2=Medium,4=Wide,8=Large。</summary>
        public void SetAvailableSizes(int mask)
        {
            RowSmall.Visibility = (mask & 1) != 0 ? Visibility.Visible : Visibility.Collapsed;
            RowMedium.Visibility = (mask & 2) != 0 ? Visibility.Visible : Visibility.Collapsed;
            RowWide.Visibility = (mask & 4) != 0 ? Visibility.Visible : Visibility.Collapsed;
            RowLarge.Visibility = (mask & 8) != 0 ? Visibility.Visible : Visibility.Collapsed;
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
            var grid = sender as FrameworkElement;
            if (grid == null)
            {
                return;
            }

            var tag = grid.Tag as string;
            switch (tag)
            {
                case TagSmall:
                    SizeSelected?.Invoke(this, TileSizeKind.Small);
                    break;
                case TagMedium:
                    SizeSelected?.Invoke(this, TileSizeKind.Medium);
                    break;
                case TagWide:
                    SizeSelected?.Invoke(this, TileSizeKind.Wide);
                    break;
                case TagLarge:
                    SizeSelected?.Invoke(this, TileSizeKind.Large);
                    break;
                case TagUnpin:
                    UnpinRequested?.Invoke(this, EventArgs.Empty);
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
                case TagSmall: return BgSmall;
                case TagMedium: return BgMedium;
                case TagWide: return BgWide;
                case TagLarge: return BgLarge;
                case TagUnpin: return BgUnpin;
                case TagUninstall: return BgUninstall;
                default: return null;
            }
        }
    }
}