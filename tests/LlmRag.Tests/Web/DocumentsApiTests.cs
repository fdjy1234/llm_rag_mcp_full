using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class DocumentsApiTests(PostgresFixture pg)
{
    private async Task<(TestAppFactory App, HttpClient Client)> StartAsync()
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        var app = new TestAppFactory(cs, new FakeEmbedder());
        return (app, app.CreateClient());
    }

    private static MultipartFormDataContent Upload(string fileName, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", fileName);
        return form;
    }

    private static MultipartFormDataContent Upload(string fileName, string text) => Upload(fileName, Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Post_ValidMd_Returns201AndAppearsInList()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        var response = await client.PostAsync("/api/documents", Upload("shop.md", "我們賣咖啡"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Created", body.GetProperty("outcome").GetString());
        Assert.Equal(1, body.GetProperty("chunkCount").GetInt32());
        Assert.NotNull(response.Headers.Location);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/documents");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("shop.md", list[0].GetProperty("fileName").GetString());
        Assert.Equal("Ready", list[0].GetProperty("status").GetString());
        Assert.False(list[0].TryGetProperty("content", out _));
    }

    [Fact]
    public async Task Post_TxtWithChinese_RoundTripsContent()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        var created = await (await client.PostAsync("/api/documents", Upload("星河.txt", "星河咖啡：退貨期限 23 天")))
            .Content.ReadFromJsonAsync<JsonElement>();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{created.GetProperty("documentId").GetGuid()}");

        Assert.Equal("星河咖啡：退貨期限 23 天", detail.GetProperty("content").GetString());
        Assert.Equal("星河.txt", detail.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task Post_SameFileTwice_Returns200Unchanged()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        await client.PostAsync("/api/documents", Upload("a.md", "咖啡"));

        var second = await client.PostAsync("/api/documents", Upload("a.md", "咖啡"));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("Unchanged", (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Post_WrongExtension_Returns400WithMessage()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        var response = await client.PostAsync("/api/documents", Upload("a.xlsx", "x"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(".md", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Post_FileOverTwoMbButUnderRequestLimit_Returns400()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        var bytes = new byte[2_500_000];
        Array.Fill(bytes, (byte)'a');

        var response = await client.PostAsync("/api/documents", Upload("big.txt", bytes));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("2 MB", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Post_NoFile_Returns400()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        var response = await client.PostAsync("/api/documents", new MultipartFormDataContent());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Post_EmbedderDown_Returns503WithFailedOutcome()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        app.Embedder.FailNext = true;

        var response = await client.PostAsync("/api/documents", Upload("a.md", "咖啡"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Failed", body.GetProperty("outcome").GetString());
        Assert.Contains("ollama down", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_UnknownId_Returns404()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/documents/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Delete_Existing_Returns204_ThenGet404()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        var id = (await (await client.PostAsync("/api/documents", Upload("a.md", "咖啡"))).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("documentId").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/documents/{id}")).StatusCode);
    }

    [Fact]
    public async Task Search_ReturnsHitsWithFileName()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        await client.PostAsync("/api/documents", Upload("coffee.md", "我們賣咖啡"));
        await client.PostAsync("/api/documents", Upload("refund.md", "請辦理退貨"));

        var hits = await client.GetFromJsonAsync<JsonElement>("/api/search?q=咖啡&topK=1");

        Assert.Equal(1, hits.GetArrayLength());
        Assert.Equal("coffee.md", hits[0].GetProperty("fileName").GetString());
        Assert.Contains("咖啡", hits[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Search_EmptyQuery_Returns400()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/search?q=")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/search")).StatusCode);
    }

    [Fact]
    public async Task Search_EmbedderDown_Returns503()
    {
        var (app, client) = await StartAsync();
        using var scope = app;
        await client.PostAsync("/api/documents", Upload("a.md", "咖啡"));
        app.Embedder.FailNext = true;

        var response = await client.GetAsync("/api/search?q=咖啡");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ollama down", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Startup_MarksInterruptedProcessingDocumentsAsFailed()
    {
        var (factory, cs) = await TestDb.CreateAsync(pg);
        await using (var db = factory.CreateDbContext())
        {
            db.Documents.Add(new Document { FileName = "stuck.md", ContentHash = "h", Content = "x", Status = DocumentStatus.Processing });
            await db.SaveChangesAsync();
        }

        using var app = new TestAppFactory(cs, new FakeEmbedder());
        var list = await app.CreateClient().GetFromJsonAsync<JsonElement>("/api/documents");

        Assert.Equal("Failed", list[0].GetProperty("status").GetString());
        Assert.Contains("中斷", list[0].GetProperty("error").GetString());
    }

    [Fact]
    public async Task Startup_ResumesPendingImportsInBackground()
    {
        var (factory, cs) = await TestDb.CreateAsync(pg);
        await new DocumentService(factory, new FakeEmbedder()).QueueAsync("a.md", "咖啡"u8.ToArray());

        using var app = new TestAppFactory(cs, new FakeEmbedder());
        var client = app.CreateClient();

        var status = "";
        for (var i = 0; i < 100 && status != "Ready"; i++)
        {
            await Task.Delay(100);
            status = (await client.GetFromJsonAsync<JsonElement>("/api/documents"))[0].GetProperty("status").GetString();
        }
        Assert.Equal("Ready", status);
    }

    [Fact]
    public async Task Post_Pdf_IsSearchableWithPageNumber()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        var response = await client.PostAsync("/api/documents", Upload("保險合約.pdf", Fixtures.Read("保險合約.pdf")));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var hits = await client.GetFromJsonAsync<JsonElement>("/api/search?q=" + Uri.EscapeDataString("第一審管轄法院"));
        Assert.Equal(3, hits[0].GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task Post_PdfLargerThanTextLimit_IsNotRejectedForSize()
    {
        var (app, client) = await StartAsync();
        using var scope = app;

        var response = await client.PostAsync("/api/documents", Upload("big.pdf", new byte[10_000_000]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("無法讀取", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }
}
