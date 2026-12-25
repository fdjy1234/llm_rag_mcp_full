using LlmRag.Core.Advice;
using LlmRag.Core.Data;
using LlmRag.Tests.Support;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class AdviceStatsTests(PostgresFixture pg)
{
    private static readonly DateTime Noon = new(2026, 12, 10, 4, 0, 0, DateTimeKind.Utc);   // 台灣時間 12/10 中午

    private static AdviceRecord Record(string caseNo, DateTime at, params (AdviceDecisionKind Kind, string Reason)[] decisions) => new()
    {
        CaseNo = caseNo, CreatedAt = at, CaseKind = "Claim", Line = "車險", CaseJson = "{}", ModelName = "m1", PromptVersion = "v1",
        Status = AdviceStatus.Completed, Conclusion = "建議賠付",
        Decisions = decisions.Select((d, i) => new AdviceDecision { Kind = d.Kind, Reason = d.Reason, CreatedAt = at.AddMinutes(i + 1) }).ToList(),
    };

    private async Task<AdviceStatsService> CreateAsync(params AdviceRecord[] records)
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        await using var db = factory.CreateDbContext();
        db.AdviceRecords.AddRange(records);
        await db.SaveChangesAsync();
        return new AdviceStatsService(factory);
    }

    [Fact]
    public async Task Counts_UseLatestDecision_AndRateIgnoresUndecidedAndFailed()
    {
        var failed = Record("C5", Noon);
        (failed.Status, failed.Conclusion, failed.ModelName) = (AdviceStatus.Failed, "", "m2");
        var service = await CreateAsync(
            Record("C1", Noon, (AdviceDecisionKind.Rejected, "看錯"), (AdviceDecisionKind.Accepted, "更正")),
            Record("C2", Noon, (AdviceDecisionKind.Modified, "補文件")),
            Record("C3", Noon, (AdviceDecisionKind.Rejected, "條款引用錯誤")),
            Record("C4", Noon), failed);

        var stats = await service.GetAsync();

        Assert.Equal(new AdviceCounts(1, 1, 1, 1, 1), stats.Overall);
        Assert.Equal(1.0 / 3, stats.Overall.AcceptRate!.Value, 5);
        Assert.Equal(["m1（提示詞 v1）", "m2（提示詞 v1）"], stats.ByModel.Select(g => g.Name));
        Assert.Null(stats.ByModel[1].Counts.AcceptRate);
        Assert.Equal(["理賠 · 建議賠付"], stats.ByConclusion.Select(g => g.Name));   // 失敗的沒有結論
        Assert.Equal(["C2", "C3"], stats.Objections.Select(o => o.CaseNo).Order());   // C1 已更正為採納
        Assert.Contains(stats.Objections, o => o.Reason == "條款引用錯誤");
    }

    [Fact]
    public async Task UnderwritingAndClaims_AreCountedSeparately_EvenWithTheSameLineAndConclusion()
    {
        var underwriting = Record("U1", Noon, (AdviceDecisionKind.Rejected, "不同意"));
        underwriting.CaseKind = "Underwriting";
        underwriting.Conclusion = AdviceService.Insufficient;
        var claim = Record("C1", Noon, (AdviceDecisionKind.Accepted, "可"));
        claim.Conclusion = AdviceService.Insufficient;

        var stats = await (await CreateAsync(underwriting, claim)).GetAsync();

        AdviceCounts accepted = new(1, 0, 0, 0, 0), rejected = new(0, 0, 1, 0, 0);
        Assert.Equal([new("核保", rejected), new("理賠", accepted)], stats.ByKind.OrderBy(g => g.Name, StringComparer.Ordinal));
        Assert.Equal([new("核保 · 車險", rejected), new("理賠 · 車險", accepted)], stats.ByLine.OrderBy(g => g.Name, StringComparer.Ordinal));
        Assert.Equal(2, stats.ByConclusion.Count);
    }

    [Fact]
    public async Task Pending_OnlyLatestCompletedAdvicePerCase_OldestFirst_IgnoringDates()
    {
        var retryFailed = Record("C2", Noon.AddDays(3));
        retryFailed.Status = AdviceStatus.Failed;
        var service = await CreateAsync(
            Record("C1", Noon), Record("C1", Noon.AddDays(1), (AdviceDecisionKind.Accepted, "可")),   // 重新產生後已決定
            Record("C2", Noon.AddDays(2)), retryFailed,                                               // 重試失敗不影響
            Record("C3", Noon, (AdviceDecisionKind.Accepted, "可")), Record("C3", Noon.AddDays(1)));  // 決定後又重新產生

        var stats = await service.GetAsync(from: new DateOnly(2030, 1, 1));

        Assert.Equal(["C3", "C2"], stats.Pending.Select(p => p.CaseNo));
        Assert.Equal(2, stats.PendingCount);
        Assert.Equal(0, stats.Overall.Total);
    }

    [Fact]
    public async Task DateRange_UsesTaiwanDays()
    {
        var service = await CreateAsync(
            Record("C1", new DateTime(2026, 12, 9, 15, 59, 0, DateTimeKind.Utc)),    // 台灣 12/9 23:59
            Record("C2", new DateTime(2026, 12, 9, 16, 0, 0, DateTimeKind.Utc)),     // 台灣 12/10 00:00
            Record("C3", new DateTime(2026, 12, 10, 16, 0, 0, DateTimeKind.Utc)));   // 台灣 12/11 00:00

        Assert.Equal(1, (await service.GetAsync(new(2026, 12, 10), new(2026, 12, 10))).Overall.Total);
    }

    [Fact]
    public async Task NoRecords_GivesEmptyStats()
    {
        var stats = await (await CreateAsync()).GetAsync();

        Assert.Equal(0, stats.Overall.Total);
        Assert.Null(stats.Overall.AcceptRate);
        Assert.Empty(stats.Pending);
    }
}
