using System;
using System.Threading.Tasks;
using Windows.Graphics.Display;

namespace ComposableShell
{
    // 系统屏幕亮度：公开 WinRT API 只有 BrightnessOverride
    //   （没有「读当前亮度」的公开 API；GetLevelForScenario(DefaultBrightness) 只是试一下）。
    //   GetForCurrentView() 必须在主 UI 线程调用；IsSupported=false 或任何异常 → 视为不可用，
    //   调用方静默忽略（兜底：什么都不做，滑块保持纯视觉）。
    // 文档：https://learn.microsoft.com/en-us/uwp/api/windows.graphics.display.brightnessoverride
    internal static class SystemBrightness
    {
        private static BrightnessOverride _bo;
        private static bool _initTried;
        private static bool _supported;

        public static bool IsSupported
        {
            get { return _supported; }
        }

        // 主 UI 线程调用
        public static void Initialize()
        {
            if (_initTried)
            {
                return;
            }

            _initTried = true;

            // 优先用「系统级」对象（不绑定 CoreWindow，切到别的应用/视图停用时覆盖不会被系统收回），
            // 拿不到再退回 GetForCurrentView()（必须在主 UI 线程调用）。
            try
            {
                _bo = BrightnessOverride.GetDefaultForSystem();
                Diag.Log("Brightness: got GetDefaultForSystem");
            }
            catch (Exception ex)
            {
                Diag.LogException("SystemBrightness.Initialize(GetDefaultForSystem)", ex);
                try
                {
                    _bo = BrightnessOverride.GetForCurrentView();
                    Diag.Log("Brightness: got GetForCurrentView");
                }
                catch (Exception ex2)
                {
                    Diag.LogException("SystemBrightness.Initialize(GetForCurrentView)", ex2);
                    _bo = null;
                }
            }

            try
            {
                _supported = _bo != null && _bo.IsSupported;
            }
            catch (Exception ex)
            {
                Diag.LogException("SystemBrightness.Initialize(IsSupported)", ex);
                _supported = false;
            }

            if (!_supported)
            {
                _bo = null;
            }
        }

        // 读当前亮度：公开 API 没有这个能力，只有 GetLevelForScenario(DefaultBrightness) 可以试。
        // 失败返回 -1（调用方保持滑块原值）。
        public static double TryGetCurrentLevel()
        {
            if (_bo == null || !_supported)
            {
                return -1.0;
            }

            try
            {
                double v = _bo.GetLevelForScenario(DisplayBrightnessScenario.DefaultBrightness);
                if (v >= 0.0 && v <= 1.0)
                {
                    return v;
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("SystemBrightness.TryGetCurrentLevel", ex);
            }

            return -1.0;
        }

        // 拖动中：设置 override 亮度并开始覆盖（立即生效）
        public static void SetLevel(double level)
        {
            if (_bo == null || !_supported)
            {
                return;
            }

            try
            {
                double v = Math.Max(0.0, Math.Min(1.0, level));
                _bo.SetBrightnessLevel(v, DisplayBrightnessOverrideOptions.None);
                if (!_bo.IsOverrideActive)
                {
                    _bo.StartOverride();
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("SystemBrightness.SetLevel", ex);
            }
        }

        // 松手：把 override 提交到用户设置，但**不** StopOverride。
        // 实测（2026-12-16 00:18 日志）：SaveForSystemAsync 返回 true，但随后 StopOverride 亮度仍弹回
        // 覆盖前的值（0.54），说明提交没有真正写进「用户亮度设置」。
        // 因此保持覆盖激活（亮度停在用户刚设的值上）；下次拖动只是 SetBrightnessLevel + 已激活的覆盖。
        // 代价：应用退出后覆盖释放，亮度会回到进入前的系统值；覆盖期间系统设置里的亮度滑块/亮度键不起作用。
        public static async Task CommitAsync()
        {
            if (_bo == null || !_supported)
            {
                return;
            }

            try
            {
                bool saved = await BrightnessOverride.SaveForSystemAsync(_bo);
                Diag.Log("Brightness: SaveForSystemAsync=" + saved + " level=" + _bo.BrightnessLevel.ToString("0.###") + " active=" + _bo.IsOverrideActive);
            }
            catch (Exception ex)
            {
                Diag.LogException("SystemBrightness.CommitAsync", ex);
            }
        }
    }
}
