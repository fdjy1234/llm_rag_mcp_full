using System.Net;
using LlmRag.Core;
using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using LlmRag.Web.Accounts;
using LlmRag.Web.Chat;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class AccountTests(PostgresFixture pg)
{
    private const string Password = TestAppFactory.Password;
    private static readonly Actor Admin = new("管理員", "admin");

    private async Task<TestAppFactory> StartAsync()
    {
        var (_, cs) = await TestDb.CreateAsync(pg);
        return new TestAppFactory(cs, new FakeEmbedder());
    }

    private async Task<(UserService Users, TestDbFactory Factory)> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        return (new UserService(factory), factory);
    }

    private static HttpClient NoRedirect(TestAppFactory app) => app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Theory]
    [InlineData("/")]
    [InlineData("/ask")]
    [InlineData("/cases")]
    [InlineData("/cases/CLM-2026-0001")]
    [InlineData("/clauses")]
    [InlineData("/audit")]
    [InlineData("/stats")]
    [InlineData("/events")]
    [InlineData("/accounts")]
    [InlineData("/account/password")]
    [InlineData("/audit/export.csv")]
    [InlineData("/audit/training.jsonl")]
    [InlineData("/clauses/01a2a938-3373-7e58-a373-de6f55dc3bf5/file")]
    [InlineData("/no-such-page")]
    public async Task Everything_RequiresLogin(string url)
    {
        using var app = await StartAsync();

        var response = await NoRedirect(app).GetAsync(url);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/login", response.Headers.Location!.ToString());
    }

    /// <summary>核保理賠系統用這種連結開啟案件（見 docs/case-api.md）。編號可能有斜線、空白或中文。</summary>
    [Theory]
    [InlineData("CLM-2026-0001", "路口碰撞")]
    [InlineData("A/1 甲?b", "找不到案件 A/1 甲?b")]
    public async Task CaseLink_AfterSignIn_OpensTheSameCase(string caseNo, string expected)
    {
        using var app = await StartAsync();
        await app.AddUserAsync(UserRoles.Handler, "wang");
        var client = app.CreateClient();
        var link = $"/cases/{Uri.EscapeDataString(caseNo)}";

        var login = (await client.GetAsync(link)).RequestMessage!.RequestUri!;
        Assert.Equal("/login", login.AbsolutePath);
        var opened = await TestAppFactory.PostFormAsync(client, login.PathAndQuery, "login", new() { ["Login"] = "wang", ["Password"] = Password });

        Assert.Equal((HttpStatusCode.OK, "/cases/" + caseNo), (opened.StatusCode, Uri.UnescapeDataString(opened.RequestMessage!.RequestUri!.PathAndQuery)));
        Assert.Contains(expected, WebUtility.HtmlDecode(await opened.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task CaseLink_WithoutACaseRole_IsForbidden()
    {
        using var app = await StartAsync();

        var html = WebUtility.HtmlDecode(await (await app.SignedInClientAsync(UserRoles.ClauseManager)).GetStringAsync("/cases/CLM-2026-0001"));

        Assert.DoesNotContain("路口碰撞", html);
    }

    [Fact]
    public async Task LiveConnection_RequiresLogin()
    {
        using var app = await StartAsync();

        Assert.Equal(HttpStatusCode.Redirect, (await NoRedirect(app).PostAsync("/_blazor/negotiate?negotiateVersion=1", null)).StatusCode);
    }

    [Theory]
    [InlineData(UserRoles.Handler, "/cases", "/clauses")]
    [InlineData(UserRoles.Supervisor, "/cases", "/audit", "/audit/export.csv", "/audit/training.jsonl", "/stats", "/clauses")]
    [InlineData(UserRoles.Auditor, "/audit", "/audit/export.csv", "/audit/training.jsonl", "/stats", "/events", "/clauses")]
    [InlineData(UserRoles.ClauseManager, "/clauses")]
    [InlineData(UserRoles.Admin, "/accounts", "/events", "/clauses")]
    public async Task EachRole_OpensOnlyItsPages(UserRoles role, params string[] allowed)
    {
        using var app = await StartAsync();
        var client = await app.SignedInClientAsync(role);

        foreach (var url in new[] { "/cases", "/audit", "/audit/export.csv", "/audit/training.jsonl", "/stats", "/events", "/accounts", "/clauses" })
        {
            var response = await client.GetAsync(url);
            Assert.True(allowed.Contains(url) == (response.RequestMessage!.RequestUri!.AbsolutePath == url), $"{role} {url}");
        }
        Assert.Equal(role == UserRoles.ClauseManager, WebUtility.HtmlDecode(await client.GetStringAsync("/clauses")).Contains("載入虛構範例"));
    }

    [Fact]
    public async Task FirstVisit_CreatesAccountOnce_AndTakesOverOldConversations()
    {
        using var app = await StartAsync();
        var factory = app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Conversations.Add(new Conversation { Title = "舊對話" });
            await db.SaveChangesAsync();
        }
        var client = app.CreateClient();
        Assert.Contains("建立第一個帳號", WebUtility.HtmlDecode(await client.GetStringAsync("/")));

        await TestAppFactory.PostFormAsync(client, "/setup", "setup",
            new() { ["Login"] = "Wang", ["DisplayName"] = "王大明", ["Password"] = Password, ["Repeat"] = Password });

        Assert.Contains("王大明", WebUtility.HtmlDecode(await client.GetStringAsync("/")));
        await using (var db = await factory.CreateDbContextAsync())
            Assert.Equal((await db.Users.SingleAsync()).Id, (await db.Conversations.SingleAsync()).OwnerId);
        Assert.Equal("/login", (await app.CreateClient().GetAsync("/setup")).RequestMessage!.RequestUri!.AbsolutePath);
        await Assert.ThrowsAsync<AccountException>(() => app.Services.GetRequiredService<UserService>().SetupAsync("evil", "x", Password));
    }

    [Fact]
    public async Task LoginForm_WithoutAntiforgeryToken_IsRejected()
    {
        using var app = await StartAsync();
        await app.AddUserAsync(UserRoles.Handler, "wang");

        var response = await app.CreateClient().PostAsync("/login",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["_handler"] = "login", ["Login"] = "wang", ["Password"] = Password }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/cases", "/cases")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("/\t/evil.example", "/")]
    [InlineData(null, "/")]
    public void ReturnUrl_StaysOnThisSite(string? returnUrl, string expected) => Assert.Equal(expected, SignIn.LocalPath(returnUrl));

    [Fact]
    public async Task DisabledAccount_LosesAccessImmediately_AndRoleChangesApply()
    {
        using var app = await StartAsync();
        var client = await app.SignedInClientAsync(UserRoles.Handler, "wang");
        var users = app.Services.GetRequiredService<UserService>();
        var id = (await users.ListAsync()).Single(u => u.Login == "wang").Id;

        await users.UpdateAsync(id, "王", UserRoles.Auditor, disabled: false, Admin);
        Assert.Equal("/forbidden", (await client.GetAsync("/cases")).RequestMessage!.RequestUri!.AbsolutePath);
        Assert.Equal("/audit", (await client.GetAsync("/audit")).RequestMessage!.RequestUri!.AbsolutePath);

        await users.UpdateAsync(id, "王", UserRoles.Auditor, disabled: true, Admin);
        Assert.Equal("/login", (await client.GetAsync("/audit")).RequestMessage!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task TemporaryPassword_MustBeChangedBeforeAnythingElse()
    {
        using var app = await StartAsync();
        var users = app.Services.GetRequiredService<UserService>();
        await users.SetupAsync("admin", "管理員", Password);
        var temporary = await users.CreateAsync("wang", "王", UserRoles.Supervisor, Admin);
        var client = app.CreateClient();

        await TestAppFactory.PostFormAsync(client, "/login", "login", new() { ["Login"] = "WANG", ["Password"] = temporary });

        Assert.Equal("/account/password", (await client.GetAsync("/audit/export.csv")).RequestMessage!.RequestUri!.AbsolutePath);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", null)).StatusCode);
        await TestAppFactory.PostFormAsync(client, "/account/password", "password",
            new() { ["Current"] = temporary, ["Password"] = "another long password", ["Repeat"] = "another long password" });
        Assert.Equal("/audit", (await client.GetAsync("/audit")).RequestMessage!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Logout_EndsSession()
    {
        using var app = await StartAsync();
        var client = await app.SignedInClientAsync();

        var html = await client.GetStringAsync("/account/password");
        var token = System.Text.RegularExpressions.Regex.Match(html, "__RequestVerificationToken\" value=\"([^\"]+)").Groups[1].Value;
        await client.PostAsync("/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));

        Assert.Equal("/login", (await client.GetAsync("/")).RequestMessage!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task WrongPassword_LocksAfterFiveTries_ResetUnlocks()
    {
        var (users, factory) = await CreateAsync();
        var user = await users.SetupAsync("wang", "王", Password);
        for (var i = 0; i < 5; i++) await Assert.ThrowsAsync<AccountException>(() => users.SignInAsync("wang", "wrong"));

        await Assert.ThrowsAsync<AccountException>(() => users.SignInAsync("wang", Password));

        var temporary = await users.ResetPasswordAsync(user.Id, Admin);
        Assert.True((await users.SignInAsync("wang", temporary)).MustChangePassword);
        await using var db = factory.CreateDbContext();
        Assert.Equal(["建立第一個帳號", "帳號鎖定", "重設密碼", "登入"], await db.SystemEvents.OrderBy(e => e.CreatedAt).Select(e => e.Action).ToListAsync());
    }

    [Fact]
    public async Task UnknownAccountAndWrongPassword_GiveSameMessage()
    {
        var (users, _) = await CreateAsync();
        await users.SetupAsync("wang", "王", Password);

        var unknown = await Assert.ThrowsAsync<AccountException>(() => users.SignInAsync("nobody", "x"));
        var wrong = await Assert.ThrowsAsync<AccountException>(() => users.SignInAsync("wang", "x"));

        Assert.Equal(unknown.Message, wrong.Message);
    }

    [Fact]
    public async Task LastAdmin_CannotBeDisabledOrDemoted_EvenConcurrently()
    {
        var (users, _) = await CreateAsync();
        var first = await users.SetupAsync("one", "一", Password);
        await Assert.ThrowsAsync<AccountException>(() => users.UpdateAsync(first.Id, "一", UserRoles.Handler, false, Admin));
        await Assert.ThrowsAsync<AccountException>(() => users.UpdateAsync(first.Id, "一", UserRoles.Admin, true, Admin));

        await users.CreateAsync("two", "二", UserRoles.Admin, Admin);
        var all = await users.ListAsync();
        await Task.WhenAll(all.Select(async u =>
        {
            try { await users.UpdateAsync(u.Id, u.DisplayName, u.Roles, true, Admin); } catch (AccountException) { }
        }));

        Assert.Single(await users.ListAsync(), u => !u.Disabled);
    }

    [Theory]
    [InlineData("a", "王", UserRoles.Handler)]
    [InlineData("有中文", "王", UserRoles.Handler)]
    [InlineData("wang", " ", UserRoles.Handler)]
    [InlineData("wang", "王", UserRoles.None)]
    [InlineData("ADMIN", "王", UserRoles.Handler)]   // 大小寫不同仍視為同一個帳號
    public async Task InvalidOrDuplicateAccount_IsRejected(string login, string name, UserRoles roles)
    {
        var (users, _) = await CreateAsync();
        await users.SetupAsync("admin", "管理員", Password);

        await Assert.ThrowsAsync<AccountException>(() => users.CreateAsync(login, name, roles, Admin));
    }

    [Fact]
    public async Task Conversations_AreVisibleOnlyToOwner()
    {
        var (_, factory) = await CreateAsync();
        var store = new ConversationStore(factory);
        var (me, other) = (Guid.NewGuid(), Guid.NewGuid());
        var mine = await store.CreateAsync(me);
        await store.CreateAsync(other);

        Assert.Equal(mine, Assert.Single(await store.ListAsync(me)).Id);
    }
}
