using System.Net;
using LlmRag.Core.Data;
using LlmRag.Core.Models;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class UiSmokeTests(PostgresFixture pg)
{
    private async Task<TestAppFactory> StartAsync() => new((await TestDb.CreateAsync(pg)).ConnectionString, new FakeEmbedder());

    private static async Task<ImportResult> ImportAsync(TestAppFactory app, string name, string text)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DocumentService>().ImportAsync(name, System.Text.Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public async Task Ask_RendersDocumentsAndChat()
    {
        using var app = await StartAsync();
        await ImportAsync(app, "作業手冊.md", "收件後兩天內回覆");

        var response = await (await app.SignedInClientAsync()).GetAsync("/ask");
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());   // Razor 會把中文編成 &#x…; 實體

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("作業手冊.md", html);
        Assert.Contains("條款問答", html);
        Assert.Contains("內容會原樣送出", html);   // 預設是內部模型
        Assert.Contains("MudBlazor", html);          // 有載入 MudBlazor 的樣式與腳本
    }

    [Theory]
    [InlineData(UserRoles.Handler, "/cases")]
    [InlineData(UserRoles.Supervisor, "/cases")]
    [InlineData(UserRoles.Auditor, "/audit")]
    [InlineData(UserRoles.Admin, "/accounts")]
    [InlineData(UserRoles.ClauseManager, "/clauses")]
    public async Task Home_OpensThePageForTheRole(UserRoles role, string page)
    {
        using var app = await StartAsync();

        var response = await (await app.SignedInClientAsync(role)).GetAsync("/");

        Assert.Equal((HttpStatusCode.OK, page), (response.StatusCode, response.RequestMessage!.RequestUri!.AbsolutePath));
    }

    [Theory]
    [InlineData("/no-such-page")]
    [InlineData("/api/documents")]   // 已移除：一把金鑰就能讀寫全部文件，也對不到個人
    [InlineData("/api/search?q=x")]
    public async Task UnknownPage_Returns404(string url)
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await (await app.SignedInClientAsync()).GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Ask_ShowsWhenLastUpdateFailedButOldVersionIsStillUsed()
    {
        using var app = await StartAsync();
        await ImportAsync(app, "a.md", "舊版");
        app.Embedder.FailNext = true;
        Assert.Equal(ImportOutcome.Failed, (await ImportAsync(app, "a.md", "新版")).Outcome);

        var html = WebUtility.HtmlDecode(await (await app.SignedInClientAsync()).GetStringAsync("/ask"));

        Assert.Contains("就緒", html);
        Assert.Contains("仍使用上一版", html);
    }

    /// <summary>直接拿得到聊天用戶端，就可能繞過個資規則。</summary>
    [Fact]
    public async Task ModelIsReachableOnlyThroughTheGateway()
    {
        using var app = await StartAsync();

        Assert.Null(app.Services.GetService<IChatClient>());
        Assert.NotNull(app.Services.GetService<ModelGateway>());
    }

    [Fact]
    public async Task Startup_MarksInterruptedDocumentsAsFailed_AndResumesPendingOnes()
    {
        var (factory, cs) = await TestDb.CreateAsync(pg);
        await using (var db = factory.CreateDbContext())
        {
            db.Documents.Add(new Document { FileName = "stuck.md", ContentHash = "h", Content = "x", Status = DocumentStatus.Processing });
            await db.SaveChangesAsync();
        }
        await new DocumentService(factory, new FakeEmbedder()).QueueAsync("a.md", "咖啡"u8.ToArray());

        using var app = new TestAppFactory(cs, new FakeEmbedder());
        _ = app.Services;   // 啟動
        var docs = new DocumentService(factory, new FakeEmbedder());
        IReadOnlyDictionary<string, Document> list = new Dictionary<string, Document>();
        for (var i = 0; i < 100 && list.GetValueOrDefault("a.md")?.Status != DocumentStatus.Ready; i++)
        {
            await Task.Delay(100);
            list = (await docs.ListAsync()).ToDictionary(d => d.FileName);
        }

        Assert.Equal(DocumentStatus.Ready, list["a.md"].Status);
        Assert.Equal(DocumentStatus.Failed, list["stuck.md"].Status);
        Assert.Contains("中斷", list["stuck.md"].Error);
    }

    [Fact]
    public async Task ImportedPdf_IsSearchableWithPageNumber()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        await new DocumentService(factory, new FakeEmbedder()).ImportAsync("保險合約.pdf", Fixtures.Read("保險合約.pdf"));

        Assert.Equal(3, (await new SearchService(factory, new FakeEmbedder()).SearchAsync("第一審管轄法院"))[0].Page);
    }
}
