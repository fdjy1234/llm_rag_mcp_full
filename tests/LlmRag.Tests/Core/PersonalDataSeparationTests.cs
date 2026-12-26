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
using LlmRag.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace LlmRag.Tests.Core;

/// <summary>查核紀錄不能刪改，所以裡面不能有個資；原文另外存放，到期可以刪除。</summary>
[Collection("postgres")]
public class PersonalDataSeparationTests(PostgresFixture pg)
{
    private const string Reply = """{"summary":"碰撞","items":[{"item":1,"verdict":"可賠付","reason":"碰撞","sources":[1],"documents":[]}],"reasons":[],"missing":[],"confirm":[]}""";
    private static readonly Actor Handler = new("王承辦", "wang");
    private static readonly string[] Personal = ["林測試", "0900-000-001", "A123456789"];

    private ScriptedChatClient _model = null!;

    /// <summary>每一個文字欄位都夾帶個資的案件。</summary>
    private sealed class Source : ICaseSource
    {
        public string Name => "測試";
        public bool IsSimulated => true;
        public Task<IReadOnlyList<CaseSummary>> SearchAsync(string query, Actor actor, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CaseSummary>>([]);
        public Task<CaseFile?> GetAsync(string caseNo, Actor actor, CancellationToken ct = default) => Task.FromResult<CaseFile?>(new(caseNo, CaseKind.Claim, "汽車車體損失保險",
            new(2026, 3, 1), "保單生效日", "林測試碰撞", "林測試（A123456789）碰撞護欄",
            [new("被保險人", "林測試", true), new("聯絡電話", "0900-000-001", true), new("備註", "請聯絡林測試")],
            new([new("林測試的車", "林測試 50 萬", "林測試 3,000")], ["保單條款"]), [new("林測試的車輛修復", "0900-000-001")]));
    }

    private async Task<(AdviceService Advice, TestDbFactory Factory)> CreateAsync(ModelTrust trust = ModelTrust.External, string reply = Reply)
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var docs = new DocumentService(factory, new FakeEmbedder());
        var clause = SampleClause.All.First(c => c is { Line: "汽車車體損失保險", Name: "保單條款" } && c.EffectiveFrom <= new DateOnly(2026, 3, 1));
        await docs.ProcessAsync((await new ClauseService(factory, docs).QueueVersionAsync(clause.Line, clause.Name, clause.Kind, clause.EffectiveFrom, clause.File, clause.ReadBytes(), Handler)).DocumentId);
        return (new AdviceService(factory, new Source(), new SearchService(factory, new FakeEmbedder()),
            new ModelGateway(_model = new ScriptedChatClient((_, _, _) => reply[0] == '!' ? throw new HttpRequestException(reply) : [ScriptedChatClient.Text(reply)]), trust)), factory);
    }

    /// <summary>不能刪改的資料表裡，資料庫實際存的全部文字。</summary>
    private static async Task<string> PermanentTextAsync(TestDbFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return string.Join('\n', await db.Database.SqlQuery<string>($"""
            SELECT row_to_json(a)::text AS "Value" FROM "AdviceRecords" a UNION ALL SELECT row_to_json(d)::text FROM "AdviceDecisions" d UNION ALL SELECT row_to_json(e)::text FROM "SystemEvents" e
            """).ToListAsync());
    }

    [Fact]
    public async Task PermanentRecords_HaveNoPersonalData_ButStaffStillSeeTheOriginal()
    {
        var (advice, factory) = await CreateAsync();
        var shown = await advice.GenerateAsync("C1", "已致電林測試", Handler);
        Assert.Equal(AdviceStatus.Completed, shown.Status);
        var decision = await advice.DecideAsync(shown.Id, AdviceDecisionKind.Modified, "林測試補了 A123456789", Handler, "建議部分賠付");

        var stored = await PermanentTextAsync(factory);
        Assert.All(Personal, p => Assert.DoesNotContain(p, stored));
        Assert.Contains("〔被保險人〕補了 〔身分證字號〕", stored);
        Assert.Contains("保單條款", stored);   // 判斷改版影響時要用

        Assert.Equal("林測試補了 A123456789", decision.Reason);
        foreach (var r in new[] { shown, (await advice.GetAsync(shown.Id))!, (await advice.ListAsync(new())).Single() })
        {
            var file = JsonSerializer.Deserialize<CaseFile>(r.CaseJson, AdviceService.Json)!;
            Assert.Equal(("林測試碰撞", "林測試", "已致電林測試", false), (file.Title, file.Fields[0].Value, r.Notes, r.OriginalDeleted));
            Assert.Equal("林測試的車輛修復", JsonSerializer.Deserialize<AdviceResult>(r.ResultJson!, AdviceService.Json)!.Items!.Single().Name);
        }
        Assert.Equal("林測試補了 A123456789", (await advice.GetAsync(shown.Id))!.Decisions.Single().Reason);
    }

    [Fact]
    public async Task InternalModel_ReceivesPersonalData_ButPermanentRecordsAndExportDoNot()
    {
        // 模型的輸出裡有個資，其中一處寫成 \u 編碼（林測試）
        var (advice, factory) = await CreateAsync(ModelTrust.Internal,
            """{"summary":"林測試碰撞","items":[{"item":1,"verdict":"可賠付","reason":"A123456789 駕駛","sources":[1],"documents":["\u6797\u6e2c\u8a66的駕照"]}],"reasons":[{"text":"林測試有通知","sources":[1]}],"missing":["0900-000-001"],"confirm":["林測試"]}""");

        var shown = await advice.GenerateAsync("C1", "已致電林測試", Handler);
        await advice.DecideAsync(shown.Id, AdviceDecisionKind.Accepted, "可", Handler);

        Assert.Equal((AdviceStatus.Completed, true), (shown.Status, shown.PersonalDataSent));
        Assert.All(Personal, p => Assert.Contains(p, _model.Seen.Single()[1].Text));
        Assert.Contains("被保險人：林測試", shown.Prompt);
        Assert.Equal(shown.Prompt, _model.Seen.Single()[0].Text + "\n\n" + _model.Seen.Single()[1].Text);

        var stored = await PermanentTextAsync(factory);
        Assert.All([.. Personal, "6797"], p => Assert.DoesNotContain(p, stored));
        Assert.Contains("被保險人：〔被保險人〕", stored);

        var read = (await advice.GetAsync(shown.Id))!;
        Assert.Equal((shown.Prompt, shown.RawOutput, shown.ResultJson), (read.Prompt, read.RawOutput, read.ResultJson));
        Assert.Contains("林測試碰撞", read.ResultJson);

        var export = (await advice.ExportTrainingAsync(new(), Handler)).Jsonl;
        Assert.All([.. Personal, "6797"], p => Assert.DoesNotContain(p, export));

        await using (var db = factory.CreateDbContext()) await db.AdviceOriginals.ExecuteDeleteAsync();
        var purged = (await advice.GetAsync(shown.Id))!;
        Assert.True(purged.OriginalDeleted);
        Assert.All(Personal, p => Assert.DoesNotContain(p, purged.Prompt + purged.RawOutput + purged.ResultJson));
        Assert.Equal("可賠付", JsonSerializer.Deserialize<AdviceResult>(purged.ResultJson!, AdviceService.Json)!.Items!.Single().Verdict);
    }

    [Fact]
    public async Task ServiceError_RepeatingTheRequest_IsMaskedInTheRecord()
    {
        var (advice, factory) = await CreateAsync(ModelTrust.Internal, "!林測試 A123456789");

        Assert.Equal(AdviceStatus.Failed, (await advice.GenerateAsync("C1", "", Handler)).Status);

        var stored = await PermanentTextAsync(factory);
        Assert.Contains("〔被保險人〕 〔身分證字號〕", stored);
        Assert.All(Personal, p => Assert.DoesNotContain(p, stored));
    }

    private static AdviceRecord Record(string caseNo, DateTime at, string prompt = "內容") => new()
    {
        CaseNo = caseNo, CreatedAt = at, CaseKind = "Claim", Line = "車險", Status = AdviceStatus.Completed, Conclusion = "建議賠付", PersonalDataSeparated = true,
        CaseJson = JsonSerializer.Serialize(new CaseFile(caseNo, CaseKind.Claim, "車險", default, "", "遮蔽", "", []), AdviceService.Json), Prompt = prompt, RawOutput = "{}", ResultJson = null,
        Original = new() { CaseJson = JsonSerializer.Serialize(new CaseFile(caseNo, CaseKind.Claim, "車險", default, "", "原文", "", []), AdviceService.Json) },
        Decisions = [new() { CreatedAt = at, Kind = AdviceDecisionKind.Accepted, Reason = "遮蔽", FinalConclusion = "建議賠付", Original = new() { Reason = "原文" } }],
    };

    [Fact]
    public async Task Purge_RemovesOnlyExpiredOriginals_AndLeavesAnEvent()
    {
        var (advice, factory) = await CreateAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.AdviceRecords.AddRange(Record("OLD", DateTime.UtcNow.AddDays(-31)), Record("NEW", DateTime.UtcNow.AddDays(-29)));
            await db.SaveChangesAsync();
        }
        var retention = new PersonalDataRetention(factory);

        Assert.Equal(2, await retention.PurgeAsync(30));
        Assert.Equal(0, await retention.PurgeAsync(30));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => retention.PurgeAsync(0));

        var records = (await advice.ListAsync(new())).ToDictionary(r => r.CaseNo);
        Assert.Equal((true, "遮蔽"), (records["OLD"].OriginalDeleted, records["OLD"].Decisions[0].Reason));
        Assert.Contains("遮蔽", records["OLD"].CaseJson);
        Assert.Equal((false, "原文"), (records["NEW"].OriginalDeleted, records["NEW"].Decisions[0].Reason));
        await using var check = factory.CreateDbContext();
        var purged = await check.SystemEvents.SingleAsync(e => e.Action == "刪除個資原文");   // 沒有刪到東西時不留事件
        Assert.Contains("建議 1 筆、決定 1 筆", purged.Detail);
    }

    [Theory]
    [InlineData("AdviceOriginals")]
    [InlineData("DecisionOriginals")]
    public async Task Originals_CannotBeChanged(string table)
    {
        var (_, factory) = await CreateAsync();
        await using var db = factory.CreateDbContext();
        db.AdviceRecords.Add(Record("C1", DateTime.UtcNow));
        await db.SaveChangesAsync();

        var sql = table == "AdviceOriginals" ? "UPDATE \"AdviceOriginals\" SET \"Notes\" = 'x'" : "UPDATE \"DecisionOriginals\" SET \"Reason\" = 'x'";
        Assert.Contains("不可修改", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql))).MessageText);
    }

    [Fact]
    public async Task TrainingExport_IsMasked_HasTheFinalDecision_AndSkipsUnusableAdvice()
    {
        var (advice, factory) = await CreateAsync();
        var id = (await advice.GenerateAsync("CASE-77", "", Handler)).Id;
        await advice.DecideAsync(id, AdviceDecisionKind.Accepted, "可", Handler);
        await advice.DecideAsync(id, AdviceDecisionKind.Rejected, "林測試更正", Handler, "建議不予賠付");
        await using (var db = factory.CreateDbContext())
        {
            // 自動遮蔽與分開存放之前的紀錄：內容是原文，也沒有最終結論
            var old = Record("OLD1", DateTime.UtcNow.AddDays(-1), "證人 A123456789、林測試");
            (old.PersonalDataSeparated, old.Original, old.RawOutput) = (null, null, "林測試");
            old.CaseJson = JsonSerializer.Serialize((await new Source().GetAsync("OLD1", Handler))!, AdviceService.Json);
            old.Decisions = [new() { Kind = AdviceDecisionKind.Accepted, Reason = "已問 0900-000-001" }];
            var oldModified = Record("OLD2", DateTime.UtcNow.AddDays(-1));
            oldModified.Decisions = [new() { Kind = AdviceDecisionKind.Modified, Reason = "改" }];
            var undecided = Record("OLD3", DateTime.UtcNow.AddDays(-1));
            undecided.Decisions = [];
            db.AdviceRecords.AddRange(old, oldModified, undecided);
            await db.SaveChangesAsync();
        }

        var file = await advice.ExportTrainingAsync(new(), new Actor("李主管", "lee"));

        Assert.Equal((2, 2), (file.Count, file.Skipped));
        Assert.All([.. Personal, "CASE-77", "王承辦", "wang"], p => Assert.DoesNotContain(p, file.Jsonl));
        var lines = file.Jsonl.TrimEnd('\n').Split('\n').Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var decision = lines[0].GetProperty("decision");
        Assert.Equal(("Rejected", "建議不予賠付", "〔被保險人〕更正", true), (decision.GetProperty("kind").GetString(), decision.GetProperty("finalConclusion").GetString(),
            decision.GetProperty("reason").GetString(), decision.GetProperty("sawAdvice").GetBoolean()));
        Assert.Contains("# 條款段落", lines[0].GetProperty("prompt").GetString());
        Assert.Equal(Reply, lines[0].GetProperty("output").GetString());
        Assert.Equal("建議賠付", lines[1].GetProperty("decision").GetProperty("finalConclusion").GetString());
        Assert.Equal("證人 〔身分證字號〕、〔被保險人〕", lines[1].GetProperty("prompt").GetString());
        await using var check = factory.CreateDbContext();
        Assert.Equal(("lee", "2 筆"), await check.SystemEvents.Where(e => e.Action == "匯出微調資料").Select(e => new ValueTuple<string, string>(e.ActorLogin, e.Target)).SingleAsync());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", null)]
    [InlineData("365", 365)]
    [InlineData("0", -1)]
    [InlineData("30天", -1)]
    public void RetentionSetting_EmptyMeansNever_AndMistakesStopTheSite(string? value, int? expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("PersonalData:RetentionDays", value)]).Build();

        if (expected == -1) Assert.Throws<InvalidOperationException>(() => RetentionWorker.Days(config));
        else Assert.Equal(expected, RetentionWorker.Days(config));
    }
}
