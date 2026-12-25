using System.Text;
using System.Text.RegularExpressions;

namespace LlmRag.Core.Rag;

/// <summary>
/// 依 Markdown 標題切段：每個標題底下的內容（例如保單的「第五條 代位權之行使」）自成一段，
/// 段落開頭加上它的位置，例如「新光產物強制汽車責任保險 › 主條款 › 第五條 代位權之行使」，
/// 讓向量搜尋與模型都看得出這段來自哪份文件的哪一條。
/// <list type="bullet">
/// <item>開頭的 YAML front matter 不會被索引；其中的 <c>title:</c> 會當成文件標題。</item>
/// <item>文件標題依序取 front matter 的 title、第一個 # 標題、檔名。</item>
/// <item>只有標題、沒有內容的小節（例如「## 主條款」底下直接是「### 第一條」）不另成一段。</item>
/// <item>一節超過 <c>maxChars</c> 時在換行處拆開，每一部分都保留位置前綴；單一行太長才硬切。</item>
/// <item>程式碼區塊裡的 # 不算標題；--- 分隔線會略過。</item>
/// </list>
/// </summary>
public static partial class MarkdownChunker
{
    public const int DefaultMaxChars = 800;
    private const string PathSeparator = " › ";

    [GeneratedRegex(@"^ {0,3}(#{1,6})[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*$")]
    internal static partial Regex HeadingRegex();

    [GeneratedRegex(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$")]
    private static partial Regex ThematicBreakRegex();

    public static IReadOnlyList<string> Split(string text, string fileName, int maxChars = DefaultMaxChars) =>
        SplitPages(text, fileName, maxChars).Select(c => c.Text).ToList();

    /// <summary>同 Split，並記下每一段從第幾頁開始。只有 .pdf 有頁碼：DocumentConverter 用單獨一行的 \f 隔開每一頁。</summary>
    public static IReadOnlyList<TextChunk> SplitPages(string text, string fileName, int maxChars = DefaultMaxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 200);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var start = SkipFrontMatter(lines, out var frontMatterTitle);
        var title = frontMatterTitle ?? FirstH1(lines, start) ?? Path.GetFileNameWithoutExtension(fileName);

        var chunks = new List<TextChunk>();
        int? page = fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? 1 : null;
        var headings = new string?[7];               // headings[1..6]：目前所在的各層標題
        var body = new List<string>();
        var inFence = false;

        void Flush()
        {
            var path = string.Join(PathSeparator,
                new[] { title }.Concat(headings.Skip(1).Where(h => h is not null && h != title))!);
            foreach (var part in Pack(body, maxChars))
                chunks.Add(new TextChunk(path + "\n" + part, page));
            body.Clear();
        }

        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i];
            if (page is not null && line == "\f")
            {
                Flush();   // 換頁就分段，頁碼才準確；標題位置會延續到下一頁
                page++;
                continue;
            }
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
            {
                inFence = !inFence;
                body.Add(line);
                continue;
            }
            if (!inFence)
            {
                var heading = HeadingRegex().Match(line);
                if (heading.Success)
                {
                    Flush();
                    var level = heading.Groups[1].Length;
                    headings[level] = heading.Groups[2].Value.Trim();
                    for (var deeper = level + 1; deeper < headings.Length; deeper++) headings[deeper] = null;
                    continue;
                }
                if (ThematicBreakRegex().IsMatch(line)) continue;
            }
            body.Add(line);
        }
        Flush();
        return chunks;
    }

    /// <summary>front matter 必須從第一行的 --- 開始並有結尾的 --- 或 ...；沒有結尾就當成一般內容。</summary>
    internal static int SkipFrontMatter(string[] lines, out string? title)
    {
        title = null;
        if (lines.Length == 0 || lines[0].TrimEnd() != "---") return 0;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line is "---" or "...")
            {
                for (var j = 1; j < i; j++)
                {
                    var kv = lines[j].Split(':', 2);
                    if (kv.Length == 2 && kv[0].Trim() == "title")
                    {
                        var value = kv[1].Trim().Trim('"', '\'').Trim();
                        if (value.Length > 0) title = value;
                    }
                }
                return i + 1;
            }
        }
        return 0;
    }

    private static string? FirstH1(string[] lines, int start)
    {
        var inFence = false;
        for (var i = start; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~")) { inFence = !inFence; continue; }
            if (inFence) continue;
            var heading = HeadingRegex().Match(lines[i]);
            if (heading.Success && heading.Groups[1].Length == 1) return heading.Groups[2].Value.Trim();
        }
        return null;
    }

    /// <summary>把一節的內容在換行處打包成不超過 maxChars 的幾份；單一行太長才交給 TextChunker 硬切。</summary>
    private static IEnumerable<string> Pack(List<string> lines, int maxChars)
    {
        var current = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length > maxChars)
            {
                if (Trim(current) is { } before) yield return before;
                current.Clear();
                foreach (var piece in TextChunker.Split(line, maxChars, overlap: 100)) yield return piece;
                continue;
            }
            if (current.Length > 0 && current.Length + 1 + line.Length > maxChars)
            {
                if (Trim(current) is { } full) yield return full;
                current.Clear();
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }
        if (Trim(current) is { } rest) yield return rest;
    }

    private static string? Trim(StringBuilder sb)
    {
        var text = sb.ToString().Trim('\n');
        return string.IsNullOrWhiteSpace(text) ? null : text.TrimEnd();
    }
}
