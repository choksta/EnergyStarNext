using System.Text;

namespace EnergyStarNext;

/// <summary>本地 JSON 等状态文件的原子写入 + 损坏备份，避免写到一半崩溃导致配置/账本丢失。</summary>
internal static class Storage
{
    public static bool WriteAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true); }
                catch { File.Move(tmp, path, overwrite: true); }
            }
            else File.Move(tmp, path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Info($"storage: write {Path.GetFileName(path)} failed: {ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>把无法解析的文件另存为 .corrupt-时间戳 备份，返回备份路径（失败返回空串）。</summary>
    public static string BackupCorrupt(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            string bak = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(path, bak, overwrite: true);
            Log.Info($"storage: backed up corrupt {Path.GetFileName(path)} -> {Path.GetFileName(bak)}");
            return bak;
        }
        catch (Exception ex)
        {
            Log.Info("storage: backup corrupt failed: " + ex.Message);
            return "";
        }
    }
}
