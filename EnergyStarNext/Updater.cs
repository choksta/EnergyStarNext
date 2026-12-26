using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnergyStarNext;

/// <summary>一次更新的检查结果。失败时 Ok=false 且 Error 有可读原因。</summary>
internal sealed class UpdateInfo
{
    public bool Ok { get; set; }
    public bool HasUpdate { get; set; }
    public string Current { get; set; } = "";
    public string Latest { get; set; } = "";
    public string Tag { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public string Notes { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string AssetUrl { get; set; } = "";
    public long AssetSize { get; set; }
    public string Sha256Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string PublishedAt { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>
/// 检查与下载更新：只访问本仓库的 GitHub Releases 公开接口，不携带任何设备/用户标识（仅一个 User-Agent）。
/// 纯逻辑（版本解析 / JSON 解析）与网络分离，便于 --selftest 覆盖。
/// </summary>
internal static class Updater
{
    public const string ReleasesApi = "https://api.github.com/repos/choksta/EnergyStarNext/releases/latest";
    public const string ReleasesPage = "https://github.com/choksta/EnergyStarNext/releases";
    private const string UserAgent = "EnergyStarNext-Updater";

    public static string FormatVersion(Version? v)
        => v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";

    /// <summary>"v0.11.0" / "0.11" / "v0.11.0-beta.1" → Version（预发布后缀忽略，只比较主版本号）。</summary>
    public static bool TryParseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor)) return false;
        if (major < 0 || minor < 0) return false;
        int build = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], out build)) return false;
        if (build < 0) return false;
        version = new Version(major, minor, build);
        return true;
    }

    /// <summary>解析 GitHub "latest release" 的 JSON。纯函数，--selftest 直接喂样本。</summary>
    public static UpdateInfo ParseReleaseJson(string json, Version current)
    {
        var result = new UpdateInfo { Current = FormatVersion(current) };
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { result.Error = "GitHub 返回了无法识别的数据"; return result; }

            if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
            {
                string msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                result.Error = msg.Length > 0 ? "GitHub 返回：" + msg : "发布信息里缺少版本号（tag_name）";
                return result;
            }

            result.Tag = tagEl.GetString() ?? "";
            result.ReleaseUrl = GetString(root, "html_url");
            if (result.ReleaseUrl.Length == 0) result.ReleaseUrl = ReleasesPage;
            result.Notes = (GetString(root, "body") ?? "").Replace("\r\n", "\n").Trim();
            result.PublishedAt = GetString(root, "published_at");
            bool prerelease = root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            bool draft = root.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True;

            if (!TryParseTag(result.Tag, out var latest))
            {
                result.Error = $"无法识别版本号：{result.Tag}";
                return result;
            }
            result.Latest = FormatVersion(latest);
            result.HasUpdate = !prerelease && !draft && latest > new Version(current.Major, current.Minor, Math.Max(current.Build, 0));
            result.Ok = true;

            // 优先选安装包资产（EnergyStarNext-Setup-*.exe），其次 zip；同时找 Setup 的 .sha256 资产
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                JsonElement? setup = null, zip = null, setupSha = null;
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string name = GetString(a, "name");
                    if (name.StartsWith("EnergyStarNext-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe.sha256", StringComparison.OrdinalIgnoreCase))
                        setupSha = a;
                    else if (name.StartsWith("EnergyStarNext-Setup-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        setup = a;
                    else if (name.StartsWith("EnergyStarNext-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        zip = a;
                }
                var pick = setup ?? zip;
                if (pick is { } p)
                {
                    result.AssetName = GetString(p, "name");
                    result.AssetUrl = GetString(p, "browser_download_url");
                    if (p.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out long n))
                        result.AssetSize = n;
                }
                if (setup != null && setupSha is { } sh)
                    result.Sha256Url = GetString(sh, "browser_download_url");
            }
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "解析发布信息失败：" + ex.Message;
            return result;
        }
    }

    private static string GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";

    /// <summary>是否该向用户提示这个版本：有更新，且不是用户点过「跳过此版本」的那个（手动检查不受此限）。</summary>
    public static bool ShouldOffer(bool hasUpdate, string? latest, string? skippedVersion)
        => hasUpdate && (string.IsNullOrEmpty(skippedVersion) || !string.Equals(skippedVersion, latest, StringComparison.OrdinalIgnoreCase));

    /// <summary>从 sha256 文件内容提取 64 位十六进制哈希（支持 "HASH  filename" 或纯 HASH）；解析失败返回空串。</summary>
    public static string ParseSha256(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var m = Regex.Match(text, @"[0-9a-fA-F]{64}");
        return m.Success ? m.Value.ToLowerInvariant() : "";
    }

    private static async Task<string> FetchSha256Async(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return "";
            return ParseSha256(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            Log.Info("update sha fetch failed: " + ex.Message);
            return "";
        }
    }

    private static HttpClient CreateClient(int timeoutSec)
    {
        var handler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSec) };
    }

    /// <summary>请求 GitHub 最新 Release 并和当前版本比较。任何异常都转成 Ok=false + Error，不向外抛。</summary>
    public static async Task<UpdateInfo> CheckAsync(Version current, CancellationToken ct = default)
    {
        var result = new UpdateInfo { Current = FormatVersion(current) };
        try
        {
            using var http = CreateClient(12);
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                result.Error = code switch
                {
                    403 or 429 => "GitHub 接口请求过于频繁（未登录限流），请稍后再试或点「打开发布页」",
                    404 => "仓库还没有发布任何 Release",
                    _ => $"GitHub 返回 HTTP {code}",
                };
                // 403 的 body 里通常带 "API rate limit exceeded" 说明，写日志备查
                if (body.Length > 0) Log.Info($"update check http {code}: {body[..Math.Min(body.Length, 200)]}");
                return result;
            }
            var info = ParseReleaseJson(body, current);
            info.Current = FormatVersion(current);
            if (info.Ok && info.Sha256Url.Length > 0)
                info.Sha256 = await FetchSha256Async(http, info.Sha256Url, ct).ConfigureAwait(false);
            return info;
        }
        catch (OperationCanceledException)
        {
            result.Error = "检查超时：12 秒内连不上 GitHub";
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "无法连接 GitHub：" + ex.Message;
            return result;
        }
    }

    /// <summary>
    /// 下载安装包到 destPath（先写 .part 再改名）。expectedSize &gt; 0 校验文件大小；expectedSha256 非空时校验 SHA-256。
    /// 任一校验失败则删除 .part 并返回 false。
    /// </summary>
    public static async Task<bool> DownloadInstallerAsync(string url, string destPath, long expectedSize, string expectedSha256,
        IProgress<(long Done, long Total)>? progress, CancellationToken ct = default)
    {
        string part = destPath + ".part";
        try
        {
            using var http = CreateClient(300);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { Log.Info($"update download http {(int)resp.StatusCode}"); return false; }

            long total = resp.Content.Headers.ContentLength ?? expectedSize;
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                var buf = new byte[81920];
                long done = 0;
                int lastPct = -1;
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    int pct = total > 0 ? (int)Math.Min(100, done * 100 / total) : 0;
                    if (total <= 0 || pct != lastPct || done >= total)
                    {
                        lastPct = pct;
                        progress?.Report((done, total));
                    }
                }
                if (expectedSize > 0 && done != expectedSize)
                {
                    Log.Info($"update download size mismatch: got={done} expected={expectedSize}");
                    try { File.Delete(part); } catch { }
                    return false;
                }
            }
            if (expectedSha256.Length == 0)
                Log.Info("update download: no sha256 asset, verified by size only");
            else
            {
                string got;
                using (var fs = File.OpenRead(part))
                    got = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                if (!string.Equals(got, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info($"update download sha256 mismatch: got={got} expected={expectedSha256}");
                    try { File.Delete(part); } catch { }
                    return false;
                }
            }
            File.Move(part, destPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            return false;
        }
        catch (Exception ex)
        {
            Log.Info("update download failed: " + ex.Message);
            try { if (File.Exists(part)) File.Delete(part); } catch { }
            return false;
        }
    }
}
