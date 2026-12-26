using System.Management;

namespace EnergyStarNext;

/// <summary>主页“证据”一行 / 能耗账本用的电量读数：WMI BatteryStatus 的放电功率（毫瓦→瓦）、剩余容量、满充容量。</summary>
internal static class Metrics
{
    private static DateTime _last = DateTime.MinValue;
    private static (bool Online, double Watts) _cache = (true, 0);
    private static double _fullMWh;

    /// <summary>一次电池读数（W）。Online=true 表示接着电源（放电功率 0）。</summary>
    public readonly record struct BatteryReading(bool Online, double Watts, double RemainingMWh, double FullMWh);

    /// <summary>界面每秒刷新用的缓存版（3 秒）。</summary>
    public static (bool Online, double Watts) Power()
    {
        if ((DateTime.Now - _last).TotalSeconds < 3) return _cache;
        _last = DateTime.Now;
        var r = Read();
        _cache = (r.Online, r.Watts);
        return _cache;
    }

    /// <summary>电池满充容量（mWh），读不到返回 0。</summary>
    public static double FullCapacityMWh => _fullMWh;

    /// <summary>直接读一次电池状态（不缓存，给能耗账本 5 秒采样与 A/B 实测用）。失败按插电、0W 兜底。</summary>
    public static BatteryReading Read()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT PowerOnline, DischargeRate, RemainingCapacity FROM BatteryStatus");
            foreach (var obj in searcher.Get())
            {
                using var mo = (ManagementObject)obj;
                bool online = Convert.ToBoolean(mo["PowerOnline"] ?? true);
                double watts = online ? 0 : Convert.ToUInt32(mo["DischargeRate"] ?? 0u) / 1000.0;
                double rem = Convert.ToUInt32(mo["RemainingCapacity"] ?? 0u);
                if (_fullMWh <= 0) _fullMWh = ReadFullMWh();
                return new BatteryReading(online, watts, rem, _fullMWh);
            }
        }
        catch { }
        return new BatteryReading(!SysPower.IsOnBattery(), 0, 0, _fullMWh);
    }

    private static double ReadFullMWh()
    {
        try
        {
            using var s = new ManagementObjectSearcher("root\\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity");
            foreach (var o in s.Get())
            {
                using var mo = (ManagementObject)o;
                return Convert.ToUInt32(mo["FullChargedCapacity"] ?? 0u);
            }
        }
        catch { }
        return 0;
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
