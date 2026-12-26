using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace EnergyStarNext;

internal static class SysPower
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static bool IsOnBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var s)) return false;
            if (s.BatteryFlag == 128) return false; // 128 = 没有系统电池（台式机 / 无电池设备）：一律按“插电”处理
            return s.ACLineStatus == 0;
        }
        catch { }
        return false;
    }

    /// <summary>直流叠加电源模式（Settings &gt; 系统 &gt; 电源下的“最佳电源效率/最佳性能/平衡”）。</summary>
    public static string OverlayName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes");
            string id = (key?.GetValue("ActiveOverlayDcPowerScheme") as string ?? "").Trim('{', '}').ToLowerInvariant();
            return id switch
            {
                "961cc777-2547-4f9d-8174-7d86181b8a7a" => "最佳电源效率",
                "ded574b5-45a0-4f42-8737-46345c09c238" => "最佳性能",
                _ => "平衡",
            };
        }
        catch { return "未知"; }
    }

    public static bool HibernateEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
            if (Convert.ToInt32(key?.GetValue("HibernateEnabled") ?? 0) != 1) return false;
            // 注册表可能是 1 但休眠文件因磁盘空间不足没建出来（powercfg /a 报 0xc000007f，休眠实际不可用）：
            // 必须 hiberfil.sys 也在，才算真的启用
            string root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
            return File.Exists(Path.Combine(root, "hiberfil.sys"));
        }
        catch { return false; }
    }

    /// <summary>弹 UAC 运行一条命令（隐藏窗口），返回退出码是否为 0；用户取消 UAC 返回 false。</summary>
    public static bool RunElevated(string command)
    {
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{command}\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>弹 UAC 运行：启用休眠 + 离电 15 分钟自动休眠。返回退出码，-2 表示用户取消 UAC。</summary>
    public static int RunPowerTune()
    {
        var psi = new ProcessStartInfo(
            "powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"powercfg /hibernate on; powercfg /change hibernate-timeout-dc 15\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi);
            p?.WaitForExit();
            return p?.ExitCode ?? -1;
        }
        catch (Win32Exception) { return -2; }
    }
}
