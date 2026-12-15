using System.Net.Http.Json;
using System.Text.Json;
using LlmRag.Web.Chat;

namespace LlmRag.Web.Infrastructure;

/// <summary>畫面上方狀態晶片用：Ollama 是否可連、必要模型是否已下載、MCP 工具有幾個。</summary>
public record SystemStatus(bool OllamaUp, IReadOnlyList<string> MissingModels, string? OllamaError, int McpToolCount, string? McpError);

public class SystemStatusService(IConfiguration config, IMcpToolProvider mcp, HttpMessageHandler? handler = null)
{
    private static readonly TimeSpan OllamaTimeout = TimeSpan.FromSeconds(3);

    public async Task<SystemStatus> CheckAsync(CancellationToken ct = default)
    {
        var (up, missing, error) = await CheckOllamaAsync(ct);
        var tools = await mcp.GetToolsAsync(ct);
        return new SystemStatus(up, missing, error, tools.Count, mcp.LastError);
    }

    private async Task<(bool Up, IReadOnlyList<string> Missing, string? Error)> CheckOllamaAsync(CancellationToken ct)
    {
        var required = new[]
        {
            config["Ollama:ChatModel"] ?? "qwen3:30b-a3b",
            config["Ollama:EmbeddingModel"] ?? "bge-m3",
        };

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = new Uri(config["Ollama:Url"] ?? "http://localhost:11434");
        http.Timeout = OllamaTimeout;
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

    /// <summary>沒寫標籤的模型名稱（例如 bge-m3）視為任何標籤都可以（bge-m3:latest、bge-m3:567m）。</summary>
    private static bool IsInstalled(IEnumerable<string> installed, string model) =>
        installed.Any(name => name.Equals(model, StringComparison.OrdinalIgnoreCase)
            || (!model.Contains(':') && name.StartsWith(model + ":", StringComparison.OrdinalIgnoreCase)));
}
