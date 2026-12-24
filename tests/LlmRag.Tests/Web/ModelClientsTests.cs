using System.Net;
using System.Text;
using System.Text.Json;
using LlmRag.Tests.Support;
using LlmRag.Web.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace LlmRag.Tests.Web;

public class ModelClientsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    private static readonly (string, string?)[] External = [("Llm:Provider", "openai"), ("Llm:Url", "https://llm.test/v1"), ("Llm:Model", "m1"), ("Llm:ApiKey", "secret-key")];

    [Fact]
    public void Default_IsLocalOllama_EvenWhenComposePassesEmptyValues()
    {
        var settings = LlmSettings.From(Config(("Llm:Provider", ""), ("Llm:Url", ""), ("Llm:Model", "")));

        Assert.True(settings is { IsOllama: true, Model: "qwen3:30b-a3b", IsPlaintext: false });
    }

    [Theory]
    [InlineData("openai", null, "m1", null)]
    [InlineData("openai", "https://llm.test/v1", null, null)]
    [InlineData("openai", "llm.test/v1", "m1", null)]
    [InlineData("openai", "https://llm.test/v1", "m1", "yes")]
    [InlineData("opnai", "https://llm.test/v1", "m1", null)]   // 打錯字不能默默退回 Ollama
    public void IncompleteOrWrongSettings_AreRejected(string provider, string? url, string? model, string? omit) =>
        Assert.Throws<InvalidOperationException>(() =>
            LlmSettings.From(Config(("Llm:Provider", provider), ("Llm:Url", url), ("Llm:Model", model), ("Llm:OmitTemperature", omit))));

    [Fact]
    public void ToString_NeverContainsApiKey() => Assert.DoesNotContain("secret-key", LlmSettings.From(Config(External)).ToString());

    [Fact]
    public void PlainHttp_IsFlaggedOnlyWhenItLeavesTheMachine()
    {
        bool Plain(string url) => LlmSettings.From(Config(("Llm:Provider", "openai"), ("Llm:Url", url), ("Llm:Model", "m"))).IsPlaintext;

        Assert.True(Plain("http://llm.internal/v1"));
        Assert.False(Plain("http://localhost:8000/v1"));
        Assert.False(Plain("https://llm.internal/v1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAiCompatible_SendsKeyModelAndSchema_AndStreamsAnswer(bool omitTemperature)
    {
        string? key = null, body = null, path = null;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.Run(async context =>
        {
            (key, path) = (context.Request.Headers.Authorization, context.Request.Path);
            body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            context.Response.ContentType = "text/event-stream";
            foreach (var part in new[] { "你", "好" })
                await context.Response.WriteAsync($$$"""data: {"id":"1","object":"chat.completion.chunk","created":1,"model":"m1-2026","choices":[{"index":0,"delta":{"role":"assistant","content":"{{{part}}}"}}]}""" + "\n\n");
            await context.Response.WriteAsync("data: [DONE]\n\n", Encoding.UTF8);
        });
        await server.StartAsync();
        var url = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var chat = ModelClients.CreateChat(new LlmSettings(false, new Uri(url + "/v1"), "m1", "secret-key", omitTemperature));

        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        var updates = await chat.GetStreamingResponseAsync("嗨", new ChatOptions { Temperature = 0, ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, "advice") }).ToListAsync();

        Assert.Equal("你好", string.Concat(updates.Select(u => u.Text)));
        Assert.Contains(updates, u => u.ModelId == "m1-2026");
        Assert.Equal(("Bearer secret-key", "/v1/chat/completions"), (key, path));
        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal("m1", json.GetProperty("model").GetString());
        Assert.Equal("json_schema", json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal(!omitTemperature, json.TryGetProperty("temperature", out _));
        Assert.Equal("127.0.0.1", ((ChatClientMetadata)chat.GetService(typeof(ChatClientMetadata))!).ProviderUri!.Host);
    }

    private sealed class Stub(HttpStatusCode llm) : HttpMessageHandler
    {
        public string? Key;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "llm.test") return Task.FromResult(FakeHttpFactory.Json("""{"models":[{"name":"bge-m3:latest"}]}"""));
            Key = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(llm));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.NotFound, false)]   // 有些閘道沒有列出模型的端點
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    public async Task Status_ExternalModel_ChecksItAndOnlyNeedsEmbeddingFromOllama(HttpStatusCode code, bool error)
    {
        var (config, stub) = (Config(External), new Stub(code));

        var status = await new SystemStatusService(config, LlmSettings.From(config), new FakeMcpToolProvider(), stub).CheckAsync();

        Assert.Equal(error, status.LlmError is not null);
        Assert.Equal("Bearer secret-key", stub.Key);
        Assert.Empty(status.MissingModels);
    }
}
