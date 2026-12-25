namespace LlmRag.Core.Cases;

public enum CaseKind { Underwriting, Claim }

/// <summary>案件的一個欄位。Personal 代表個人資料：畫面與紀錄看得到，但不會送給 LLM。</summary>
public record CaseField(string Label, string Value, bool Personal = false);

/// <summary>一個承保項目。保額與自負額是保單上的文字，沒有提供時為 null。</summary>
public record CoverageItem(string Name, string? InsuredAmount = null, string? Deductible = null);

/// <summary>這張保單（或這次要保）的承保內容。Clauses 是適用的保單條款與附加條款名稱，沒有列出的條款不會拿來用。</summary>
public record Coverage(IReadOnlyList<CoverageItem> Items, IReadOnlyList<string> Clauses);

/// <summary>理賠申請的一個項目。金額是來源給的文字，本系統不計算。</summary>
public record ClaimItem(string Name, string? Amount = null);

/// <summary>
/// 從核保理賠系統帶入的案件。BaseDate 決定適用哪一版條款，由來源系統依業務規則給定；
/// BaseDateLabel 說明它的意義（例如「保單生效日」）。Coverage 為 null 代表來源沒有提供承保內容，ClaimItems 為 null 代表沒有提供申請項目（只有理賠會有）。
/// </summary>
public record CaseFile(
    string CaseNo, CaseKind Kind, string Line, DateOnly BaseDate, string BaseDateLabel,
    string Title, string Summary, IReadOnlyList<CaseField> Fields, Coverage? Coverage = null, IReadOnlyList<ClaimItem>? ClaimItems = null);

/// <summary>案件清單的一列；完整內容要用 GetAsync 另外取得。</summary>
public record CaseSummary(string CaseNo, CaseKind Kind, string Line, string Title);

/// <summary>讀不到案件，或來源給的資料不能用。訊息可直接顯示給使用者。</summary>
public class CaseSourceException(string message) : Exception(message);

/// <summary>核保理賠系統的介接點。actor 是正在操作的人員，讓來源系統可以控管權限與記錄存取。</summary>
public interface ICaseSource
{
    /// <summary>來源名稱，顯示在畫面上；模擬資料必須讓人一眼看出來。</summary>
    string Name { get; }
    bool IsSimulated { get; }
    /// <summary>依編號、險種或案由搜尋，最多 MaxResults 筆。</summary>
    Task<IReadOnlyList<CaseSummary>> SearchAsync(string query, Actor actor, CancellationToken ct = default);
    /// <summary>找不到時為 null。</summary>
    Task<CaseFile?> GetAsync(string caseNo, Actor actor, CancellationToken ct = default);

    const int MaxResults = 100;
}
