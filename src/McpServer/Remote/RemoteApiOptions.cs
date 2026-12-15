using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace LlmRag.McpServer.Remote;

/// <summary>一個遠端 API 的連線設定。要換成自己的 API，只要改設定（環境變數），不用改程式。</summary>
public record RemoteApiOptions(string BaseUrl, string? ApiKey = null, string ApiKeyHeader = "X-Api-Key", int TimeoutSeconds = 10);

public static class RemoteApiRegistration
{
    /// <summary>
    /// 註冊一個具名的 HttpClient：基底網址、逾時、選用的 API Key，以及標準的「重試 + 逾時 + 斷路器」。
    /// </summary>
    public static IServiceCollection AddRemoteApi(this IServiceCollection services, string name, RemoteApiOptions options)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));

        services.AddHttpClient(name, client =>
        {
            client.BaseAddress = new Uri(options.BaseUrl);
            client.Timeout = timeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("LlmRagMcp/1.0");
            if (!string.IsNullOrEmpty(options.ApiKey))
                client.DefaultRequestHeaders.Add(options.ApiKeyHeader, options.ApiKey);
        })
        .AddStandardResilienceHandler(o =>
        {
            o.TotalRequestTimeout.Timeout = timeout;
            o.AttemptTimeout.Timeout = timeout * 0.6;
            o.CircuitBreaker.SamplingDuration = timeout * 2;   // 必須至少是 AttemptTimeout 的兩倍
            o.Retry.MaxRetryAttempts = 2;
            o.Retry.Delay = TimeSpan.FromMilliseconds(300);
        });

        return services;
    }
}
