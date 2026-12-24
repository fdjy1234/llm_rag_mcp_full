namespace LlmRag.Core.Cases;

public enum CaseKind { Underwriting, Claim }

/// <summary>案件的一個欄位。Personal 代表個人資料：畫面與紀錄看得到，但不會送給 LLM。</summary>
public record CaseField(string Label, string Value, bool Personal = false);

/// <summary>
/// 從核保理賠系統帶入的案件。BaseDate 決定適用哪一版條款，由來源系統依業務規則給定；
/// BaseDateLabel 說明它的意義（例如「保單生效日」）。
/// </summary>
public record CaseFile(
    string CaseNo, CaseKind Kind, string Line, DateOnly BaseDate, string BaseDateLabel,
    string Title, string Summary, IReadOnlyList<CaseField> Fields);

/// <summary>核保理賠系統的介接點。正式串接時新增一個實作，其他程式不必改。</summary>
public interface ICaseSource
{
    /// <summary>來源名稱，顯示在畫面上；模擬資料必須讓人一眼看出來。</summary>
    string Name { get; }
    bool IsSimulated { get; }
    Task<IReadOnlyList<CaseFile>> ListAsync(CancellationToken ct = default);
    Task<CaseFile?> GetAsync(string caseNo, CancellationToken ct = default);
}
