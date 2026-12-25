using LlmRag.Core.Cases;
using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Advice;

/// <summary>一組建議的結果筆數。同一筆建議有多次決定時，以最新的為準。</summary>
public record AdviceCounts(int Accepted, int Modified, int Rejected, int Undecided, int Failed)
{
    public int Decided => Accepted + Modified + Rejected;
    public int Total => Decided + Undecided + Failed;
    /// <summary>採納 ÷ 已有決定的建議；修改後採納不算採納。還沒有任何決定時為 null。</summary>
    public double? AcceptRate => Decided == 0 ? null : (double)Accepted / Decided;
}

public record AdviceGroup(string Name, AdviceCounts Counts);

/// <summary>被修改或不採納的一筆建議，以及人員寫的原因。</summary>
public record AdviceObjection(Guid AdviceId, string CaseNo, string Conclusion, AdviceDecisionKind Kind, string Reason, DateTime DecidedAt);

public record PendingAdvice(Guid AdviceId, string CaseNo, string Line, string Conclusion, DateTime CreatedAt);

public record AdviceStats(
    AdviceCounts Overall, IReadOnlyList<AdviceGroup> ByKind, IReadOnlyList<AdviceGroup> ByLine, IReadOnlyList<AdviceGroup> ByConclusion, IReadOnlyList<AdviceGroup> ByModel,
    IReadOnlyList<AdviceObjection> Objections, IReadOnlyList<PendingAdvice> Pending, int PendingCount);

/// <summary>從查核紀錄統計建議被採納的情形。只讀，不寫入任何資料。</summary>
public class AdviceStatsService(IDbContextFactory<AppDbContext> dbFactory)
{
    public const int ListLimit = 20;

    /// <summary>日期為台灣日期，含起訖當天，以建議產生的時間計算。等待決定的案件不受日期影響。</summary>
    public async Task<AdviceStats> GetAsync(DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.AdviceRecords.AsNoTracking();
        if (from is { } f) { var start = TaiwanTime.StartOfDayUtc(f); query = query.Where(a => a.CreatedAt >= start); }
        if (to is { } t) { var end = TaiwanTime.StartOfDayUtc(t.AddDays(1)); query = query.Where(a => a.CreatedAt < end); }

        // 只取統計要用的欄位：每筆紀錄的案件與提示詞全文很大
        var rows = (await query.Select(a => new
        {
            a.Id, a.CaseNo, a.CaseKind, a.Line, a.Conclusion, a.ModelName, a.PromptVersion, a.Status,
            Decision = a.Decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Select(d => new { d.Kind, d.Reason, d.CreatedAt }).FirstOrDefault(),
        }).ToListAsync(ct))
            .Select(a => new Row(a.Id, a.CaseNo, Enum.Parse<CaseKind>(a.CaseKind).Label(), a.Line, a.Conclusion, $"{a.ModelName}（提示詞 {a.PromptVersion}）", a.Status, a.Decision?.Kind, a.Decision?.Reason ?? "", a.Decision?.CreatedAt ?? default))
            .ToList();

        // 重新產生過的案件只看最新一筆成功的建議
        var pending = db.AdviceRecords.AsNoTracking().LatestPerCase().Where(a => !a.Decisions.Any());

        // 核保與理賠可能有相同的險種或結論（例如資料不足），不能加在一起
        return new AdviceStats(Count(rows), Group(rows, r => r.Kind), Group(rows, r => $"{r.Kind} · {r.Line}"),
            Group(rows.Where(r => r.Status == AdviceStatus.Completed), r => $"{r.Kind} · {r.Conclusion}"), Group(rows, r => r.Model),
            rows.Where(r => r.Decision is AdviceDecisionKind.Modified or AdviceDecisionKind.Rejected).OrderByDescending(r => r.DecidedAt).Take(ListLimit)
                .Select(r => new AdviceObjection(r.Id, r.CaseNo, r.Conclusion, r.Decision!.Value, r.Reason, r.DecidedAt)).ToList(),
            await pending.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Take(ListLimit)
                .Select(a => new PendingAdvice(a.Id, a.CaseNo, a.Line, a.Conclusion, a.CreatedAt)).ToListAsync(ct),
            await pending.CountAsync(ct));
    }

    private static List<AdviceGroup> Group(IEnumerable<Row> rows, Func<Row, string> key) =>
        rows.GroupBy(key).Select(g => new AdviceGroup(g.Key, Count(g.ToList()))).OrderByDescending(g => g.Counts.Total).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();

    private static AdviceCounts Count(IReadOnlyCollection<Row> rows)
    {
        int Decided(AdviceDecisionKind kind) => rows.Count(r => r.Decision == kind);
        return new(Decided(AdviceDecisionKind.Accepted), Decided(AdviceDecisionKind.Modified), Decided(AdviceDecisionKind.Rejected),
            rows.Count(r => r.Status == AdviceStatus.Completed && r.Decision is null), rows.Count(r => r.Status == AdviceStatus.Failed));
    }

    private record Row(Guid Id, string CaseNo, string Kind, string Line, string Conclusion, string Model, AdviceStatus Status, AdviceDecisionKind? Decision, string Reason, DateTime DecidedAt);
}
