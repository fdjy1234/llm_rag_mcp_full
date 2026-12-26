using System.Text;
using System.Text.Json;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Cases;
using LlmRag.Core.Cases.Simulated;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Models;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using LlmRag.Tests.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class AdviceServiceTests(PostgresFixture pg)
{
    private const string Good = """{"summary":"扣除自負額","items":[{"item":1,"verdict":"可賠付","reason":"屬碰撞","sources":[1],"documents":["修車發票"]}],"reasons":[{"text":"自負額","sources":[1]}],"missing":["發票"],"confirm":["金額"]}""";

    private sealed record Rig(AdviceService Advice, DocumentService Docs, ClauseService Clauses, ScriptedChatClient Model, TestDbFactory Factory, FakeEmbedder Queries);

    private async Task<Rig> CreateAsync(string? reply = Good, bool loadClauses = true, ICaseSource? cases = null)
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var docs = new DocumentService(factory, new FakeEmbedder());
        var clauses = new ClauseService(factory, docs);
        if (loadClauses)
            foreach (var c in SampleClause.All)
                await docs.ProcessAsync((await clauses.QueueVersionAsync(c.Line, c.Name, c.Kind, c.EffectiveFrom, c.File, c.ReadBytes(), new Actor("條管"))).DocumentId);
        var model = new ScriptedChatClient((_, _, _) => reply is null ? throw new HttpRequestException("model down") : [ScriptedChatClient.Text(reply)]);
        var queries = new FakeEmbedder();
        return new Rig(new AdviceService(factory, cases ?? new SimulatedCaseSource(), new SearchService(factory, queries), new ModelGateway(model, ModelTrust.External)), docs, clauses, model, factory, queries);
    }

    private static AdviceResult Result(AdviceRecord r) => JsonSerializer.Deserialize<AdviceResult>(r.ResultJson!, JsonSerializerOptions.Web)!;
    private static List<AdviceSource> Sources(AdviceRecord r) => JsonSerializer.Deserialize<List<AdviceSource>>(r.SourcesJson, JsonSerializerOptions.Web)!;

    [Theory]
    [InlineData("CLM-2026-0001", "2025-01-01", "三千元", "五千元")]   // 保單 2026-03-01 生效 → 舊版
    [InlineData("CLM-2026-0002", "2026-07-01", "五千元", "三千元")]   // 保單 2026-08-15 生效 → 新版
    public async Task Generate_UsesClauseVersionForBaseDate(string caseNo, string version, string expected, string other)
    {
        var rig = await CreateAsync();

        var record = await rig.Advice.GenerateAsync(caseNo, "", new Actor("王承辦"));

        Assert.All(Sources(record), s => Assert.Equal(DateOnly.Parse(version), s.EffectiveFrom));
        Assert.Contains(expected, record.Prompt);
        Assert.DoesNotContain(other, record.Prompt);
    }

    /// <summary>回傳改過的模擬案件。</summary>
    private sealed class Modified(Func<CaseFile, CaseFile> change) : ICaseSource
    {
        private readonly SimulatedCaseSource _inner = new();
        public string Name => "測試";
        public bool IsSimulated => true;
        public Task<IReadOnlyList<CaseSummary>> SearchAsync(string query, Actor actor, CancellationToken ct = default) => _inner.SearchAsync(query, actor, ct);
        public async Task<CaseFile?> GetAsync(string caseNo, Actor actor, CancellationToken ct = default) =>
            change((await _inner.GetAsync(caseNo, actor, ct))!);
    }

    private static Modified WithCoverage(Coverage? coverage) => new(c => c with { Coverage = coverage });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generate_UsesOnlyThePolicysClauses(bool withRider)
    {
        var rig = await CreateAsync(cases: WithCoverage(new([new("倉庫內貨物", "4,000,000 元")], withRider ? ["保單條款", "營業中斷附加條款"] : ["保單條款"])));

        var record = await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.Equal(withRider, Sources(record).Any(s => s.FileName.Contains("營業中斷")));
        Assert.Equal(withRider ? 2 : 1, record.DocumentIds.Length);
        Assert.Contains("倉庫內貨物（保險金額：4,000,000 元", record.Prompt);
        Assert.DoesNotContain(AdviceService.NoCoverage, Result(record).Confirm);
    }

    [Fact]
    public async Task Generate_WithoutCoverage_UsesTheWholeLine_AndSaysSo()
    {
        var rig = await CreateAsync(cases: WithCoverage(null));

        var record = await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.Equal(2, record.DocumentIds.Length);
        Assert.Equal(AdviceService.NoCoverage, Result(record).Confirm[0]);
    }

    [Theory]
    [InlineData("CLM-2026-0004")]
    [InlineData("UW-2026-0001")]
    public async Task Generate_ListedClauseNotFound_IsRefused(string caseNo)
    {
        var rig = await CreateAsync(cases: WithCoverage(new([new("貨物")], ["保單條款", "地震附加條款"])));

        var ex = await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.GenerateAsync(caseNo, "", new Actor("王承辦")));

        Assert.Contains("地震附加條款", ex.Message);
        Assert.Empty(rig.Model.Seen);
    }

    [Fact]
    public async Task Generate_UnderwritingGuide_IsUsedEvenIfNotListed()
    {
        var rig = await CreateAsync("""{"conclusion":"建議附條件承保","reasons":[{"text":"x","sources":[1]}]}""");

        var record = await rig.Advice.GenerateAsync("UW-2026-0001", "", new Actor("王承辦"));

        Assert.Contains(Sources(record), s => s.FileName.Contains("核保準則"));
        Assert.DoesNotContain(Sources(record), s => s.FileName.Contains("營業中斷"));
    }

    [Fact]
    public async Task Generate_MasksPersonalDataInCoverage()
    {
        var rig = await CreateAsync(cases: WithCoverage(new([new("虛構貿易有限公司的貨物")], ["保單條款"])));

        await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.DoesNotContain("虛構貿易有限公司", string.Join('\n', rig.Model.Seen.SelectMany(m => m).Select(m => m.Text).Concat(rig.Queries.Seen)));
    }

    [Fact]
    public async Task Generate_SavesEverythingNeededForAudit()
    {
        var rig = await CreateAsync();

        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "已電話確認", new Actor("王承辦"))).Id;

        var r = (await rig.Advice.GetAsync(id))!;
        Assert.Equal((AdviceStatus.Completed, "建議賠付", "王承辦", false), (r.Status, r.Conclusion, r.Actor, r.ActorVerified));
        Assert.Contains("路口碰撞", JsonSerializer.Deserialize<CaseFile>(r.CaseJson, AdviceService.Json)!.Title);
        Assert.Contains("已電話確認", r.Prompt);
        Assert.Equal(Good, r.RawOutput);
        Assert.NotEmpty(r.PromptVersion);
        Assert.NotEmpty(r.ModelName);
        Assert.NotEmpty(r.DocumentIds);
        Assert.All(Sources(r), s => { Assert.NotEmpty(s.Text); Assert.NotEmpty(s.ContentHash); });
        Assert.Equal(["發票"], Result(r).Missing);
    }

    [Fact]
    public async Task SignedInActor_IsRecordedAsVerified()
    {
        var rig = await CreateAsync();

        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦", "wang"))).Id;
        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", new Actor("李主管", "lee"));

        var r = (await rig.Advice.GetAsync(id))!;
        Assert.Equal(("wang", true, "lee", true), (r.ActorLogin, r.ActorVerified, r.Decisions[0].ActorLogin, r.Decisions[0].ActorVerified));
    }

    [Fact]
    public async Task Generate_DoesNotSendPersonalFieldsToModel()
    {
        var rig = await CreateAsync();

        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));

        var sent = string.Join('\n', rig.Model.Seen.SelectMany(m => m).Select(m => m.Text));
        Assert.Contains("48,000", sent);
        Assert.DoesNotContain("林測試", sent);
        Assert.DoesNotContain("0900-000-001", sent);
        Assert.Contains("林測試", JsonSerializer.Deserialize<CaseFile>(record.CaseJson, AdviceService.Json)!.Fields.Select(f => f.Value));
    }

    [Fact]
    public async Task Generate_MasksPersonalValuesTypedIntoNotes()
    {
        var rig = await CreateAsync();

        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "已致電林測試 0900-000-001 確認", new Actor("王承辦"));

        Assert.Contains("已致電〔被保險人〕 〔聯絡電話〕 確認", record.Prompt);
        Assert.DoesNotContain("林測試", string.Join('\n', rig.Model.Seen.SelectMany(m => m).Select(m => m.Text)));
    }

    [Fact]
    public async Task Generate_MasksUnmarkedPersonalData_InPromptAndSearch_ButKeepsOriginalInRecord()
    {
        var rig = await CreateAsync();

        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "證人 A123456789，電話 02-2345-6789", new Actor("王承辦"));

        Assert.Contains("承辦人員補充：證人 〔身分證字號〕，電話 〔電話〕", record.Prompt);
        Assert.Contains("證人 〔身分證字號〕，電話 〔電話〕", rig.Queries.Seen);
        var sent = string.Join('\n', rig.Model.Seen.SelectMany(m => m).Select(m => m.Text).Concat(rig.Queries.Seen));
        Assert.DoesNotContain("A123456789", sent);
        Assert.DoesNotContain("2345-6789", sent);
        Assert.Contains("A123456789", record.Notes);
        var file = JsonSerializer.Deserialize<CaseFile>(record.CaseJson, AdviceService.Json)!;
        Assert.Contains(AdviceService.Preview(file, record.Notes, PersonalDataRule.Mask), record.Prompt);   // 預覽就是實際送出的內容
    }

    [Fact]
    public async Task Generate_ToleratesMissingAndNullFields()
    {
        var rig = await CreateAsync("""<think>先看 {條款}</think>{"items":[null,{"item":1,"verdict":"可賠付","sources":[1]}],"reasons":[null,{"text":"屬碰撞","sources":[1]},{"text":"無依據"}],"missing":null}""");

        var result = Result(await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦")));

        Assert.Equal("建議賠付", result.Conclusion);
        Assert.Equal([1, 0], result.Reasons.Select(r => r.Sources.Count));
        Assert.Empty(result.Missing);
    }

    [Fact]
    public async Task Generate_CancelledOrSearchDown_IsRecordedToo()
    {
        var rig = await CreateAsync();
        var broken = new AdviceService(rig.Factory, new SimulatedCaseSource(), new SearchService(rig.Factory, new FakeEmbedder { FailNext = true }), new ModelGateway(rig.Model, ModelTrust.External));
        using var cts = new CancellationTokenSource();
        var cancelling = new ScriptedChatClient((_, _, _) => { cts.Cancel(); return [ScriptedChatClient.Text("{")]; });
        var cancelled = new AdviceService(rig.Factory, new SimulatedCaseSource(), new SearchService(rig.Factory, new FakeEmbedder()), new ModelGateway(cancelling, ModelTrust.External));

        await broken.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));
        await cancelled.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"), cts.Token);

        var saved = await rig.Advice.ListAsync(new());
        Assert.All(saved, r => Assert.Equal(AdviceStatus.Failed, r.Status));
        Assert.Equal(["產生途中被人員中斷。", "ollama down"], saved.Select(r => r.Error));
    }

    [Theory]
    [InlineData("""{"items":[{"item":1,"verdict":"可賠付","reason":"沒有依據","sources":[]}]}""")]
    [InlineData("""{"items":[{"item":1,"verdict":"不賠付","reason":"捏造","sources":[99]}]}""")]
    [InlineData("""{"items":[{"item":1,"verdict":"隨便賠","reason":"屬碰撞","sources":[1]}]}""")]
    [InlineData("""{"items":[{"item":1,"verdict":"可賠付","sources":[1]},{"item":1,"verdict":"不賠付","sources":[1]}]}""")]
    [InlineData("""{"items":[{"item":7,"verdict":"可賠付","reason":"多出來的項目","sources":[1]}]}""")]
    [InlineData("""{"conclusion":"建議賠付","items":[]}""")]
    public async Task Generate_WithoutValidBasisOrConclusion_IsInsufficient(string reply)
    {
        var rig = await CreateAsync(reply);

        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));

        Assert.Equal(AdviceService.Insufficient, record.Conclusion);
        Assert.Equal(AdviceService.Insufficient, Result(record).Conclusion);
        var item = Assert.Single(Result(record).Items!);
        Assert.Equal(AdviceItem.Pending, item.Verdict);
        Assert.NotNull(item.Note);
        Assert.DoesNotContain(99, item.Sources);
        Assert.Equal(reply, record.RawOutput);
    }

    [Theory]
    [InlineData("可賠付", "不賠付", "不賠付", "建議部分賠付")]
    [InlineData("可賠付", "可賠付", "可賠付", "建議賠付")]
    [InlineData("不賠付", "不賠付", "不賠付", "建議不予賠付")]
    [InlineData("可賠付", "不賠付", "待確認", AdviceService.PartlyPending)]
    [InlineData("待確認", "待確認", "待確認", AdviceService.Insufficient)]
    public async Task Claim_OverallConclusionFollowsItems_NotTheModel(string a, string b, string c, string expected)
    {
        var rig = await CreateAsync($$"""{"conclusion":"建議賠付","items":[{"item":3,"verdict":"{{c}}","sources":[1]},{"item":1,"verdict":"{{a}}","sources":[1]},{"item":2,"verdict":"{{b}}","sources":[2]}]}""");

        var record = await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.Equal(expected, record.Conclusion);
        Assert.Equal([("倉庫內貨物", a), ("配電箱", b), ("營業損失", c)], Result(record).Items!.Select(i => (i.Name, i.Verdict)));
        Assert.Contains("2. 配電箱（申請金額：新臺幣 60,000 元）", record.Prompt);
    }

    [Fact]
    public async Task Claim_ItemTheModelSkipped_IsAddedAsPending()
    {
        var rig = await CreateAsync();   // 只判斷第一項

        var record = await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.Equal(AdviceService.PartlyPending, record.Conclusion);
        Assert.Equal(["可賠付", "待確認", "待確認"], Result(record).Items!.Select(i => i.Verdict));
        Assert.Contains("沒有判斷", Result(record).Items![2].Note);
        Assert.Equal(["修車發票"], Result(record).Items![0].Documents);
        Assert.Contains("倉庫內貨物：可賠付；配電箱：待確認", AdviceCsv.Write([record]));
    }

    [Fact]
    public async Task Claim_WithoutItems_IsJudgedAsAWhole_AndSaysSo()
    {
        var rig = await CreateAsync(cases: new Modified(c => c with { ClaimItems = null }));

        var result = Result(await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦")));

        Assert.Equal(("整件申請", "建議賠付"), (result.Items!.Single().Name, result.Conclusion));
        Assert.Contains(AdviceService.NoClaimItems, result.Confirm);
    }

    [Fact]
    public async Task Claim_MasksPersonalDataInItems_ButShowsTheOriginalNameToStaff()
    {
        var rig = await CreateAsync(cases: new Modified(c => c with { ClaimItems = [new("虛構貿易有限公司的貨物")] }));

        var record = await rig.Advice.GenerateAsync("CLM-2026-0004", "", new Actor("王承辦"));

        Assert.DoesNotContain("虛構貿易有限公司", string.Join('\n', rig.Model.Seen.SelectMany(m => m).Select(m => m.Text).Concat(rig.Queries.Seen)));
        Assert.Equal("虛構貿易有限公司的貨物", Result(record).Items!.Single().Name);
    }

    [Theory]
    [InlineData("""{"conclusion":"建議承保","reasons":[{"text":"沒有依據","sources":[99]}]}""", AdviceService.Insufficient)]
    [InlineData("""{"conclusion":"隨便","reasons":[{"text":"x","sources":[1]}]}""", AdviceService.Insufficient)]
    [InlineData("""{"conclusion":"建議送總公司核定","reasons":[{"text":"x","sources":[1]}]}""", "建議送總公司核定")]
    public async Task Underwriting_ConclusionNeedsBasis(string reply, string expected)
    {
        var rig = await CreateAsync(reply);

        var record = await rig.Advice.GenerateAsync("UW-2026-0001", "", new Actor("王承辦"));

        Assert.Equal(expected, record.Conclusion);
        Assert.Null(Result(record).Items);
        Assert.DoesNotContain("申請項目", record.Prompt);
    }

    [Fact]
    public async Task Generate_AcceptsJsonWrappedInText()
    {
        var rig = await CreateAsync("好的：\n```json\n" + Good + "\n```");

        Assert.Equal("建議賠付", (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).Conclusion);
    }

    [Theory]
    [InlineData(null, "model down")]
    [InlineData("我不知道", "格式")]
    public async Task Generate_Failure_IsRecordedToo(string? reply, string error)
    {
        var rig = await CreateAsync(reply);

        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));

        var saved = (await rig.Advice.GetAsync(record.Id))!;
        Assert.Equal(AdviceStatus.Failed, saved.Status);
        Assert.Contains(error, saved.Error);
        Assert.Equal("", saved.Conclusion);
    }

    [Fact]
    public async Task Generate_ClaimIgnoresUnderwritingGuide_ButUnderwritingUsesIt()
    {
        var rig = await CreateAsync();

        Assert.DoesNotContain("核保準則", (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("a"))).SourcesJson);
        Assert.Contains(Sources(await rig.Advice.GenerateAsync("UW-2026-0001", "", new Actor("a"))), s => s.FileName.Contains("核保準則"));
    }

    [Fact]
    public async Task Generate_WithoutApplicableClause_IsRefusedBeforeCallingModel()
    {
        var rig = await CreateAsync(loadClauses: false);

        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦")));

        Assert.Equal(0, rig.Model.Calls);
    }

    [Fact]
    public async Task Generate_WhenNewerApplicableVersionIsNotReady_IsRefusedInsteadOfUsingOldOne()
    {
        var rig = await CreateAsync();
        await rig.Clauses.QueueVersionAsync("汽車車體損失保險", "保單條款", ClauseKind.PolicyTerms, new(2026, 8, 1), "a.md", "新條款"u8.ToArray(), new Actor("條管"));

        var ex = await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.GenerateAsync("CLM-2026-0002", "", new Actor("王承辦")));

        Assert.Contains("尚未處理完成", ex.Message);
        Assert.Equal(AdviceStatus.Completed, (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).Status);   // 較早的案件不受影響
    }

    [Theory]
    [InlineData("CLM-2026-0001", " ")]
    [InlineData("不存在", "王承辦")]
    public async Task Generate_InvalidRequest_IsRefused(string caseNo, string actor)
    {
        var rig = await CreateAsync(loadClauses: false);

        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.GenerateAsync(caseNo, "", new Actor(actor)));
    }

    [Theory]
    [InlineData("""UPDATE "AdviceRecords" SET "Conclusion" = '建議賠付'""")]
    [InlineData("""DELETE FROM "AdviceRecords" """)]
    [InlineData("""TRUNCATE "AdviceRecords" CASCADE""")]
    [InlineData("""UPDATE "AdviceDecisions" SET "Reason" = 'x'""")]
    [InlineData("""DELETE FROM "AdviceDecisions" """)]
    [InlineData("""UPDATE "SystemEvents" SET "Detail" = 'x'""")]
    [InlineData("""TRUNCATE "SystemEvents" """)]
    public async Task Records_CannotBeChangedOrDeleted(string sql)
    {
        var rig = await CreateAsync();
        var record = await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));
        await rig.Advice.DecideAsync(record.Id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦"));

        await using var db = rig.Factory.CreateDbContext();
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));

        Assert.Contains("不可修改或刪除", ex.MessageText);
    }

    [Fact]
    public async Task Decide_AppendsAndLatestComesFirst()
    {
        var rig = await CreateAsync();
        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).Id;

        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦"));
        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Rejected, "金額有誤", new Actor("李主管"), "建議不予賠付");

        var decisions = (await rig.Advice.GetAsync(id))!.Decisions;
        Assert.Equal([AdviceDecisionKind.Rejected, AdviceDecisionKind.Accepted], decisions.Select(d => d.Kind));
        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, " ", new Actor("王承辦")));
    }

    private const string ConditionalAdvice = """{"conclusion":"建議附條件承保","reasons":[{"text":"設有烤漆房","sources":[1]}],"conditions":[{"text":"加費","sources":[1,99]},{"text":""}]}""";

    [Fact]
    public async Task Underwriting_ConditionsKeepOnlyValidSources()
    {
        var rig = await CreateAsync(ConditionalAdvice);

        var condition = Result(await rig.Advice.GenerateAsync("UW-2026-0001", "", new Actor("王承辦"))).Conditions!.Single();

        Assert.Equal("加費", condition.Text);
        Assert.Equal([1], condition.Sources);
    }

    [Fact]
    public async Task Underwriting_ConditionalWithoutConditions_IsFlagged()
    {
        var rig = await CreateAsync("""{"conclusion":"建議附條件承保","reasons":[{"text":"x","sources":[1]}]}""");

        Assert.Contains("沒有列出條件", Result(await rig.Advice.GenerateAsync("UW-2026-0001", "", new Actor("王承辦"))).Confirm[0]);
    }

    [Fact]
    public async Task Decide_StoresFinalConclusionAndConditionsSeparately()
    {
        var rig = await CreateAsync(ConditionalAdvice);
        var actor = new Actor("王承辦");
        var id = (await rig.Advice.GenerateAsync("UW-2026-0001", "", actor)).Id;

        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", actor));   // 附條件卻沒填條件
        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Rejected, "風險過高", actor));   // 沒選最終結論
        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Rejected, "風險過高", actor, "建議賠付"));   // 理賠的結論
        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Rejected, "風險過高", actor, "建議不予承保", "加費"));   // 不承保就不會有條件
        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", actor, "建議不予承保", " 加費 20% ");   // 採納時以建議的結論為準
        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Rejected, "風險過高", actor, "建議不予承保", " ");

        var decisions = (await rig.Advice.GetAsync(id))!.Decisions;
        Assert.Equal([("建議不予承保", null, true), ("建議附條件承保", "加費 20%", true)], decisions.Select(d => (d.FinalConclusion, d.Conditions, d.SawAdvice)));
    }

    [Fact]
    public async Task Decide_ClaimCannotHaveConditions()
    {
        var rig = await CreateAsync();
        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).Id;

        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦"), conditions: "加費"));
    }

    [Fact]
    public async Task Decide_OnFailedAdvice_IsRefused()
    {
        var rig = await CreateAsync(reply: null);
        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).Id;

        await Assert.ThrowsAsync<AdviceException>(() => rig.Advice.DecideAsync(id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦")));
    }

    [Fact]
    public async Task UsedClauseVersion_CannotBeDeleted_UnusedCan()
    {
        var rig = await CreateAsync();
        var used = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"))).DocumentIds.Single();
        var unused = (await rig.Clauses.ListAsync()).SelectMany(c => c.Versions).First(v => v.Id != used).Id;

        await Assert.ThrowsAsync<DocumentInUseException>(() => rig.Clauses.DeleteVersionAsync(used, new Actor("條管", "clause")));
        await Assert.ThrowsAsync<DocumentInUseException>(() => rig.Docs.DeleteAsync(unused));   // 一般刪除不留事件，不能用在條款

        Assert.NotNull(await rig.Docs.GetAsync(used));
        Assert.True(await rig.Clauses.DeleteVersionAsync(unused, new Actor("條管", "clause")));
        await using var db = rig.Factory.CreateDbContext();
        Assert.Equal("clause", (await db.SystemEvents.SingleAsync(e => e.Action == "刪除條款版本")).ActorLogin);
    }

    [Fact]
    public async Task List_Filters()
    {
        var rig = await CreateAsync();
        await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("王承辦"));
        await rig.Advice.GenerateAsync("CLM-2026-0002", "", new Actor("李承辦"));
        var today = LlmRag.Core.TaiwanTime.Today;

        Assert.Equal(["CLM-2026-0002", "CLM-2026-0001"], (await rig.Advice.ListAsync(new())).Select(r => r.CaseNo));
        Assert.Equal(["CLM-2026-0001"], (await rig.Advice.ListAsync(new(CaseNo: "0001"))).Select(r => r.CaseNo));
        Assert.Equal(["CLM-2026-0002"], (await rig.Advice.ListAsync(new(Actor: "李"))).Select(r => r.CaseNo));
        Assert.Equal(2, (await rig.Advice.ListAsync(new(From: today, To: today))).Count);
        Assert.Empty(await rig.Advice.ListAsync(new(To: today.AddDays(-1))));
    }

    [Fact]
    public async Task Csv_ContainsDecision_AndNeutralizesFormulas()
    {
        var rig = await CreateAsync();
        var id = (await rig.Advice.GenerateAsync("CLM-2026-0001", "", new Actor("=cmd()"))).Id;
        await rig.Advice.DecideAsync(id, AdviceDecisionKind.Modified, "改為\"全額\",另計", new Actor("李主管"), "建議部分賠付");

        var csv = AdviceCsv.Write(await rig.Advice.ListAsync(new()));

        Assert.StartsWith("\uFEFF", csv);   // Excel 才會用 UTF-8 開啟
        Assert.Contains("\"'=cmd()\"", csv);
        Assert.Contains("\"改為\"\"全額\"\",另計\"", csv);
        Assert.Contains("修改後採納", csv);
        Assert.Contains("\"建議部分賠付\",\"\"\r\n", csv);   // 最後兩欄：最終結論、附加條件
    }
}
