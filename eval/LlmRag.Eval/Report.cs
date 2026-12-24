using System.Text;

namespace LlmRag.Eval;

public static class Report
{
    private static readonly double[] Thresholds = [0.40, 0.45, 0.50, 0.55, 0.60, 0.65];

    public static string Retrieval(IReadOnlyList<RetrievalResult> results, int documents, int chunks, string embeddingModel)
    {
        const int k = RetrievalEval.TopK;
        var answerable = results.Where(r => r.Question.Answerable).ToList();
        var unanswerable = results.Where(r => !r.Question.Answerable).ToList();
        bool Hit(RetrievalResult r, string method, int at) => Scoring.HitAt(r.Rankings[method], r.Question.Evidence, at);

        var sb = new StringBuilder($"## 檢索\n\n{documents} 份文件、{chunks} 個段落；{answerable.Count} 題有答案、{unanswerable.Count} 題沒有。向量模型 `{embeddingModel}`。\n\n");
        sb.Append($"| 方式 | Hit@1 | Hit@{k} | Hit@10 | MRR |\n|---|---|---|---|---|\n");
        foreach (var m in RetrievalEval.Methods)
            sb.Append($"| {m} | {Rate(answerable, r => Hit(r, m, 1))} | {Rate(answerable, r => Hit(r, m, k))} | {Rate(answerable, r => Hit(r, m, 10))} | " +
                      $"{answerable.Average(r => Scoring.ReciprocalRank(r.Rankings[m], r.Question.Evidence)):F3} |\n");

        sb.Append($"\n### 各題型 Hit@{k}\n\n| 題型 | {string.Join(" | ", RetrievalEval.Methods)} |\n|---|---|---|---|\n");
        foreach (var group in answerable.GroupBy(r => r.Question.Kind))
            sb.Append($"| {group.Key} | {string.Join(" | ", RetrievalEval.Methods.Select(m => Rate(group.ToList(), r => Hit(r, m, k))))} |\n");

        sb.Append("\n### 相似度門檻\n\n最相近段落的餘弦相似度低於門檻時視為「沒有相關資料」。\n\n| 門檻 | 有答案的題目保留 | 沒答案的題目擋下 |\n|---|---|---|\n");
        foreach (var t in Thresholds)
            sb.Append($"| {t:F2} | {Rate(answerable, r => r.TopSimilarity >= t)} | {Rate(unanswerable, r => r.TopSimilarity < t)} |\n");
        sb.Append($"\n有答案：{Range(answerable)}；沒答案：{Range(unanswerable)}。\n");

        sb.Append($"\n### 目前方式前 {k} 名沒有找齊依據的題目\n\n");
        var misses = answerable.Where(r => !Hit(r, RetrievalEval.Hybrid, k)).ToList();
        foreach (var r in misses)
            sb.Append($"- {r.Question.Id} {r.Question.Question}（依據名次：{string.Join("、", RetrievalEval.Methods.Select(m =>
                $"{m} {string.Join("/", r.Question.Evidence.Select(e => Scoring.RankOf(r.Rankings[m], e)?.ToString() ?? "無"))}"))}）\n");
        if (misses.Count == 0) sb.Append("無。\n");
        return sb.ToString();
    }

    public static string Answers(IReadOnlyList<AnswerResult> results, string chatModel)
    {
        var answerable = results.Where(r => r.Cited is not null).ToList();
        var unanswerable = results.Where(r => r.Cited is null).ToList();
        var sb = new StringBuilder($"## 回答\n\n抽樣 {results.Count} 題，聊天模型 `{chatModel}`，平均每題 {results.Average(r => r.Seconds):F0} 秒。\n\n| 指標 | 結果 |\n|---|---|\n");
        sb.Append($"| 有先搜尋知識庫 | {Rate(results, r => r.Searched)} |\n");
        sb.Append($"| 答案正確 | {Rate(answerable, r => r.Correct)} |\n");
        sb.Append($"| 引用來源含有依據段落 | {Rate(answerable, r => r.SourcesHit == true)} |\n");
        sb.Append($"| 回答中註明正確檔名 | {Rate(answerable, r => r.Cited == true)} |\n");
        sb.Append($"| 沒有答案時說不知道 | {Rate(unanswerable, r => r.Correct)} |\n\n");
        sb.Append("| 題目 | 正確 | 註明檔名 | 秒 | 回答 |\n|---|---|---|---|---|\n");
        foreach (var r in results)
            sb.Append($"| {r.Id} {r.Question} | {Mark(r.Correct)} | {(r.Cited is { } c ? Mark(c) : "—")} | {r.Seconds:F0} | {Cell(r.Error ?? r.Answer)} |\n");
        return sb.ToString();
    }

    private static string Rate<T>(IReadOnlyList<T> items, Func<T, bool> predicate) =>
        items.Count == 0 ? "—" : $"{100.0 * items.Count(predicate) / items.Count:F0}%（{items.Count(predicate)}/{items.Count}）";

    private static string Range(IReadOnlyList<RetrievalResult> r) =>
        r.Count == 0 ? "—" : $"{r.Min(x => x.TopSimilarity):F3}–{r.Max(x => x.TopSimilarity):F3}（平均 {r.Average(x => x.TopSimilarity):F3}）";

    private static string Mark(bool ok) => ok ? "✓" : "✗";

    private static string Cell(string text)
    {
        text = text.ReplaceLineEndings(" ").Replace("|", "\\|");
        return text.Length > 160 ? text[..160] + "…" : text;
    }
}
