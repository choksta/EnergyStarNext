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

    [JsonIgnore] public bool DryRun { get; set; }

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
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Opts) ?? new Settings();
        }
        catch (Exception e)
        {
            Log.Info("config load failed: " + e.Message);
            Storage.BackupCorrupt(FilePath);
        }
        var s = new Settings();
        s.Save();
        return s;
    }

    public void Save()
    {
        Storage.WriteAtomic(FilePath, JsonSerializer.Serialize(this, Opts));
    }
}
