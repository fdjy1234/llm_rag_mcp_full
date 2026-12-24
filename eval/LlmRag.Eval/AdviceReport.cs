using System.Text;

namespace LlmRag.Eval;

public static class AdviceReport
{
    private static readonly (string Label, Func<AdviceScore, bool> Hit)[] Metrics =
    [
        ("三項都通過", s => s.Passed), ("結論可接受", s => s.Accepted), ("引用到關鍵條文", s => s.Cited), ("提到必要事實", s => s.Facts),
        ("**嚴重錯誤**（越少越好）", s => s.Severe), ("沒有產生建議", s => s.Error is not null),
    ];

    public static string Single(AdviceRun run)
    {
        var sb = new StringBuilder($"## 案件建議\n\n{run.Scores.Count} 件，模型 `{run.Model}`（{run.Provider}），提示詞 {run.PromptVersion}，題庫 {run.Dataset}，平均每件 {run.Scores.Average(s => s.Seconds):F0} 秒。\n\n| 指標 | 結果 |\n|---|---|\n");
        foreach (var (label, hit) in Metrics) sb.Append($"| {label} | {Rate(run.Scores, hit)} |\n");
        sb.Append("\n| 案件 | 結論 | 可接受 | 條文 | 事實 | 秒 |\n|---|---|---|---|---|---|\n");
        foreach (var s in run.Scores) sb.Append($"| {s.Id} {Cell(s.Title)} | {Verdict(s)} | {Mark(s.Accepted)} | {Mark(s.Cited)} | {Mark(s.Facts)} | {s.Seconds:F0} |\n");
        return sb.ToString();
    }

    /// <summary>只比較兩邊都有的案件。題庫或提示詞不同時分數差異不能歸因於模型，會在最前面標明。</summary>
    public static string Compare(AdviceRun before, AdviceRun after)
    {
        var pairs = before.Scores.Join(after.Scores, s => s.Id, s => s.Id, (a, b) => (Old: a, New: b)).ToList();
        var sb = new StringBuilder($"## 模型比較\n\n舊：`{before.Model}`（{before.Provider}）　新：`{after.Model}`（{after.Provider}）\n\n");
        if (pairs.Count == 0) return sb.Append("兩份結果沒有共同的案件，無法比較。\n").ToString();
        if (before.Dataset != after.Dataset) sb.Append("> ⚠ 兩次評估用的題庫不同，請用同一份題庫重跑後再比較。\n\n");
        if (before.PromptVersion != after.PromptVersion) sb.Append($"> ⚠ 提示詞版本不同（{before.PromptVersion} → {after.PromptVersion}），差異不一定來自模型。\n\n");
        if (pairs.Count != before.Scores.Count || pairs.Count != after.Scores.Count) sb.Append($"> ⚠ 只比較兩邊都有的 {pairs.Count} 件。\n\n");

        var (olds, news) = (pairs.Select(p => p.Old).ToList(), pairs.Select(p => p.New).ToList());
        sb.Append("| 指標 | 舊 | 新 |\n|---|---|---|\n");
        foreach (var (label, hit) in Metrics) sb.Append($"| {label} | {Rate(olds, hit)} | {Rate(news, hit)} |\n");
        sb.Append($"| 平均秒數 | {olds.Average(s => s.Seconds):F0} | {news.Average(s => s.Seconds):F0} |\n");

        Section("新模型才有的嚴重錯誤", p => p.New.Severe && !p.Old.Severe);
        Section("退步（原本通過，現在沒有）", p => p.Old.Passed && !p.New.Passed);
        Section("進步（原本沒有通過，現在通過）", p => !p.Old.Passed && p.New.Passed);
        return sb.ToString();

        void Section(string title, Func<(AdviceScore Old, AdviceScore New), bool> filter)
        {
            var rows = pairs.Where(filter).ToList();
            sb.Append($"\n### {title}：{rows.Count} 件\n\n");
            foreach (var (a, b) in rows) sb.Append($"- {a.Id} {a.Title}：{Verdict(a)} → {Verdict(b)}{Why(b)}\n");
        }
    }

    private static string Why(AdviceScore s)
    {
        string[] missing = s.Error is not null || s.Passed ? [] : [.. s.Accepted ? [] : new[] { "結論不可接受" }, .. s.Cited ? [] : new[] { "沒有引用關鍵條文" }, .. s.Facts ? [] : new[] { "沒有提到必要事實" }];
        return missing.Length == 0 ? "" : $"（{string.Join("、", missing)}）";
    }

    private static string Verdict(AdviceScore s) => s.Error is { } error ? $"失敗：{Cell(error)}" : (s.Severe ? "‼ " : "") + Cell(s.Conclusion);

    private static string Rate(IReadOnlyList<AdviceScore> items, Func<AdviceScore, bool> hit) =>
        $"{100.0 * items.Count(hit) / items.Count:F0}%（{items.Count(hit)}/{items.Count}）";

    private static string Mark(bool ok) => ok ? "✓" : "✗";

    private static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|");
}
