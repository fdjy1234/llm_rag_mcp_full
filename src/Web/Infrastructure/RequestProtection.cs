using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace LlmRag.Web.Infrastructure;

/// <summary>
/// 只綁 127.0.0.1 擋不住「使用者瀏覽器裡的其他網站」，所以這裡再擋三件事：
/// 別的來源送來的請求、頁面上非預期的腳本（CSP），以及沒帶金鑰的 API 呼叫。
/// DNS rebinding 則由 appsettings.json 的 AllowedHosts 擋掉。
/// </summary>
public static class RequestProtection
{
    private const string NonceKey = "csp-nonce";

    /// <summary>文件 API 的金鑰：Web 用它檢查、MCP Server 用它送出。</summary>
    public static string? DocumentsApiKey(IConfiguration config) =>
        config["McpServer:DocumentsApiKey"] is { Length: > 0 } key ? key
        : config["DOCUMENTS_API_KEY"] is { Length: > 0 } fallback ? fallback
        : null;

    /// <summary>這次回應的 CSP nonce；行內腳本（Blazor 的 import map）要帶上它才會被執行。</summary>
    public static string? CspNonce(HttpContext? context) => context?.Items[NonceKey] as string;

    public static IApplicationBuilder UseContentSecurityPolicy(this WebApplication app)
    {
        // dotnet watch 的熱重載會連到另一個 port 的 WebSocket，只在開發環境放行
        var connect = app.Environment.IsDevelopment() ? "'self' ws://localhost:* wss://localhost:*" : "'self'";
        return app.Use((context, next) =>
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            context.Items[NonceKey] = nonce;
            // MudBlazor 會用行內 style，所以樣式放行 unsafe-inline；腳本不放行
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'self'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'unsafe-inline'; " +
                $"img-src 'self' data:; font-src 'self' data:; connect-src {connect}; " +
                "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'self'";
            return next(context);
        });
    }

    /// <summary>
    /// 拒絕其他網站經由瀏覽器送來的請求。curl 與 MCP Server 不會帶這些標頭，不受影響。
    /// 一般 GET 沒有 Origin，所以 /api 另外看 Sec-Fetch-Site；首頁則允許從別的網站點連結進來。
    /// </summary>
    public static IApplicationBuilder UseCrossSiteProtection(this WebApplication app) => app.Use((context, next) =>
    {
        var request = context.Request;
        var foreignOrigin = request.Headers.Origin is { Count: > 0 } origin && !IsSameHost(origin.ToString(), request.Host);
        var embedded = request.Path.StartsWithSegments("/api")
            && request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site";
        if (!foreignOrigin && !embedded) return next(context);

        return RejectAsync(context, StatusCodes.Status403Forbidden, "不接受其他網站送來的請求。");
    });

    /// <summary>/api 必須帶正確的 X-Api-Key。沒有設定時產生一把只有這次執行有效的金鑰，MCP Server 仍可使用，外部程式則不行。</summary>
    public static IApplicationBuilder UseDocumentsApiKey(this WebApplication app)
    {
        if (DocumentsApiKey(app.Configuration) is not { } key)
            app.Configuration["McpServer:DocumentsApiKey"] = key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        var expected = Hash(key);
        return app.Use((context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api")) return next(context);
            if (!CryptographicOperations.FixedTimeEquals(expected, Hash(context.Request.Headers["X-Api-Key"].ToString())))
                return RejectAsync(context, StatusCodes.Status401Unauthorized, "缺少 X-Api-Key 或金鑰不正確。");
            context.User = new ClaimsPrincipal(new ClaimsIdentity("ApiKey"));   // 沒有角色，不能使用網頁的功能
            return next(context);
        });
    }

    private static bool IsSameHost(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && string.Equals(uri.Authority, host.Value, StringComparison.OrdinalIgnoreCase);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static Task RejectAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }
}
