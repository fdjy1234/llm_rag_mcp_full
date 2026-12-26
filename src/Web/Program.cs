using LlmRag.Core.Advice;
using LlmRag.Core.Cases;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Web.Accounts;
using LlmRag.Web.Api;
using LlmRag.Web.Chat;
using LlmRag.Web.Components;
using LlmRag.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;

if (args is ["migrate"]) return await DatabaseInitializer.MigrateAsync();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass = MudBlazor.Defaults.Classes.Position.BottomRight;
    config.SnackbarConfiguration.VisibleStateDuration = 4000;
});

// 資料庫：連線字串在「第一次使用時」才讀取，讓測試與 Docker 的環境變數都能覆寫
builder.Services.AddDbContextFactory<AppDbContext>((sp, options) =>
    options.UseLlmRagPostgres(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default")
        ?? throw new InvalidOperationException("缺少連線字串 ConnectionStrings:Default")));

builder.Services.AddAccounts();
builder.Services.AddModels();
builder.Services.AddScoped<DocumentService>();
builder.Services.AddScoped<SearchService>();
builder.Services.AddScoped<ClauseService>();
builder.Services.AddCaseSource();
builder.Services.AddScoped<AdviceService>();
builder.Services.AddScoped<AdviceStatsService>();
builder.Services.AddSingleton<PersonalDataRetention>();
builder.Services.AddHostedService<RetentionWorker>();
builder.Services.AddScoped<OutdatedAdviceService>();
builder.Services.AddSingleton<ImportQueue>();
builder.Services.AddHostedService<ImportWorker>();
builder.Services.AddSingleton<ConversationStore>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddSingleton<SystemStatusService>();

var app = builder.Build();

var llm = app.Services.GetRequiredService<LlmSettings>();   // 設定錯誤時在這裡就停止，不等到有人提問
app.Logger.LogInformation("聊天模型：{Llm}", llm);
var cases = app.Services.GetRequiredService<ICaseSource>();
app.Logger.LogInformation("案件來源：{Name}（{Kind}）", cases.Name, cases.IsSimulated ? "虛構資料" : "核保理賠系統");
if (cases is HttpCaseSource { IsPlaintext: true }) app.Logger.LogWarning("Cases:Url 使用 http，案件的個人資料與金鑰會以明文經過網路；請改用 https。");
if (llm.IsPlaintext) app.Logger.LogWarning("聊天模型的網址使用 http，{Content}與金鑰會以明文經過網路；請改用 https。", llm.IsInternal() ? "案件個資" : "案件內容");

await DatabaseInitializer.InitializeAsync(app.Services.CreateScope().ServiceProvider, app.Logger, app.Environment.IsDevelopment());

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseContentSecurityPolicy();
app.UseCrossSiteProtection();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAuthentication();
app.UseAuthorization();
app.UsePasswordChange();
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();   // 登入頁也需要樣式與腳本
app.MapInsuranceDownloads();
app.MapPost(SignIn.LogoutPath, async (HttpContext context, [FromForm] string? _) =>   // 收表單才會檢查防偽 token
{
    await context.SignOutAsync();
    return Results.LocalRedirect(SignIn.LoginPath);
});
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
return 0;

// 讓測試專案可以用 WebApplicationFactory<Program>
public partial class Program;
