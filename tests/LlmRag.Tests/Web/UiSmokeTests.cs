using System.Net;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class UiSmokeTests(PostgresFixture pg)
{
    private async Task<TestAppFactory> StartAsync()
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        return new TestAppFactory(cs, new FakeEmbedder(), services =>
        {
            // 不要真的啟動 MCP 子行程
            services.RemoveAll<IMcpToolProvider>();
            services.AddSingleton<IMcpToolProvider>(new FakeMcpToolProvider());
        });
    }

    [Fact]
    public async Task Home_RendersLibraryAndChat()
    {
        using var app = await StartAsync();

        var response = await app.CreateClient().GetAsync("/");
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
        var client = app.CreateClient();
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

        Assert.Equal(HttpStatusCode.NotFound, (await app.CreateClient().GetAsync("/no-such-page")).StatusCode);
    }

    [Fact]
    public async Task UnknownApiPath_Returns404WithoutHtmlPage()
    {
        using var app = await StartAsync();

        var response = await app.CreateClient().GetAsync("/api/no-such-endpoint");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("<html", await response.Content.ReadAsStringAsync());
    }
}
