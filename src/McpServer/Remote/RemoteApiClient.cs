using System.Net.Http.Json;
using System.Text.Json;

namespace LlmRag.McpServer.Remote;

/// <summary>遠端呼叫的結果：成功時 Value 有值；失敗時 Error 是給人（和 LLM）看的說明。</summary>
public record RemoteResult<T>(T? Value, string? Error, int? StatusCode = null);

/// <summary>
/// 呼叫遠端 Web API 的薄薄一層：把「逾時、連不上、非 2xx、回傳不是 JSON」全部轉成 Error，
/// 讓工具可以回傳一段可讀的文字，而不是丟例外讓 MCP 通道出錯。
/// </summary>
public class RemoteApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RemoteResult<T>> GetJsonAsync<T>(string relativeUrl, CancellationToken ct = default)
    {
        try
        {
            using var response = await http.GetAsync(relativeUrl, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return new RemoteResult<T>(default, $"遠端 API 回應 {status} {response.ReasonPhrase}".TrimEnd(), status);
            }

            var value = await response.Content.ReadFromJsonAsync<T>(Json, ct);
            return value is null
                ? new RemoteResult<T>(default, "遠端 API 沒有回傳內容")
                : new RemoteResult<T>(value, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // 是呼叫端自己取消的，不是遠端的問題
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return new RemoteResult<T>(default, "遠端 API 逾時（沒有在時限內回應）");
        }
        catch (HttpRequestException ex)
        {
            return new RemoteResult<T>(default, $"無法連線到遠端 API：{ex.Message}");
        }
        catch (JsonException)
        {
            return new RemoteResult<T>(default, "遠端 API 回傳的內容不是有效的 JSON");
        }
        catch (Exception ex)
        {
            // 例如重試機制的「斷路器已開啟」
            return new RemoteResult<T>(default, $"呼叫遠端 API 失敗：{ex.Message}");
        }
    }
}
