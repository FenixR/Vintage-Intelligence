using System.Runtime.InteropServices;

namespace VSModToolkit.Core.DebugBridge;

internal static class WindowsClientSilencer
{
    private static readonly IntPtr HwndBottom = new(1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    internal static IntPtr CaptureForegroundWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        try
        {
            return GetForegroundWindow();
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    internal static (bool WindowSentBehind, bool AudioMuted) SuppressWindowAndAudio(int pid, IntPtr previousForeground)
    {
        if (!OperatingSystem.IsWindows() || pid <= 0)
        {
            return (false, false);
        }

        bool sentBehind = TrySendProcessWindowsBehind(pid, previousForeground);
        bool muted = TryMuteProcessAudio(pid);
        return (sentBehind, muted);
    }

    private static bool TrySendProcessWindowsBehind(int pid, IntPtr previousForeground)
    {
        try
        {
            bool any = false;
            IntPtr fg = GetForegroundWindow();
            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out uint winPid);
                if (winPid != (uint)pid || !IsWindowVisible(hWnd))
                {
                    return true;
                }

                SetWindowPos(hWnd, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
                any = true;

                if (hWnd == fg && previousForeground != IntPtr.Zero && previousForeground != hWnd && IsWindow(previousForeground))
                {
                    SetForegroundWindow(previousForeground);
                }
                return true;
            }, IntPtr.Zero);
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryMuteProcessAudio(int pid)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        object? enumeratorObj = null;
        IMMDevice? device = null;
        object? managerObj = null;
        IAudioSessionEnumerator? sessionEnum = null;
        bool mutedAny = false;
        try
        {
            var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var type = Type.GetTypeFromCLSID(clsid);
            if (type is null)
            {
                return false;
            }

            enumeratorObj = Activator.CreateInstance(type);
            if (enumeratorObj is not IMMDeviceEnumerator enumerator)
            {
                return false;
            }

            if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device) != 0 || device is null)
            {
                return false;
            }

            var iidManager = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iidManager, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out managerObj) != 0 ||
                managerObj is not IAudioSessionManager2 manager)
            {
                return false;
            }

            if (manager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
            {
                return false;
            }

            if (sessionEnum.GetCount(out int count) != 0)
            {
                return false;
            }

            var emptyGuid = Guid.Empty;
            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl is null)
                    {
                        continue;
                    }

                    if (ctrl is IAudioSessionControl2 ctrl2 &&
                        ctrl2.GetProcessId(out uint sessionPid) == 0 &&
                        sessionPid == (uint)pid &&
                        ctrl is ISimpleAudioVolume vol)
                    {
                        vol.SetMute(true, ref emptyGuid);
                        mutedAny = true;
                    }
                }
                finally
                {
                    if (ctrl is not null) Marshal.ReleaseComObject(ctrl);
                }
            }

            return mutedAny;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (sessionEnum is not null) Marshal.ReleaseComObject(sessionEnum);
            if (managerObj is not null) Marshal.ReleaseComObject(managerObj);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumeratorObj is not null) Marshal.ReleaseComObject(enumeratorObj);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr audioVolume);
        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);
        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl vtable slots (9 methods) must precede IAudioSessionControl2 methods.
        int GetState(out int state);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        int GetGroupingParam(out Guid groupingId);
        int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);
        int RegisterAudioSessionNotification(IntPtr client);
        int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig]
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig]
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig]
        int GetProcessId(out uint retVal);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig]
        int GetMasterVolume(out float level);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
