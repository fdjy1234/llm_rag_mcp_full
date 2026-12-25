using LlmRag.Core.Cases;
using LlmRag.Core.Cases.Simulated;

namespace LlmRag.Web.Infrastructure;

public static class CaseSources
{
    /// <summary>有設定 Cases:Url 就讀真正的核保理賠系統，否則用虛構案件。設定錯誤時丟出例外，不會退回虛構案件。</summary>
    public static ICaseSource Create(IConfiguration config)
    {
        // compose 傳進來的空字串視為沒有設定
        string? Get(string key) => config[key]?.Trim() is { Length: > 0 } value ? value : null;

        if (Get("Cases:Url") is not { } value)
            return Get("Cases:ApiKey") is null ? new SimulatedCaseSource() : throw new InvalidOperationException("案件來源設定錯誤：設定了 Cases:ApiKey，但沒有 Cases:Url。");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.Query.Length > 0)
            throw new InvalidOperationException("案件來源設定錯誤：Cases:Url 必須是完整的 http(s) 網址，例如 https://claims.example.com/api。");
        return new HttpCaseSource(url, Get("Cases:ApiKey"), Get("Cases:Name") ?? "核保理賠系統");
    }

    public static IServiceCollection AddCaseSource(this IServiceCollection services) =>
        services.AddSingleton(sp => Create(sp.GetRequiredService<IConfiguration>()));
}
