using System;
using System.IO;
using System.Text;
using Windows.Storage;

namespace ComposableShell
{
    /// <summary>
    /// 最小侵入的启动期诊断日志。
    /// 只写文本文件，不参与任何界面逻辑。
    /// </summary>
    internal static class Diag
    {
        private static readonly object Gate = new object();
        private static string _path;
        private static int _firstChanceCount;

        internal static string LogPath
        {
            get { EnsurePath(); return _path; }
        }

        private static void EnsurePath()
        {
            if (_path != null)
            {
                return;
            }

            try
            {
                _path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "diag.log");
            }
            catch
            {
                try
                {
                    _path = Path.Combine(Path.GetTempPath(), "ComposableShell-diag.log");
                }
                catch
                {
                    _path = null;
                }
            }
        }

        internal static void Reset()
        {
            EnsurePath();
            if (_path == null)
            {
                return;
            }

            try
            {
                lock (Gate)
                {
                    File.WriteAllText(_path, "", Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败不能影响启动
            }
        }

        internal static void Log(string message)
        {
            EnsurePath();
            if (_path == null)
            {
                return;
            }

            try
            {
                lock (Gate)
                {
                    File.AppendAllText(
                        _path,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败不能影响启动
            }
        }

        internal static void LogException(string origin, Exception ex)
        {
            if (ex == null)
            {
                Log("[" + origin + "] <null exception>");
                return;
            }

            Log("[" + origin + "] " + ex.GetType().FullName + "  HResult=0x" + ex.HResult.ToString("X8") + Environment.NewLine
                + "            Message: " + ex.Message + Environment.NewLine
                + "            Stack:   " + ex.StackTrace);
        }

        internal static void LogFirstChance(Exception ex, string origin)
        {
            if (_firstChanceCount >= 40)
            {
                return;
            }

            _firstChanceCount++;
            Log("[FIRSTCHANCE #" + _firstChanceCount + " from " + origin + "] "
                + (ex == null ? "<null>" : ex.GetType().FullName + " 0x" + ex.HResult.ToString("X8") + " : " + ex.Message));
        }
    }
}