using System.Text.Json;
using LlmRag.Core.Cases;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Advice;

/// <summary>一份條款當時用的版本與現在應適用的版本。Used 為 null 代表當時還沒有這份條款。</summary>
public record VersionChange(string Clause, DateOnly? Used, DateOnly Applicable);

/// <summary>案件最新的建議，用的條款版本與現在應適用的不同。</summary>
public record OutdatedAdvice(
    Guid AdviceId, string CaseNo, string Line, DateOnly BaseDate, string Conclusion, DateTime CreatedAt, AdviceDecisionKind? Decision, IReadOnlyList<VersionChange> Changes)
{
    public string Reason => string.Join("；", Changes.Select(c => c.Used is { } used
        ? $"「{c.Clause}」用的是 {used:yyyy-MM-dd} 版，應適用 {c.Applicable:yyyy-MM-dd} 版"
        : $"當時還沒有「{c.Clause}」{c.Applicable:yyyy-MM-dd} 版"));
}

/// <summary>
/// 條款晚於生效日才上傳時，中間產生的建議會用到舊版。這裡找出需要重新產生的案件。
/// 只有重新產生才會消失；記錄決定不會，因為決定依據的仍是舊版條款。
/// </summary>
public class OutdatedAdviceService(IDbContextFactory<AppDbContext> dbFactory)
{
    /// <summary>最早產生的在前。caseNo 只看一個案件；login 只看這個帳號產生或決定過的建議。</summary>
    public async Task<IReadOnlyList<OutdatedAdvice>> ListAsync(string? caseNo = null, string? login = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // 還不能用的版本先不算：這時重新產生也會被拒絕
        var versions = (await db.Documents.AsNoTracking().Where(d => d.ClauseId != null && d.Status == DocumentStatus.Ready)
            .Select(d => new Document { Id = d.Id, ClauseId = d.ClauseId, Clause = d.Clause, EffectiveFrom = d.EffectiveFrom }).ToListAsync(ct))
            .ToLookup(d => d.Clause!.Line);

        var latest = db.AdviceRecords.AsNoTracking().LatestPerCase();
        if (caseNo is not null) latest = latest.Where(a => a.CaseNo == caseNo);
        if (login is not null) latest = latest.Where(a => a.ActorLogin == login || a.Decisions.Any(d => d.ActorLogin == login));
        var rows = await latest.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Select(a => new
        {
            a.Id, a.CaseNo, a.CaseKind, a.Line, a.BaseDate, a.Conclusion, a.CreatedAt, a.DocumentIds, a.CaseJson,
            Decision = a.Decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Select(d => (AdviceDecisionKind?)d.Kind).FirstOrDefault(),
        }).ToListAsync(ct);

        var result = new List<OutdatedAdvice>();
        foreach (var a in rows)
        {
            var known = versions[a.Line].ToList();
            var changes = ClauseService.Applicable(known, Enum.Parse<CaseKind>(a.CaseKind), a.BaseDate, JsonSerializer.Deserialize<CoverageOnly>(a.CaseJson, AdviceService.Json)?.Coverage)
                .Where(v => !a.DocumentIds.Contains(v.Id))
                .Select(v => new VersionChange(v.Clause!.Name,
                    known.FirstOrDefault(u => u.ClauseId == v.ClauseId && a.DocumentIds.Contains(u.Id))?.EffectiveFrom, v.EffectiveFrom!.Value))
                .ToList();
            if (changes.Count > 0) result.Add(new(a.Id, a.CaseNo, a.Line, a.BaseDate, a.Conclusion, a.CreatedAt, a.Decision, changes));
        }
        return result;
    }

    /// <summary>紀錄裡的案件只需要承保內容。</summary>
    private record CoverageOnly(Coverage? Coverage);
}

internal static class AdviceQueries
{
    /// <summary>每個案件最新一筆成功的建議；重新產生過的舊建議與失敗的都不算。</summary>
    public static IQueryable<AdviceRecord> LatestPerCase(this IQueryable<AdviceRecord> records) =>
        records.Where(a => a.Status == AdviceStatus.Completed && !records.Any(n => n.CaseNo == a.CaseNo && n.Status == AdviceStatus.Completed
            && (n.CreatedAt > a.CreatedAt || (n.CreatedAt == a.CreatedAt && n.Id > a.Id))));
}
