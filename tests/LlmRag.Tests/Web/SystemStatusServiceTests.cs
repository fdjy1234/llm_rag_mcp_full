using System.Net;
using LlmRag.Tests.Support;
using LlmRag.Web.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace LlmRag.Tests.Web;

public class SystemStatusServiceTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static IConfiguration Config(string url = "http://ollama.test") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ollama:Url"] = url, ["Ollama:ChatModel"] = "qwen3:30b-a3b", ["Ollama:EmbeddingModel"] = "bge-m3",
        }).Build();

    private static StubHandler Tags(params string[] models) => new(r =>
        FakeHttpFactory.Json($$"""{"models":[{{string.Join(',', models.Select(m => $$"""{"name":"{{m}}"}"""))}}]}"""));

    [Fact]
    public async Task Status_AllModelsInstalled_ReportsUpWithNothingMissing()
    {
        var service = new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider(), Tags("qwen3:30b-a3b", "bge-m3:latest"));

        var status = await service.CheckAsync();

        Assert.True(status.OllamaUp);
        Assert.Empty(status.MissingModels);
        Assert.Null(status.OllamaError);
    }

    [Fact]
    public async Task Status_ModelsMissing_ListsThemWithPullHint()
    {
        var service = new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider(), Tags("llama3:8b"));

        var status = await service.CheckAsync();

        Assert.True(status.OllamaUp);
        Assert.Equal(["qwen3:30b-a3b", "bge-m3"], status.MissingModels);
    }

    [Fact]
    public async Task Status_ModelWithoutTagMatchesAnyInstalledTag()
    {
        var service = new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider(), Tags("qwen3:30b-a3b", "bge-m3:567m"));

        Assert.Empty((await service.CheckAsync()).MissingModels);
    }

    [Fact]
    public async Task Status_OllamaUnreachable_ReportsDownWithError()
    {
        var service = new SystemStatusService(Config("http://127.0.0.1:1"), LlmSettings.From(Config("http://127.0.0.1:1")), new FakeMcpToolProvider());

        var status = await service.CheckAsync();

        Assert.False(status.OllamaUp);
        Assert.NotNull(status.OllamaError);
    }

    [Fact]
    public async Task Status_OllamaReturnsError_ReportsDown()
    {
        var service = new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider(),
            new StubHandler(_ => FakeHttpFactory.Status(HttpStatusCode.InternalServerError)));

        var status = await service.CheckAsync();

        Assert.False(status.OllamaUp);
        Assert.Contains("500", status.OllamaError);
    }

    [Fact]
    public async Task Status_CountsMcpTools_AndReportsMcpError()
    {
        var tools = new AITool[] { AIFunctionFactory.Create(() => "x", "a"), AIFunctionFactory.Create(() => "y", "b") };
        var ok = await new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider(tools), Tags()).CheckAsync();
        var bad = await new SystemStatusService(Config(), LlmSettings.From(Config()), new FakeMcpToolProvider([], lastError: "找不到 MCP Server"), Tags()).CheckAsync();

        Assert.Equal(2, ok.McpToolCount);
        Assert.Null(ok.McpError);
        Assert.Equal(0, bad.McpToolCount);
        Assert.Equal("找不到 MCP Server", bad.McpError);
    }
}
