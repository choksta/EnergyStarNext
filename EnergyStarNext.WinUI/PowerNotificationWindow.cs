using System.Runtime.InteropServices;

namespace EnergyStarNext;

/// <summary>
/// 隐藏顶层窗口，只为了收 WM_POWERBROADCAST：电源状态变化 / 睡眠恢复 / 显示器开关（GUID_CONSOLE_DISPLAY_STATE）。
/// shortcut: 消息只用于触发重新评估，不做任何阻塞操作；回调里自己 marshal 回 UI 线程。
/// </summary>
internal sealed class PowerNotificationWindow : IDisposable
{
    private const uint WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMPOWERSTATUSCHANGE = 0x0A;
    private const int PBT_APMRESUMESUSPEND = 0x07;
    private const int PBT_APMRESUMEAUTOMATIC = 0x12;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x0;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;

    // GUID_CONSOLE_DISPLAY_STATE {6fe69556-704a-47a0-8f24-c28d936fda47}
    private static readonly Guid DisplayStateGuid = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string name);

    private const string ExitRequestMessage = "EnergyStarNext.ExitRequest";
    private static PowerNotificationWindow? _instance;
    private static WndProc? _proc; // keep delegate alive
    private static uint _exitMsg;
    private IntPtr _hwnd;
    private IntPtr _displayNotify;
    private readonly Action<bool> _onPower;       // true = 从睡眠恢复，false = 电源状态变化（AC↔电池）
    private readonly Action<bool> _onDisplayOff;  // true = 显示器关闭，false = 点亮/变暗恢复
    private readonly Action _onExitRequest;       // 安装器/升级脚本通过 --exit 请求优雅退出

    public PowerNotificationWindow(Action<bool> onPower, Action<bool> onDisplayOff, Action onExitRequest)
    {
        _onPower = onPower;
        _onDisplayOff = onDisplayOff;
        _onExitRequest = onExitRequest;
        _exitMsg = RegisterWindowMessageW(ExitRequestMessage);
        _instance = this;
        _proc = StaticWndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = _proc,
            hInstance = GetModuleHandleW(null),
            lpszClassName = "EnergyStarNextPowerWnd",
        };
        RegisterClassExW(ref wc);
        // 必须是顶层隐藏窗口：message-only 窗口收不到广播消息
        _hwnd = CreateWindowExW(WS_EX_TOOLWINDOW, wc.lpszClassName!, "", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd != IntPtr.Zero)
        {
            var guid = DisplayStateGuid;
            _displayNotify = RegisterPowerSettingNotification(_hwnd, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (_displayNotify == IntPtr.Zero) Log.Info("display notify: register failed " + Marshal.GetLastWin32Error());
        }
        else
        {
            Log.Info("power window: create failed " + Marshal.GetLastWin32Error());
        }
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_exitMsg != 0 && msg == _exitMsg && _instance != null)
        {
            try { _instance._onExitRequest(); } catch { }
            return IntPtr.Zero;
        }
        if (msg == WM_POWERBROADCAST && _instance != null)
        {
            int ev = wParam.ToInt32();
            try
            {
                if (ev == PBT_APMPOWERSTATUSCHANGE || ev == PBT_APMRESUMESUSPEND || ev == PBT_APMRESUMEAUTOMATIC)
                {
                    _instance._onPower(ev != PBT_APMPOWERSTATUSCHANGE);
                }
                else if (ev == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                {
                    // POWERBROADCAST_SETTING { GUID PowerSetting; DWORD DataLength; BYTE Data[]; }
                    var guid = Marshal.PtrToStructure<Guid>(lParam);
                    if (guid == DisplayStateGuid)
                    {
                        int state = Marshal.ReadInt32(lParam, 16 + 4); // 0 = 熄屏, 1 = 亮, 2 = 变暗
                        _instance._onDisplayOff(state == 0);
                    }
                }
            }
            catch { }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (ReferenceEquals(_instance, this)) _instance = null;
        if (_displayNotify != IntPtr.Zero) { UnregisterPowerSettingNotification(_displayNotify); _displayNotify = IntPtr.Zero; }
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
    }
}
