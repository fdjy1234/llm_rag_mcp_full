using Microsoft.Extensions.AI;
using OllamaSharp;

namespace LlmRag.Web.Infrastructure;

public static class OllamaClients
{
    /// <summary>建立連到 Ollama 的用戶端。逾時放寬到 10 分鐘，因為大型模型第一次載入進記憶體可能很久。</summary>
    public static OllamaApiClient Create(IConfiguration config, string model)
    {
        var url = config["Ollama:Url"] ?? "http://localhost:11434";
        var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromMinutes(10) };
        return new OllamaApiClient(http, model);
    }

    public static IServiceCollection AddOllama(this IServiceCollection services)
    {
        // OllamaApiClient 同時實作聊天與 embedding 兩種介面，這裡分別註冊成兩個不同模型的單例
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return Create(config, config["Ollama:EmbeddingModel"] ?? "bge-m3");
        });
        services.AddSingleton<IChatClient>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return Create(config, config["Ollama:ChatModel"] ?? "qwen3:30b-a3b");
        });
        return services;
    }
}
