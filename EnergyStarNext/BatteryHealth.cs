using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace EnergyStarNext;

internal sealed class BatteryHealthInfo
{
    public double DesignMWh { get; set; }
    public double FullMWh { get; set; }
    public int? Cycles { get; set; }
    public bool Ok => FullMWh > 0 || DesignMWh > 0 || Cycles.HasValue;
    /// <summary>相对设计容量的损耗百分比（满充低于设计时为正）。</summary>
    public double WearPct => DesignMWh > 0 && FullMWh > 0 ? Math.Max(0, (1 - FullMWh / DesignMWh) * 100) : 0;
}

/// <summary>从 powercfg /batteryreport 的 HTML 读电池健康（设计容量 / 满充容量 / 循环次数）；无需管理员。</summary>
internal static class BatteryHealth
{
    public static BatteryHealthInfo? Read()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"esn-battery-{Guid.NewGuid():N}.html");
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg", $"/batteryreport /output \"{tmp}\"")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            p?.WaitForExit(15000);
            if (!File.Exists(tmp)) return null;
            var info = ParseHtml(File.ReadAllText(tmp));
            return info.Ok ? info : null;
        }
        catch (Exception ex)
        {
            Log.Info("battery health failed: " + ex.Message);
            return null;
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    /// <summary>纯解析函数，自检直接喂样例 HTML。</summary>
    public static BatteryHealthInfo ParseHtml(string html)
    {
        var r = new BatteryHealthInfo
        {
            DesignMWh = ParseMWh(html, "DESIGN CAPACITY"),
            FullMWh = ParseMWh(html, "FULL CHARGE CAPACITY"),
        };
        var cm = Regex.Match(html, @"CYCLE COUNT</span></td><td>\s*([0-9,]+)\s*</td>", RegexOptions.IgnoreCase);
        if (cm.Success && int.TryParse(cm.Groups[1].Value.Replace(",", ""), out int cyc)) r.Cycles = cyc;
        return r;
    }

    private static double ParseMWh(string html, string label)
    {
        var m = Regex.Match(html, Regex.Escape(label) + @"</span></td><td>\s*([0-9.,]+)\s*mWh\s*</td>", RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        return double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
    }
}
