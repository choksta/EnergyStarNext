using System.Text.Json;

namespace EnergyStarNext;

/// <summary>一次 A/B 对照实测的结果：节流生效段 vs 全部暂停段的平均放电功率。</summary>
internal sealed class AbTestResult
{
    public string Time { get; set; } = "";
    public double AvgOnW { get; set; }
    public double AvgOffW { get; set; }
    public double DeltaW { get; set; }     // AvgOffW - AvgOnW
    public double DeltaPct { get; set; }   // DeltaW / AvgOffW * 100
    public int SamplesOn { get; set; }
    public int SamplesOff { get; set; }
    public double NoiseW { get; set; }     // 两段样本标准差之和（原始波动）
    public double SeW { get; set; }        // 均差的标准误 sqrt(sOn²/nOn + sOff²/nOff)，判断可信度用它
    public bool Reliable { get; set; }
    public string Note { get; set; } = "";
}

internal sealed class DayEnergy
{
    public double MWh { get; set; }          // 当日电池放电积分（毫瓦时）
    public double BatterySec { get; set; }   // 当日离电时长（秒）
    public double ThrottledSec { get; set; } // 当日离电且节流生效的时长（秒）
}

/// <summary>
/// 本地能耗账本：只记可实测的量（电池放电功率积分 → 耗电 mWh、离电时长、节流覆盖时长），
/// 加最近一次 A/B 对照实测的结果，以及按它推算的“约省”。全部在本机 JSON，不联网。
/// 不建“CPU 时间 × 功耗系数”之类的模型——那只是看着精确的拍脑袋。
/// </summary>
internal sealed class EnergyBook
{
    private const int KeepDays = 14;

    private const int KeepAbHistory = 12;

    private sealed class Store
    {
        public Dictionary<string, DayEnergy> Days { get; set; } = new();
        public AbTestResult? LastAbTest { get; set; }
        public List<AbTestResult> AbHistory { get; set; } = new();
    }

    private readonly string _path;
    private readonly Store _store = new();
    private bool _inSession;
    private double _sessionMWh, _sessionSec;
    private double _prevRemaining;      // 上一次采样的电池剩余容量（mWh），用于 ΔRemainingCapacity 口径
    private bool _deltaStalled;         // 固件 30 分钟都不刷新剩余容量 → 本会话退回功率积分
    private DateTime _deltaZeroSince;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext", "energy-daily.json");

    public EnergyBook(string? path = null)
    {
        _path = path ?? DefaultPath;
        Load();
    }

    /// <summary>本次电池会话（最近一次离电开始至今；接上电后保留最后一次的数值，下次离电清零）。</summary>
    public double SessionMWh => _sessionMWh;
    public double SessionSec => _sessionSec;

    public AbTestResult? LastAbTest => _store.LastAbTest;

    /// <summary>最近的 A/B 实测历史（新→旧，最多 12 次）。</summary>
    public IReadOnlyList<AbTestResult> AbHistory => _store.AbHistory;

    /// <summary>可信（Reliable 且 DeltaPct&gt;0）的实测次数。</summary>
    public int ReliableAbCount => _store.AbHistory.Count(a => a.Reliable && a.DeltaPct > 0);

    /// <summary>
    /// 用来推算「今日约省」的差值比例：取历史里所有可信实测 Δ% 的中位数（单次波动大，多次取中位数更稳）。
    /// 没有可信历史时退回旧逻辑：仅当 LastAbTest 可信才用它；否则 0。
    /// </summary>
    public double EffectiveDeltaPct
    {
        get
        {
            var vals = _store.AbHistory.Where(a => a.Reliable && a.DeltaPct > 0).Select(a => a.DeltaPct).ToList();
            if (vals.Count > 0) return Median(vals);
            var a = _store.LastAbTest;
            return a != null && a.Reliable && a.DeltaPct > 0 ? a.DeltaPct : 0;
        }
    }

    /// <summary>中位数（偶数个取中间两数平均）；空集返回 0。纯函数，可自检。</summary>
    public static double Median(IEnumerable<double> values)
    {
        var v = values.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList();
        if (v.Count == 0) return 0;
        int m = v.Count / 2;
        return v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2.0;
    }

    public DayEnergy Today => Day(DateTime.Now);
    public DayEnergy DayOf(DateTime t) => Day(t);

    private static string Key(DateTime t) => t.ToString("yyyy-MM-dd");

    private DayEnergy Day(DateTime t)
    {
        string k = Key(t);
        if (!_store.Days.TryGetValue(k, out var d)) { d = new DayEnergy(); _store.Days[k] = d; }
        return d;
    }

    /// <summary>
    /// 记一次采样：dischargeMw 放电功率（毫瓦），dtSec 距上次采样的秒数，onBattery 是否离电，throttledActive 节流是否生效，
    /// remainingMWh / fullMWh 电池剩余容量与满充容量（读不到传 0）。
    /// 电量优先用电池剩余容量差（ΔRemainingCapacity）计：它直接反映真实耗电，包含 5 秒采样间隙与待机/唤醒期间的消耗
    /// （跨睡眠时 dtSec 会被截断，纯功率积分会严重低估）；读不到容量、容量 30 分钟不刷新或差值异常才退回功率×时间积分。
    /// 插电时（onBattery=false）只结束当前会话，不累计任何能量。
    /// </summary>
    public void Tick(double dischargeMw, double dtSec, bool onBattery, bool throttledActive, DateTime now,
        double remainingMWh = 0, double fullMWh = 0)
    {
        if (double.IsNaN(dtSec) || dtSec <= 0) return;
        if (dtSec > 120) dtSec = 120; // 时间口径（离电/节流时长）只认 5 秒采样周期，跨睡眠的大间隔不计入时长
        if (!onBattery) { _inSession = false; _prevRemaining = 0; _deltaStalled = false; _deltaZeroSince = default; return; }

        if (!_inSession)
        {
            _inSession = true; _sessionMWh = 0; _sessionSec = 0;
            _prevRemaining = 0; _deltaStalled = false; _deltaZeroSince = default;
        }

        double powerMWh = Math.Max(0, dischargeMw) * dtSec / 3600.0; // mW × s ÷ 3600 = mWh
        double mWh;
        if (remainingMWh > 0 && !_deltaStalled)
        {
            if (_prevRemaining > 0)
            {
                double delta = _prevRemaining - remainingMWh;
                double cap = fullMWh > 0 ? fullMWh : double.MaxValue;
                if (delta > 0 && delta <= cap)
                {
                    mWh = delta; // 真实耗电（含待机/唤醒/采样间隙）
                    _deltaZeroSince = default;
                }
                else if (delta == 0)
                {
                    // 容量读数还没刷新（固件粒度比 5 秒粗）：先记 0，等下次跳变一次补齐，避免功率积分重复计入
                    mWh = 0;
                    if (_deltaZeroSince == default) _deltaZeroSince = now;
                    else if ((now - _deltaZeroSince).TotalMinutes >= 30) { _deltaStalled = true; mWh = powerMWh; }
                }
                else
                {
                    mWh = powerMWh; // 剩余容量反涨（电量校准）或一跳超过满充：本步退回功率积分
                }
            }
            else
            {
                mWh = powerMWh; // 本次离电的第一次采样：只有基准点，按功率积分算这一步
            }
            _prevRemaining = remainingMWh;
        }
        else
        {
            mWh = powerMWh;
        }

        _sessionMWh += mWh;
        _sessionSec += dtSec;

        var d = Day(now);
        d.MWh += mWh;
        d.BatterySec += dtSec;
        if (throttledActive) d.ThrottledSec += dtSec;

        Prune(now);
        Save();
    }

    public void SaveAbTest(AbTestResult r)
    {
        _store.LastAbTest = r;
        _store.AbHistory.Insert(0, r);
        if (_store.AbHistory.Count > KeepAbHistory) _store.AbHistory.RemoveRange(KeepAbHistory, _store.AbHistory.Count - KeepAbHistory);
        Save();
    }

    public IReadOnlyList<KeyValuePair<string, DayEnergy>> RecentDays(int n)
    {
        return _store.Days
            .Where(kv => kv.Value.MWh > 0 || kv.Value.BatterySec > 0)
            .OrderByDescending(kv => kv.Key, StringComparer.Ordinal)
            .Take(n)
            .ToList();
    }

    /// <summary>
    /// 按可信 A/B 实测比例的中位数，推算某天大约省了多少 mWh；没有可信实测返回 0。
    /// 只对「节流生效时段」的耗电生效；Δ% 是相对“全部暂停”的基准算的，节流时段耗电 M_on 对应的节省 = M_on × Δ/(1−Δ)。
    /// </summary>
    public double EstimateSavedMWh(DateTime day)
    {
        double pct = EffectiveDeltaPct;
        if (pct <= 0 || pct >= 100) return 0;
        var d = Day(day);
        double frac = d.BatterySec > 0 ? Math.Clamp(d.ThrottledSec / d.BatterySec, 0, 1) : 0;
        return d.MWh * frac * (pct / (100.0 - pct));
    }

    /// <summary>把 mWh 折算成“多撑几分钟续航”（用参考功率 W）。</summary>
    public static double SavedMinutes(double mWh, double refWatts)
        => refWatts > 0 ? mWh / 1000.0 / refWatts * 60.0 : 0;

    /// <summary>A/B 统计：平均放电功率、差值、占比、噪声（两段标准差之和）与是否可信。纯函数，便于自检。</summary>
    public static AbTestResult ComputeAbTest(IReadOnlyList<double> on, IReadOnlyList<double> off, DateTime at)
    {
        var r = new AbTestResult { Time = at.ToString("yyyy-MM-dd HH:mm"), SamplesOn = on.Count, SamplesOff = off.Count };
        if (on.Count == 0 || off.Count == 0) { r.Note = "样本不足"; return r; }

        double avgOn = on.Average(), avgOff = off.Average();
        double sOn = Std(on), sOff = Std(off);
        double se = Math.Sqrt(sOn * sOn / on.Count + sOff * sOff / off.Count); // 均差的标准误
        r.AvgOnW = Math.Round(avgOn, 2);
        r.AvgOffW = Math.Round(avgOff, 2);
        r.DeltaW = Math.Round(avgOff - avgOn, 2);
        r.DeltaPct = avgOff > 0 ? Math.Round((avgOff - avgOn) / avgOff * 100, 1) : 0;
        r.NoiseW = Math.Round(sOn + sOff, 2);
        r.SeW = Math.Round(se, 2);
        // 差值要超过 2 倍标准误（约 95% 置信）才算测得出来；样本太少时 se 大，自然不可信
        r.Reliable = r.DeltaW > Math.Max(0.2, 2.0 * se);
        r.Note = r.DeltaW <= 0 ? "没测出节流收益（可能负载变化，或当前已经很省电）"
            : r.Reliable ? "可信：差值超过 2 倍标准误"
            : "波动较大（差值未超过 2 倍标准误），仅供参考";
        return r;
    }

    private static double Std(IReadOnlyList<double> v)
    {
        if (v.Count < 2) return 0;
        double avg = v.Average(), sum = 0;
        foreach (var x in v) sum += (x - avg) * (x - avg);
        return Math.Sqrt(sum / (v.Count - 1));
    }

    private void Prune(DateTime now)
    {
        if (_store.Days.Count <= KeepDays) return;
        string cutoff = Key(now.AddDays(-KeepDays));
        foreach (var k in _store.Days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList())
            _store.Days.Remove(k);
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var s = JsonSerializer.Deserialize<Store>(File.ReadAllText(_path));
            if (s == null) return;
            _store.Days = s.Days ?? new();
            _store.LastAbTest = s.LastAbTest;
            _store.AbHistory = s.AbHistory ?? new();
            // 旧账本没有历史：把 LastAbTest 补进历史，保证中位数口径一致
            if (_store.AbHistory.Count == 0 && _store.LastAbTest != null) _store.AbHistory.Add(_store.LastAbTest);
            // 旧记录没有 SeW（早期按“差值 > 标准差之和”判的）：用 std 和样本数反推标准误重判一次
            var a = _store.LastAbTest;
            if (a != null && a.SeW <= 0 && a.NoiseW > 0 && a.SamplesOn > 0 && a.SamplesOff > 0)
            {
                double se = a.NoiseW / Math.Sqrt(2.0 * Math.Min(a.SamplesOn, a.SamplesOff));
                a.SeW = Math.Round(se, 2);
                a.Reliable = a.DeltaW > Math.Max(0.2, 2.0 * se);
                a.Note = a.DeltaW <= 0 ? "没测出节流收益（可能负载变化，或当前已经很省电）"
                    : a.Reliable ? "可信：差值超过 2 倍标准误"
                    : "波动较大（差值未超过 2 倍标准误），仅供参考";
                Save();
            }
        }
        catch (Exception e)
        {
            Log.Info("energy ledger load failed: " + e.Message);
            Storage.BackupCorrupt(_path);
        }
    }

    private void Save()
    {
        Storage.WriteAtomic(_path, JsonSerializer.Serialize(_store));
    }
}
