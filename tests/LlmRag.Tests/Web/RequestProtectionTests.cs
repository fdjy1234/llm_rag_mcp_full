using System.Net;
using System.Text.RegularExpressions;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Web;

/// <summary>別的網站不能透過使用者的瀏覽器操作本機的知識庫（跨站請求、DNS rebinding）；API 一律檢查金鑰。</summary>
[Collection("postgres")]
public class RequestProtectionTests(PostgresFixture pg)
{
    private async Task<WebApplicationFactory<Program>> StartAsync(string? apiKey = null)
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        return new TestAppFactory(cs, new FakeEmbedder(), services =>
        {
            services.RemoveAll<IMcpToolProvider>();
            services.AddSingleton<IMcpToolProvider>(new FakeMcpToolProvider());
        }).WithWebHostBuilder(b => b.UseSetting("DOCUMENTS_API_KEY", apiKey ?? TestAppFactory.ApiKey));
    }

    private static HttpRequestMessage Upload(params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/documents")
        {
            Content = new MultipartFormDataContent { { new ByteArrayContent("咖啡"u8.ToArray()), "file", "a.md" } },
        };
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        return request;
    }

    private static HttpRequestMessage Get(string path, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        return request;
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:3000")]   // 同一台機器上的另一個網站也是不同來源
    [InlineData("null")]
    public async Task Upload_FromOtherOrigin_IsRejectedAndNothingIsStored(string origin)
    {
        using var app = await StartAsync();
        var client = app.CreateClient();

        var response = await client.SendAsync(Upload(("Origin", origin)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("[]", await client.GetStringAsync("/api/documents"));
    }

    [Fact]
    public async Task Upload_FromSameOrigin_IsAccepted()
    {
        using var app = await StartAsync();

        var response = await app.CreateClient().SendAsync(Upload(("Origin", "http://localhost"), ("Sec-Fetch-Site", "same-origin")));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task BlazorConnection_FromOtherOrigin_IsRejected()
    {
        using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1");
        request.Headers.Add("Origin", "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, (await app.CreateClient().SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task ApiGet_EmbeddedByOtherSite_IsRejected(string fetchSite)
    {
        using var app = await StartAsync();

        // <img>、no-cors fetch 等 GET 不會帶 Origin，但瀏覽器會標示 Sec-Fetch-Site
        var response = await app.CreateClient().SendAsync(Get("/api/search?q=x", ("Sec-Fetch-Site", fetchSite)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Home_OpenedFromLinkOnOtherSite_StillWorks()
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().SendAsync(Get("/", ("Sec-Fetch-Site", "cross-site")))).StatusCode);
    }

    [Fact]
    public async Task UnknownHost_IsRejected()
    {
        using var app = await StartAsync();

        // DNS rebinding：惡意網域改指向 127.0.0.1，瀏覽器送來的 Host 仍是惡意網域
        Assert.Equal(HttpStatusCode.BadRequest, (await app.CreateClient().SendAsync(Get("/api/documents", ("Host", "evil.example:8080")))).StatusCode);
    }

    [Theory]
    [InlineData("localhost:8080")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("[::1]:8080")]
    public async Task LoopbackHosts_AreAccepted(string host)
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().SendAsync(Get("/api/documents", ("Host", host)))).StatusCode);
    }

    [Fact]
    public async Task Home_OnlyAllowsScriptsFromSelfOrWithNonce()
    {
        using var app = await StartAsync();

        var response = await app.CreateClient().GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        var policy = string.Join("; ", response.Headers.GetValues("Content-Security-Policy"));
        var scripts = Regex.Match(policy, "script-src ([^;]*)").Groups[1].Value;
        Assert.Contains("'self'", scripts);
        Assert.DoesNotContain("unsafe", scripts);
        // Blazor 的 import map 是行內腳本，nonce 必須和標頭一致，否則瀏覽器會擋掉它
        var nonce = Regex.Match(scripts, "'nonce-([^']+)'").Groups[1].Value;
        Assert.NotEmpty(nonce);
        var importMap = Regex.Match(html, "<script[^>]*importmap[^>]*>").Value;
        Assert.Contains($"nonce=\"{nonce}\"", WebUtility.HtmlDecode(importMap));
    }

    [Fact]
    public async Task ApiKeyConfigured_RequestWithoutOrWithWrongKey_Returns401()
    {
        using var app = await StartAsync("s3cret-測試");
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/documents"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/documents", ("X-Api-Key", "wrong")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Upload())).StatusCode);
    }

    [Fact]
    public async Task ApiKeyConfigured_CorrectKeyWorks_AndPagesNeedNoKey()
    {
        using var app = await StartAsync("s3cret");
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/api/documents", ("X-Api-Key", "s3cret")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task ApiKeyNotConfigured_ApiIsClosedInsteadOfOpen()
    {
        using var app = await StartAsync("");

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().SendAsync(Get("/api/documents"))).StatusCode);
    }
}
