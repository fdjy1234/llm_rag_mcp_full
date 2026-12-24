using System.Security.Claims;
using System.Xml.Linq;
using LlmRag.Core;
using LlmRag.Core.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Web.Accounts;

/// <summary>頁面與端點用的角色組合（[Authorize(Roles = …)]）。</summary>
public static class RoleSets
{
    public const string Cases = $"{nameof(UserRoles.Handler)},{nameof(UserRoles.Supervisor)}";
    public const string Audit = $"{nameof(UserRoles.Supervisor)},{nameof(UserRoles.Auditor)}";
    public const string Clauses = nameof(UserRoles.ClauseManager);
    public const string Admin = nameof(UserRoles.Admin);
    public const string Events = $"{nameof(UserRoles.Auditor)},{nameof(UserRoles.Admin)}";
}

/// <summary>登入 cookie 的內容與檢查。cookie 只用來認人；角色與狀態每次都以資料庫為準。</summary>
public static class SignIn
{
    public const string LoginPath = "/login", PasswordPath = "/account/password", LogoutPath = "/logout";
    private const string StampClaim = "stamp", MustChangeClaim = "must_change_password";

    public static ClaimsPrincipal ToPrincipal(AppUser user)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id.ToString()), new(ClaimTypes.Name, user.DisplayName), new(StampClaim, user.SecurityStamp.ToString()),
            .. Enum.GetValues<UserRoles>().Where(r => r != UserRoles.None && user.Roles.HasFlag(r)).Select(r => new Claim(ClaimTypes.Role, r.ToString())),
        ];
        if (user.MustChangePassword) claims.Add(new(MustChangeClaim, "1"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    /// <summary>依 cookie 找出帳號；已停用、換過密碼或不是帳號登入時為 null。</summary>
    public static async Task<AppUser?> FindAsync(ClaimsPrincipal? principal, UserService users) =>
        Guid.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && Guid.TryParse(principal?.FindFirstValue(StampClaim), out var stamp)
            ? await users.GetActiveAsync(id, stamp) : null;

    public static bool SameAccess(ClaimsPrincipal principal, AppUser user)
    {
        static IEnumerable<string> Key(ClaimsPrincipal p) => p.Claims.Where(c => c.Type is ClaimTypes.Role or ClaimTypes.Name or MustChangeClaim).Select(c => c.Value).Order();
        return Key(principal).SequenceEqual(Key(ToPrincipal(user)));
    }

    public static IServiceCollection AddAccounts(this IServiceCollection services)
    {
        services.AddSingleton<UserService>();
        services.AddScoped<CurrentUser>();
        services.AddScoped<AuthenticationStateProvider, CircuitAuthenticationStateProvider>();
        services.AddCascadingAuthenticationState();
        services.AddDataProtection().SetApplicationName("LlmRag");
        services.AddOptions<KeyManagementOptions>().Configure<IDbContextFactory<AppDbContext>>((o, db) => o.XmlRepository = new DatabaseKeyRepository(db));

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "llmrag";
            o.LoginPath = LoginPath;
            o.AccessDeniedPath = "/forbidden";
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.Events.OnValidatePrincipal = async context =>
            {
                if (await FindAsync(context.Principal, context.HttpContext.RequestServices.GetRequiredService<UserService>()) is { } user)
                {
                    if (SameAccess(context.Principal!, user)) return;
                    context.ReplacePrincipal(ToPrincipal(user));
                    context.ShouldRenew = true;
                    return;
                }
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync();
            };
        });
        // 沒有特別標示的端點一律要登入，新增頁面時忘了標也不會變成公開
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return services;
    }

    /// <summary>暫時密碼還沒換掉之前，只能開換密碼的頁面。</summary>
    public static IApplicationBuilder UsePasswordChange(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (!context.User.HasClaim(c => c.Type == MustChangeClaim)
            || context.Request.Path == PasswordPath || context.Request.Path == LogoutPath
            || context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null) return next(context);
        if (HttpMethods.IsGet(context.Request.Method)) context.Response.Redirect(PasswordPath);
        else context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    });

    /// <summary>登入後要回到的位置。只接受本站路徑，避免被用來導向其他網站。</summary>
    public static string LocalPath(string? returnUrl) =>
        returnUrl is ['/', ..] && !returnUrl.StartsWith("//") && !returnUrl.Contains('\\') && !returnUrl.Any(char.IsControl) ? returnUrl : "/";
}

/// <summary>頁面執行寫入動作前，用它取得「現在」的帳號；角色可能在頁面開著的時候被取消。</summary>
public class CurrentUser(AuthenticationStateProvider state, UserService users)
{
    /// <summary>需要登入，而且至少有其中一個角色（None 代表不限角色）。不符時丟出 AccountException。</summary>
    public async Task<AppUser> RequireAsync(UserRoles anyOf = UserRoles.None)
    {
        var user = await SignIn.FindAsync((await state.GetAuthenticationStateAsync()).User, users)
            ?? throw new AccountException("登入已失效，請重新登入。");
        if (user.MustChangePassword) throw new AccountException("請先更換暫時密碼。");
        if (anyOf != UserRoles.None && (user.Roles & anyOf) == 0) throw new AccountException("你的帳號已經沒有這項權限，請洽系統管理員。");
        return user;
    }

    public async Task<Actor> RequireActorAsync(UserRoles anyOf) => UserService.ActorOf(await RequireAsync(anyOf));
}

/// <summary>頁面開著時連線不會重新送出請求，所以每分鐘檢查一次；帳號停用、換密碼或改角色就視為登出。</summary>
public class CircuitAuthenticationStateProvider(ILoggerFactory loggers, UserService users) : RevalidatingServerAuthenticationStateProvider(loggers)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct) =>
        await SignIn.FindAsync(state.User, users) is { } user && SignIn.SameAccess(state.User, user);
}

/// <summary>把保護 cookie 的金鑰存在資料庫。</summary>
public class DatabaseKeyRepository(IDbContextFactory<AppDbContext> dbFactory) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        using var db = dbFactory.CreateDbContext();
        return db.ProtectionKeys.Select(k => k.Xml).ToList().Select(XElement.Parse).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        using var db = dbFactory.CreateDbContext();
        db.ProtectionKeys.Add(new ProtectionKey { Xml = element.ToString(SaveOptions.DisableFormatting) });
        db.SaveChanges();
    }
}
