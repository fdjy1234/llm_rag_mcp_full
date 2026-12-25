using System.ClientModel;
using LlmRag.Core.Models;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace LlmRag.Web.Infrastructure;

/// <summary>
/// 聊天與案件建議用的模型。預設是本機 Ollama；Provider 為 openai 時改用任何 OpenAI 相容端點。
/// 向量模型不在這裡：一律用本機 Ollama，換它等於整個知識庫要重新索引。
/// </summary>
public record LlmSettings(bool IsOllama, Uri Url, string Model, string? ApiKey = null, bool OmitTemperature = false)
{
    /// <summary>設定有缺漏或不正確時丟出例外，讓系統拒絕啟動，而不是默默改用別的模型。</summary>
    public static LlmSettings From(IConfiguration config)
    {
        // compose 傳進來的空字串視為沒有設定
        string? Get(string key) => config[key]?.Trim() is { Length: > 0 } value ? value : null;
        InvalidOperationException Invalid(string message) => new($"聊天模型設定錯誤：{message}");

        var provider = Get("Llm:Provider") ?? "ollama";
        if (provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
            return new LlmSettings(true, new Uri(Get("Ollama:Url") ?? "http://localhost:11434"), Get("Ollama:ChatModel") ?? "qwen3:30b-a3b");
        if (!provider.Equals("openai", StringComparison.OrdinalIgnoreCase)) throw Invalid($"Llm:Provider 只能是 ollama 或 openai，目前是「{provider}」。");

        if (!Uri.TryCreate(Get("Llm:Url") ?? throw Invalid("使用 openai 時必須設定 Llm:Url。"), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw Invalid("Llm:Url 必須是完整的 http(s) 網址，例如 https://api.openai.com/v1。");
        var omit = Get("Llm:OmitTemperature");
        if (omit is not null && !bool.TryParse(omit, out _)) throw Invalid("Llm:OmitTemperature 只能是 true 或 false。");
        return new LlmSettings(false, url, Get("Llm:Model") ?? throw Invalid("使用 openai 時必須設定 Llm:Model。"), Get("Llm:ApiKey"), omit is not null && bool.Parse(omit));
    }

    /// <summary>金鑰與案件內容會以明文經過網路。</summary>
    public bool IsPlaintext => !IsOllama && Url.Scheme == "http" && !Url.IsLoopback;

    // record 預設的 ToString 會印出金鑰
    public override string ToString() => $"{(IsOllama ? "ollama" : "openai")} {Model} @ {Url.Host}";
}

public static class ModelClients
{
    // 大型模型第一次載入進記憶體、或產生很長的回答時可能很久
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public static OllamaApiClient CreateOllama(string url, string model) =>
        new(new HttpClient { BaseAddress = new Uri(url), Timeout = Timeout }, model);

    public static IEmbeddingGenerator<string, Embedding<float>> CreateEmbedder(IConfiguration config) =>
        CreateOllama(config["Ollama:Url"] ?? "http://localhost:11434", config["Ollama:EmbeddingModel"] ?? "bge-m3");

    public static IChatClient CreateChat(LlmSettings settings)
    {
        if (settings.IsOllama) return CreateOllama(settings.Url.ToString(), settings.Model);

        // 內部服務可能不需要金鑰，但用戶端規定要有值
        var client = new OpenAIClient(new ApiKeyCredential(settings.ApiKey ?? "none"), new OpenAIClientOptions { Endpoint = settings.Url, NetworkTimeout = Timeout })
            .GetChatClient(settings.Model).AsIChatClient();
        return settings.OmitTemperature ? new ChatClientBuilder(client).ConfigureOptions(o => o.Temperature = null).Build() : client;
    }

    public static IServiceCollection AddModels(this IServiceCollection services)
    {
        services.AddSingleton(sp => LlmSettings.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp => CreateEmbedder(sp.GetRequiredService<IConfiguration>()));
        // 不直接註冊 IChatClient：送往模型的內容都要經過 ModelGateway
        services.AddSingleton(sp => new ModelGateway(CreateChat(sp.GetRequiredService<LlmSettings>())));
        return services;
    }
}
