using LlmRag.Core.Cases;
using LlmRag.Core.Data;

namespace LlmRag.Core.Advice;

/// <summary>無法產生或記錄建議的原因，可直接顯示給使用者。</summary>
public class AdviceException(string message) : Exception(message);

/// <summary>一條理由與它依據的段落編號（AdviceSource.Number）。</summary>
public record AdviceReason(string Text, IReadOnlyList<int> Sources);

/// <summary>
/// 一個理賠申請項目的判斷。Documents 是這個項目還要補的文件；Note 說明系統為什麼改了模型的判斷。
/// </summary>
public record AdviceItem(string Name, string Verdict, string Reason, IReadOnlyList<int> Sources, IReadOnlyList<string> Documents, string? Note = null)
{
    public const string Payable = "可賠付", NotPayable = "不賠付", Pending = "待確認";
}

/// <summary>
/// 建議的內容。Items 只有理賠才有，Conditions（建議附加的承保條件）只有核保才有；這兩項功能上線前的紀錄都是 null。
/// </summary>
public record AdviceResult(string Conclusion, string Summary, IReadOnlyList<AdviceReason> Reasons, IReadOnlyList<string> Missing, IReadOnlyList<string> Confirm,
    IReadOnlyList<AdviceItem>? Items = null, IReadOnlyList<AdviceReason>? Conditions = null);

/// <summary>提供給模型的一個段落，以及它屬於哪一版條款。</summary>
public record AdviceSource(int Number, Guid DocumentId, string FileName, DateOnly EffectiveFrom, string ContentHash, int ChunkIndex, int? Page, string Text)
{
    public string Location() => Page is { } page ? $"第 {page} 頁" : $"第 {ChunkIndex + 1} 段";
}

/// <summary>查核紀錄的查詢條件。日期為台灣日期，含起訖當天；人員包含產生建議與做決定的人。</summary>
public record AdviceFilter(string? CaseNo = null, string? Actor = null, DateOnly? From = null, DateOnly? To = null);

public static class Labels
{
    public static string Label(this CaseKind kind) => kind == CaseKind.Claim ? "理賠" : "核保";
    public static string Label(this ClauseKind kind) => kind == ClauseKind.PolicyTerms ? "保單條款" : "核保準則";
    public static string Label(this AdviceDecisionKind kind) => kind switch
    {
        AdviceDecisionKind.Accepted => "採納",
        AdviceDecisionKind.Modified => "修改後採納",
        _ => "不採納",
    };

    /// <summary>角色的名稱；多個角色以頓號分隔。</summary>
    public static string Label(this UserRoles roles) => string.Join("、", Enum.GetValues<UserRoles>().Where(r => r != UserRoles.None && roles.HasFlag(r)).Select(r => r switch
    {
        UserRoles.Handler => "承辦",
        UserRoles.Supervisor => "主管",
        UserRoles.Auditor => "稽核",
        UserRoles.ClauseManager => "條款管理",
        _ => "系統管理",
    }));
}
