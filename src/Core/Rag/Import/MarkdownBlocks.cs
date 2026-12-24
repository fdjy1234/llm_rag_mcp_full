using System.Text.RegularExpressions;

namespace LlmRag.Core.Rag.Import;

/// <summary>轉換過程中的一塊內容。HeadingLevel 為 null 代表內文；Raw 代表已經是 Markdown（例如表格），不必跳脫。</summary>
internal record Block(string Text, int? HeadingLevel = null, bool Raw = false, bool PageBreak = false);

internal static partial class MarkdownBlocks
{
    private const string ClauseKinds = "編章節條";   // 由大到小
    private const int MaxClauseTitleLength = 25;

    /// <summary>
    /// 法規與合約常用的「第一條 標題」。後面必須是空白、冒號或結尾，「依第二條規定」這類引用不算。
    /// </summary>
    [GeneratedRegex(@"^(第[〇零一二三四五六七八九十百千\d]+([編章節條])(?:之[一二三四五六七八九十\d]+)?)(?:[\s　:：]+(.*))?$", RegexOptions.Singleline)]
    private static partial Regex ClauseRegex();

    /// <summary>會被 Markdown 當成標題、分隔線或程式碼區塊的行首；原稿只是一般文字，要跳脫。</summary>
    [GeneratedRegex(@"^(?=#{1,6}\s|```|~~~|([-*_])(?:[ \t]*\1){2,}[ \t]*$)", RegexOptions.Multiline)]
    private static partial Regex MarkdownSyntaxRegex();

    public static bool IsClause(string text) => ClauseRegex().IsMatch(text);

    public static string Render(IReadOnlyList<Block> blocks) => string.Join("\n\n", PromoteClauses(blocks).Select(b =>
        b.PageBreak ? "\f"
        : b.HeadingLevel is { } level ? new string('#', level) + " " + b.Text.ReplaceLineEndings(" ")
        : b.Raw ? b.Text
        : MarkdownSyntaxRegex().Replace(b.Text, "\\")));

    /// <summary>沒有套用標題樣式的「第一條」也當成標題，層級接在既有標題之下，並依編 › 章 › 節 › 條排列。</summary>
    private static IEnumerable<Block> PromoteClauses(IReadOnlyList<Block> blocks)
    {
        var baseLevel = blocks.Max(b => b.HeadingLevel) ?? 0;
        var kinds = blocks.Where(b => b is { HeadingLevel: null, Raw: false })
            .Select(b => ClauseRegex().Match(b.Text)).Where(m => m.Success)
            .Select(m => ClauseKinds.IndexOf(m.Groups[2].Value, StringComparison.Ordinal)).Distinct().Order().ToList();

        foreach (var block in blocks)
        {
            var match = block is { HeadingLevel: null, Raw: false } ? ClauseRegex().Match(block.Text) : Match.Empty;
            if (!match.Success)
            {
                yield return block;
                continue;
            }

            var level = Math.Min(6, baseLevel + 1 + kinds.IndexOf(ClauseKinds.IndexOf(match.Groups[2].Value, StringComparison.Ordinal)));
            var rest = match.Groups[3].Value.Trim();
            var isTitle = rest.Length <= MaxClauseTitleLength && !rest.Contains('\n') && !rest.EndsWith('。') && !rest.EndsWith('；') && !rest.EndsWith('，');
            if (isTitle)
            {
                yield return new Block($"{match.Groups[1].Value} {rest}".TrimEnd(), level);
            }
            else   // 條號後面直接接內文
            {
                yield return new Block(match.Groups[1].Value, level);
                yield return new Block(rest);
            }
        }
    }
}
