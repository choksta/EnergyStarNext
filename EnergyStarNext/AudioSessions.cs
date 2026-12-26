using System.Runtime.InteropServices;

namespace EnergyStarNext;

/// <summary>
/// 正在播放音频的进程（CoreAudio 会话枚举：IMMDeviceEnumerator → IAudioSessionManager2 → IAudioSessionControl2）。
/// 只读公开 COM 接口、无需管理员。听歌/看视频的程序常没有可见窗口、也早已超过“最近用过”的窗口，
/// 不加这一层就会被节流甚至进熄屏深档（卡顿 / 断流）。
/// 任何失败（没有声卡、音频服务停了、COM 异常）一律当空集处理，绝不影响主流程。
/// </summary>
internal static class AudioSessions
{
    private const int E_RENDER = 0;
    private const uint DEVICE_STATE_ACTIVE = 0x1;
    private const int AUDIO_SESSION_STATE_ACTIVE = 1;
    private const int CLSCTX_ALL = 0x17;

    // 2 秒缓存：前台切换会频繁触发 RunPass，不必每次都枚举一遍 COM
    private static readonly object CacheGate = new();
    private static HashSet<int>? _cache;
    private static long _cacheTick;

    /// <summary>当前正在输出音频的进程 PID 集合（失败返回空集）。</summary>
    public static HashSet<int> ActivePids()
    {
        lock (CacheGate)
        {
            long now = Environment.TickCount64;
            if (_cache != null && now - _cacheTick < 2000) return new HashSet<int>(_cache);
        }
        var pids = Query();
        lock (CacheGate) { _cache = pids; _cacheTick = Environment.TickCount64; }
        return new HashSet<int>(pids);
    }

    private static HashSet<int> Query()
    {
        var pids = new HashSet<int>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(E_RENDER, DEVICE_STATE_ACTIVE, out devices) != 0 || devices == null) return pids;
            if (devices.GetCount(out uint count) != 0) return pids;
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? dev = null;
                try
                {
                    if (devices.Item(i, out dev) != 0 || dev == null) continue;
                    Guid iid = typeof(IAudioSessionManager2).GUID;
                    if (dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0 || mgrObj == null) continue;
                    IAudioSessionManager2? mgr = mgrObj as IAudioSessionManager2;
                    if (mgr == null) { Marshal.ReleaseComObject(mgrObj); continue; }
                    try
                    {
                        if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator? sessions) != 0 || sessions == null) continue;
                        try
                        {
                            if (sessions.GetCount(out int n) != 0) continue;
                            for (int j = 0; j < n; j++)
                            {
                                object? raw = null;
                                try
                                {
                                    if (sessions.GetSession(j, out raw) != 0 || raw == null) continue;
                                    var ctl = raw as IAudioSessionControl2;
                                    if (ctl == null) continue;
                                    if (ctl.GetState(out int state) != 0 || state != AUDIO_SESSION_STATE_ACTIVE) continue;
                                    if (ctl.GetProcessId(out uint pid) != 0 || pid <= 4) continue;
                                    pids.Add((int)pid);
                                }
                                catch { }
                                finally { if (raw != null) Marshal.ReleaseComObject(raw); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(sessions); }
                    }
                    finally { Marshal.ReleaseComObject(mgr); }
                }
                catch { }
                finally { if (dev != null) Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        finally
        {
            if (devices != null) Marshal.ReleaseComObject(devices);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
        return pids;
    }

    // --- CoreAudio COM 契约（vtable 顺序必须与编号接口一致，别随意调整顺序/增删方法） ---

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint streamFlags, out IntPtr audioVolume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
        [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl（基接口方法与上面保持完全一致的顺序）
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(ref Guid groupingParam, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }
}
