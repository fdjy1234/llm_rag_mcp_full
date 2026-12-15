using System.Net;
using LlmRag.McpServer.Remote;
using LlmRag.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace LlmRag.Tests.McpServer;

public class RemoteApiClientTests
{
    private record Sample(string Name, int Count);

    private static RemoteApiClient ClientFor(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new FakeHttpFactory().On("x", respond).CreateClient("x"));

    [Fact]
    public async Task GetJson_Success_ReturnsValue()
    {
        var client = ClientFor(_ => FakeHttpFactory.Json("""{"name":"咖啡","count":3}"""));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Null(result.Error);
        Assert.Equal(new Sample("咖啡", 3), result.Value);
    }

    [Fact]
    public async Task GetJson_404_ReturnsErrorWithStatus()
    {
        var client = ClientFor(_ => FakeHttpFactory.Status(HttpStatusCode.NotFound));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Null(result.Value);
        Assert.Contains("404", result.Error);
        Assert.Equal(404, result.StatusCode);
    }

    [Fact]
    public async Task GetJson_ServerError_ReturnsErrorWithStatus()
    {
        var client = ClientFor(_ => FakeHttpFactory.Status(HttpStatusCode.InternalServerError));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Contains("500", result.Error);
    }

    [Fact]
    public async Task GetJson_Timeout_ReturnsError()
    {
        // HttpClient 逾時時會丟 TaskCanceledException（內部是 TimeoutException）
        var client = ClientFor(_ => throw new TaskCanceledException("timeout", new TimeoutException()));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Contains("逾時", result.Error);
    }

    [Fact]
    public async Task GetJson_CallerCancels_StillThrows()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var client = ClientFor(_ => throw new OperationCanceledException(cts.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetJsonAsync<Sample>("/api/x", cts.Token));
    }

    [Fact]
    public async Task GetJson_ConnectionFailure_ReturnsError()
    {
        var client = ClientFor(_ => throw new HttpRequestException("connection refused"));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Contains("無法連線", result.Error);
        Assert.Contains("connection refused", result.Error);
    }

    [Theory]
    [InlineData("<html>not json</html>")]
    [InlineData("")]
    [InlineData("null")]
    public async Task GetJson_InvalidOrEmptyJson_ReturnsError(string body)
    {
        var client = ClientFor(_ => FakeHttpFactory.Json(body));

        var result = await client.GetJsonAsync<Sample>("/api/x");

        Assert.Null(result.Value);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void AddRemoteApi_ConfiguresBaseAddressAndApiKey()
    {
        var services = new ServiceCollection();
        services.AddRemoteApi("documents", new RemoteApiOptions("http://docs.test:8080", ApiKey: "secret", TimeoutSeconds: 7));

        using var provider = services.BuildServiceProvider();
        var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("documents");

        Assert.Equal(new Uri("http://docs.test:8080"), http.BaseAddress);
        // 逾時由標準重試/逾時處理器接管（HttpClient.Timeout 會被設成無限），這裡不檢查它
        Assert.Equal("secret", http.DefaultRequestHeaders.GetValues("X-Api-Key").Single());
    }

    [Fact]
    public void AddRemoteApi_WithoutApiKey_AddsNoHeader()
    {
        var services = new ServiceCollection();
        services.AddRemoteApi("weather", new RemoteApiOptions("https://api.open-meteo.com"));

        using var provider = services.BuildServiceProvider();
        var http = provider.GetRequiredService<IHttpClientFactory>().CreateClient("weather");

        Assert.False(http.DefaultRequestHeaders.Contains("X-Api-Key"));
    }
}
