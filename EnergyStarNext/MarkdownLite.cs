using System.Text;
using System.Text.RegularExpressions;

namespace EnergyStarNext;

/// <summary>把 GitHub Release 说明里常见的 Markdown 轻量转成适合 TextBlock 展示的纯文本（标题/列表/粗体/行内代码/链接）。</summary>
internal static class MarkdownLite
{
    public static string ToPlainText(string? md)
    {
        if (string.IsNullOrWhiteSpace(md)) return "";
        var lines = md.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            string line = raw.TrimEnd();
            var h = Regex.Match(line, @"^\s{0,3}(#{1,6})\s+(.*)$");
            if (h.Success) line = h.Groups[2].Value.Trim();
            else if (Regex.IsMatch(line, @"^\s*[-*+]\s+")) line = "• " + Regex.Replace(line, @"^\s*[-*+]\s+", "");
            else if (Regex.IsMatch(line, @"^\s*>\s?")) line = Regex.Replace(line, @"^\s*>\s?", "");

            line = Regex.Replace(line, @"\[([^\]]+)\]\(([^)]+)\)", "$1（$2）");
            line = Regex.Replace(line, @"\*\*([^*]+)\*\*", "$1");
            line = Regex.Replace(line, @"__([^_]+)__", "$1");
            line = Regex.Replace(line, @"(?<!\*)\*([^*\n]+)\*(?!\*)", "$1");
            line = line.Replace("`", "");
            sb.Append(line.TrimEnd()).Append('\n');
        }
        string result = Regex.Replace(sb.ToString(), @"\n{3,}", "\n\n");
        return result.Trim();
    }
}
