using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnergyStarNext;

internal sealed class Settings
{
    public bool ThrottleOnBattery { get; set; } = true;
    public bool ThrottleOnAc { get; set; } = false;
    public bool SwitchRefreshRateOnBattery { get; set; } = true;
    public int BatteryRefreshRate { get; set; } = 60;
    public int RecentMinutes { get; set; } = 2;
    /// <summary>正在播放音频的进程不节流（CoreAudio 会话 Active 的进程，含熄屏深档豁免）。</summary>
    public bool AudioExemption { get; set; } = true;
    public List<string> ExtraWhitelist { get; set; } = new();
    public List<string> Blacklist { get; set; } = new();
    public bool FirstRunDone { get; set; } = false;
    public bool TrayHintShown { get; set; } = false;
    /// <summary>上次成功检查更新的 Unix 秒（自动检查每 24 小时最多一次）。</summary>
    public long LastUpdateCheckUnix { get; set; } = 0;
    /// <summary>启动后是否自动静默检查更新（每 24 小时最多一次，只访问 GitHub API）。</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>用户点了「跳过此版本」的版本号（如 "0.13.0"）；自动检查不再提示，手动检查仍会弹窗。</summary>
    public string SkippedVersion { get; set; } = "";
    /// <summary>离电降刷新率只动笔记本内屏，外接显示器保持原刷新率。</summary>
    public bool RefreshInternalOnly { get; set; } = false;

    [JsonIgnore] public bool DryRun { get; set; }
    /// <summary>本次 Load() 是否因文件损坏而重建了默认配置（值 = 损坏备份文件名，空 = 正常）。</summary>
    [JsonIgnore] public static string LoadRecoveryNote { get; private set; } = "";

    /// <summary>同一条规则同时出现在白名单和黑名单里（黑名单优先，白名单那条不会生效）。返回交集，去重保序。</summary>
    public static List<string> FindConflicts(IEnumerable<string> whitelist, IEnumerable<string> blacklist)
    {
        var black = new HashSet<string>(blacklist ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var res = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in whitelist ?? Enumerable.Empty<string>())
            if (black.Contains(w) && seen.Add(w)) res.Add(w);
        return res;
    }

    /// <summary>文本框内容 → 规则列表：按行（兼容 CRLF / LF / WinUI TextBox 的 CR）、去 // 注释、去空行、转小写。</summary>
    public static List<string> ParseRules(string? text)
    {
        var list = new List<string>();
        foreach (var raw in (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw;
            int c = line.IndexOf("//", StringComparison.Ordinal);
            if (c >= 0) line = line[..c];
            line = line.Trim().ToLowerInvariant();
            if (line.Length > 0) list.Add(line);
        }
        return list;
    }

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EnergyStarNext");
    private static string FilePath => Path.Combine(Dir, "config.json");

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Settings Load()
    {
        LoadRecoveryNote = "";
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Opts) ?? new Settings();
        }
        catch (Exception e)
        {
            Log.Info("config load failed: " + e.Message);
            string bak = Storage.BackupCorrupt(FilePath);
            LoadRecoveryNote = bak.Length > 0 ? Path.GetFileName(bak) : "config.json.corrupt";
        }
        var s = new Settings();
        s.Save();
        return s;
    }

    public void Save()
    {
        Storage.WriteAtomic(FilePath, JsonSerializer.Serialize(this, Opts));
    }

    /// <summary>导出为 JSON 文本（给「导出配置」用）。</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    /// <summary>解析导入的配置 JSON；格式不对/为空返回 null（不抛异常）。纯逻辑，可自检。</summary>
    public static Settings? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(json, Opts);
            if (s == null) return null;
            s.ExtraWhitelist ??= new();
            s.Blacklist ??= new();
            s.SkippedVersion ??= "";
            return s;
        }
        catch { return null; }
    }
}
