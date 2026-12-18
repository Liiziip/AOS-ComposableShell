using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace ComposableShell.Controls
{
    /// <summary>
    /// 卸载确认下拉面板：视觉和 AppContextMenu 同一套（宽 240、#2B2B2B 底、1px #767676 外框），
    /// 内容按实机截图：提示文字 + 右下角扁平灰 "Uninstall" 按钮，没有取消按钮
    /// （点面板外取消，由宿主页面弹层背板处理）。
    /// 点 Uninstall 触发 <see cref="Confirmed"/>，宿主把已有的卸载确认事件挂上来即可。
    /// </summary>
    public sealed partial class UninstallConfirm : UserControl
    {
        public UninstallConfirm()
        {
            this.InitializeComponent();
        }

        /// <summary>点了 Uninstall 按钮。</summary>
        public event EventHandler Confirmed;

        /// <summary>提示文字。</summary>
        public string Message
        {
            get => MessageText.Text;
            set => MessageText.Text = value ?? string.Empty;
        }

        /// <summary>确认按钮文字。</summary>
        public string OkText
        {
            get => OkLabel.Text;
            set => OkLabel.Text = value ?? string.Empty;
        }

        private void Uninstall_Click(object sender, RoutedEventArgs e)
        {
            Confirmed?.Invoke(this, EventArgs.Empty);
        }
    }
}
