using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace EnergyStarNext;

/// <summary>
/// 前台感知 + 集中豁免 + 黑白名单 + 记账式节流。
/// 与 EnergyStarX 的差别：只恢复自己压过的进程（PID+启动时间）、前台进程组/父子/同名进程整体豁免、
/// 有可见窗口或刚用过的进程不动、后台同时压“忽略定时器精度”（IGNORE_TIMER_RESOLUTION）。
/// 黑名单优先于一切豁免（含白名单与前台）；白名单模式切换时仍可命中黑名单进程。
/// </summary>
internal sealed class Engine : IDisposable
{
    public static readonly string[] BuiltinWhitelist =
    {
        "explorer.exe", "textinputhost.exe", "ctfmon.exe", "tabtip.exe", "lockapp.exe",
        "dwm.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "smss.exe", "lsass.exe",
        "svchost.exe", "sihost.exe", "shellhost.exe", "startmenuexperiencehost.exe", "searchhost.exe",
        "searchapp.exe", "shellexperiencehost.exe", "applicationframehost.exe", "systemsettings.exe",
        "taskmgr.exe", "audiodg.exe", "msmpeng.exe", "securityhealthsystray.exe", "energystarnext.exe",
        // 输入法：被节流就是打字卡（对应原项目 #22）
        "wetype*", "sogou*", "qqpinyin*", "baidupinyin*",
        // 鼠标/键鼠驱动面板：被节流就是指针卡顿（对应原项目 #73）
        "lghub*", "logioptions*", "o+connect.exe", "setpoint.exe",
        // 触摸板/指点杆驱动常驻（跨品牌：Synaptics / ELAN / Alps）：被压就是指针卡顿、轻点不灵
        "syntpenh.exe", "syntphelper.exe", "etdctrl.exe", "etdservice.exe", "apoint.exe",
        // 音频驱动常驻服务：不出声时也要能正常响应耳机插拔/降噪切换
        "rtkauduservice64.exe", "rtkbtmanserv.exe", "nahimic*.exe", "wavesyssvc64.exe",
        // 截图工具从后台起手，压了会慢半拍
        "sharex.exe",
    };

    // 沿父进程向上找“应用本体”时，碰到这些外壳/代理就停，绝不把 explorer 或终端收进豁免组
    private static readonly HashSet<string> StopNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "svchost.exe", "services.exe", "wininit.exe", "smss.exe", "userinit.exe",
        "sihost.exe", "runtimebroker.exe", "dllhost.exe", "conhost.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
        "startmenuexperiencehost.exe", "searchhost.exe", "shellexperiencehost.exe", "applicationframehost.exe",
        "lockapp.exe", "winlogon.exe",
    };

    private sealed class Tracked
    {
        public int Pid;
        public long Start;
        public string Name = "";
        public bool Deep; // 熄屏深档：已额外套 PROCESS_MODE_BACKGROUND_BEGIN（IO/内存优先级一起降）
    }

    private sealed class JournalEntry
    {
        public int Pid { get; set; }
        public long Start { get; set; }
        public string Name { get; set; } = "";
    }

    private const uint ThrottleControlMask = Native.THROTTLING_EXECUTION_SPEED | Native.THROTTLING_IGNORE_TIMER_RESOLUTION;

    private readonly Settings _s;
    private readonly bool _dry;
    private readonly bool _useHook;
    private readonly object _gate = new();
    private string[] _whitelist;
    private string[] _blacklist;
    private readonly Dictionary<int, Tracked> _tracked = new();
    private readonly Dictionary<int, (long Start, long Cpu)> _cpu = new(); // 被压进程的 CPU 时间采样（100ns）
    private long _throttledCpuMs;
    private readonly Dictionary<string, long> _recent = new(); // 进程名 -> 最近一次成为前台的 TickCount64

    private System.Threading.Timer? _passTimer;
    private Native.WinEventProc? _hookProc;
    private IntPtr _hook;
    private int _fgPid;
    private string _fgName = "";
    private bool _onBattery;
    private bool _paused;
    private bool _displayOff;
    private bool _dirty;
    private bool _disposed;

    public Action? Changed;

    /// <summary>启动时对账 throttled.json 发现上次没正常退出、并已还原的残留进程数（0 = 正常）。</summary>
    public int RecoveredOnStart { get; private set; }

    private long Now => Environment.TickCount64;

    public Engine(Settings s, bool useHook, bool startTimer)
    {
        _s = s;
        _dry = s.DryRun;
        _useHook = useHook;
        _whitelist = BuildPatterns(BuiltinWhitelist, s.ExtraWhitelist);
        _blacklist = BuildPatterns(Array.Empty<string>(), s.Blacklist);
        if (startTimer)
            _passTimer = new System.Threading.Timer(_ => SafePass(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private static string[] BuildPatterns(IEnumerable<string> first, IEnumerable<string>? second)
        => first.Concat(second ?? Enumerable.Empty<string>())
            .Select(x => (x ?? "").Trim().ToLowerInvariant())
            .Where(x => x.Length > 0)
            .ToArray();

    /// <summary>设置里的白/黑名单改动后调用：重建规则并立即重新决策。</summary>
    public void ApplySettings()
    {
        lock (_gate)
        {
            _whitelist = BuildPatterns(BuiltinWhitelist, _s.ExtraWhitelist);
            _blacklist = BuildPatterns(Array.Empty<string>(), _s.Blacklist);
        }
        Log.Info($"rules updated: whitelist+{_s.ExtraWhitelist.Count}, blacklist {_s.Blacklist.Count}");
        RequestPass(0);
    }

    public bool OnBattery { get { lock (_gate) return _onBattery; } }
    public bool Paused { get { lock (_gate) return _paused; } }
    public int ThrottledCount { get { lock (_gate) return _tracked.Count; } }
    public string ForegroundName { get { lock (_gate) return _fgName; } }

    /// <summary>熄屏深档是否正在生效（熄屏 + 离电 + 未暂停）。</summary>
    public bool DeepActive { get { lock (_gate) return _displayOff && _onBattery && !_paused; } }

    /// <summary>熄屏/亮屏（来自 GUID_CONSOLE_DISPLAY_STATE 通知）。熄屏且离电时，已压的后台进程再进 PROCESS_MODE_BACKGROUND_BEGIN（IO + 内存优先级一起降）。</summary>
    public void SetDisplayOff(bool off)
    {
        bool changed;
        lock (_gate) { changed = _displayOff != off; _displayOff = off; }
        if (changed)
        {
            Log.Info(off ? "display: off (deep tier armed on battery)" : "display: on");
            RequestPass(0);
        }
    }

    /// <summary>本次运行期间，被节流进程累计消耗的后台 CPU 时间（毫秒，30 秒粒度的采样差值）。</summary>
    public long ThrottledCpuMs { get { lock (_gate) return _throttledCpuMs; } }

    public List<(int Pid, string Name)> ThrottledSnapshot()
    {
        lock (_gate) return _tracked.Values.Select(t => (t.Pid, t.Name)).ToList();
    }

    public bool ActiveNow
    {
        get { lock (_gate) return !_paused && ((_onBattery ? _s.ThrottleOnBattery : _s.ThrottleOnAc) || _blacklist.Length > 0); }
    }

    public string StatusLine
    {
        get
        {
            lock (_gate)
            {
                if (_paused) return "已暂停";
                bool general = _onBattery ? _s.ThrottleOnBattery : _s.ThrottleOnAc;
                if (general) return (_onBattery ? "离电节流中" : "插电节流中") + $" · 已压 {_tracked.Count} 个";
                if (_blacklist.Length > 0) return $"仅黑名单节流 · 已压 {_tracked.Count} 个";
                return _onBattery ? "离电 · 节流关闭" : "插电 · 待机";
            }
        }
    }

    public void Init(bool onBattery)
    {
        lock (_gate) { _onBattery = onBattery; _paused = false; }
        if (!_dry) RecoverJournal();
        if (_useHook) InstallHook();
        OnForeground(Native.GetForegroundWindow());
        RunPass();
    }

    public void RequestPass(int delayMs = 250) => _passTimer?.Change(Math.Max(0, delayMs), Timeout.Infinite);

    private void SafePass()
    {
        try { RunPass(); }
        catch (Exception e) { Log.Info("pass error: " + e.Message); }
    }

    public void SetOnBattery(bool onBattery)
    {
        bool changed;
        lock (_gate) { changed = _onBattery != onBattery; _onBattery = onBattery; }
        if (changed)
        {
            Log.Info(onBattery ? "power: battery" : "power: AC");
            RequestPass(0);
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_paused == paused) return;
            _paused = paused;
            Log.Info(paused ? "paused" : "resumed");
        }
        RequestPass(0);
    }

    public void OnForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var (pid, name) = ResolveWindowProcess(hwnd);
        if (pid == 0) return;
        lock (_gate)
        {
            _fgPid = pid;
            if (name.Length > 0) { _fgName = name; _recent[name] = Now; }
        }
        RequestPass();
    }

    internal static (int Pid, string Name) ResolveWindowProcess(IntPtr hwnd)
    {
        // 被 DWM 隐藏的窗口（虚拟桌面切换、UWP 挂起帧等）不算前台
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return (0, "");

        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || (int)pid == Environment.ProcessId) return (0, "");
        string name = ProcessName((int)pid);

        // UWP/WinUI 宿主：真正的应用在 ApplicationFrameHost 的子窗口里
        if (name == "applicationframehost.exe")
        {
            int inner = 0;
            Native.EnumChildWindows(hwnd, (child, _) =>
            {
                Native.GetWindowThreadProcessId(child, out uint cpid);
                if (cpid != 0 && cpid != pid) { inner = (int)cpid; return false; }
                return true;
            }, IntPtr.Zero);
            if (inner != 0) { pid = (uint)inner; name = ProcessName(inner); }
        }

        // 取不到合法 exe 名（打不开/短名异常）时退回窗口标题，至少界面上显示的是人能认出的名字
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string title = WindowTitle(hwnd);
            if (title.Length > 0) name = title;
        }
        return ((int)pid, name);
    }

    private static string WindowTitle(IntPtr hwnd)
    {
        int len = Native.GetWindowTextLengthW(hwnd);
        if (len <= 0) return "";
        var buf = new char[Math.Min(len + 1, 128)];
        Native.GetWindowTextW(hwnd, buf, buf.Length);
        string s = new string(buf).TrimEnd('\0').Trim();
        return s.Length > 28 ? s[..28] + "…" : s;
    }

    private static string ProcessName(int pid)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var buf = new char[1024];
            uint size = (uint)buf.Length;
            if (!Native.QueryFullProcessImageNameW(h, 0, buf, ref size)) return "";
            return Path.GetFileName(new string(buf, 0, (int)size)).ToLowerInvariant();
        }
        finally { Native.CloseHandle(h); }
    }

    private void InstallHook()
    {
        if (_hook != IntPtr.Zero) return;
        _hookProc = (_, _, hwnd, _, _, _, _) => OnForeground(hwnd);
        _hook = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _hookProc, 0, 0,
            Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        if (_hook == IntPtr.Zero) Log.Info("hook install failed: " + Marshal.GetLastWin32Error());
    }

    public void RunPass()
    {
        lock (_gate)
        {
            if (_disposed) return;

            var table = ProcessTable.Snapshot();
            var byPid = new Dictionary<int, ProcInfo>(table.Count);
            foreach (var p in table) byPid[p.Pid] = p;

            bool general = !_paused && (_onBattery ? _s.ThrottleOnBattery : _s.ThrottleOnAc);
            bool anyWanted = !_paused && (general || _blacklist.Length > 0);
            if (!anyWanted)
            {
                RestoreAllLocked("inactive");
                PersistJournalLocked();
                Changed?.Invoke();
                return;
            }

            var group = BuildGroup(table, _fgPid);
            var visible = VisibleWindowPids();
            // 有可见窗口的应用，按“前台同款”整组保护（Chrome 渲染器、Steam 子进程、后台网页通话/音乐都不误伤）
            foreach (int vpid in visible)
                if (!group.Contains(vpid)) group.UnionWith(BuildGroup(table, vpid));
            // 正在出声的程序同样整组保护：后台听歌/放视频常没有可见窗口，也早过了“最近用过”的窗口
            if (_s.AudioExemption)
            {
                var audio = AudioSessions.ActivePids();
                if (audio.Count > 0) group.UnionWith(audio);
            }
            long cutoff = Now - Math.Max(0, _s.RecentMinutes) * 60_000L;
            PruneRecentLocked(cutoff);

            bool deep = _displayOff && _onBattery;
            int deepOn = 0, deepOff = 0;

            // 先让位：已压过但按新规则不该压（或被豁免/退出）的，恢复；仍该压的按深档状态切换
            foreach (var t in _tracked.Values.ToList())
            {
                bool keep = byPid.TryGetValue(t.Pid, out var p) && p.Name == t.Name
                            && WantThrottle(p, group, visible, cutoff, general);
                if (!keep) { RestoreOneLocked(t, "policy change"); continue; }
                if (deep != t.Deep)
                {
                    ToggleDeepLocked(t, deep);
                    if (deep) deepOn++; else deepOff++;
                }
            }

            // 再压：按规则该压的新进程
            int self = Environment.ProcessId;
            foreach (var p in table)
            {
                if (p.Pid <= 4 || p.Pid == self) continue;
                if (_tracked.ContainsKey(p.Pid)) continue;
                if (!WantThrottle(p, group, visible, cutoff, general)) continue;
                TryThrottleLocked(p, deep, ref deepOn);
            }
            if (deepOn + deepOff > 0) Log.Info($"deep tier: +{deepOn} -{deepOff} (displayOff={_displayOff}, battery={_onBattery})");

            SampleCpuLocked();
            PersistJournalLocked();
        }
        Changed?.Invoke();
    }

    private void SampleCpuLocked()
    {
        if (_dry) return;
        foreach (var t in _tracked.Values)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, t.Pid);
            if (h == IntPtr.Zero) { _cpu.Remove(t.Pid); continue; }
            try
            {
                if (!Native.GetProcessTimes(h, out long created, out _, out long kernel, out long user) || created != t.Start)
                {
                    _cpu.Remove(t.Pid);
                    continue;
                }
                long cur = kernel + user;
                if (_cpu.TryGetValue(t.Pid, out var prev) && prev.Start == t.Start && cur > prev.Cpu)
                    _throttledCpuMs += (cur - prev.Cpu) / 10_000;
                _cpu[t.Pid] = (t.Start, cur);
            }
            finally { Native.CloseHandle(h); }
        }
        if (_cpu.Count > _tracked.Count)
            foreach (var k in _cpu.Keys.Where(k => !_tracked.ContainsKey(k)).ToList()) _cpu.Remove(k);
    }

    private bool WantThrottle(ProcInfo p, HashSet<int> group, HashSet<int> visible, long cutoff, bool general)
        => WantThrottle(p.Name, p.Pid, false, general, _blacklist, _whitelist, group, visible, _recent, cutoff);

    /// <summary>
    /// 单个进程的最终决策：暂停 → 都不压；黑名单 → 压（压过白名单/前台/可见窗口）；
    /// general 关（插电或离电节流关闭）→ 只压黑名单；否则豁免组/可见窗口/最近用过/白名单 → 不压。
    /// </summary>
    internal static bool WantThrottle(string name, int pid, bool paused, bool general,
        IReadOnlyList<string> blacklist, IReadOnlyList<string> whitelist,
        HashSet<int> group, HashSet<int> visible, IReadOnlyDictionary<string, long> recent, long cutoff)
    {
        if (paused) return false;
        if (IsWhitelisted(name, blacklist)) return true;
        if (!general) return false;
        if (group.Contains(pid) || visible.Contains(pid)) return false;
        if (recent.TryGetValue(name, out long tick) && tick >= cutoff) return false;
        return !IsWhitelisted(name, whitelist);
    }

    /// <summary>
    /// 前台进程的“豁免组”：本人 + 沿父链向上的应用本体（遇外壳即停）+ 同名进程（Electron/Chrome/Steam 多进程）+ 它们的全部后代。
    /// </summary>
    internal static HashSet<int> BuildGroup(IReadOnlyList<ProcInfo> table, int fgPid)
    {
        var group = new HashSet<int>();
        var byPid = new Dictionary<int, ProcInfo>(table.Count);
        foreach (var p in table) byPid[p.Pid] = p;
        if (fgPid <= 4 || !byPid.ContainsKey(fgPid)) return group;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int cur = fgPid, depth = 0;
        while (cur > 4 && depth++ < 6 && byPid.TryGetValue(cur, out var pi))
        {
            if (StopNames.Contains(pi.Name)) break;
            names.Add(pi.Name);
            cur = pi.ParentPid;
        }
        foreach (var p in table)
            if (names.Contains(p.Name)) group.Add(p.Pid);

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var p in table)
            {
                if (!group.Contains(p.Pid) && group.Contains(p.ParentPid))
                {
                    group.Add(p.Pid);
                    changed = true;
                }
            }
        }
        return group;
    }

    internal static bool IsWhitelisted(string name, IReadOnlyList<string> whitelist)
    {
        foreach (var w in whitelist)
        {
            if (w == name) return true;
            if ((w.Contains('*') || w.Contains('?')) && FileSystemName.MatchesSimpleExpression(w, name, ignoreCase: true))
                return true;
        }
        return false;
    }

    private static HashSet<int> VisibleWindowPids()
    {
        var set = new HashSet<int>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (!Native.IsWindowVisible(hwnd)) return true;
            if (Native.GetWindowTextLengthW(hwnd) <= 0) return true;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0) set.Add((int)pid);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    private void PruneRecentLocked(long cutoff)
    {
        if (_recent.Count < 64) return;
        foreach (var k in _recent.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList()) _recent.Remove(k);
    }

    /// <summary>熄屏深档开关：BACKGROUND_BEGIN 同时降 CPU/IO/内存优先级；BACKGROUND_END 回到进档前（空闲优先级 + EcoQoS）。</summary>
    private void ToggleDeepLocked(Tracked t, bool on)
    {
        t.Deep = on;
        if (_dry) return;
        IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, t.Pid);
        if (h == IntPtr.Zero) return;
        try
        {
            if (!Native.GetProcessTimes(h, out long created, out _, out _, out _) || created != t.Start) return;
            Native.SetPriorityClass(h, on ? Native.PROCESS_MODE_BACKGROUND_BEGIN : Native.PROCESS_MODE_BACKGROUND_END);
        }
        finally { Native.CloseHandle(h); }
    }

    private void TryThrottleLocked(ProcInfo p, bool deep, ref int deepOn)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Pid);
        if (h == IntPtr.Zero) return; // 受保护/系统进程打不开就跳过
        try
        {
            if (!Native.GetProcessTimes(h, out long created, out _, out _, out _)) return;
            if (_dry)
            {
                Log.Info($"[dry] throttle {p.Name} ({p.Pid})");
                return;
            }

            var st = new Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Native.THROTTLING_CURRENT_VERSION,
                ControlMask = ThrottleControlMask,
                StateMask = ThrottleControlMask,
            };
            if (!Native.SetProcessInformation(h, Native.ProcessPowerThrottling, ref st, (uint)Marshal.SizeOf<Native.PROCESS_POWER_THROTTLING_STATE>()))
            {
                Log.Info($"throttle {p.Name} ({p.Pid}) failed: win32 {Marshal.GetLastWin32Error()}");
                return;
            }
            Native.SetPriorityClass(h, Native.IDLE_PRIORITY_CLASS);
            var tracked = new Tracked { Pid = p.Pid, Start = created, Name = p.Name };
            _tracked[p.Pid] = tracked;
            _dirty = true;
            if (deep)
            {
                ToggleDeepLocked(tracked, true);
                deepOn++;
            }
            Log.Info($"throttle {p.Name} ({p.Pid})");
        }
        finally { Native.CloseHandle(h); }
    }

    private void RestoreOneLocked(Tracked t, string reason)
    {
        _tracked.Remove(t.Pid);
        _dirty = true;
        if (_dry) return;

        IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, t.Pid);
        if (h == IntPtr.Zero) return;
        try
        {
            if (!Native.GetProcessTimes(h, out long created, out _, out _, out _)) return;
            if (created != t.Start) return; // PID 被复用：不碰这个新进程

            if (t.Deep)
            {
                // 先退出后台模式（否则直接写 NORMAL 会被后台模式的内存/IO 优先级残留拖着）
                Native.SetPriorityClass(h, Native.PROCESS_MODE_BACKGROUND_END);
                t.Deep = false;
            }

            var st = new Native.PROCESS_POWER_THROTTLING_STATE
            {
                Version = Native.THROTTLING_CURRENT_VERSION,
                ControlMask = ThrottleControlMask,
                StateMask = 0,
            };
            Native.SetProcessInformation(h, Native.ProcessPowerThrottling, ref st, (uint)Marshal.SizeOf<Native.PROCESS_POWER_THROTTLING_STATE>());
            Native.SetPriorityClass(h, Native.NORMAL_PRIORITY_CLASS);
            Log.Info($"restore {t.Name} ({t.Pid}) {reason}");
        }
        finally { Native.CloseHandle(h); }
    }

    private void RestoreAllLocked(string reason)
    {
        foreach (var t in _tracked.Values.ToList()) RestoreOneLocked(t, reason);
    }

    // --- 崩溃恢复：只记录“我们压过谁”，下次启动把还活着的清掉 ---

    private static string JournalDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext");
    private static string JournalPath => Path.Combine(JournalDir, "throttled.json");

    private void PersistJournalLocked()
    {
        if (!_dirty || _dry) return;
        _dirty = false;
        try
        {
            if (_tracked.Count == 0)
            {
                if (File.Exists(JournalPath)) File.Delete(JournalPath);
                return;
            }
            Directory.CreateDirectory(JournalDir);
            var list = _tracked.Values.Select(t => new JournalEntry { Pid = t.Pid, Start = t.Start, Name = t.Name }).ToList();
            File.WriteAllText(JournalPath, JsonSerializer.Serialize(list));
        }
        catch (Exception e) { Log.Info("journal write failed: " + e.Message); }
    }

    private void RecoverJournal()
    {
        try
        {
            if (!File.Exists(JournalPath)) return;
            var list = JsonSerializer.Deserialize<List<JournalEntry>>(File.ReadAllText(JournalPath)) ?? new List<JournalEntry>();
            int n = 0;
            foreach (var e in list)
            {
                IntPtr h = Native.OpenProcess(Native.PROCESS_SET_INFORMATION | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, e.Pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (!Native.GetProcessTimes(h, out long created, out _, out _, out _) || created != e.Start) continue;
                    var st = new Native.PROCESS_POWER_THROTTLING_STATE
                    {
                        Version = Native.THROTTLING_CURRENT_VERSION,
                        ControlMask = ThrottleControlMask,
                        StateMask = 0,
                    };
                    Native.SetProcessInformation(h, Native.ProcessPowerThrottling, ref st, (uint)Marshal.SizeOf<Native.PROCESS_POWER_THROTTLING_STATE>());
                    Native.SetPriorityClass(h, Native.NORMAL_PRIORITY_CLASS);
                    n++;
                }
                finally { Native.CloseHandle(h); }
            }
            File.Delete(JournalPath);
            RecoveredOnStart = n;
            if (n > 0) Log.Info($"crash-recovery: restored {n} leftover process(es)");
        }
        catch (Exception e) { Log.Info("journal recover failed: " + e.Message); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _passTimer?.Dispose();
            _passTimer = null;
            if (_hook != IntPtr.Zero) { Native.UnhookWinEvent(_hook); _hook = IntPtr.Zero; }
            if (!_dry)
            {
                RestoreAllLocked("shutdown");
                PersistJournalLocked();
            }
        }
    }
}
