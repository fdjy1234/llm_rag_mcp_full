using System.Net;
using System.Text.RegularExpressions;
using LlmRag.Tests.Support;

namespace LlmRag.Tests.Web;

/// <summary>別的網站不能透過使用者的瀏覽器操作本系統（跨站請求、DNS rebinding）。</summary>
[Collection("postgres")]
public class RequestProtectionTests(PostgresFixture pg)
{
    private async Task<TestAppFactory> StartAsync() => new((await TestDb.CreateAsync(pg)).ConnectionString, new FakeEmbedder());

    private static HttpRequestMessage Request(HttpMethod method, string path, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        return request;
    }

    [Theory]
    [InlineData("/logout", "https://evil.example")]
    [InlineData("/logout", "http://localhost:3000")]   // 同一台機器上的另一個網站也是不同來源
    [InlineData("/logout", "null")]
    [InlineData("/_blazor/negotiate?negotiateVersion=1", "https://evil.example")]
    public async Task Post_FromOtherOrigin_IsRejected(string path, string origin)
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await app.CreateClient().SendAsync(Request(HttpMethod.Post, path, ("Origin", origin)))).StatusCode);
    }

    [Fact]
    public async Task Post_FromSameOrigin_IsNotRejectedByOriginCheck()
    {
        using var app = await StartAsync();

        Assert.NotEqual(HttpStatusCode.Forbidden, (await app.CreateClient().SendAsync(
            Request(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", ("Origin", "http://localhost")))).StatusCode);
    }

    [Fact]
    public async Task Case_OpenedFromLinkOnOtherSite_StillWorks()
    {
        using var app = await StartAsync();

        var response = await (await app.SignedInClientAsync()).SendAsync(Request(HttpMethod.Get, "/cases/CLM-2026-0001", ("Sec-Fetch-Site", "cross-site")));

        Assert.Equal((HttpStatusCode.OK, "/cases/CLM-2026-0001"), (response.StatusCode, response.RequestMessage!.RequestUri!.AbsolutePath));
    }

    [Theory]
    [InlineData("evil.example:8080", HttpStatusCode.BadRequest)]   // DNS rebinding：惡意網域改指向 127.0.0.1，Host 仍是惡意網域
    [InlineData("localhost:8080", HttpStatusCode.OK)]
    [InlineData("127.0.0.1:8080", HttpStatusCode.OK)]
    [InlineData("[::1]:8080", HttpStatusCode.OK)]
    public async Task OnlyKnownHosts_AreAccepted(string host, HttpStatusCode expected)
    {
        using var app = await StartAsync();

        Assert.Equal(expected, (await app.CreateClient().SendAsync(Request(HttpMethod.Get, "/setup", ("Host", host)))).StatusCode);
    }

    [Fact]
    public async Task Pages_OnlyAllowScriptsFromSelfOrWithNonce()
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
}
