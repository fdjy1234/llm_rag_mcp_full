using System.Net;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Models;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class InsuranceWebTests(PostgresFixture pg)
{
    private async Task<(TestAppFactory App, AdviceRecord Record)> StartWithAdviceAsync(string? connectionString = null)
    {
        var cs = connectionString ?? (await TestDb.CreateAsync(pg)).ConnectionString;
        var app = new TestAppFactory(cs, new FakeEmbedder(), services =>
        {
            services.RemoveAll<ModelGateway>();
            services.AddSingleton(new ModelGateway(new ScriptedChatClient((_, _, _) =>
                [ScriptedChatClient.Text("""{"summary":"屬承保範圍","items":[{"item":1,"verdict":"可賠付","reason":"碰撞屬承保範圍","sources":[1],"documents":["修車發票"]}],"reasons":[{"text":"碰撞","sources":[1]}],"missing":[],"confirm":[]}""")]), ModelTrust.External));
        });
        using var scope = app.Services.CreateScope();
        foreach (var id in await scope.ServiceProvider.GetRequiredService<ClauseService>().QueueSamplesAsync(new Actor("條管")))
            await scope.ServiceProvider.GetRequiredService<DocumentService>().ProcessAsync(id);
        return (app, await scope.ServiceProvider.GetRequiredService<AdviceService>().GenerateAsync("CLM-2026-0001", "", new Actor("王承辦")));
    }

    private static async Task<string> HtmlAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pages_ShowCaseClausesAndAudit()
    {
        var (app, _) = await StartWithAdviceAsync();
        using var _app = app;
        var client = await app.SignedInClientAsync();

        var detail = await HtmlAsync(client, "/cases/CLM-2026-0001");
        Assert.Contains("模擬資料", detail);
        Assert.Contains("建議賠付", detail);
        Assert.Contains("記錄你的決定", detail);
        Assert.Contains("舊版，仍用於基準日較早的案件", await HtmlAsync(client, "/clauses"));
        Assert.Contains("人員尚未決定", await HtmlAsync(client, "/audit"));
        Assert.DoesNotContain("2025-01-01 生效", await HtmlAsync(client, "/ask"));   // 條款版本不在作業文件清單
    }

    /// <summary>正式部署時網站用權限較低的資料庫帳號，所有功能都要能用。</summary>
    [Fact]
    public async Task WholeSite_WorksWithTheRestrictedDatabaseAccount()
    {
        var (owner, cs) = await TestDb.CreateAsync(pg);
        var role = "site_" + Guid.NewGuid().ToString("N")[..12];
        await using (var db = owner.CreateDbContext()) await DatabaseRoles.GrantAsync(db, role, "site-password");
        var (app, record) = await StartWithAdviceAsync(new NpgsqlConnectionStringBuilder(cs) { Username = role, Password = "site-password" }.ConnectionString);
        using var _app = app;
        using var scope = app.Services.CreateScope();
        T Get<T>() where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

        Assert.Equal(AdviceStatus.Completed, record.Status);
        await Get<AdviceService>().DecideAsync(record.Id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦"));
        var unused = (await Get<ClauseService>().ListAsync()).SelectMany(c => c.Versions).First(v => v.Id != record.DocumentIds[0]);
        Assert.True(await Get<ClauseService>().DeleteVersionAsync(unused.Id, new Actor("條管")));
        var document = await Get<DocumentService>().ImportAsync("手冊.md", "內容"u8.ToArray());
        Assert.Equal(ImportOutcome.Created, document.Outcome);
        Assert.True(await Get<DocumentService>().DeleteAsync((await Get<DocumentService>().ListAsync()).Single(d => d.FileName == "手冊.md").Id));

        await using (var db = Get<Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext>>().CreateDbContext())
        {
            db.AdviceRecords.Add(new() { CaseNo = "OLD", CaseKind = "Claim", CaseJson = "{}", CreatedAt = DateTime.UtcNow.AddDays(-40), Original = new() });
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await Get<PersonalDataRetention>().PurgeAsync(30));   // 到期的原文可以刪

        var client = await app.SignedInClientAsync();   // 建帳號、換密碼、登入、寫入系統事件與登入金鑰
        foreach (var page in new[] { "/cases/CLM-2026-0001", "/clauses", "/ask", "/audit", "/stats", "/events", "/accounts" }) await HtmlAsync(client, page);
    }

    [Fact]
    public async Task Downloads_ExportCsvAndOriginalFile()
    {
        var (app, record) = await StartWithAdviceAsync();
        using var _app = app;
        var client = await app.SignedInClientAsync();

        Assert.Contains("建議賠付", await client.GetStringAsync("/audit/export.csv?caseNo=0001"));
        Assert.DoesNotContain("建議賠付", await client.GetStringAsync("/audit/export.csv?caseNo=9999"));
        var training = await client.GetAsync("/audit/training.jsonl?caseNo=0001");
        Assert.Equal((HttpStatusCode.OK, ""), (training.StatusCode, await training.Content.ReadAsStringAsync()));   // 還沒有決定
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AdviceService>().DecideAsync(record.Id, AdviceDecisionKind.Accepted, "同意", new Actor("王承辦"));
        Assert.Contains("\"finalConclusion\":\"建議賠付\"", await client.GetStringAsync("/audit/training.jsonl?caseNo=0001"));
        Assert.Contains("匯出微調資料", await HtmlAsync(client, "/events"));
        Assert.Contains("三千元", await client.GetStringAsync($"/clauses/{record.DocumentIds[0]}/file"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/clauses/{Guid.NewGuid()}/file")).StatusCode);
    }
}
