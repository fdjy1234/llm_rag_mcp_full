using System.Net.Http.Json;
using System.Text.Json;
using LlmRag.Web.Chat;

namespace LlmRag.Web.Infrastructure;

/// <summary>畫面上方狀態晶片用：Ollama 是否可連、必要模型是否已下載、MCP 工具有幾個。LlmError 只在使用外部聊天模型時才可能有值。</summary>
public record SystemStatus(bool OllamaUp, IReadOnlyList<string> MissingModels, string? OllamaError, int McpToolCount, string? McpError, string? LlmError = null);

public class SystemStatusService(IConfiguration config, LlmSettings llm, IMcpToolProvider mcp, HttpMessageHandler? handler = null)
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(3);

    public async Task<SystemStatus> CheckAsync(CancellationToken ct = default)
    {
        var llmCheck = CheckLlmAsync(ct);
        var (up, missing, error) = await CheckOllamaAsync(ct);
        var tools = await mcp.GetToolsAsync(ct);
        return new SystemStatus(up, missing, error, tools.Count, mcp.LastError, await llmCheck);
    }

    private async Task<(bool Up, IReadOnlyList<string> Missing, string? Error)> CheckOllamaAsync(CancellationToken ct)
    {
        List<string> required = [config["Ollama:EmbeddingModel"] ?? "bge-m3"];
        if (llm.IsOllama) required.Insert(0, llm.Model);

        using var http = CreateHttp();
        http.BaseAddress = new Uri(config["Ollama:Url"] ?? "http://localhost:11434");
        try
        {
            using var response = await http.GetAsync("/api/tags", ct);
            if (!response.IsSuccessStatusCode) return (false, [], $"Ollama 回應 {(int)response.StatusCode}");

            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var installed = body.GetProperty("models").EnumerateArray()
                .Select(m => m.GetProperty("name").GetString() ?? "").ToList();
            return (true, required.Where(model => !IsInstalled(installed, model)).ToList(), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, [], ex is OperationCanceledException ? "Ollama 沒有在時限內回應" : ex.Message);
        }
    }

    /// <summary>列出模型不會產生費用，用它確認外部服務連得到、金鑰有效。有些閘道沒有這個端點，回 404 之類的仍視為正常。</summary>
    private async Task<string?> CheckLlmAsync(CancellationToken ct)
    {
        if (llm.IsOllama) return null;
        using var http = CreateHttp();
        using var request = new HttpRequestMessage(HttpMethod.Get, llm.Url.ToString().TrimEnd('/') + "/models");
        if (llm.ApiKey is not null) request.Headers.Authorization = new("Bearer", llm.ApiKey);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)response.StatusCode switch
            {
                401 or 403 => $"{llm.Url.Host} 拒絕了金鑰（{(int)response.StatusCode}）",
                >= 500 => $"{llm.Url.Host} 回應 {(int)response.StatusCode}",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ex is OperationCanceledException ? $"{llm.Url.Host} 沒有在時限內回應" : $"連不到 {llm.Url.Host}：{ex.Message}";
        }
    }

    private HttpClient CreateHttp()
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = CheckTimeout;
        return http;
    }

    /// <summary>沒寫標籤的模型名稱（例如 bge-m3）視為任何標籤都可以（bge-m3:latest、bge-m3:567m）。</summary>
    private static bool IsInstalled(IEnumerable<string> installed, string model) =>
        installed.Any(name => name.Equals(model, StringComparison.OrdinalIgnoreCase)
            || (!model.Contains(':') && name.StartsWith(model + ":", StringComparison.OrdinalIgnoreCase)));
}
