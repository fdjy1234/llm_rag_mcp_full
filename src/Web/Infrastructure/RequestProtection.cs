using System.Security.Cryptography;

namespace LlmRag.Web.Infrastructure;

/// <summary>
/// 只綁 127.0.0.1 擋不住「使用者瀏覽器裡的其他網站」，所以這裡再擋兩件事：
/// 別的來源送來的請求，以及頁面上非預期的腳本（CSP）。
/// DNS rebinding 則由 appsettings.json 的 AllowedHosts 擋掉。
/// </summary>
public static class RequestProtection
{
    private const string NonceKey = "csp-nonce";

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
    /// 拒絕其他網站經由瀏覽器送來的請求。允許從別的網站點連結進來。
    /// </summary>
    public static IApplicationBuilder UseCrossSiteProtection(this WebApplication app) => app.Use((context, next) =>
    {
        var request = context.Request;
        var foreignOrigin = request.Headers.Origin is { Count: > 0 } origin && !IsSameHost(origin.ToString(), request.Host);
        if (!foreignOrigin) return next(context);

        return RejectAsync(context, StatusCodes.Status403Forbidden, "不接受其他網站送來的請求。");
    });

    private static bool IsSameHost(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && string.Equals(uri.Authority, host.Value, StringComparison.OrdinalIgnoreCase);

    private static Task RejectAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }
}
