using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace EnergyStarNext;

internal sealed class StandbyDiagInfo
{
    public bool ModernStandby { get; set; }       // 待机 (S0 低电量待机) 连接的网络
    public bool S3Supported { get; set; }
    public bool HibernateSupported { get; set; }
    public int LastWakeCount { get; set; } = -1;  // -1 = 没读到
    public string LastWakeSource { get; set; } = "";
    public List<string> WakeArmed { get; set; } = new();
    public bool Ok => ModernStandby || S3Supported || HibernateSupported || LastWakeCount >= 0;
}

/// <summary>
/// 待机诊断（无需管理员）：powercfg /a 睡眠状态、/lastwake 上次唤醒、/devicequery wake_armed 能唤醒机器的设备。
/// 完整的 Modern Standby 会话报告（powercfg /sleepstudy）需要管理员，界面里另给入口按需提权生成。
/// 解析是纯函数，可自检（中英文系统输出都兼容）。
/// </summary>
internal static class StandbyDiag
{
    public static StandbyDiagInfo Read()
    {
        var info = new StandbyDiagInfo();
        try
        {
            ParseSleepStates(Run("powercfg", "/a"), info);
            ParseLastWake(Run("powercfg", "/lastwake"), info);
            string armed = Run("powercfg", "/devicequery wake_armed") ?? "";
            foreach (var line in armed.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 0) info.WakeArmed.Add(t);
            }
        }
        catch (Exception ex) { Log.Info("standby diag failed: " + ex.Message); }
        return info;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] src, int srcLen, [Out] char[]? dst, int dstLen);

    private static string Run(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            using var ms = new MemoryStream();
            var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
            p.WaitForExit(8000);
            copy.Wait(2000);
            return Decode(ms.ToArray());
        }
        catch (Exception ex)
        {
            Log.Info($"standby diag: {exe} {args} failed: {ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// 解码控制台程序被重定向时的输出：powercfg 按 OEM 代码页写管道（中文系统是 GBK/936），不是 UTF-8。
    /// 依次判断：UTF-16LE（带 BOM 或奇数位大量 0）→ 严格 UTF-8 → 系统 OEM 代码页（MultiByteToWideChar）。
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return "";
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        int zeros = 0;
        foreach (byte b in bytes) if (b == 0) zeros++;
        if (zeros > 0 && bytes.Length % 2 == 0 && zeros * 4 >= bytes.Length) return Encoding.Unicode.GetString(bytes);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { }
        try
        {
            uint cp = GetOEMCP();
            int need = MultiByteToWideChar(cp, 0, bytes, bytes.Length, null, 0);
            if (need > 0)
            {
                var buf = new char[need];
                int got = MultiByteToWideChar(cp, 0, bytes, bytes.Length, buf, need);
                if (got > 0) return new string(buf, 0, got);
            }
        }
        catch { }
        return Encoding.Latin1.GetString(bytes);
    }

    /// <summary>解析 powercfg /a 的输出：只认「可用」那一段里的睡眠状态（S0 低电量待机 / S3 / 休眠）。</summary>
    public static void ParseSleepStates(string? text, StandbyDiagInfo info)
    {
        if (string.IsNullOrEmpty(text)) return;
        bool inUnavailable = false;
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            // 中文：「此系统上没有以下睡眠状态:」；英文：「The following sleep states are not available on this system:」
            if (line.Contains("没有以下") || line.Contains("not available", StringComparison.OrdinalIgnoreCase))
            {
                inUnavailable = true;
                continue;
            }
            if (inUnavailable) continue;
            if (Regex.IsMatch(line, @"\bS0\b") && (line.Contains("低电量") || line.Contains("Low Power Idle", StringComparison.OrdinalIgnoreCase)))
                info.ModernStandby = true;
            else if (Regex.IsMatch(line, @"\bS3\b"))
                info.S3Supported = true;
            else if (line.Contains("休眠") || Regex.IsMatch(line, @"\bHibernate\b", RegexOptions.IgnoreCase))
                info.HibernateSupported = true;
        }
    }

    /// <summary>解析 powercfg /lastwake：唤醒历史计数 + 最近一次唤醒源的类型。</summary>
    public static void ParseLastWake(string? text, StandbyDiagInfo info)
    {
        if (string.IsNullOrEmpty(text)) return;
        var m = Regex.Match(text, @"(?:计数|Count)\s*[-:：]\s*(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int n)) info.LastWakeCount = n;
        if (info.LastWakeCount <= 0) { info.LastWakeSource = ""; return; }
        var types = new List<string>();
        foreach (Match tm in Regex.Matches(text, @"(?:类型|Type)\s*[:：]\s*(.+)"))
        {
            string v = tm.Groups[1].Value.Trim();
            if (v.Length > 0 && !types.Contains(v)) types.Add(v);
        }
        info.LastWakeSource = string.Join(" / ", types);
    }
}
