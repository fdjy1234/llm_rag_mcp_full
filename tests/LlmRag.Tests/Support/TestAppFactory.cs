using System.Text.RegularExpressions;
using LlmRag.Core;
using LlmRag.Core.Data;
using LlmRag.Web.Accounts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace LlmRag.Tests.Support;

/// <summary>啟動真正的 Web 應用，但把資料庫指到測試容器、embedding 換成假的。</summary>
public sealed class TestAppFactory(string connectionString, FakeEmbedder embedder, Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<Program>
{
    public FakeEmbedder Embedder { get; } = embedder;

    public const string ApiKey = "test-key";
    public const string Password = "correct horse battery";

    /// <summary>測試用的 client 預設帶 API 金鑰；網頁仍要另外登入。</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
    }

    /// <summary>建立擁有指定角色的帳號，並經由真正的登入表單登入。</summary>
    public async Task<HttpClient> SignedInClientAsync(UserRoles roles = UserService.AllRoles, string login = "user")
    {
        await AddUserAsync(roles, login);
        var client = CreateClient();
        var response = await PostFormAsync(client, "/login", "login", new() { ["Login"] = login, ["Password"] = Password });
        Assert.DoesNotContain("name=\"Password\"", await response.Content.ReadAsStringAsync());
        return client;
    }

    public async Task<AppUser> AddUserAsync(UserRoles roles, string login)
    {
        var users = Services.GetRequiredService<UserService>();
        var admin = new Actor("系統", "test");
        if (!await users.AnyAsync()) await users.SetupAsync("first-admin", "第一位", Password);
        var temporary = await users.CreateAsync(login, "測試人員", roles, admin);
        return await users.ChangePasswordAsync((await users.ListAsync()).Single(u => u.Login == login).Id, temporary, Password);
    }

    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, string handler, Dictionary<string, string> fields)
    {
        var html = await client.GetStringAsync(url);
        fields["__RequestVerificationToken"] = Regex.Match(html, "__RequestVerificationToken\" value=\"([^\"]+)").Groups[1].Value;
        fields["_handler"] = handler;
        return await client.PostAsync(url, new FormUrlEncodedContent(fields));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", connectionString);
        builder.UseSetting("DOCUMENTS_API_KEY", ApiKey);
        builder.UseSetting("Ollama:Url", "http://127.0.0.1:1");   // 測試不要碰到真的 Ollama
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(Embedder);
            configure?.Invoke(services);
        });
    }
}
