using System.Text;
using System.Text.Json;
using LlmRag.Core.Cases;
using LlmRag.Core.Data;

namespace LlmRag.Core.Advice;

/// <summary>查核紀錄匯出成 CSV。每個決定一列（還沒有決定的建議也有一列），用「紀錄編號」對回同一筆建議。</summary>
public static class AdviceCsv
{
    private static readonly string[] Header =
    [
        "紀錄編號", "產生時間", "案件編號", "類型", "險種", "基準日", "產生人員", "產生人員帳號", "狀態", "結論", "摘要", "錯誤",
        "條款版本", "模型供應商", "模型", "提示詞版本", "決定", "決定原因", "決定人員", "決定人員帳號", "決定時間", "逐項判斷", "最終結論", "附加條件",
    ];

    public static string Write(IEnumerable<AdviceRecord> records)
    {
        var sb = new StringBuilder("\uFEFF");   // 有 BOM，Excel 才會當成 UTF-8
        Append(sb, Header);
        foreach (var r in records)
        {
            var result = r.ResultJson is null ? null : JsonSerializer.Deserialize<AdviceResult>(r.ResultJson, AdviceService.Json);
            var clauses = JsonSerializer.Deserialize<List<AdviceSource>>(r.SourcesJson, AdviceService.Json)!.Select(s => s.FileName).Distinct();
            string[] advice =
            [
                r.Id.ToString(), Time(r.CreatedAt), r.CaseNo, Enum.Parse<CaseKind>(r.CaseKind).Label(), r.Line, r.BaseDate.ToString("yyyy-MM-dd"),
                r.Actor, Login(r.ActorLogin), r.Status == AdviceStatus.Completed ? "完成" : "失敗", r.Conclusion, result?.Summary ?? "", r.Error ?? "",
                string.Join("；", clauses), r.ModelProvider, r.ModelName, r.PromptVersion,
            ];
            var items = string.Join("；", (result?.Items ?? []).Select(i => $"{i.Name}：{i.Verdict}"));
            if (r.Decisions.Count == 0) Append(sb, [.. advice, "", "", "", "", "", items, "", ""]);
            foreach (var d in r.Decisions)
                Append(sb, [.. advice, d.Kind.Label(), d.Reason, d.Actor, Login(d.ActorLogin), Time(d.CreatedAt), items, d.FinalConclusion ?? "", d.Conditions ?? ""]);
        }
        return sb.ToString();
    }

    private static string Time(DateTime utc) => TaiwanTime.FromUtc(utc).ToString("yyyy-MM-dd HH:mm:ss");
    private static string Login(string login) => login.Length > 0 ? login : "未驗證";

    private static void Append(StringBuilder sb, IEnumerable<string> cells) => sb.AppendJoin(',', cells.Select(Cell)).Append("\r\n");

    /// <summary>試算表會執行以 = + - @ 開頭的內容，前面加上單引號讓它只是文字。</summary>
    private static string Cell(string value)
    {
        if (value.TrimStart() is { Length: > 0 } text && "=+-@".Contains(text[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
