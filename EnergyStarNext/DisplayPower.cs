using System.Runtime.InteropServices;
using System.Text.Json;

namespace EnergyStarNext;

internal static class DisplayModeMath
{
    /// <summary>在可用刷新率里挑最接近 target 的（忽略 &lt;48Hz 的隔行/异常模式），空集返回 0。</summary>
    public static uint PickBest(IEnumerable<uint> freqs, int target)
    {
        uint best = 0;
        int bestDist = int.MaxValue;
        foreach (var f in freqs.Distinct())
        {
            if (f < 48) continue;
            int d = Math.Abs((int)f - target);
            if (d < bestDist || (d == bestDist && f < best))
            {
                best = f;
                bestDist = d;
            }
        }
        return best;
    }
}

/// <summary>
/// 离电降刷新率（所有活动显示器）。用 DisplayConfig 按“显示路径”改 refreshRate——相比 GDI 的 ChangeDisplaySettingsEx：
/// ① 多屏各改各的；② 只动刷新率这一项，不重置该屏的其它模式属性（HDR/高级颜色不会被打回 SDR）。
/// 哪一步走不通（老驱动 / 远程会话）就回退到原来的 GDI 主屏逻辑。
/// 改之前把每块屏的原刷新率写进 display.json，崩溃/被结束后下次启动照样能还原（含旧版单屏格式兼容）。
/// </summary>
internal sealed class DisplayPower
{
    private sealed class SavedDisplay
    {
        public string Target { get; set; } = ""; // "adapterLow:targetId"
        public uint Num { get; set; }
        public uint Den { get; set; } = 1;
    }

    private sealed class State
    {
        public List<SavedDisplay> Displays { get; set; } = new();
        // 旧版（v0.7.0 及以前）单屏 GDI 格式的兼容字段
        public uint W { get; set; }
        public uint H { get; set; }
        public uint Bpp { get; set; }
        public uint Freq { get; set; }
    }

    private static string StatePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnergyStarNext", "display.json");

    private bool _lowered;
    private readonly List<SavedDisplay> _saved = new();
    private uint _legacyW, _legacyH, _legacyBpp, _legacyFreq;

    public bool Lowered => _lowered;

    public DisplayPower()
    {
        // 上次（可能崩溃/被强杀）降了刷新率还没还原：接上记录，等 AC 或退出时还原
        try
        {
            if (!File.Exists(StatePath)) return;
            var st = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath));
            if (st == null) return;
            if (st.Displays != null && st.Displays.Count > 0)
            {
                _saved.AddRange(st.Displays);
                _lowered = true;
                Log.Info($"display: adopted persisted state ({_saved.Count} display(s))");
            }
            else if (st.Freq > 0 && st.W > 0)
            {
                _legacyW = st.W; _legacyH = st.H; _legacyBpp = st.Bpp; _legacyFreq = st.Freq; _lowered = true;
                Log.Info($"display: adopted persisted state (legacy), restore target @{st.Freq}Hz");
            }
        }
        catch { }
    }

    /// <summary>内屏判定：DisplayConfig 里 outputTechnology 为 INTERNAL（eDP 面板）；其余（HDMI/DP/USB-C 外接）不算。</summary>
    public static bool IsInternalTarget(in Native.DISPLAYCONFIG_PATH_TARGET_INFO t)
        => t.outputTechnology == Native.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL;

    public bool LowerTo(int target, bool internalOnly = false)
    {
        if (_lowered) return true;
        if (!QueryActive(out var paths, out _) || paths.Length == 0)
            return LowerToLegacy(target);

        var newPaths = (Native.DISPLAYCONFIG_PATH_INFO[])paths.Clone();
        var changed = new List<SavedDisplay>();

        for (int i = 0; i < newPaths.Length; i++)
        {
            ref var p = ref newPaths[i];
            if (p.targetInfo.targetAvailable == 0) continue;
            var t = p.targetInfo;
            if (internalOnly && !IsInternalTarget(t)) continue; // 只动内屏时跳过外接显示器
            if (t.refreshRate.Denominator == 0 || t.refreshRate.Numerator == 0) continue;
            double cur = (double)t.refreshRate.Numerator / t.refreshRate.Denominator;
            if (cur <= target + 1) continue; // 这块屏已经够低

            // 候选刷新率：用 GDI 枚举该屏当前分辨率下可用的频率（DisplayConfig 没有直接列模式列表的接口）
            string gdi = SourceGdiName(paths[i]);
            var freqs = FrequenciesOf(gdi, out uint w, out uint h, out uint bpp);
            uint best = DisplayModeMath.PickBest(freqs, target);
            if (best == 0 || best >= cur) continue;

            changed.Add(new SavedDisplay { Target = KeyOf(t), Num = t.refreshRate.Numerator, Den = t.refreshRate.Denominator });
            p.targetInfo.refreshRate.Numerator = best;
            p.targetInfo.refreshRate.Denominator = 1;
            p.targetInfo.modeInfoIdx = Native.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
        }
        if (changed.Count == 0) return false;

        int rc = ApplyConfig(newPaths, out _);
        if (rc != 0)
        {
            Log.Info($"display: DisplayConfig set failed ({rc}), falling back to GDI");
            return LowerToLegacy(target);
        }

        _saved.Clear();
        _saved.AddRange(changed);
        _lowered = true;
        Persist();
        Log.Info($"display: lowered {changed.Count} display(s) toward {target}Hz (battery{(internalOnly ? ", internal only" : "")})");
        return true;
    }

    public void Restore()
    {
        if (!_lowered) return;
        _lowered = false;
        bool ok = true;
        bool any = false;

        if (_saved.Count > 0)
        {
            any = true;
            ok = RestoreDisplayConfig();
            _saved.Clear();
        }
        if (_legacyFreq > 0)
        {
            any = true;
            ok = LegacyApply(_legacyW, _legacyH, _legacyBpp, _legacyFreq) && ok;
            _legacyFreq = 0;
        }
        if (!any) return;
        if (ok)
        {
            try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
        }
        Log.Info(ok ? "display: restored" : "display: restore failed");
    }

    /// <summary>主屏当前刷新率（Hz），读取失败返回 0。</summary>
    public static uint CurrentRefreshHz() => Current(out _, out _, out _, out uint f) ? f : 0;

    /// <summary>
    /// 合盖/待机唤醒后，系统或显卡驱动常把刷新率重置回默认（现象：离电 60Hz 睡一觉醒来变 120Hz）。
    /// 已经降过、且当前有屏幕的刷新率又高于目标时，按原记录重新降一次；正常（仍低于目标）什么都不做。
    /// </summary>
    public void Reapply(int target, bool internalOnly = false)
    {
        if (!_lowered) return;
        if (!QueryActive(out var paths, out _) || paths.Length == 0)
        {
            // 读不到当前拓扑：只有旧版 GDI 记录时按原状态重放一次（Legacy 内部会自己判断当前频率）
            if (_legacyFreq > 0)
            {
                var bak = (_legacyW, _legacyH, _legacyBpp, _legacyFreq);
                _lowered = false; _legacyFreq = 0;
                if (!LowerToLegacy(target)) { (_legacyW, _legacyH, _legacyBpp, _legacyFreq) = bak; _lowered = true; }
            }
            return;
        }
        bool anyHigh = false;
        foreach (var p in paths)
        {
            if (p.targetInfo.targetAvailable == 0) continue;
            if (internalOnly && !IsInternalTarget(p.targetInfo)) continue;
            if (p.targetInfo.refreshRate.Denominator == 0 || p.targetInfo.refreshRate.Numerator == 0) continue;
            double cur = (double)p.targetInfo.refreshRate.Numerator / p.targetInfo.refreshRate.Denominator;
            if (cur > target + 1) { anyHigh = true; break; }
        }
        if (!anyHigh) return;

        Log.Info($"display: refresh rose above {target}Hz after resume -> re-applying");
        var savedBackup = _saved.ToList();
        _lowered = false;
        _saved.Clear();
        if (!LowerTo(target, internalOnly))
        {
            // 重降失败（无可用模式等）：保留原来的记录，后续 AC/退出时仍能还原
            _saved.AddRange(savedBackup);
            _lowered = true;
        }
    }

    // ---------- DisplayConfig 实现 ----------

    private static bool QueryActive(out Native.DISPLAYCONFIG_PATH_INFO[] paths, out Native.DISPLAYCONFIG_MODE_INFO[] modes)
    {
        paths = Array.Empty<Native.DISPLAYCONFIG_PATH_INFO>();
        modes = Array.Empty<Native.DISPLAYCONFIG_MODE_INFO>();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (Native.GetDisplayConfigBufferSizes(Native.QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0 || np == 0) return false;
            var p = new Native.DISPLAYCONFIG_PATH_INFO[np];
            var m = new Native.DISPLAYCONFIG_MODE_INFO[Math.Max(nm, 1)];
            int rc = Native.QueryDisplayConfig(Native.QDC_ONLY_ACTIVE_PATHS, ref np, p, ref nm, m, IntPtr.Zero);
            if (rc == Native.ERROR_INSUFFICIENT_BUFFER) continue; // 两次调用之间拓扑变了，重来
            if (rc != 0) return false;
            paths = p[..(int)np];
            modes = m[..(int)Math.Min(nm, (uint)m.Length)];
            return true;
        }
        return false;
    }

    private static int ApplyConfig(Native.DISPLAYCONFIG_PATH_INFO[] paths, out Native.DISPLAYCONFIG_MODE_INFO[] modes)
    {
        // 改完路径后重新取一次 mode 数组（QueryDisplayConfig 需要配套的 modeInfo 才能提交）
        modes = Array.Empty<Native.DISPLAYCONFIG_MODE_INFO>();
        if (!QueryActive(out var cur, out var curModes) || cur.Length != paths.Length) return -1;
        return Native.SetDisplayConfig((uint)paths.Length, paths, (uint)curModes.Length, curModes,
            Native.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Native.SDC_APPLY | Native.SDC_ALLOW_CHANGES);
    }

    private static string KeyOf(in Native.DISPLAYCONFIG_PATH_TARGET_INFO t) => $"{t.adapterId.LowPart}:{t.id}";

    private static string SourceGdiName(in Native.DISPLAYCONFIG_PATH_INFO p)
    {
        var req = new Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = new Native.DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = Native.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size = (uint)Marshal.SizeOf<Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                adapterId = p.sourceInfo.adapterId,
                id = p.sourceInfo.id,
            },
            viewGdiDeviceName = "",
        };
        return Native.DisplayConfigGetDeviceInfo(ref req) == 0 ? req.viewGdiDeviceName ?? "" : "";
    }

    private static List<uint> FrequenciesOf(string gdiDevice, out uint w, out uint h, out uint bpp)
    {
        w = h = bpp = 0;
        var freqs = new List<uint>();
        if (gdiDevice.Length == 0) return freqs;
        var cur = new Native.DEVMODE { dmSize = (ushort)Marshal.SizeOf<Native.DEVMODE>() };
        if (!Native.EnumDisplaySettingsW(gdiDevice, Native.ENUM_CURRENT_SETTINGS, ref cur)) return freqs;
        w = cur.dmPelsWidth; h = cur.dmPelsHeight; bpp = cur.dmBitsPerPel;

        var dm = new Native.DEVMODE();
        for (int i = 0; ; i++)
        {
            dm.dmSize = (ushort)Marshal.SizeOf<Native.DEVMODE>();
            if (!Native.EnumDisplaySettingsW(gdiDevice, i, ref dm)) break;
            if (dm.dmPelsWidth == w && dm.dmPelsHeight == h && dm.dmBitsPerPel == bpp) freqs.Add(dm.dmDisplayFrequency);
        }
        return freqs;
    }

    private bool RestoreDisplayConfig()
    {
        if (!QueryActive(out var paths, out _)) return false;
        var newPaths = (Native.DISPLAYCONFIG_PATH_INFO[])paths.Clone();
        int hit = 0;
        for (int i = 0; i < newPaths.Length; i++)
        {
            string key = KeyOf(paths[i].targetInfo);
            SavedDisplay? saved = null;
            foreach (var s in _saved) if (s.Target == key) { saved = s; break; }
            if (saved == null || saved.Num == 0) continue;
            newPaths[i].targetInfo.refreshRate.Numerator = saved.Num;
            newPaths[i].targetInfo.refreshRate.Denominator = saved.Den == 0 ? 1 : saved.Den;
            newPaths[i].targetInfo.modeInfoIdx = Native.DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            hit++;
        }
        if (hit == 0) return false;
        return ApplyConfig(newPaths, out _) == 0;
    }

    private void Persist()
    {
        var st = new State { Displays = _saved.ToList(), W = _legacyW, H = _legacyH, Bpp = _legacyBpp, Freq = _legacyFreq };
        Storage.WriteAtomic(StatePath, JsonSerializer.Serialize(st));
    }

    // ---------- 老 GDI 实现（只主屏，作为回退与旧状态兼容） ----------

    private bool LowerToLegacy(int target)
    {
        if (!Current(out uint w, out uint h, out uint bpp, out uint freq)) return false;
        if (freq <= target + 1) return false;

        var freqs = new List<uint>();
        var dm = new Native.DEVMODE();
        for (int i = 0; ; i++)
        {
            dm.dmSize = (ushort)Marshal.SizeOf<Native.DEVMODE>();
            if (!Native.EnumDisplaySettingsW(null, i, ref dm)) break;
            if (dm.dmPelsWidth == w && dm.dmPelsHeight == h && dm.dmBitsPerPel == bpp) freqs.Add(dm.dmDisplayFrequency);
        }

        uint best = DisplayModeMath.PickBest(freqs, target);
        if (best == 0 || best >= freq) return false;
        if (!LegacyApply(w, h, bpp, best)) return false;

        _legacyW = w; _legacyH = h; _legacyBpp = bpp; _legacyFreq = freq;
        _lowered = true;
        _saved.Clear();
        Persist();
        Log.Info($"display: {w}x{h}@{freq}Hz -> @{best}Hz (battery, legacy GDI)");
        return true;
    }

    private static bool Current(out uint w, out uint h, out uint bpp, out uint freq)
    {
        w = h = bpp = freq = 0;
        var dm = new Native.DEVMODE { dmSize = (ushort)Marshal.SizeOf<Native.DEVMODE>() };
        if (!Native.EnumDisplaySettingsW(null, Native.ENUM_CURRENT_SETTINGS, ref dm)) return false;
        w = dm.dmPelsWidth; h = dm.dmPelsHeight; bpp = dm.dmBitsPerPel; freq = dm.dmDisplayFrequency;
        return w > 0 && h > 0;
    }

    private static bool LegacyApply(uint w, uint h, uint bpp, uint freq)
    {
        var dm = new Native.DEVMODE { dmSize = (ushort)Marshal.SizeOf<Native.DEVMODE>() };
        if (!Native.EnumDisplaySettingsW(null, Native.ENUM_CURRENT_SETTINGS, ref dm)) return false;
        dm.dmFields = Native.DM_PELSWIDTH | Native.DM_PELSHEIGHT | Native.DM_BITSPERPEL | Native.DM_DISPLAYFREQUENCY;
        dm.dmPelsWidth = w; dm.dmPelsHeight = h; dm.dmBitsPerPel = bpp; dm.dmDisplayFrequency = freq;
        // flags = 0：仅本次会话生效，不写注册表
        return Native.ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, 0, IntPtr.Zero) == 0;
    }
}
