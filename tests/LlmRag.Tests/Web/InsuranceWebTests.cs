using System.Net;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class InsuranceWebTests(PostgresFixture pg)
{
    private async Task<(TestAppFactory App, AdviceRecord Record)> StartWithAdviceAsync()
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        var app = new TestAppFactory(cs, new FakeEmbedder(), services =>
        {
            services.RemoveAll<IMcpToolProvider>();
            services.AddSingleton<IMcpToolProvider>(new FakeMcpToolProvider());
            services.RemoveAll<IChatClient>();
            services.AddSingleton<IChatClient>(new ScriptedChatClient((_, _, _) =>
                [ScriptedChatClient.Text("""{"conclusion":"建議賠付","summary":"屬承保範圍","reasons":[{"text":"碰撞","sources":[1]}],"missing":[],"confirm":[]}""")]));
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
        Assert.DoesNotContain("2025-01-01 生效", await HtmlAsync(client, "/"));   // 條款版本不在知識庫清單
    }

    [Fact]
    public async Task Downloads_ExportCsvAndOriginalFile()
    {
        var (app, record) = await StartWithAdviceAsync();
        using var _app = app;
        var client = await app.SignedInClientAsync();

        Assert.Contains("建議賠付", await client.GetStringAsync("/audit/export.csv?caseNo=0001"));
        Assert.DoesNotContain("建議賠付", await client.GetStringAsync("/audit/export.csv?caseNo=9999"));
        Assert.Contains("三千元", await client.GetStringAsync($"/clauses/{record.DocumentIds[0]}/file"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/clauses/{Guid.NewGuid()}/file")).StatusCode);
    }

    [Fact]
    public async Task DeletingUsedClauseVersion_ReturnsConflict()
    {
        var (app, record) = await StartWithAdviceAsync();
        using var _app = app;

        Assert.Equal(HttpStatusCode.Conflict, (await app.CreateClient().DeleteAsync($"/api/documents/{record.DocumentIds[0]}")).StatusCode);
    }
}
