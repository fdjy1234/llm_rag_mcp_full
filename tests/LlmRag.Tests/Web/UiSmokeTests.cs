using System.Net;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class UiSmokeTests(PostgresFixture pg)
{
    private async Task<TestAppFactory> StartAsync(IMcpToolProvider? mcp = null)
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        return new TestAppFactory(cs, new FakeEmbedder(), services =>
        {
            // 不要真的啟動 MCP 子行程
            services.RemoveAll<IMcpToolProvider>();
            services.AddSingleton<IMcpToolProvider>(mcp ?? new FakeMcpToolProvider());
        });
    }

    [Fact]
    public async Task Home_RendersLibraryAndChat()
    {
        using var app = await StartAsync();

        var response = await (await app.SignedInClientAsync()).GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("知識庫", html);
        Assert.Contains("聊天", html);
        Assert.Contains("MudBlazor", html);          // 有載入 MudBlazor 的樣式與腳本
        Assert.DoesNotContain("bootstrap", html);    // 範本殘留的樣式已移除
    }

    [Fact]
    public async Task Home_ListsUploadedDocumentOnFirstRender()
    {
        using var app = await StartAsync();
        var client = await app.SignedInClientAsync();
        var form = new MultipartFormDataContent { { new ByteArrayContent("我們賣咖啡"u8.ToArray()), "file", "咖啡店.md" } };
        var upload = await client.PostAsync("/api/documents", form);
        Assert.True(upload.IsSuccessStatusCode, await upload.Content.ReadAsStringAsync());

        var html = await (await client.GetAsync("/")).Content.ReadAsStringAsync();

        Assert.Contains("咖啡店.md", System.Net.WebUtility.HtmlDecode(html));   // Razor 會把中文編成 &#x…; 實體
    }

    [Fact]
    public async Task UnknownPage_Returns404()
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await (await app.SignedInClientAsync()).GetAsync("/no-such-page")).StatusCode);
    }

    [Fact]
    public async Task UnknownApiPath_Returns404WithoutHtmlPage()
    {
        using var app = await StartAsync();

        var response = await app.CreateClient().GetAsync("/api/no-such-endpoint");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("<html", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Home_ListsMcpToolsTab()
    {
        IReadOnlyList<Microsoft.Extensions.AI.AITool> tools =
            [Microsoft.Extensions.AI.AIFunctionFactory.Create((string city) => "", "get_weather", "查詢某個城市目前的天氣")];
        using var app = await StartAsync(new FakeMcpToolProvider(tools));

        var html = System.Net.WebUtility.HtmlDecode(await (await (await app.SignedInClientAsync()).GetAsync("/")).Content.ReadAsStringAsync());

        Assert.Contains("MCP 工具", html);
        Assert.Contains("get_weather", html);
        Assert.Contains("查詢某個城市目前的天氣", html);
        Assert.Contains("search_knowledge", html);   // 內建工具也列出來，讓使用者知道模型能用哪些工具
    }

    [Fact]
    public async Task Home_McpToolsTab_ShowsWhyServerIsUnavailable()
    {
        using var app = await StartAsync(new FakeMcpToolProvider(lastError: "找不到 MCP Server：x.dll"));

        var html = System.Net.WebUtility.HtmlDecode(await (await (await app.SignedInClientAsync()).GetAsync("/")).Content.ReadAsStringAsync());

        Assert.Contains("找不到 MCP Server：x.dll", html);
    }

    [Fact]
    public async Task Home_ShowsWhenLastUpdateFailedButOldVersionIsStillUsed()
    {
        using var app = await StartAsync();
        var client = await app.SignedInClientAsync();
        Task<HttpResponseMessage> UploadAsync(byte[] bytes) =>
            client.PostAsync("/api/documents", new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "a.md" } });
        await UploadAsync("舊版"u8.ToArray());
        app.Embedder.FailNext = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await UploadAsync("新版"u8.ToArray())).StatusCode);

        var html = System.Net.WebUtility.HtmlDecode(await (await client.GetAsync("/")).Content.ReadAsStringAsync());

        Assert.Contains("就緒", html);
        Assert.Contains("仍使用上一版", html);
    }
}
