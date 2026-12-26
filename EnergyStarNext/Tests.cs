using System.Runtime.InteropServices;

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
