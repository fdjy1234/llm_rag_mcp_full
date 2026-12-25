using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Advice;

/// <summary>刪除超過保存期限的個資原文。查核紀錄本身（遮蔽版）不受影響。</summary>
public class PersonalDataRetention(IDbContextFactory<AppDbContext> dbFactory)
{
    /// <summary>刪除超過 days 天的原文，並在同一個交易留下系統事件。回傳刪除的筆數。無法復原。</summary>
    public async Task<int> PurgeAsync(int days, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var advice = await db.AdviceOriginals.Where(o => o.Advice.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
        var decisions = await db.DecisionOriginals.Where(o => o.Decision.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
        if (advice + decisions == 0) return 0;
        db.SystemEvents.Add(new Actor("系統").Event("刪除個資原文", $"{TaiwanTime.FromUtc(cutoff):yyyy-MM-dd HH:mm} 之前",
            $"保存期限 {days} 天；建議 {advice} 筆、決定 {decisions} 筆"));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return advice + decisions;
    }
}
