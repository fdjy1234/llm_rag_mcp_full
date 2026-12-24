using System.Text;
using System.Text.RegularExpressions;

namespace LlmRag.Eval;

public record RankedChunk(string FileName, string Text);

/// <summary>評分規則。全部是固定規則而不是另一個模型，所以同樣的輸出一定得到同樣的分數。</summary>
public static partial class Scoring
{
    /// <summary>答案依據排在第幾名（從 1 開始）；檔案與原文都要符合。找不到回傳 null。</summary>
    public static int? RankOf(IReadOnlyList<RankedChunk> ranked, Evidence evidence)
    {
        var text = Compact(evidence.Text);
        for (var i = 0; i < ranked.Count; i++)
            if (ranked[i].FileName == evidence.File && Compact(ranked[i].Text).Contains(text)) return i + 1;
        return null;
    }

    /// <summary>前 k 名是否包含回答所需的「全部」依據。</summary>
    public static bool HitAt(IReadOnlyList<RankedChunk> ranked, IReadOnlyList<Evidence> evidence, int k) =>
        evidence.All(e => RankOf(ranked, e) <= k);

    /// <summary>第一個依據名次的倒數；都找不到為 0。</summary>
    public static double ReciprocalRank(IReadOnlyList<RankedChunk> ranked, IReadOnlyList<Evidence> evidence) =>
        evidence.Min(e => RankOf(ranked, e)) is { } best ? 1.0 / best : 0;

    /// <summary>回答是否包含每一項事實。數字前後不能再接數字，避免 123 被當成 23。</summary>
    public static bool ContainsFacts(string answer, IReadOnlyList<string> facts)
    {
        var text = Normalize(answer);
        return facts.All(fact => Regex.IsMatch(text, $@"(?<!\d)(?:{fact})(?!\d)", RegexOptions.IgnoreCase));
    }

    public static bool IsRefusal(string answer) => RefusalRegex().IsMatch(Normalize(answer));

    /// <summary>回答是否註明了每個依據的檔名（可省略副檔名）。</summary>
    public static bool CitesFiles(string answer, IReadOnlyList<Evidence> evidence)
    {
        var text = Normalize(answer);
        return evidence.All(e => text.Contains(Normalize(Path.GetFileNameWithoutExtension(e.File))));
    }

    private static string Compact(string text) => Whitespace().Replace(text, "");

    /// <summary>去掉空白、粗體符號與千分位，全形轉半形，讓比對只看內容。</summary>
    private static string Normalize(string text) =>
        ThousandsSeparator().Replace(Compact(text).Normalize(NormalizationForm.FormKC).Replace("*", ""), "");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"(?<=\d),(?=\d{3})")]
    private static partial Regex ThousandsSeparator();

    [GeneratedRegex("不知道|不清楚|(查|找)不到|(沒有|未|無)(找到|查到|提及|提到|提供|記載|說明|包含|列出|相關|關於)|(沒有|無)(任何)?.{0,12}(資料|資訊|記載|說明|規定|內容)|無法(確認|得知|提供|回答)")]
    private static partial Regex RefusalRegex();
}
