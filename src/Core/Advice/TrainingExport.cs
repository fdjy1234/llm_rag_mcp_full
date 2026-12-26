using System.Text;
using System.Text.Json;
using LlmRag.Core.Data;

namespace LlmRag.Core.Advice;

/// <summary>Skipped 是沒有成功、還沒有決定，或決定沒有最終結論的建議。</summary>
public record TrainingFile(string Jsonl, int Count, int Skipped);

/// <summary>
/// 把建議與人員的決定整理成微調用的 JSONL，一行一筆。所有文字都遮蔽個資，也不含案件編號與人員姓名。
/// 要傳入還沒有換回原文的紀錄：單一個字的個資無法在文字中比對，只有存檔時依欄位遮蔽的版本才乾淨。
/// 沒有標示的姓名、生日與銀行帳號認不出來，使用前仍要人工抽查。
/// </summary>
public static class TrainingExport
{
    public static TrainingFile Write(IReadOnlyCollection<AdviceRecord> records)
    {
        var sb = new StringBuilder();
        var count = 0;
        foreach (var r in records)
        {
            var decision = r.Decisions.FirstOrDefault();   // 新到舊，以最新的為準
            // 加入「最終結論」之前的採納，結論就是建議的結論；修改與不採納則無從得知
            var final = decision?.FinalConclusion ?? (decision?.Kind == AdviceDecisionKind.Accepted ? r.Conclusion : null);
            if (r.Status != AdviceStatus.Completed || final is null) continue;

            // 較早的紀錄存的是原文，所以要再遮一次
            string Mask(string text) => AdviceService.Mask(r.CaseJson, text);
            sb.Append(JsonSerializer.Serialize(new
            {
                r.Id, Kind = r.CaseKind, r.Line, Model = r.ModelName, r.PromptVersion,
                Prompt = Mask(r.Prompt), Output = Mask(AdvicePrompt.Unescape(r.RawOutput)),
                Decision = new
                {
                    decision!.Kind, FinalConclusion = final, Conditions = decision.Conditions is null ? null : Mask(decision.Conditions),
                    Reason = Mask(decision.Reason), decision.SawAdvice,
                },
            }, AdviceService.Json)).Append('\n');
            count++;
        }
        return new(sb.ToString(), count, records.Count - count);
    }
}
