using Windows.Foundation;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 磁贴尺寸种类。对应 Win10 / Andromeda 开始菜单的四种磁贴：
    /// 小(1x1) / 中(2x2) / 宽(4x2) / 大(4x4)。
    /// </summary>
    public enum TileSizeKind
    {
        Small,
        Medium,
        Wide,
        Large
    }

    /// <summary>
    /// 磁贴视觉度量常量。
    ///
    /// 数据来源：对 Andromeda(Windows Core OS) 的 StartUI.dll 做 IDA 反编译后提取——
    ///   · StartUI.TileMetrics / StartUI.GridMetrics 中大量出现 48.0f 等常量；
    ///   · 磁贴组合尺寸在代码里以 1x1 / 2x2 / 4x2 / 4x4 的格数表达（即 48 的整数倍）。
    /// 实测（实机截图）确认：Andromeda 磁贴**没有 3D 倾斜、没有悬停放大/弹起**；
    /// 悬停效果只是一个跟随鼠标的柔光斑，照亮附近磁贴靠近光斑的边角（同一光斑可同时照亮多块磁贴）。
    /// 因此这里只保留“辉光”相关参数，去掉了倾斜/抬升/放大。
    /// 需要微调观感时改本文件即可。
    /// </summary>
    public static class TileMetrics
    {
        // ---- 网格 ----
        // 开始页用「小磁贴」为最小单位：6 列 × 若干行。
        //   · 小 = 1×1、中 = 2×2、宽 = 4×2、大 = 4×4
        //   · 格间距 = 2，排布节距 = 47 + 2 = 49
        //   · 内容宽 = 6*47 + 5*2 = 292，左右各留 12 → 316（与开始面板同宽）
        // 校验：中 = 2*47+2 = 96，宽/大 = 4*47+3*2 = 194，与实机（Win10 19041）量得的一致。
        public const int Columns = 6;
        public const double Cell = 47;                       // 小磁贴边长
        public const double Gutter = 2;
        public const double Pitch = Cell + Gutter;           // 49
        public const double GridPadding = 12;                // 内容距面板左右边
        public const double ContentWidth = Columns * Cell + (Columns - 1) * Gutter; // 292

        // ---- 各尺寸磁贴的实际边长（px） ----
        public const double SmallSize = 47;                  // 1x1
        public const double MediumSize = 96;                 // 2x2
        public const double WideWidth = 194;                 // 4x2 = 4*47+3*2
        public const double WideHeight = 96;
        public const double LargeSize = 194;                 // 4x4 = 4*47+3*2

        /// <summary>磁贴圆角。Win10 / Andromeda 磁贴为直角，故为 0。</summary>
        public const double CornerRadius = 0;

        // ---- 悬停 Reveal（复刻 Win10 / Andromeda） ----
        // 由实机截图逐像素标定：磁贴本体在鼠标处叠一层白色柔光（峰值约 20% 白），
        // 向外线性衰减到 0；边框则四条边各自按“到鼠标的距离”独立变亮（近边约 50%~80% 白）。

        /// <summary>本体柔光峰值不透明度（0~1）。实机测量约 0.19。</summary>
        public const float BodyMaxAlpha = 0.19f;
        /// <summary>本体柔光半径 = 该系数 × 磁贴长边。实机测量约 1.46。</summary>
        public const double BodyRadiusFactor = 1.46;

        /// <summary>边框高光峰值不透明度（0~1）。实机测量约 0.52。</summary>
        public const float BorderPeakAlpha = 0.52f;
        /// <summary>边框高光窄条宽度 = 该系数 × 磁贴长边。实机测量约 0.012。</summary>
        public const double BorderThicknessFrac = 0.012;

        /// <summary>鼠标压在磁贴内时：垂直距离 ≤ 该系数×长边 → 该边全亮。</summary>
        public const double BorderFullFrac = 0.46;
        /// <summary>鼠标压在磁贴内时：垂直距离 ≥ 该系数×长边 → 该边熄灭。</summary>
        public const double BorderZeroFrac = 0.68;

        /// <summary>鼠标在磁贴外靠近时：径向条带半径 = 该系数×长边（只有靠得很近才亮）。</summary>
        public const double BorderNearRangeFrac = 0.20;
        /// <summary>鼠标在磁贴外靠近时：条带峰值不透明度（比悬停暗，只是“一点点亮”）。</summary>
        public const float BorderNearPeakAlpha = 0.40f;

        // ---- 按压 ----
        /// <summary>按下时整体缩放（轻微内缩，非抬升）。</summary>
        public const double PressScale = 0.975;
        public const int PressDurationMs = 90;

        // ---- 尺寸切换动画 ----
        public const int ResizeDurationMs = 260;

        public static Size SizeOf(TileSizeKind kind)
        {
            switch (kind)
            {
                case TileSizeKind.Small:
                    return new Size(SmallSize, SmallSize);
                case TileSizeKind.Wide:
                    return new Size(WideWidth, WideHeight);
                case TileSizeKind.Large:
                    return new Size(LargeSize, LargeSize);
                case TileSizeKind.Medium:
                default:
                    return new Size(MediumSize, MediumSize);
            }
        }

        public static TileSizeKind Next(TileSizeKind kind)
        {
            switch (kind)
            {
                case TileSizeKind.Small: return TileSizeKind.Medium;
                case TileSizeKind.Medium: return TileSizeKind.Wide;
                case TileSizeKind.Wide: return TileSizeKind.Large;
                case TileSizeKind.Large:
                default: return TileSizeKind.Small;
            }
        }
    }
}
