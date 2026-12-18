using System;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 通用 Reveal 容器，两种用法：
    ///
    /// 1) 磁贴模式（默认，<see cref="SelfDriven"/>=false）：由宿主传全局鼠标坐标驱动，
    ///    A 态（鼠标压在控件内）= 四条边整条亮 + 圆形柔光；B 态（鼠标在控件外靠近）= 只有靠近的一小段边亮。
    ///    —— 用于 All apps 按钮。
    ///
    /// 2) 列表项模式（<see cref="SelfDriven"/>=true, <see cref="EdgeOnly"/>=true）：控件自己挂鼠标事件，
    ///    只有“指针真正落在本项上”时才响应，且只画“边缘发光”（鼠标靠近磁贴边缘那种一小段径向亮边），
    ///    不整条亮、不画本体柔光。相邻项完全不受影响（不会因为有别的项离鼠标近就亮）。
    ///    —— 用于二级菜单的应用行 / A-B-C 分组项。
    /// </summary>
    public sealed partial class RevealSurface : UserControl
    {
        public static readonly DependencyProperty InnerContentProperty =
            DependencyProperty.Register(nameof(InnerContent), typeof(UIElement), typeof(RevealSurface),
                new PropertyMetadata(null, (d, e) => ((RevealSurface)d).ApplyContent()));

        public UIElement InnerContent
        {
            get => (UIElement)GetValue(InnerContentProperty);
            set => SetValue(InnerContentProperty, value);
        }

        /// <summary>true = 自己挂鼠标事件并在指针进入本项时自绘（列表项用法）。</summary>
        public bool SelfDriven { get; set; }

        /// <summary>true = 只画边缘发光（不整条亮、不画本体柔光）。配合 SelfDriven 使用。</summary>
        public bool EdgeOnly { get; set; }

        /// <summary>true = 悬停时叠加“整行平铺的浅色块”（#29FFFFFF、圆角 2）并淡入淡出。</summary>
        public bool HoverFillEnabled { get; set; }

        /// <summary>true = 同时绘制“跟着鼠标走的圆形柔光”（磁贴那种本体柔光）；列表项模式下按高度取半径。</summary>
        public bool BodyGlowEnabled { get; set; }

        /// <summary>&gt;0 时边缘发光改用固定像素半径（默认按控件尺寸 × BorderNearRangeFrac）。
        /// 索引格这种小格子需要更远的响应距离，才能在鼠标压着邻格时也把本格靠近的一小段边点亮。</summary>
        public double NearRangePx { get; set; }

        /// <summary>&gt;0 时覆盖边缘发光峰值透明度（默认 BorderNearPeakAlpha）。</summary>
        public float NearPeakAlpha { get; set; }

        /// <summary>列表项所属的分组键（"A".."Z" / "~recent" 等），右键菜单据此决定要不要显示“最近添加”的项。</summary>
        public string GroupKey { get; set; }

        private bool _loaded;

        public RevealSurface()
        {
            this.InitializeComponent();
            this.Loaded += (s, e) => { _loaded = true; UpdateClip(); };
            this.SizeChanged += (s, e) => UpdateClip();

            Root.PointerMoved += OnRootPointerMoved;
            Root.PointerEntered += OnRootPointerEntered;
            Root.PointerExited += OnRootPointerExited;
            Root.PointerCanceled += OnRootPointerExited;
        }

        private void ApplyContent()
        {
            Presenter.Content = InnerContent;
        }

        // ---------------- 自驱动（列表项模式） ----------------

        private void OnRootPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (!SelfDriven) return;
            if (HoverFillEnabled) AnimateHoverFill(1.0);
            RenderFromEvent(e);
        }

        private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!SelfDriven) return;
            RenderFromEvent(e);
        }

        private void OnRootPointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!SelfDriven) return;
            if (HoverFillEnabled) AnimateHoverFill(0.0);
            ClearGlow();
        }

        /// <summary>平铺高亮淡入/淡出（120ms）。</summary>
        private void AnimateHoverFill(double target)
        {
            var anim = new DoubleAnimation
            {
                To = target,
                Duration = new Duration(TimeSpan.FromMilliseconds(120)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, HoverFill);
            Storyboard.SetTargetProperty(anim, "Opacity");
            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Begin();
        }

        /// <summary>立即把平铺高亮归零（pane/列表重新显示时复位用）。</summary>
        public void ResetHoverFill()
        {
            HoverFill.Opacity = 0;
        }

        private void RenderFromEvent(PointerRoutedEventArgs e)
        {
            try
            {
                var p = e.GetCurrentPoint(ClipHost).Position;
                UpdateReveal(p);
            }
            catch (Exception ex)
            {
                Diag.LogException("RevealSurface.RenderFromEvent", ex);
            }
        }

        // ---------------- 绘制 ----------------

        /// <summary>用“鼠标在本控件局部坐标系里的位置”刷新 Reveal（可为负 / 超出宽高 = 在控件外）。</summary>
        public void UpdateReveal(Point local)
        {
            if (!_loaded)
            {
                return;
            }

            double w = ClipHost.ActualWidth;
            double h = ClipHost.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                return;
            }

            if (double.IsNaN(local.X) || double.IsNaN(local.Y) ||
                double.IsInfinity(local.X) || double.IsInfinity(local.Y))
            {
                ClearGlow();
                return;
            }

            double lx = local.X;
            double ly = local.Y;

            // 实机测量：这类元素边框约 2px（不随尺寸变化）
            double band = 2.0;
            BorderTop.Height = band;
            BorderBottom.Height = band;
            BorderLeft.Width = band;
            BorderRight.Width = band;

            EdgeTop.Height = band;
            EdgeBottom.Height = band;
            EdgeLeft.Width = band;
            EdgeRight.Width = band;

            // ---- 列表项模式：只画边缘发光，永远不整条亮；按需追加本体柔光 ----
            if (EdgeOnly)
            {
                BorderTop.Opacity = 0;
                BorderBottom.Opacity = 0;
                BorderLeft.Opacity = 0;
                BorderRight.Opacity = 0;
                Glow.Opacity = 0;
                ShowEdgeStrips(lx, ly, w, h, band);
                if (BodyGlowEnabled)
                {
                    // 细长行按“高度”取半径，才是跟着鼠标走的圆形光斑（用长边会把整行铺平）
                    DrawBodyGlow(lx, ly, Math.Min(w, h));
                }
                return;
            }

            bool inside = lx >= 0 && lx <= w && ly >= 0 && ly <= h;

            if (inside)
            {
                // ==== A. 悬停：四条边整条全亮 ====
                HideEdgeStrips();
                BorderTop.Opacity = TileMetrics.BorderPeakAlpha;
                BorderBottom.Opacity = TileMetrics.BorderPeakAlpha;
                BorderLeft.Opacity = TileMetrics.BorderPeakAlpha;
                BorderRight.Opacity = TileMetrics.BorderPeakAlpha;

                // 本体柔光：以鼠标为圆心，半径按长边放大 → 细长元素会被整条填满
                DrawBodyGlow(lx, ly, Math.Max(w, h));
                return;
            }

            // ==== B. 靠近未压上 ====
            BorderTop.Opacity = 0;
            BorderBottom.Opacity = 0;
            BorderLeft.Opacity = 0;
            BorderRight.Opacity = 0;
            Glow.Opacity = 0;
            ShowEdgeStrips(lx, ly, w, h, band);
        }

        /// <summary>画“跟着鼠标走的圆形本体柔光”，圆心=鼠标，半径=BodyRadiusFactor×baseSize。</summary>
        private void DrawBodyGlow(double lx, double ly, double baseSize)
        {
            double radius = TileMetrics.BodyRadiusFactor * baseSize;
            if (radius <= 0)
            {
                Glow.Opacity = 0;
                return;
            }

            double d = radius * 2.0;
            Glow.Width = d;
            Glow.Height = d;
            Canvas.SetLeft(Glow, lx - radius);
            Canvas.SetTop(Glow, ly - radius);
            Glow.Opacity = TileMetrics.BodyMaxAlpha;
        }

        /// <summary>画四条边上的“鼠标附近一小段”径向亮边（B 态 / 列表项边缘发光共用）。</summary>
        private void ShowEdgeStrips(double lx, double ly, double w, double h, double band)
        {
            double ss = Math.Max(w, h);
            double R = NearRangePx > 0 ? NearRangePx : TileMetrics.BorderNearRangeFrac * ss;
            if (R <= 0)
            {
                HideEdgeStrips();
                return;
            }

            double dd = R * 2.0;
            EdgeTopImg.Width = dd; EdgeTopImg.Height = dd;
            EdgeBottomImg.Width = dd; EdgeBottomImg.Height = dd;
            EdgeLeftImg.Width = dd; EdgeLeftImg.Height = dd;
            EdgeRightImg.Width = dd; EdgeRightImg.Height = dd;

            // 径向纹理圆心对准鼠标；各条带原点：Top/Left=(0,0)，Bottom=(0,h-band)，Right=(w-band,0)
            Canvas.SetLeft(EdgeTopImg, lx - R);
            Canvas.SetTop(EdgeTopImg, ly - R);
            Canvas.SetLeft(EdgeLeftImg, lx - R);
            Canvas.SetTop(EdgeLeftImg, ly - R);
            Canvas.SetLeft(EdgeBottomImg, lx - R);
            Canvas.SetTop(EdgeBottomImg, ly - (h - band) - R);
            Canvas.SetLeft(EdgeRightImg, lx - (w - band) - R);
            Canvas.SetTop(EdgeRightImg, ly - R);

            double op = NearPeakAlpha > 0 ? NearPeakAlpha : TileMetrics.BorderNearPeakAlpha;
            EdgeTopImg.Opacity = op;
            EdgeBottomImg.Opacity = op;
            EdgeLeftImg.Opacity = op;
            EdgeRightImg.Opacity = op;
        }

        private void HideEdgeStrips()
        {
            EdgeTopImg.Opacity = 0;
            EdgeBottomImg.Opacity = 0;
            EdgeLeftImg.Opacity = 0;
            EdgeRightImg.Opacity = 0;
        }

        public void ClearGlow()
        {
            if (!_loaded)
            {
                return;
            }

            Glow.Opacity = 0;
            BorderTop.Opacity = 0;
            BorderBottom.Opacity = 0;
            BorderLeft.Opacity = 0;
            BorderRight.Opacity = 0;
            HideEdgeStrips();
        }

        private void UpdateClip()
        {
            double w = ClipHost.ActualWidth;
            double h = ClipHost.ActualHeight;
            ClipHost.Clip = (w > 0 && h > 0)
                ? new RectangleGeometry { Rect = new Rect(0, 0, w, h) }
                : null;

            ClipStrip(EdgeTop);
            ClipStrip(EdgeBottom);
            ClipStrip(EdgeLeft);
            ClipStrip(EdgeRight);
        }

        private static void ClipStrip(Canvas strip)
        {
            double w = strip.ActualWidth;
            double h = strip.ActualHeight;
            strip.Clip = (w > 0 && h > 0)
                ? new RectangleGeometry { Rect = new Rect(0, 0, w, h) }
                : null;
        }
    }
}
