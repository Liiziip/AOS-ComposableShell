using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Windows.UI.ViewManagement;

namespace ComposableShell
{
    /// <summary>
    /// 提供特定于应用程序的行为，以补充默认的应用程序类。
    ///
    /// 这里额外挂了启动期诊断日志：任何未处理异常、以及第一次异常（first-chance）
    /// 都会写进 LocalState\diag.log，便于定位“一启动就被调试器断下”的位置。
    /// </summary>
    sealed partial class App : Application
    {
        public App()
        {
            Diag.Reset();
            Diag.Log("App ctor: begin");

            // 启动方式：普通窗口（Auto = 系统默认窗口化；不记忆上次的全屏状态）
            try
            {
                ApplicationView.PreferredLaunchWindowingMode = ApplicationViewWindowingMode.Auto;
                Diag.Log("App ctor: PreferredLaunchWindowingMode=Auto");
            }
            catch (Exception ex)
            {
                Diag.LogException("App ctor: PreferredLaunchWindowingMode", ex);
            }

            AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;

            try
            {
                this.InitializeComponent();
                Diag.Log("App ctor: InitializeComponent ok");
            }
            catch (Exception ex)
            {
                Diag.LogException("App.InitializeComponent", ex);
                throw;
            }

            this.Suspending += OnSuspending;
            this.UnhandledException += OnUnhandledException;
            Diag.Log("App ctor: done");
        }

        private static void OnFirstChanceException(object sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            Diag.LogFirstChance(e.Exception, "AppDomain");
        }

        private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            Diag.LogException("UnhandledException", e.Exception);
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            Diag.Log("OnLaunched: begin, state=" + e.PreviousExecutionState);

            try
            {
                Frame rootFrame = Window.Current.Content as Frame;

                // 不要在窗口已包含内容时重复应用程序初始化，
                // 只需确保窗口处于活动状态
                if (rootFrame == null)
                {
                    // 创建要充当导航上下文的框架，并导航到第一页
                    rootFrame = new Frame();
                    Diag.Log("OnLaunched: Frame created");

                    rootFrame.NavigationFailed += OnNavigationFailed;

                    if (e.PreviousExecutionState == ApplicationExecutionState.Terminated)
                    {
                        //TODO: 从之前挂起的应用程序加载状态
                    }

                    // 将框架放在当前窗口中
                    Window.Current.Content = rootFrame;
                    Diag.Log("OnLaunched: Frame set as window content");
                }

                if (e.PrelaunchActivated == false)
                {
                    if (rootFrame.Content == null)
                    {
                        Diag.Log("OnLaunched: navigating to MainPage");
                        rootFrame.Navigate(typeof(MainPage), e.Arguments);
                        Diag.Log("OnLaunched: Navigate returned");
                    }

                    // 确保当前窗口处于活动状态
                    Window.Current.Activate();
                    Diag.Log("OnLaunched: Activated");

                    // 系统会记住上次关闭时的窗口状态（上次若是全屏，这次启动会恢复成全屏）。
                    // 启动时若发现是全屏，立即退出，保证每次启动都是普通窗口。
                    try
                    {
                        var view = ApplicationView.GetForCurrentView();
                        if (view != null && view.IsFullScreenMode)
                        {
                            view.ExitFullScreenMode();
                            Diag.Log("OnLaunched: startup fullscreen exited");
                        }
                        else
                        {
                            Diag.Log("OnLaunched: startup not fullscreen");
                        }
                    }
                    catch (Exception ex)
                    {
                        Diag.LogException("OnLaunched: startup fullscreen check", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.LogException("OnLaunched", ex);
                throw;
            }
        }

        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            Diag.Log("OnNavigationFailed: " + (e.SourcePageType == null ? "<null>" : e.SourcePageType.FullName)
                + " / " + e.Exception);
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        private async void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                // 所有磁贴变更调用 SavePinsFromTilesAsync 时就已经进入 PinStore 的串行写队列；
                // 挂起时等队列里的最新快照刷盘，避免应用被挂起/回收时丢掉最后一次操作。
                await PinStore.FlushAsync();
            }
            catch (Exception ex)
            {
                Diag.LogException("App.Suspending.FlushPins", ex);
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
