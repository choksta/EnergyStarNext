using System.Diagnostics;

namespace EnergyStarNext;

internal readonly record struct ProcCpuSample(int Pid, string Name, double CpuMs);

internal sealed class ProcEnergyRow
{
    public int Pid { get; set; }
    public string Name { get; set; } = "";
    public double CpuMs { get; set; }
    public double AvgCpuPct { get; set; }
}

/// <summary>
/// 按进程累计 CPU 时间，给「进程能量影响排行」用。只反映 CPU 占用（相对整机容量），不等同于耗电瓦数。
/// 纯逻辑（Tick/Top）可自检。
/// </summary>
internal sealed class ProcessEnergyTracker
{
    private sealed class Acc { public int Pid; public string Name = ""; public double CpuMs; }

    private readonly Dictionary<int, Acc> _acc = new();
    private readonly Dictionary<int, (string Name, double CpuMs)> _last = new();
    private double _elapsedMs;

    public double ElapsedSec => _elapsedMs / 1000.0;

    /// <summary>抓一次所有进程的累计 CPU 时间（毫秒）。开销约几十毫秒，放在后台线程调用。</summary>
    public static List<ProcCpuSample> Collect()
    {
        var list = new List<ProcCpuSample>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string name = p.ProcessName.ToLowerInvariant();
                    if (name == "idle") continue;
                    list.Add(new ProcCpuSample(p.Id, name, p.TotalProcessorTime.TotalMilliseconds));
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return list;
    }

    public void Tick(IReadOnlyList<ProcCpuSample> samples, double dtSec)
    {
        if (double.IsNaN(dtSec) || dtSec <= 0 || dtSec > 600 || samples.Count == 0) return;
        _elapsedMs += dtSec * 1000.0;
        var seen = new HashSet<int>();
        foreach (var s in samples)
        {
            seen.Add(s.Pid);
            if (_last.TryGetValue(s.Pid, out var prev) && prev.Name == s.Name && s.CpuMs >= prev.CpuMs)
            {
                double delta = s.CpuMs - prev.CpuMs;
                if (!_acc.TryGetValue(s.Pid, out var a)) { a = new Acc { Pid = s.Pid, Name = s.Name }; _acc[s.Pid] = a; }
                a.CpuMs += delta;
                a.Name = s.Name;
            }
            _last[s.Pid] = (s.Name, s.CpuMs);
        }
        foreach (var pid in _last.Keys.Where(k => !seen.Contains(k)).ToList()) _last.Remove(pid);
    }

    /// <summary>按累计 CPU 时间降序，AvgCpuPct 为相对整机（全部核心）的百分比。</summary>
    public IReadOnlyList<ProcEnergyRow> Top(int n)
    {
        double totalMs = Math.Max(1.0, _elapsedMs * Math.Max(1, Environment.ProcessorCount));
        return _acc.Values
            .OrderByDescending(a => a.CpuMs)
            .Take(Math.Max(1, n))
            .Select(a => new ProcEnergyRow
            {
                Pid = a.Pid,
                Name = a.Name,
                CpuMs = Math.Round(a.CpuMs),
                AvgCpuPct = Math.Round(a.CpuMs / totalMs * 100.0, 1),
            })
            .ToList();
    }
}
