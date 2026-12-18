using System;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Shapes;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 开始菜单磁贴（仅视觉）：复刻 Win10 / Andromeda 的 Reveal 悬停效果。
    ///
    ///   · 纯色主题底面 + Segoe MDL2 图标 + 名称（直角、无边框，同 Win10/Andromeda）；
    ///   · 悬停 / 靠近：由“外部（页面）”传入鼠标在画布上的全局坐标，本控件据此绘制两层：
    ///       1) 本体柔光：仅当鼠标位于磁贴矩形“内部”时显示——一团以鼠标为圆心、
    ///          向外线性衰减成 0 的圆形高光（对应实机里“中间有个圆形亮区”）；
    ///       2) 边框高光：四条边各自按“鼠标到该边所在直线的距离”独立变亮——靠近鼠标的
    ///          边亮（约 50% 白），远的边几乎不亮。于是鼠标在磁贴缝隙 / 角落、并未压住
    ///          磁贴时，只有靠近鼠标的那几条“边缘”发亮，磁贴本体不亮。
    ///   · 无 3D 倾斜、无悬停放大/弹起；
    ///   · 按下轻微内缩；单击可在 小/中/宽/大 之间循环切换尺寸（带补间）。
    /// </summary>
    public sealed partial class StartTile : UserControl
    {
        // ---------------- 依赖属性 ----------------

        public static readonly DependencyProperty TitleProperty =
            DependencyProperty.Register(nameof(Title), typeof(string), typeof(StartTile),
                new PropertyMetadata("应用", (d, e) => ((StartTile)d).ApplyTitle()));

        public static readonly DependencyProperty GlyphProperty =
            DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StartTile),
                new PropertyMetadata("\uE7FC", (d, e) => ((StartTile)d).ApplyGlyph()));

        public static readonly DependencyProperty AccentColorProperty =
            DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(StartTile),
                new PropertyMetadata(Color.FromArgb(0xFF, 0x00, 0x78, 0xD7), (d, e) => ((StartTile)d).ApplyAccent()));

        public static readonly DependencyProperty LogoSourceProperty =
            DependencyProperty.Register(nameof(LogoSource), typeof(ImageSource), typeof(StartTile),
                new PropertyMetadata(null, (d, e) => ((StartTile)d).ApplyLogo()));

        public static readonly DependencyProperty TileSizeProperty =
            DependencyProperty.Register(nameof(TileSize), typeof(TileSizeKind), typeof(StartTile),
                new PropertyMetadata(TileSizeKind.Medium, (d, e) => ((StartTile)d).OnTileSizeChanged()));

        public static readonly DependencyProperty BadgeNumberProperty =
            DependencyProperty.Register(nameof(BadgeNumber), typeof(int), typeof(StartTile),
                new PropertyMetadata(0, (d, e) => ((StartTile)d).ApplyBadge()));

        public static readonly DependencyProperty BadgeGlyphProperty =
            DependencyProperty.Register(nameof(BadgeGlyph), typeof(string), typeof(StartTile),
                new PropertyMetadata(string.Empty, (d, e) => ((StartTile)d).ApplyBadge()));

        public static readonly DependencyProperty LiveCaptionProperty =
            DependencyProperty.Register(nameof(LiveCaption), typeof(string), typeof(StartTile),
                new PropertyMetadata(string.Empty, (d, e) => ((StartTile)d).ApplyLiveCaption()));

        public string Title
        {
            get => (string)GetValue(TitleProperty);
            set => SetValue(TitleProperty, value);
        }

        public string Glyph
        {
            get => (string)GetValue(GlyphProperty);
            set => SetValue(GlyphProperty, value);
        }

        public Color AccentColor
        {
            get => (Color)GetValue(AccentColorProperty);
            set => SetValue(AccentColorProperty, value);
        }

        /// <summary>应用 Logo 图片；非空时替代字形图标显示（正式磁贴用）。</summary>
        public ImageSource LogoSource
        {
            get => (ImageSource)GetValue(LogoSourceProperty);
            set => SetValue(LogoSourceProperty, value);
        }

        public TileSizeKind TileSize
        {
            get => (TileSizeKind)GetValue(TileSizeProperty);
            set => SetValue(TileSizeProperty, value);
        }

        public int BadgeNumber
        {
            get => (int)GetValue(BadgeNumberProperty);
            set => SetValue(BadgeNumberProperty, value);
        }

        public string BadgeGlyph
        {
            get => (string)GetValue(BadgeGlyphProperty);
            set => SetValue(BadgeGlyphProperty, value);
        }

        /// <summary>动态磁贴正文（活磁贴内容）；运行时改它即可刷新。</summary>
        public string LiveCaption
        {
            get => (string)GetValue(LiveCaptionProperty);
            set => SetValue(LiveCaptionProperty, value);
        }

        public void SetLiveCaption(string text) => LiveCaption = text;

        public void SetBadge(int number, string glyph)
        {
            BadgeNumber = number;
            BadgeGlyph = glyph ?? string.Empty;
        }

        // ---------------- 内部状态 ----------------

        private bool _loaded;
        private bool _pressed;
        private bool _suppressSizeAnim;

        public StartTile()
        {
            this.InitializeComponent();
            Diag.Log("StartTile ctor: InitializeComponent ok");

            this.Loaded += OnLoaded;
            this.SizeChanged += OnSizeChanged;

            Root.PointerPressed += OnPointerPressed;
            Root.PointerReleased += OnPointerReleased;
            Root.PointerCanceled += OnPointerReleased;
            Root.PointerCaptureLost += OnPointerReleased;

            ApplyGlyph();
            ApplyTitle();
            ApplyAccent();
            ApplyLogo();
            ApplyBadge();
            ApplyLiveCaption();
        }

        /// <summary>点击磁贴时调用：在 小/中/宽/大 之间循环切换。</summary>
        public void CycleSize()
        {
            TileSize = TileMetrics.Next(TileSize);
        }

        // ---------------- Reveal（由页面用全局鼠标坐标驱动） ----------------

        /// <summary>
        /// 用“鼠标在磁贴画布坐标系里的位置”刷新 Reveal。
        /// 页面在 PointerMoved 里遍历所有磁贴调用本方法，即可实现“一个鼠标同时影响多块磁贴”：
        /// 压住的那块亮本体，周围的块只亮靠近鼠标的那几条边。
        /// </summary>
        public void UpdateReveal(Point pointerInCanvas)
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

            double x = Canvas.GetLeft(this);
            double y = Canvas.GetTop(this);
            if (double.IsNaN(x)) x = 0;
            if (double.IsNaN(y)) y = 0;

            double lx = pointerInCanvas.X - x;   // 鼠标在磁贴局部坐标系（可为负=在磁贴外）
            double ly = pointerInCanvas.Y - y;

            double s = Math.Max(w, h);

            // ---- 边框：硬边窄条，宽度≈长边的 1.2%（实机测量值） ----
            double band = Math.Max(1.0, Math.Round(TileMetrics.BorderThicknessFrac * s));
            BorderTop.Height = band;
            BorderBottom.Height = band;
            BorderLeft.Width = band;
            BorderRight.Width = band;

            bool inside = lx >= 0 && lx <= w && ly >= 0 && ly <= h;

            // 条带（B 状态用）厚度与硬边一致
            EdgeTop.Height = band;
            EdgeBottom.Height = band;
            EdgeLeft.Width = band;
            EdgeRight.Width = band;

            if (inside)
            {
                // ==== A. 悬停：四条边整条全亮（不论鼠标在磁贴内哪个位置）====
                HideEdgeStrips();
                BorderTop.Opacity = TileMetrics.BorderPeakAlpha;
                BorderBottom.Opacity = TileMetrics.BorderPeakAlpha;
                BorderLeft.Opacity = TileMetrics.BorderPeakAlpha;
                BorderRight.Opacity = TileMetrics.BorderPeakAlpha;

                // ---- 本体柔光：只在鼠标压在磁贴内时显示 ----
                double radius = TileMetrics.BodyRadiusFactor * s;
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
                return;
            }

            // ==== B. 靠近未压上：本体不亮、整条边也不亮，只在鼠标附近一小段亮 ====
            BorderTop.Opacity = 0;
            BorderBottom.Opacity = 0;
            BorderLeft.Opacity = 0;
            BorderRight.Opacity = 0;
            Glow.Opacity = 0;

            double R = TileMetrics.BorderNearRangeFrac * s;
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

            double op = TileMetrics.BorderNearPeakAlpha;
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

        private static double BorderAlpha(double perpendicular, double size)
        {
            if (size <= 0)
            {
                return 0;
            }

            // 反复核对实机：边框亮度只取决于“鼠标到该边线的垂直距离 / 长边”
            //   220/755=0.29 全亮、240/755=0.32 全亮、505/755=0.67 灭、535/755=0.71 灭
            // => 0.46 以内全亮，0.68 以外完全熄灭
            double full = TileMetrics.BorderFullFrac * size;
            double zero = TileMetrics.BorderZeroFrac * size;
            if (zero <= full)
            {
                return perpendicular <= full ? TileMetrics.BorderPeakAlpha : 0;
            }

            double t = (zero - perpendicular) / (zero - full);
            if (t <= 0)
            {
                return 0;
            }
            if (t >= 1)
            {
                return TileMetrics.BorderPeakAlpha;
            }
            return TileMetrics.BorderPeakAlpha * t;
        }

        /// <summary>清除所有高光（鼠标离开窗口时调用）。</summary>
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

        // ---------------- 生命周期 ----------------

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _loaded = true;
            ApplyLayout(TileSize);
            SetSizeImmediate(TileSize);
            UpdateClip();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateClip();
        }

        private void UpdateClip()
        {
            double w = ClipHost.ActualWidth;
            double h = ClipHost.ActualHeight;
            if (w > 0 && h > 0)
            {
                ClipHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
            }
            else
            {
                ClipHost.Clip = null;
            }

            // 条带画布自己也要裁剪，否则 2R 高的径向图会漏进磁贴内部
            ClipStrip(EdgeTop);
            ClipStrip(EdgeBottom);
            ClipStrip(EdgeLeft);
            ClipStrip(EdgeRight);
        }

        private static void ClipStrip(Canvas strip)
        {
            double w = strip.ActualWidth;
            double h = strip.ActualHeight;
            strip.Clip = w > 0 && h > 0
                ? new RectangleGeometry { Rect = new Rect(0, 0, w, h) }
                : null;
        }

        private void OnTileSizeChanged()
        {
            if (!_loaded)
            {
                return;
            }

            ApplyLayout(TileSize);
            ApplyLogo();
            if (_suppressSizeAnim)
            {
                SetSizeImmediate(TileSize);
            }
            else
            {
                AnimateToSize(TileSize);
            }
        }

        // ---------------- 外观 ----------------

        private void ApplyTitle()
        {
            if (Label != null)
            {
                Label.Text = Title ?? string.Empty;
            }
        }

        private void ApplyGlyph()
        {
            if (Icon != null)
            {
                Icon.Text = string.IsNullOrEmpty(Glyph) ? "\uE7FC" : Glyph;
                Icon.Visibility = ResolveLogo() == null ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>Logo 变更：有图则显示图片、隐藏字形；否则反之，并按尺寸重排。</summary>
        private void ApplyLogo()
        {
            if (LogoImage == null)
            {
                return;
            }

            var src = ResolveLogo();
            if (src != null)
            {
                LogoImage.Source = src;
                LogoImage.Visibility = Visibility.Visible;
                if (Icon != null)
                {
                    Icon.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                LogoImage.Source = null;
                LogoImage.Visibility = Visibility.Collapsed;
                if (Icon != null)
                {
                    Icon.Visibility = Visibility.Visible;
                }
            }

            ApplyLogoSize(TileSize);
        }

        /// <summary>该磁贴可用的尺寸位掩码：1=Small,2=Medium,4=Wide,8=Large（默认全部可用）。</summary>
        public int AvailableSizesMask { get; set; } = 0xF;

        /// <summary>按清单登记的四种尺寸分别提供的 Logo（可为 null，回退到其它尺寸/LogoSource）。</summary>
        public ImageSource LogoSmall { get; set; }
        public ImageSource LogoMedium { get; set; }
        public ImageSource LogoWide { get; set; }
        public ImageSource LogoLarge { get; set; }

        /// <summary>按当前磁贴尺寸选 Logo，缺失时回退到 Medium / 任意 / LogoSource。</summary>
        private ImageSource ResolveLogo()
        {
            ImageSource primary;
            switch (TileSize)
            {
                case TileSizeKind.Small:
                    primary = LogoSmall ?? LogoMedium;
                    break;
                case TileSizeKind.Wide:
                    primary = LogoWide ?? LogoMedium ?? LogoLarge;
                    break;
                case TileSizeKind.Large:
                    primary = LogoLarge ?? LogoMedium;
                    break;
                default:
                    primary = LogoMedium;
                    break;
            }

            return primary ?? LogoSource;
        }

        /// <summary>Logo 缩放铺满整个磁贴（各尺寸一致：填满 ClipHost，不透明、无外边距）。</summary>
        private void ApplyLogoSize(TileSizeKind kind)
        {
            if (LogoImage == null)
            {
                return;
            }

            LogoImage.Width = double.NaN;
            LogoImage.Height = double.NaN;
            LogoImage.HorizontalAlignment = HorizontalAlignment.Stretch;
            LogoImage.VerticalAlignment = VerticalAlignment.Stretch;
            LogoImage.Margin = new Thickness(0);
        }

        private void ApplyAccent()
        {
            if (TileBackground != null)
            {
                TileBackground.Background = new SolidColorBrush(AccentColor);
            }
        }

        private void ApplyBadge()
        {
            if (BadgeNumText == null || BadgeGlyphText == null)
            {
                return;
            }

            if (TileSize == TileSizeKind.Small)
            {
                BadgeNumText.Visibility = Visibility.Collapsed;
                BadgeGlyphText.Visibility = Visibility.Collapsed;
                return;
            }

            if (BadgeNumber > 0)
            {
                BadgeNumText.Text = BadgeNumber > 99 ? "99+" : BadgeNumber.ToString();
                BadgeNumText.Visibility = Visibility.Visible;
                BadgeGlyphText.Visibility = Visibility.Collapsed;
            }
            else if (!string.IsNullOrEmpty(BadgeGlyph))
            {
                BadgeGlyphText.Text = BadgeGlyph;
                BadgeGlyphText.Visibility = Visibility.Visible;
                BadgeNumText.Visibility = Visibility.Collapsed;
            }
            else
            {
                BadgeNumText.Visibility = Visibility.Collapsed;
                BadgeGlyphText.Visibility = Visibility.Collapsed;
            }
        }

        private void ApplyLiveCaption()
        {
            if (LiveText == null)
            {
                return;
            }

            bool show = TileSize != TileSizeKind.Small && !string.IsNullOrEmpty(LiveCaption);
            LiveText.Text = LiveCaption ?? string.Empty;
            LiveText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyLayout(TileSizeKind kind)
        {
            switch (kind)
            {
                case TileSizeKind.Small:
                    Icon.FontSize = 20;
                    Icon.HorizontalAlignment = HorizontalAlignment.Center;
                    Icon.VerticalAlignment = VerticalAlignment.Center;
                    Icon.Margin = new Thickness(0);
                    Label.Visibility = Visibility.Collapsed;
                    break;

                case TileSizeKind.Medium:
                    Icon.FontSize = 30;
                    Icon.HorizontalAlignment = HorizontalAlignment.Center;
                    Icon.VerticalAlignment = VerticalAlignment.Center;
                    Icon.Margin = new Thickness(0, 0, 0, 12);
                    Label.Visibility = Visibility.Visible;
                    Label.FontSize = 12;
                    Label.Margin = new Thickness(9, 0, 9, 7);
                    break;

                case TileSizeKind.Wide:
                    Icon.FontSize = 34;
                    Icon.HorizontalAlignment = HorizontalAlignment.Left;
                    Icon.VerticalAlignment = VerticalAlignment.Top;
                    Icon.Margin = new Thickness(14, 12, 0, 0);
                    Label.Visibility = Visibility.Visible;
                    Label.FontSize = 13;
                    Label.Margin = new Thickness(14, 0, 14, 12);
                    break;

                case TileSizeKind.Large:
                    Icon.FontSize = 46;
                    Icon.HorizontalAlignment = HorizontalAlignment.Left;
                    Icon.VerticalAlignment = VerticalAlignment.Top;
                    Icon.Margin = new Thickness(18, 16, 0, 0);
                    Label.Visibility = Visibility.Visible;
                    Label.FontSize = 14;
                    Label.Margin = new Thickness(18, 0, 18, 16);
                    break;
            }

            ApplyLogoSize(kind);
            ApplyBadge();
            ApplyLiveCaption();
        }

        private void SetSizeImmediate(TileSizeKind kind)
        {
            var size = TileMetrics.SizeOf(kind);
            this.Width = size.Width;
            this.Height = size.Height;
        }

        private void AnimateToSize(TileSizeKind kind)
        {
            var size = TileMetrics.SizeOf(kind);
            double fromW = this.ActualWidth > 1 ? this.ActualWidth : size.Width;
            double fromH = this.ActualHeight > 1 ? this.ActualHeight : size.Height;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();
            AddDoubleAnim(sb, this, "Width", fromW, size.Width, TileMetrics.ResizeDurationMs, ease);
            AddDoubleAnim(sb, this, "Height", fromH, size.Height, TileMetrics.ResizeDurationMs, ease);
            sb.Begin();
        }

        // ---------------- 按压 ----------------

        private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _pressed = true;
            AnimatePress(true);
        }

        private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            AnimatePress(false);
        }

        private void AnimatePress(bool down)
        {
            double target = down ? TileMetrics.PressScale : 1.0;
            int ms = TileMetrics.PressDurationMs;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var sb = new Storyboard();
            AddDoubleAnim(sb, PressTransform, "ScaleX", PressTransform.ScaleX, target, ms, ease);
            AddDoubleAnim(sb, PressTransform, "ScaleY", PressTransform.ScaleY, target, ms, ease);
            sb.Begin();
        }

        /// <summary>立刻复位按压缩放。拖拽开始/结束时调用，避免磁贴停留在 PressScale（比原来小一圈）的状态。</summary>
        public void ResetPressScale()
        {
            _pressed = false;
            PressTransform.ScaleX = 1.0;
            PressTransform.ScaleY = 1.0;
        }

        /// <summary>平滑弹回原始大小（单击/点按结束用）。</summary>
        public void ReleasePress()
        {
            if (!_pressed && Math.Abs(PressTransform.ScaleX - 1.0) < 0.001 && Math.Abs(PressTransform.ScaleY - 1.0) < 0.001)
            {
                return;
            }

            _pressed = false;
            AnimatePress(false);
        }

        /// <summary>动画到指定像素尺寸（拖动时整体内缩 / 松手后弹回用）。ms&lt;=0 立即生效。</summary>
        public void AnimateToPixelSize(double w, double h, int ms)
        {
            if (ms <= 0)
            {
                Width = w;
                Height = h;
                return;
            }

            double fromW = ActualWidth > 1 ? ActualWidth : w;
            double fromH = ActualHeight > 1 ? ActualHeight : h;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();
            AddDoubleAnim(sb, this, "Width", fromW, w, ms, ease);
            AddDoubleAnim(sb, this, "Height", fromH, h, ms, ease);
            sb.Begin();
        }

        // ---------------- 换尺寸时的 unpin 消失 / 出现 ----------------

        /// <summary>
        /// 复刻原系统的 unpin 动画：先略微缩小（0.9），再淡出彻底消失。
        /// 完成后调用 onDone（此时磁贴已 Collapsed、状态已复位）。
        /// 参考：StartUI 的 TileGrid_Unpin（TileGrid.TileGrid_Unpin / StartUI.TileUnpinningEventPayload）。
        /// </summary>
        public void PlayUnpinHide(Action onDone)
        {
            _pressed = false;
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

            var sb = new Storyboard();
            AddDoubleAnim(sb, PressTransform, "ScaleX", PressTransform.ScaleX, 0.9, 110, easeIn);
            AddDoubleAnim(sb, PressTransform, "ScaleY", PressTransform.ScaleY, 0.9, 110, easeIn);

            var fade = new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(150)),
                BeginTime = TimeSpan.FromMilliseconds(80),
                EnableDependentAnimation = true,
                EasingFunction = easeIn
            };
            Storyboard.SetTarget(fade, this);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);

            sb.Completed += (s, e) =>
            {
                Visibility = Windows.UI.Xaml.Visibility.Collapsed;
                Opacity = 1.0;
                PressTransform.ScaleX = 1.0;
                PressTransform.ScaleY = 1.0;
                if (onDone != null)
                {
                    onDone();
                }
            };
            sb.Begin();
        }

        /// <summary>不做尺寸过渡动画，直接切到指定尺寸（换尺寸流程里在隐藏状态下调用）。</summary>
        public void SetSizeWithoutAnimation(TileSizeKind kind)
        {
            _suppressSizeAnim = true;
            TileSize = kind;
            _suppressSizeAnim = false;

            ApplyLayout(kind);
            SetSizeImmediate(kind);
        }

        /// <summary>以新尺寸"出现"：从 0.9 缩放 + 淡入到 1.0。</summary>
        public void AppearAtSlot(int ms)
        {
            Visibility = Windows.UI.Xaml.Visibility.Visible;
            if (ms <= 0)
            {
                Opacity = 1.0;
                PressTransform.ScaleX = 1.0;
                PressTransform.ScaleY = 1.0;
                return;
            }

            Opacity = 0.0;
            PressTransform.ScaleX = 0.9;
            PressTransform.ScaleY = 0.9;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var sb = new Storyboard();
            AddDoubleAnim(sb, PressTransform, "ScaleX", 0.9, 1.0, ms, ease);
            AddDoubleAnim(sb, PressTransform, "ScaleY", 0.9, 1.0, ms, ease);
            var fade = new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EnableDependentAnimation = true,
                EasingFunction = ease
            };
            Storyboard.SetTarget(fade, this);
            Storyboard.SetTargetProperty(fade, "Opacity");
            sb.Children.Add(fade);
            sb.Begin();
        }

        // ---------------- 工具 ----------------

        private static void AddDoubleAnim(Storyboard sb, DependencyObject target, string property,
            double from, double to, int ms, EasingFunctionBase ease)
        {
            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EnableDependentAnimation = true,
                EasingFunction = ease
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, property);
            sb.Children.Add(anim);
        }
    }
}
