using System.Runtime.InteropServices;
using System.Text;

namespace EnergyStarNext;

/// <summary>纯逻辑自检：dotnet run -- --selftest（或 exe --selftest）。不触碰任何真实进程/显示设置。</summary>
internal static class Tests
{
    private static int _passed;
    private static int _failed;

    private static void Check(bool ok, string what)
    {
        if (ok) _passed++;
        else { _failed++; Console.WriteLine("FAIL: " + what); }
    }

    public static int Run()
    {
        // 1. 白名单：精确 / 通配 / 大小写
        var wl = new[] { "explorer.exe", "steam*", "textinputhost.exe" };
        Check(Engine.IsWhitelisted("explorer.exe", wl), "exact whitelist");
        Check(!Engine.IsWhitelisted("chrome.exe", wl), "non-whitelisted is not whitelisted");
        Check(Engine.IsWhitelisted("steamwebhelper.exe", wl), "wildcard whitelist");
        Check(Engine.IsWhitelisted("textinputhost.exe", wl), "case-insensitive name");

        // 2. 前台豁免组
        var table = new List<ProcInfo>
        {
            new(100, 4, "explorer.exe"),
            new(200, 100, "steam.exe"),
            new(201, 200, "steamwebhelper.exe"),
            new(202, 200, "gameoverlayui.exe"),
            new(300, 201, "bigpicture.exe"),
            new(400, 100, "notepad.exe"),
            new(500, 100, "chrome.exe"),
            new(501, 500, "chrome.exe"),
            new(600, 400, "updater.exe"),
            new(700, 100, "onedrive.exe"),
        };
        var g = Engine.BuildGroup(table, 300);
        Check(g.Contains(300) && g.Contains(201) && g.Contains(200) && g.Contains(202), "group: fg + ancestors + same-name siblings");
        Check(!g.Contains(400) && !g.Contains(100) && !g.Contains(600), "group: shell and unrelated apps not adopted");

        var g2 = Engine.BuildGroup(table, 500);
        Check(g2.Contains(500) && g2.Contains(501) && !g2.Contains(400), "group: electron/chrome helpers by exe name");

        var g3 = Engine.BuildGroup(table, 400);
        Check(g3.Contains(400) && g3.Contains(600) && !g3.Contains(100), "group: descendants joined, shell not adopted");

        // 3. 节流决策：豁免与黑/白名单优先级
        long now = 100_000, cutoff = now - 120_000;
        var recent = new Dictionary<string, long> { ["wechat.exe"] = now - 30_000, ["old.exe"] = now - 300_000 };
        var visible = new HashSet<int> { 400 };
        var none = Array.Empty<string>();

        bool W(string name, int pid, bool general = true, IReadOnlyList<string>? black = null, bool paused = false)
            => Engine.WantThrottle(name, pid, paused, general, black ?? none, wl, g2, visible, recent, cutoff);

        Check(W("onedrive.exe", 700), "plain background is throttleable");
        Check(!W("chrome.exe", 500) && !W("chrome.exe", 501), "foreground group exempt");
        Check(!W("notepad.exe", 400), "visible window exempt");
        Check(!W("wechat.exe", 701), "recent app exempt by name");
        Check(W("old.exe", 702), "stale recent no longer exempt");
        Check(!W("steam.exe", 703), "whitelist exempt");
        Check(W("onedrive.exe", 700, paused: true) == false, "paused: nothing throttled");
        Check(W("onedrive.exe", 700, black: new[] { "onedrive.exe" }) && W("steam.exe", 703, black: new[] { "steam.exe" }), "blacklist beats whitelist and exemption");
        Check(W("onedrive.exe", 700, general: false, black: new[] { "onedrive.exe" }), "blacklist throttled even when general off");
        Check(W("wechat.exe", 701, general: false) == false, "non-blacklist not throttled when general off");
        Check(W("onedrive.exe", 700, general: false, black: new[] { "onedrive.exe" }, paused: true) == false, "paused disables even blacklist");
        Check(W("onedrive.exe", 700, black: new[] { "one*" }), "blacklist wildcard");

        // 4. 规则文本解析
        var parsed = Settings.ParseRules("Photoshop.exe // 修图\r\n\r\n  one*drive.exe  \n// 整行注释\n");
        Check(parsed.Count == 2 && parsed[0] == "photoshop.exe" && parsed[1] == "one*drive.exe", "ParseRules: trim, lowercase, strip // comments, skip blanks");
        var parsedCr = Settings.ParseRules("a.exe\rb.exe\r// x\r\r");
        Check(parsedCr.Count == 2 && parsedCr[0] == "a.exe" && parsedCr[1] == "b.exe", "ParseRules: CR-only line endings (WinUI TextBox)");

        // 4b. 音频豁免默认开；探测在任何环境都返回集合而不是抛异常
        Check(new Settings().AudioExemption, "audio exemption default on");
        var audioPids = AudioSessions.ActivePids();
        Check(audioPids != null, "audio probe returns a set");

        // 5. 刷新率挑选
        Check(DisplayModeMath.PickBest(new uint[] { 48, 60, 120, 180 }, 60) == 60, "pick exact 60");
        Check(DisplayModeMath.PickBest(new uint[] { 120, 180 }, 60) == 120, "pick nearest when 60 missing");
        Check(DisplayModeMath.PickBest(new uint[] { 48, 120 }, 60) == 48, "pick nearest lower when closer");
        Check(DisplayModeMath.PickBest(Array.Empty<uint>(), 60) == 0, "pick none on empty");
        Check(DisplayModeMath.PickBest(new uint[] { 48, 60, 120, 165 }, 0) == 48, "target 0 picks lowest available (>=48Hz)");

        // 5b. 跨品牌硬件白名单（触摸板 / 音频驱动常驻）
        Check(Engine.IsWhitelisted("syntpenh.exe", Engine.BuiltinWhitelist) && Engine.IsWhitelisted("rtkauduservice64.exe", Engine.BuiltinWhitelist),
            "oem touchpad/audio drivers are whitelisted");

        // 5c. 能耗账本：积分 / 会话 / A-B 对照统计
        string tmpBook = Path.Combine(Path.GetTempPath(), $"esn-energy-test-{Guid.NewGuid():N}.json");
        try
        {
            var book = new EnergyBook(tmpBook);
            var t0 = new DateTime(2026, 12, 26, 10, 0, 0);
            for (int i = 0; i < 12; i++) book.Tick(10000, 5, true, true, t0.AddSeconds(i * 5)); // 10W × 60s = 166.7 mWh
            Check(Math.Abs(book.SessionMWh - 10000 * 60 / 3600.0) < 0.01, "energy: 10W x 60s = 166.7 mWh");
            Check(Math.Abs(book.DayOf(t0).MWh - 166.667) < 0.01 && Math.Abs(book.DayOf(t0).ThrottledSec - 60) < 0.01,
                "energy: day ledger + throttled seconds");
            book.Tick(0, 5, false, false, t0.AddSeconds(65)); // 接上电源：会话结束但保留数值
            Check(book.SessionMWh > 160, "energy: last session kept after AC");
            book.Tick(10000, 5, true, false, t0.AddSeconds(70)); // 新一次离电：会话清零重算
            Check(book.SessionMWh < 20, "energy: new battery session resets");
            var ab = EnergyBook.ComputeAbTest(new double[] { 10, 10, 10, 10 }, new double[] { 12, 12, 12, 12 }, t0);
            Check(Math.Abs(ab.DeltaW - 2) < 0.01 && Math.Abs(ab.DeltaPct - 16.7) < 0.1 && ab.Reliable && ab.SeW == 0, "ab: 10W vs 12W reliable, 16.7%, se=0");
            var noisy = EnergyBook.ComputeAbTest(new double[] { 8, 12, 9, 11 }, new double[] { 13, 9, 12, 10 }, t0);
            Check(!noisy.Reliable && noisy.SeW > 1, "ab: noisy small-sample flagged unreliable (se>1)");
            // 大样本小噪声：差值 3.8W，逐样本波动 ±2W 但 32 样本 → 标准误 ~0.5W → 可信
            var n32on = Enumerable.Range(0, 32).Select(i => i % 2 == 0 ? 18.0 : 21.0).ToList();
            var n32off = Enumerable.Range(0, 32).Select(i => i % 2 == 0 ? 22.0 : 26.0).ToList();
            var big = EnergyBook.ComputeAbTest(n32on, n32off, t0);
            Check(big.Reliable && big.DeltaW > 4 && big.SeW < 1, "ab: 32-sample difference beats standard error");
            book.SaveAbTest(ab);
            Check(book.EstimateSavedMWh(t0) > 0, "energy: saved estimate from reliable ab");
            var reloaded = new EnergyBook(tmpBook);
            Check(reloaded.LastAbTest != null && reloaded.DayOf(t0).MWh > 160, "energy: ledger survives reload");
        }
        finally { try { File.Delete(tmpBook); } catch { } }

        // 5d. 检查更新：版本号解析与 Release JSON 解析（纯逻辑，不联网）
        Check(Updater.TryParseTag("v0.11.0", out var tv1) && tv1 == new Version(0, 11, 0), "update: parse tag v0.11.0");
        Check(Updater.TryParseTag("0.10", out var tv2) && tv2 == new Version(0, 10, 0), "update: parse short tag 0.10");
        Check(Updater.TryParseTag("v1.2.3-beta.1", out var tv3) && tv3 == new Version(1, 2, 3), "update: parse prerelease tag ignores suffix");
        Check(!Updater.TryParseTag("not-a-version", out _) && !Updater.TryParseTag("", out _), "update: reject invalid tags");
        Check(Updater.FormatVersion(new Version(0, 11, 0, 0)) == "0.11.0", "update: format 4-part assembly version to 3 parts");

        const string relJson = """
        {"tag_name":"v0.11.0","html_url":"https://github.com/choksta/EnergyStarNext/releases/tag/v0.11.0",
         "body":"更新说明\r\n第二行","published_at":"2026-12-27T01:00:00Z","prerelease":false,"draft":false,
         "assets":[
           {"name":"EnergyStarNext-v0.11.0-win-x64.zip","size":123,"browser_download_url":"https://example.com/a.zip"},
           {"name":"EnergyStarNext-Setup-0.11.0.exe","size":10680000,"browser_download_url":"https://example.com/setup.exe"}
         ]}
        """;
        var u1 = Updater.ParseReleaseJson(relJson, new Version(0, 10, 0));
        Check(u1.Ok && u1.HasUpdate && u1.Latest == "0.11.0" && u1.Current == "0.10.0", "update: newer release detected");
        Check(u1.AssetName == "EnergyStarNext-Setup-0.11.0.exe" && u1.AssetSize == 10680000 && u1.AssetUrl == "https://example.com/setup.exe",
            "update: prefers Setup exe asset with size + url");
        Check(u1.Notes == "更新说明\n第二行" && u1.ReleaseUrl.EndsWith("/tag/v0.11.0"), "update: notes normalized and release url kept");
        var u2 = Updater.ParseReleaseJson(relJson, new Version(0, 11, 0));
        Check(u2.Ok && !u2.HasUpdate, "update: same version is not an update");
        var uPre = Updater.ParseReleaseJson(relJson.Replace("\"prerelease\":false", "\"prerelease\":true"), new Version(0, 10, 0));
        Check(uPre.Ok && !uPre.HasUpdate, "update: prerelease never offered as update");
        var uZip = Updater.ParseReleaseJson(relJson.Replace("EnergyStarNext-Setup-0.11.0.exe", "other.bin"), new Version(0, 10, 0));
        Check(uZip.Ok && uZip.AssetName.EndsWith(".zip") && uZip.AssetSize == 123, "update: falls back to zip asset when Setup missing");
        var uErr = Updater.ParseReleaseJson("{\"message\":\"API rate limit exceeded\"}", new Version(0, 10, 0));
        Check(!uErr.Ok && uErr.Error.Contains("API rate limit exceeded"), "update: API error message surfaces");

        // 5e. 原子写与损坏备份 / Markdown 清洗 / 更新 sha256 / 进程能耗排行 / 电池健康解析
        string tmpDir = Path.Combine(Path.GetTempPath(), $"esn-storage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string f = Path.Combine(tmpDir, "state.json");
            Check(Storage.WriteAtomic(f, "{\"v\":1}") && File.ReadAllText(f) == "{\"v\":1}", "storage: atomic write creates file");
            Check(Storage.WriteAtomic(f, "{\"v\":2}") && File.ReadAllText(f) == "{\"v\":2}", "storage: atomic replace updates file");
            Check(File.Exists(f + ".bak") && File.ReadAllText(f + ".bak") == "{\"v\":1}", "storage: keeps previous version as .bak");
            string bak = Storage.BackupCorrupt(f);
            Check(bak.Length > 0 && File.Exists(bak), "storage: corrupt backup copy created");
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }

        string md = MarkdownLite.ToPlainText("## 新增\n- **重要** 修复 `bug`\n见 [发布页](https://example.com)\n\n\n结束");
        Check(md.Contains("新增") && !md.Contains("#") && !md.Contains("**"), "markdown: headings/emphasis stripped");
        Check(md.Contains("• 重要 修复 bug") && md.Contains("发布页（https://example.com）"), "markdown: bullet, inline code and link converted");

        string sha = new string('a', 64);
        Check(Updater.ParseSha256(sha + "  EnergyStarNext-Setup-0.12.0.exe\n") == sha && Updater.ParseSha256("not-a-hash") == "",
            "updater: parse sha256 file content");
        const string relWithSha = """
        {"tag_name":"v0.12.0","html_url":"https://example.com/r","body":"notes","published_at":"2026-12-27T00:00:00Z",
         "assets":[
           {"name":"EnergyStarNext-Setup-0.12.0.exe","size":100,"browser_download_url":"https://example.com/setup.exe"},
           {"name":"EnergyStarNext-Setup-0.12.0.exe.sha256","size":100,"browser_download_url":"https://example.com/setup.exe.sha256"}
         ]}
        """;
        var uSha = Updater.ParseReleaseJson(relWithSha, new Version(0, 11, 0));
        Check(uSha.Sha256Url == "https://example.com/setup.exe.sha256" && uSha.AssetName == "EnergyStarNext-Setup-0.12.0.exe",
            "updater: picks .sha256 asset alongside Setup exe");

        var tracker = new ProcessEnergyTracker();
        int cores = Environment.ProcessorCount;
        tracker.Tick(new[] { new ProcCpuSample(10, "app.exe", 1000), new ProcCpuSample(20, "other.exe", 500) }, 10);
        tracker.Tick(new[] { new ProcCpuSample(10, "app.exe", 2200), new ProcCpuSample(20, "other.exe", 600) }, 10);
        tracker.Tick(new[] { new ProcCpuSample(10, "app.exe", 2400), new ProcCpuSample(20, "other.exe", 600) }, 10);
        var top = tracker.Top(2);
        Check(top.Count == 2 && top[0].Name == "app.exe" && Math.Abs(top[0].CpuMs - 1400) < 1, "process energy: accumulates CPU delta per pid");
        Check(Math.Abs(top[0].AvgCpuPct - Math.Round(1400.0 / (30000.0 * cores) * 100, 1)) < 0.05, "process energy: avg pct relative to whole machine");
        tracker.Tick(new[] { new ProcCpuSample(10, "reused.exe", 99999) }, 5);
        Check(tracker.Top(2)[0].Name == "app.exe", "process energy: pid reuse with different name ignored");

        const string brHtml = "<td><span class=\"label\">DESIGN CAPACITY</span></td><td>99,072 mWh </td></tr><tr><td><span class=\"label\">FULL CHARGE CAPACITY</span></td><td>93,500 mWh </td></tr><tr><td><span class=\"label\">CYCLE COUNT</span></td><td> 120 </td>";
        var bh = BatteryHealth.ParseHtml(brHtml);
        Check(Math.Abs(bh.DesignMWh - 99072) < 0.1 && Math.Abs(bh.FullMWh - 93500) < 0.1 && bh.Cycles == 120, "battery health: parses design/full/cycles");
        Check(Math.Abs(bh.WearPct - 5.62) < 0.1, "battery health: wear percent");
        var bhNone = BatteryHealth.ParseHtml("<td><span class=\"label\">CYCLE COUNT</span></td><td> - </td>");
        Check(!bhNone.Ok && bhNone.Cycles == null, "battery health: missing values handled");

        // 5f. v0.13：规则冲突 / 跳过版本 / A-B 中位数 / 待机诊断解析 / 内屏判定
        var conflicts = Settings.FindConflicts(new[] { "a.exe", "b.exe", "a.exe" }, new[] { "b.exe", "c.exe" });
        Check(conflicts.Count == 1 && conflicts[0] == "b.exe", "settings: whitelist/blacklist conflict detected");
        Check(Settings.FindConflicts(new[] { "a.exe" }, Array.Empty<string>()).Count == 0, "settings: no conflict when disjoint");
        Check(Updater.ShouldOffer(true, "0.13.0", "0.12.1") && !Updater.ShouldOffer(true, "0.13.0", "0.13.0") && !Updater.ShouldOffer(false, "0.13.0", ""),
            "updater: skipped version is not offered again");

        string tmpBook2 = Path.Combine(Path.GetTempPath(), $"esn-energy-test-{Guid.NewGuid():N}.json");
        try
        {
            Check(Math.Abs(EnergyBook.Median(new double[] { 1, 3, 2 }) - 2) < 1e-9 && Math.Abs(EnergyBook.Median(new double[] { 4, 1, 3, 2 }) - 2.5) < 1e-9
                  && EnergyBook.Median(Array.Empty<double>()) == 0, "energy: median odd/even/empty");
            var book2 = new EnergyBook(tmpBook2);
            var tb = new DateTime(2026, 12, 27, 10, 0, 0);
            book2.Tick(10000, 10, true, true, tb);
            book2.SaveAbTest(new AbTestResult { DeltaPct = 10, Reliable = true, DeltaW = 2 });
            book2.SaveAbTest(new AbTestResult { DeltaPct = 30, Reliable = true, DeltaW = 6 });
            book2.SaveAbTest(new AbTestResult { DeltaPct = 50, Reliable = false, DeltaW = 1 });
            Check(Math.Abs(book2.EffectiveDeltaPct - 20) < 1e-9 && book2.ReliableAbCount == 2, "energy: effective delta is median of reliable tests");
            Check(Math.Abs(book2.EstimateSavedMWh(tb) - book2.DayOf(tb).MWh * (0.20 / 0.80)) < 1e-6, "energy: saved estimate uses median and Δ/(1−Δ)");
            Check(book2.LastAbTest != null && book2.AbHistory.Count == 3 && book2.AbHistory[0].DeltaPct == 50, "energy: ab history newest first");
            var book2r = new EnergyBook(tmpBook2);
            Check(book2r.AbHistory.Count == 3 && Math.Abs(book2r.EffectiveDeltaPct - 20) < 1e-9, "energy: ab history survives reload");
        }
        finally { try { File.Delete(tmpBook2); } catch { } }

        // v0.14 能耗口径：ΔRemainingCapacity 计电（覆盖睡眠间隔），异常回退；约省按节流覆盖占比 × Δ/(1−Δ)
        string tmpBook3 = Path.Combine(Path.GetTempPath(), $"esn-energy-test-{Guid.NewGuid():N}.json");
        string tmpBook4 = Path.Combine(Path.GetTempPath(), $"esn-energy-test-{Guid.NewGuid():N}.json");
        try
        {
            var book3 = new EnergyBook(tmpBook3);
            var tc = new DateTime(2026, 12, 27, 11, 0, 0);
            book3.Tick(15000, 5, true, true, tc, 50000, 99000);                                  // 基准点：功率积分 15W×5s
            double first = book3.SessionMWh;
            Check(Math.Abs(first - 15000 * 5 / 3600.0) < 0.01, "energy: first battery sample uses power integration as baseline");
            book3.Tick(15000, 300, true, true, tc.AddSeconds(300), 49000, 99000);                // 300s 大间隔（睡眠后醒来）：Δ容量 1000 mWh 精确入账
            Check(Math.Abs(book3.SessionMWh - (first + 1000)) < 0.01, "energy: remaining-capacity delta captures sleep gap exactly");
            book3.Tick(15000, 5, true, true, tc.AddSeconds(305), 49100, 99000);                  // 剩余容量反涨（校准）：退回功率积分
            Check(Math.Abs(book3.SessionMWh - (first + 1000 + 15000 * 5 / 3600.0)) < 0.01, "energy: negative delta falls back to power integration");
            book3.Tick(0, 5, false, false, tc.AddSeconds(310), 49100, 99000);                    // 接上电源：会话结束
            book3.Tick(15000, 5, true, true, tc.AddSeconds(315), 48000, 99000);                  // 新会话：重新建基准
            Check(book3.SessionMWh < 25, "energy: new battery session resets delta baseline");

            var book4 = new EnergyBook(tmpBook4);
            var td = new DateTime(2026, 12, 27, 12, 0, 0);
            for (int i = 0; i < 100; i++) book4.Tick(10000, 5, true, i < 50, td.AddSeconds(i * 5)); // 一半时间节流生效
            book4.SaveAbTest(new AbTestResult { DeltaPct = 20, Reliable = true, DeltaW = 4 });
            double expected = book4.DayOf(td).MWh * 0.5 * (20.0 / 80.0);
            Check(expected > 0 && Math.Abs(book4.EstimateSavedMWh(td) - expected) < 1e-6, "energy: saved = covered energy x Δ/(1−Δ)");
        }
        finally { try { File.Delete(tmpBook3); } catch { } try { File.Delete(tmpBook4); } catch { } }

        var sd = new StandbyDiagInfo();
        StandbyDiag.ParseSleepStates("此系统上有以下睡眠状态:\n    待机 (S0 低电量待机) 连接的网络\n\n此系统上没有以下睡眠状态:\n    待机 (S3)\n\t系统固件不支持此待机状态。\n    休眠\n", sd);
        Check(sd.ModernStandby && !sd.S3Supported && !sd.HibernateSupported, "standby: only states in the available section count (zh)");
        var sdEn = new StandbyDiagInfo();
        StandbyDiag.ParseSleepStates("The following sleep states are available on this system:\n    Standby (S3)\n    Hibernate\n\nThe following sleep states are not available on this system:\n    Standby (S0 Low Power Idle) Network Connected\n", sdEn);
        Check(sdEn.S3Supported && sdEn.HibernateSupported && !sdEn.ModernStandby, "standby: parses English output and excludes unavailable section");
        var lw = new StandbyDiagInfo();
        StandbyDiag.ParseLastWake("唤醒历史记录计数 - 0", lw);
        Check(lw.LastWakeCount == 0 && lw.LastWakeSource == "", "standby: lastwake zero");
        var lw2 = new StandbyDiagInfo();
        StandbyDiag.ParseLastWake("Wake History Count - 2\nWake History [0]\n  Wake Source Count - 1\n  Wake Source [0]\n    Type: Fixed Feature Button\n", lw2);
        Check(lw2.LastWakeCount == 2 && lw2.LastWakeSource == "Fixed Feature Button", "standby: lastwake count and type");

        // powercfg 重定向输出按 OEM 代码页（中文 GBK）而不是 UTF-8：验证解码回退
        byte[] gbk = { 0xB4, 0xFD, 0xBB, 0xFA, 0x20, 0x28, 0x53, 0x33, 0x29 }; // "待机 (S3)" 的 GBK 字节
        Check(StandbyDiag.Decode(gbk) == "待机 (S3)", "standby: decodes OEM (GBK) console output");
        Check(StandbyDiag.Decode(Encoding.UTF8.GetBytes("唤醒 (S0)")) == "唤醒 (S0)", "standby: decodes UTF-8 output");
        Check(StandbyDiag.Decode(Encoding.Unicode.GetBytes("S3 休眠 test")) == "S3 休眠 test", "standby: decodes UTF-16LE output");

        var jSettings = new Settings { ExtraWhitelist = { "x.exe" }, Blacklist = { "y.exe" }, SkippedVersion = "0.13.0", RefreshInternalOnly = true };
        var jBack = Settings.ParseJson(jSettings.ToJson());
        Check(jBack != null && jBack.ExtraWhitelist.Contains("x.exe") && jBack.Blacklist.Contains("y.exe") && jBack.SkippedVersion == "0.13.0" && jBack.RefreshInternalOnly
              && Settings.ParseJson("not json") == null && Settings.ParseJson("") == null, "settings: json export/import round-trip and invalid input");

        var ti = new Native.DISPLAYCONFIG_PATH_TARGET_INFO { outputTechnology = Native.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL };
        var te = new Native.DISPLAYCONFIG_PATH_TARGET_INFO { outputTechnology = 5 };
        Check(DisplayPower.IsInternalTarget(ti) && !DisplayPower.IsInternalTarget(te), "display: internal target detection (eDP vs HDMI)");

        // 6. 结构体与常量（Win32 契约）
        Check(Native.ProcessPowerThrottling == 4, "ProcessPowerThrottling == 4");
        Check(Native.THROTTLING_EXECUTION_SPEED == 0x1 && Native.THROTTLING_IGNORE_TIMER_RESOLUTION == 0x4, "throttling flags");
        Check(Marshal.SizeOf<Native.PROCESS_POWER_THROTTLING_STATE>() == 12, "PROCESS_POWER_THROTTLING_STATE is 12 bytes");
        Check(Marshal.SizeOf<Native.DEVMODE>() == 220, "DEVMODE(W) is 220 bytes");
        Check(Marshal.SizeOf<Native.DISPLAYCONFIG_PATH_INFO>() == 72, "DISPLAYCONFIG_PATH_INFO is 72 bytes");
        Check(Marshal.SizeOf<Native.DISPLAYCONFIG_MODE_INFO>() == 64, "DISPLAYCONFIG_MODE_INFO is 64 bytes");
        Check(Marshal.SizeOf<Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME>() == 84, "DISPLAYCONFIG_SOURCE_DEVICE_NAME is 84 bytes");

        Console.WriteLine(_failed == 0 ? $"selftest ok: {_passed} checks" : $"selftest FAILED: {_failed} failed, {_passed} passed");
        return _failed == 0 ? 0 : 1;
    }
}
