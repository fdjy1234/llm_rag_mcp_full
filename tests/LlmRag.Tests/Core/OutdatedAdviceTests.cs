using System.Text;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class OutdatedAdviceTests(PostgresFixture pg)
{
    private static readonly DateOnly V1 = new(2025, 1, 1), V2 = new(2026, 7, 1), Case = new(2026, 8, 1);

    private sealed record Rig(OutdatedAdviceService Service, ClauseService Clauses, DocumentService Docs, TestDbFactory Factory)
    {
        public async Task<Guid> VersionAsync(DateOnly from, string name = "保單條款", ClauseKind kind = ClauseKind.PolicyTerms, string line = "車險", bool process = true)
        {
            var id = (await Clauses.QueueVersionAsync(line, name, kind, from, "a.md", Encoding.UTF8.GetBytes($"內容 {name} {from}"), new Actor("條管"))).DocumentId;
            if (process) await Docs.ProcessAsync(id);
            return id;
        }

        public async Task AdviceAsync(string caseNo, DateOnly baseDate, Guid[] used, string kind = "Claim", int minute = 0, AdviceStatus status = AdviceStatus.Completed,
            string login = "wang", string? decidedBy = null, string caseJson = "{}")
        {
            await using var db = Factory.CreateDbContext();
            db.AdviceRecords.Add(new AdviceRecord
            {
                CaseNo = caseNo, CaseKind = kind, Line = "車險", BaseDate = baseDate, DocumentIds = used, Status = status, Conclusion = "建議賠付", CaseJson = caseJson,
                ActorLogin = login, CreatedAt = new DateTime(2026, 8, 2, 0, minute, 0, DateTimeKind.Utc),
                Decisions = decidedBy is null ? [] : [new AdviceDecision { ActorLogin = decidedBy, Kind = AdviceDecisionKind.Accepted, Reason = "可" }],
            });
            await db.SaveChangesAsync();
        }
    }

    private async Task<Rig> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var docs = new DocumentService(factory, new FakeEmbedder());
        return new Rig(new OutdatedAdviceService(factory), new ClauseService(factory, docs), docs, factory);
    }

    [Fact]
    public async Task LateUpload_ListsOnlyCasesTheNewVersionAppliesTo_EvenIfDecided()
    {
        var rig = await CreateAsync();
        var old = await rig.VersionAsync(V1);
        await rig.AdviceAsync("C1", Case, [old], decidedBy: "chen");
        await rig.AdviceAsync("C2", V2, [old], minute: 1);                 // 生效當天就適用
        await rig.AdviceAsync("C3", V2.AddDays(-1), [old], minute: 2);     // 仍適用舊版
        Assert.Empty(await rig.Service.ListAsync());

        await rig.VersionAsync(V2);

        var list = await rig.Service.ListAsync();
        Assert.Equal(["C1", "C2"], list.Select(o => o.CaseNo));
        Assert.Equal(new VersionChange("保單條款", V1, V2), Assert.Single(list[0].Changes));
        Assert.Equal(AdviceDecisionKind.Accepted, list[0].Decision);
        Assert.Contains("用的是 2025-01-01 版，應適用 2026-07-01 版", list[0].Reason);
    }

    [Fact]
    public async Task Regenerating_ClearsTheCase_ButAFailedAttemptDoesNot()
    {
        var rig = await CreateAsync();
        var (old, current) = (await rig.VersionAsync(V1), await rig.VersionAsync(V2));
        await rig.AdviceAsync("C1", Case, [old]);
        await rig.AdviceAsync("C1", Case, [current], minute: 1, status: AdviceStatus.Failed);
        Assert.Single(await rig.Service.ListAsync());

        await rig.AdviceAsync("C1", Case, [current], minute: 2);

        Assert.Empty(await rig.Service.ListAsync());
    }

    [Fact]
    public async Task VersionsThatCannotBeUsed_OrBelongElsewhere_AreIgnored()
    {
        var rig = await CreateAsync();
        var old = await rig.VersionAsync(V1);
        await rig.AdviceAsync("C1", Case, [old]);

        await rig.VersionAsync(V2, process: false);                                       // 還沒處理完
        await rig.VersionAsync(V2, line: "火險");
        await rig.VersionAsync(V2, name: "準則", kind: ClauseKind.UnderwritingGuide);      // 理賠不看核保準則

        Assert.Empty(await rig.Service.ListAsync());
    }

    [Fact]
    public async Task NewClauseForTheLine_IsReportedWithoutAnOldVersion()
    {
        var rig = await CreateAsync();
        var guide = await rig.VersionAsync(V1, name: "準則", kind: ClauseKind.UnderwritingGuide);
        await rig.AdviceAsync("U1", Case, [guide], kind: "Underwriting");
        await rig.VersionAsync(V2, name: "附加條款");

        Assert.Equal(new VersionChange("附加條款", null, V2), Assert.Single(Assert.Single(await rig.Service.ListAsync()).Changes));
    }

    [Fact]
    public async Task ClauseOutsideThePolicy_DoesNotMakeAdviceOutdated()
    {
        var rig = await CreateAsync();
        var old = await rig.VersionAsync(V1);
        await rig.AdviceAsync("C1", Case, [old], caseJson: """{"coverage":{"items":[{"name":"車體"}],"clauses":["保單條款"]}}""");

        await rig.VersionAsync(V1, "免追償附加條款");
        Assert.Empty(await rig.Service.ListAsync());

        await rig.VersionAsync(V2);   // 保單列出的條款有新版時仍要提醒
        Assert.Equal("保單條款", (await rig.Service.ListAsync()).Single().Changes.Single().Clause);
    }

    [Fact]
    public async Task Filters_ByCaseAndByPersonWhoGeneratedOrDecided()
    {
        var rig = await CreateAsync();
        var old = await rig.VersionAsync(V1);
        await rig.VersionAsync(V2);
        await rig.AdviceAsync("C1", Case, [old], login: "wang");
        await rig.AdviceAsync("C2", Case, [old], login: "lin", minute: 1, decidedBy: "wang");
        await rig.AdviceAsync("C3", Case, [old], login: "lin", minute: 2);

        Assert.Equal(["C1", "C2"], (await rig.Service.ListAsync(login: "wang")).Select(o => o.CaseNo));
        Assert.Equal(["C3"], (await rig.Service.ListAsync(caseNo: "C3")).Select(o => o.CaseNo));
    }
}
