using System.ClientModel;
using System.Net;
using System.Net.Sockets;
using LlmRag.Core.Models;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;

namespace LlmRag.Web.Infrastructure;

/// <summary>
/// 聊天與案件建議用的模型。ollama（預設）與 vllm 是內部模型，可以收到個資；openai 是任何 OpenAI 相容的外部端點，個資會先遮蔽。
/// 內部模型的主機要看得出在公司內，否則拒絕啟動（見 docs/superpowers/specs/2026-12-26-model-trust-design.md）。
/// 向量模型不在這裡：一律用本機 Ollama，換它等於整個知識庫要重新索引。
/// </summary>
public record LlmSettings(bool IsOllama, Uri Url, string Model, string? ApiKey = null, bool OmitTemperature = false, ModelTrust Trust = ModelTrust.External)
{
    /// <summary>設定有缺漏或不正確時丟出例外，讓系統拒絕啟動，而不是默默改用別的模型。</summary>
    public static LlmSettings From(IConfiguration config)
    {
        // compose 傳進來的空字串視為沒有設定
        string? Get(string key) => config[key]?.Trim() is { Length: > 0 } value ? value : null;
        InvalidOperationException Invalid(string message) => new($"聊天模型設定錯誤：{message}");

        Uri Address(string key, string value) => Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url
            : throw Invalid($"{key} 必須是完整的 http(s) 網址，例如 https://llm.example.com/v1。");

        var allowed = (Get("Llm:InternalHosts") ?? "").Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Uri Internal(string key, Uri url) => IsInternal(url, allowed) ? url
            : throw Invalid($"{key} 的主機「{url.Host}」看不出在公司內，個資可能外流。確定是公司內部的主機時，把它加進 Llm:InternalHosts；外部服務請把 Llm:Provider 設為 openai。");
        string Local(string key, string model) => !IsOllamaCloud(model) ? model
            : throw Invalid($"{key} 的「{model}」是 Ollama 雲端模型，會在公司外執行。要使用請把 Llm:Provider 設為 openai，Llm:Url 填 Ollama 網址加上 /v1。");

        // 不論用哪種聊天模型，上傳文件與查詢的原文都會送到 Ollama 計算向量，所以它一定要在公司內
        var ollama = Internal("Ollama:Url", Address("Ollama:Url", Get("Ollama:Url") ?? "http://localhost:11434"));
        Local("Ollama:EmbeddingModel", Get("Ollama:EmbeddingModel") ?? "");

        var provider = (Get("Llm:Provider") ?? "ollama").ToLowerInvariant();
        if (provider == "ollama")
            return new LlmSettings(true, ollama, Local("Ollama:ChatModel", Get("Ollama:ChatModel") ?? "qwen3:30b-a3b"), Trust: ModelTrust.Internal);
        if (provider is not ("openai" or "vllm")) throw Invalid($"Llm:Provider 只能是 ollama、vllm 或 openai，目前是「{provider}」。");

        var url = Address("Llm:Url", Get("Llm:Url") ?? throw Invalid($"使用 {provider} 時必須設定 Llm:Url。"));
        var model = Get("Llm:Model") ?? throw Invalid($"使用 {provider} 時必須設定 Llm:Model。");
        var trust = provider == "vllm" ? ModelTrust.Internal : ModelTrust.External;
        if (trust == ModelTrust.Internal) (url, model) = (Internal("Llm:Url", url), Local("Llm:Model", model));
        var omit = Get("Llm:OmitTemperature");
        if (omit is not null && !bool.TryParse(omit, out _)) throw Invalid("Llm:OmitTemperature 只能是 true 或 false。");
        return new LlmSettings(false, url, model, Get("Llm:ApiKey"), omit is not null && bool.Parse(omit), trust);
    }

    public bool IsInternal() => Trust == ModelTrust.Internal;

    /// <summary>本機、內網 IP、沒有網域的主機名稱，或明確列出的主機。不查 DNS，結果才不會隨網路環境改變。</summary>
    private static bool IsInternal(Uri url, IReadOnlyCollection<string> allowed)
    {
        var host = url.IdnHost;
        if (url.IsLoopback || allowed.Contains(host, StringComparer.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var ip)) return !host.Contains('.') || host.Equals(DockerHost, StringComparison.OrdinalIgnoreCase);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6UniqueLocal;
        return ip.GetAddressBytes() is [10, ..] or [192, 168, ..] or [172, >= 16 and <= 31, ..];
    }

    /// <summary>雲端模型經由本機的 Ollama 轉送到外部執行，只看網址分辨不出來。</summary>
    private static bool IsOllamaCloud(string model) =>
        model.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

    /// <summary>容器裡用來連到主機本身的名稱。</summary>
    private const string DockerHost = "host.docker.internal";

    /// <summary>金鑰與送出的內容會以明文經過網路。</summary>
    public bool IsPlaintext => Url.Scheme == "http" && !Url.IsLoopback && Url.Host != DockerHost;

    // record 預設的 ToString 會印出金鑰
    public override string ToString() => $"{(IsInternal() ? "內部" : "外部")}模型 {Model} @ {Url.Host}";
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
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<LlmSettings>();
            return new ModelGateway(CreateChat(settings), settings.Trust);
        });
        return services;
    }
}
