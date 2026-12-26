using System.Management;

namespace EnergyStarNext;

/// <summary>主页“证据”一行用的电量读数：WMI BatteryStatus 的放电功率（毫瓦→瓦），3 秒缓存。</summary>
internal static class Metrics
{
    private static DateTime _last = DateTime.MinValue;
    private static (bool Online, double Watts) _cache = (true, 0);

    public static (bool Online, double Watts) Power()
    {
        if ((DateTime.Now - _last).TotalSeconds < 3) return _cache;
        _last = DateTime.Now;
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT PowerOnline, DischargeRate FROM BatteryStatus");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                bool online = Convert.ToBoolean(mo["PowerOnline"] ?? true);
                double w = online ? 0 : Convert.ToUInt32(mo["DischargeRate"] ?? 0u) / 1000.0;
                _cache = (online, w);
                break;
            }
        }
        catch
        {
            _cache = (!SysPower.IsOnBattery(), 0);
        }
        return _cache;
    }

    /// <summary>诊断包用：某个 WMI 类某属性的去重非空值（多个用 " | " 连接）。失败返回空串。</summary>
    public static string WmiList(string cls, string prop)
    {
        try
        {
            var vals = new List<string>();
            using var searcher = new ManagementObjectSearcher($"SELECT {prop} FROM {cls}");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                string v = (Convert.ToString(mo[prop]) ?? "").Trim();
                if (v.Length > 0 && !vals.Contains(v)) vals.Add(v);
            }
            return string.Join(" | ", vals);
        }
        catch { return ""; }
    }

    /// <summary>系统有没有电池（Win32_Battery 有记录）。台式机/无电池设备返回 false。</summary>
    public static bool HasBattery()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Battery");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                return true;
            }
        }
        catch { }
        return false;
    }
}
