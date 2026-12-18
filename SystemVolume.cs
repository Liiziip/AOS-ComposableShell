using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media.Devices;

namespace ComposableShell
{
    // 系统主音量：WinRT 没有直接 API，走 Win32 COM 互操作
    //   ActivateAudioInterfaceAsync（Mmdevapi.dll）→ IAudioEndpointVolume
    // 文档：https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-activateaudiointerfaceasync
    // 这条激活路径是微软明确为 UWP/AppContainer 开放的（"explicitly safe activations" 里就包含 audio render + IAudioEndpointVolume），
    // 不需要 runFullTrust 能力。
    internal static class SystemVolume
    {
        private const string Mmdevapi = "Mmdevapi.dll";

        private static readonly Guid IidAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        [DllImport(Mmdevapi, ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [In, MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [In] ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        private static IAudioEndpointVolume _endpoint;
        private static Task<IAudioEndpointVolume> _activateTask;
        private static VolumeCallback _callback;
        private static Action _changedHandler;

        // ==================== 对外接口 ====================

        public static async Task<double> GetVolumeAsync()
        {
            IAudioEndpointVolume v = await GetEndpointAsync().ConfigureAwait(false);
            v.GetMasterVolumeLevelScalar(out float level);
            return level;
        }

        public static async Task SetVolumeAsync(double scalar)
        {
            IAudioEndpointVolume v = await GetEndpointAsync().ConfigureAwait(false);
            Guid ctx = Guid.Empty;
            v.SetMasterVolumeLevelScalar((float)Math.Max(0.0, Math.Min(1.0, scalar)), ref ctx);
        }

        public static async Task<bool> GetMuteAsync()
        {
            IAudioEndpointVolume v = await GetEndpointAsync().ConfigureAwait(false);
            v.GetMute(out bool mute);
            return mute;
        }

        public static async Task SetMuteAsync(bool mute)
        {
            IAudioEndpointVolume v = await GetEndpointAsync().ConfigureAwait(false);
            Guid ctx = Guid.Empty;
            v.SetMute(mute, ref ctx);
        }

        // 注册一次「音量被外部改动」的回调（音量键、其他应用、系统 UI）。
        // 回调在后台线程触发，调用方自己切回 UI 线程。
        public static async Task SubscribeAsync(Action onChanged)
        {
            _changedHandler = onChanged;
            IAudioEndpointVolume v = await GetEndpointAsync().ConfigureAwait(false);
            if (_callback == null)
            {
                _callback = new VolumeCallback(OnExternalChange);
                v.RegisterControlChangeNotify(_callback);
            }
        }

        public static Task UnsubscribeAsync()
        {
            _changedHandler = null;
            if (_callback != null && _endpoint != null)
            {
                try
                {
                    _endpoint.UnregisterControlChangeNotify(_callback);
                }
                catch
                {
                    // 忽略：注销失败不影响使用
                }
            }

            return Task.CompletedTask;
        }

        // 默认播放设备换了（插拔耳机等）时把缓存清掉，下次重新激活
        public static void Reset()
        {
            _endpoint = null;
            _activateTask = null;
            _callback = null;
        }

        // ==================== 内部 ====================

        private static void OnExternalChange()
        {
            Action h = _changedHandler;
            if (h != null)
            {
                try
                {
                    h();
                }
                catch
                {
                    // 回调里不要抛
                }
            }
        }

        private static async Task<IAudioEndpointVolume> GetEndpointAsync()
        {
            if (_endpoint != null)
            {
                return _endpoint;
            }

            Task<IAudioEndpointVolume> task = _activateTask;
            if (task == null)
            {
                task = ActivateAsync();
                _activateTask = task;
            }

            try
            {
                _endpoint = await task.ConfigureAwait(false);
                return _endpoint;
            }
            catch
            {
                _activateTask = null;
                throw;
            }
        }

        private static async Task<IAudioEndpointVolume> ActivateAsync()
        {
            string endpointId = MediaDevice.GetDefaultAudioRenderId(AudioDeviceRole.Default);
            if (string.IsNullOrEmpty(endpointId))
            {
                throw new InvalidOperationException("No default audio render device.");
            }

            // 注意：ActivateAudioInterfaceAsync 要的是「设备接口路径」，不是端点 ID。
            // MediaDevice.GetDefaultAudioRenderId 返回 {0.0.0.00000000}.{guid}，
            // 必须拼成 \\?\SWD#MMDEVAPI#{端点ID}#{DEVINTERFACE_AUDIO_RENDER} 才能激活
            // （实测：只传端点 ID 会返回 0x80070002 文件找不到）。
            string path = "\\\\?\\SWD#MMDEVAPI#" + endpointId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
            try
            {
                return await ActivateOnceAsync(path).ConfigureAwait(false);
            }
            catch
            {
                // 兜底：从设备枚举里按端点 ID 匹配真实路径
                string alt = await TryFindDevicePathAsync(endpointId).ConfigureAwait(false);
                if (alt != null && !string.Equals(alt, path, StringComparison.OrdinalIgnoreCase))
                {
                    return await ActivateOnceAsync(alt).ConfigureAwait(false);
                }

                throw;
            }
        }

        private static async Task<string> TryFindDevicePathAsync(string endpointId)
        {
            try
            {
                Windows.Devices.Enumeration.DeviceInformationCollection all =
                    await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                        Windows.Devices.Enumeration.DeviceClass.AudioRender);
                foreach (Windows.Devices.Enumeration.DeviceInformation di in all)
                {
                    if (di.Id != null && di.Id.IndexOf(endpointId, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return di.Id;
                    }
                }
            }
            catch
            {
                // 枚举失败就忽略，走构造路径
            }

            return null;
        }

        private static async Task<IAudioEndpointVolume> ActivateOnceAsync(string deviceInterfacePath)
        {
            var handler = new CompletionHandler();
            Guid iid = IidAudioEndpointVolume;
            IActivateAudioInterfaceAsyncOperation op;
            ActivateAudioInterfaceAsync(deviceInterfacePath, ref iid, IntPtr.Zero, handler, out op);

            return await handler.Task.ConfigureAwait(false);
        }

        // IAgileObject：让托管 CCW 成为 agile 对象。
        // 在 STA 线程（UWP 的 UI 线程就是 STA）调用 ActivateAudioInterfaceAsync 时，
        // 如果 completionHandler 不是 agile 对象，调用本身就会返回 E_ILLEGAL_METHOD_CALL (0x8000000E)。
        // 实测：不实现这个标记接口 → 0x8000000E；实现了 → 正常激活。
        [ComImport]
        [Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject
        {
        }

        private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            private readonly TaskCompletionSource<IAudioEndpointVolume> _tcs =
                new TaskCompletionSource<IAudioEndpointVolume>();

            public Task<IAudioEndpointVolume> Task
            {
                get { return _tcs.Task; }
            }

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    int hr = activateOperation.GetActivateResult(out int activateResult, out object iface);
                    if (hr != 0)
                    {
                        _tcs.TrySetException(Marshal.GetExceptionForHR(hr));
                        return;
                    }

                    if (activateResult != 0)
                    {
                        _tcs.TrySetException(Marshal.GetExceptionForHR(activateResult));
                        return;
                    }

                    var endpoint = iface as IAudioEndpointVolume;
                    if (endpoint == null)
                    {
                        _tcs.TrySetException(new InvalidCastException("Activated interface is not IAudioEndpointVolume."));
                        return;
                    }

                    _tcs.TrySetResult(endpoint);
                }
                catch (Exception ex)
                {
                    _tcs.TrySetException(ex);
                }
            }
        }

        private sealed class VolumeCallback : IAudioEndpointVolumeCallback, IAgileObject
        {
            private readonly Action _onChanged;

            public VolumeCallback(Action onChanged)
            {
                _onChanged = onChanged;
            }

            public void OnNotify(IntPtr pNotify)
            {
                Action h = _onChanged;
                if (h != null)
                {
                    h();
                }
            }
        }

        // ==================== COM 接口 ====================

        [ComImport]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport]
        [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig]
            int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport]
        [Guid("657804FA-D6AD-4496-8A60-352752AF4F89")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolumeCallback
        {
            void OnNotify(IntPtr pNotify);
        }

        [ComImport]
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            void RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

            void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);

            void GetChannelCount(out uint pnChannelCount);

            void SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);

            void SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);

            void GetMasterVolumeLevel(out float pfLevelDB);

            void GetMasterVolumeLevelScalar(out float pfLevel);

            void SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);

            void SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);

            void GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

            void GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

            void SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);

            void GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);

            void GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);

            void VolumeStepUp(ref Guid pguidEventContext);

            void VolumeStepDown(ref Guid pguidEventContext);

            void QueryHardwareSupport(out uint pdwHardwareSupportMask);

            void GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
        }
    }
}
