using System.Net;
using LlmRag.McpServer.Tools;
using LlmRag.Tests.Support;

namespace LlmRag.Tests.McpServer;

public class DocumentToolsTests
{
    private static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static DocumentTools ToolsFor(Func<HttpRequestMessage, HttpResponseMessage> respond, FakeHttpFactory? factory = null) =>
        new((factory ?? new FakeHttpFactory()).On("documents", respond));

    [Fact]
    public async Task ListDocuments_FormatsLines()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json($$"""
            [{"id":"{{Id}}","fileName":"退貨.md","status":"Ready","chunkCount":2,"createdAt":"2026-12-15T00:00:00Z","error":null},
             {"id":"{{Guid.Empty}}","fileName":"壞.md","status":"Failed","chunkCount":0,"createdAt":"2026-12-15T00:00:00Z","error":"ollama down"}]
            """));

        var text = await tools.ListDocumentsAsync();

        Assert.Contains($"{Id} | 退貨.md | Ready | 2 段", text);
        Assert.Contains("壞.md | Failed", text);
    }

    [Fact]
    public async Task ListDocuments_Empty_SaysSo()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json("[]"));

        Assert.Contains("沒有任何文件", await tools.ListDocumentsAsync());
    }

    [Fact]
    public async Task ListDocuments_ApiDown_ReturnsError()
    {
        var tools = ToolsFor(_ => throw new HttpRequestException("refused"));

        Assert.StartsWith("錯誤：", await tools.ListDocumentsAsync());
    }

    [Fact]
    public async Task ReadDocument_BadGuid_ReturnsError_WithoutCallingApi()
    {
        var factory = new FakeHttpFactory();
        var tools = ToolsFor(_ => FakeHttpFactory.Json("{}"), factory);

        var text = await tools.ReadDocumentAsync("not-a-guid");

        Assert.Equal("錯誤：id 格式不正確", text);
        Assert.Empty(factory.Requests);
    }

    [Fact]
    public async Task ReadDocument_NotFound_ReturnsError()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Status(HttpStatusCode.NotFound));

        var text = await tools.ReadDocumentAsync(Id.ToString());

        Assert.StartsWith("錯誤：", text);
        Assert.Contains("找不到", text);
    }

    [Fact]
    public async Task ReadDocument_ReturnsContent_AndRequestsRightUrl()
    {
        var factory = new FakeHttpFactory();
        var tools = ToolsFor(_ => FakeHttpFactory.Json($$"""
            {"id":"{{Id}}","fileName":"a.md","status":"Ready","chunkCount":1,"createdAt":"2026-12-15T00:00:00Z","error":null,"content":"退貨期限 23 天"}
            """), factory);

        var text = await tools.ReadDocumentAsync(Id.ToString());

        Assert.Contains("a.md", text);
        Assert.Contains("退貨期限 23 天", text);
        Assert.Equal($"/api/documents/{Id}", factory.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ReadDocument_LongContent_IsTruncated()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json($$"""
            {"id":"{{Id}}","fileName":"big.md","status":"Ready","chunkCount":1,"createdAt":"2026-12-15T00:00:00Z","error":null,"content":"{{new string('字', 20000)}}"}
            """));

        var text = await tools.ReadDocumentAsync(Id.ToString());

        Assert.Contains("截斷", text);
        Assert.True(text.Length < 9000);
    }

    [Fact]
    public async Task SearchDocuments_FormatsHitsWithSource_AndEscapesQuery()
    {
        var factory = new FakeHttpFactory();
        var tools = ToolsFor(_ => FakeHttpFactory.Json($$"""
            [{"documentId":"{{Id}}","fileName":"退貨.md","chunkIndex":1,"text":"未拆封商品 23 天內可退貨","score":0.0328}]
            """), factory);

        var text = await tools.SearchDocumentsAsync("退貨 & 期限");

        Assert.Contains("退貨.md", text);
        Assert.Contains("未拆封商品 23 天內可退貨", text);
        var url = factory.Requests.Single().RequestUri!;
        Assert.Equal("/api/search", url.AbsolutePath);
        Assert.Contains("q=" + Uri.EscapeDataString("退貨 & 期限"), url.Query);
    }

    [Fact]
    public async Task SearchDocuments_NoHits_SaysSo()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json("[]"));

        Assert.Contains("沒有找到", await tools.SearchDocumentsAsync("x"));
    }

    [Fact]
    public async Task SearchDocuments_BlankQuery_ReturnsError()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json("[]"));

        Assert.StartsWith("錯誤：", await tools.SearchDocumentsAsync("  "));
    }

    [Fact]
    public async Task SearchDocuments_WithPage_CitesPageInsteadOfChunk()
    {
        var tools = ToolsFor(_ => FakeHttpFactory.Json($$"""[{"documentId":"{{Id}}","fileName":"合約.pdf","chunkIndex":4,"text":"內容","score":0.03,"page":2}]"""));

        Assert.Contains("合約.pdf｜第 2 頁", await tools.SearchDocumentsAsync("管轄"));
    }
}
