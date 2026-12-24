using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LlmRag.Core.Rag;
using Microsoft.Extensions.AI;

namespace LlmRag.Web.Chat;

/// <summary>
/// 一次提問的完整流程：存使用者訊息 → 組歷史 → 讓模型（可呼叫 RAG 搜尋與 MCP 工具）串流回答 → 存助理訊息。
/// 過程中的每個動作都變成 ChatEvent，讓介面即時顯示。
/// </summary>
public class ChatService(IChatClient chat, ConversationStore store, SearchService search, IMcpToolProvider mcp)
{
    private const int MaxHistoryMessages = 20;
    private const int MaxToolIterations = 8;
    private const int PreviewLength = 400;

    private const string SystemPrompt = """
        你是一個友善的助理，一律使用繁體中文回答，回答要簡潔、直接。
        你可以使用工具：
        - 只要問題可能和使用者上傳的文件（知識庫）有關，先呼叫 search_knowledge 查資料；回答時依據查到的內容，並註明來源檔名（來源有標頁碼時一併註明頁碼）。查不到就直接說不知道，不要編造。
        - 需要某份文件的完整內容時，先用 list_documents 找到 id，再用 read_document 讀取。
        - 需要現在的日期時間，呼叫 get_current_time；需要天氣，呼叫 get_weather。
        - 搜尋文件請優先使用 search_knowledge（search_documents 是功能相同的備用工具）。
        """;

    public async IAsyncEnumerable<ChatEvent> AskAsync(
        Guid conversationId, string userText, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            yield return new ErrorEvent("請輸入內容。");
            yield break;
        }
        if (!await store.ExistsAsync(conversationId))
        {
            yield return new ErrorEvent("找不到這個對話，可能已被刪除。");
            yield break;
        }

        await store.AddAsync(conversationId, "user", userText.Trim());

        var history = await store.LoadAsync(conversationId);
        var messages = new List<ChatMessage> { new(ChatRole.System, SystemPrompt) };
        messages.AddRange(history.TakeLast(MaxHistoryMessages)
            .Select(m => new ChatMessage(m.Role == "user" ? ChatRole.User : ChatRole.Assistant, m.Content)));

        // 工具 = MCP 工具 + 本地的知識庫搜尋
        var sources = new List<SearchResult>();
        var knowledge = KnowledgeTool.Create(search, hits =>
        {
            lock (sources)
                foreach (var hit in hits)
                    if (!sources.Any(s => s.DocumentId == hit.DocumentId && s.ChunkIndex == hit.ChunkIndex)) sources.Add(hit);
        });
        var tools = new List<AITool>(await mcp.GetToolsAsync(ct)) { knowledge };

        // 模型與工具在背景執行，所有事件經由 channel 即時送出（工具呼叫發生在串流途中，不能等下一個字才通知）
        var channel = Channel.CreateUnbounded<ChatEvent>();
        var traces = new List<ToolTrace>();
        var answer = new StringBuilder();
        Exception? failure = null;

        var client = chat.AsBuilder()
            .UseFunctionInvocation(configure: f =>
            {
                f.MaximumIterationsPerRequest = MaxToolIterations;
                f.FunctionInvoker = async (context, token) =>
                {
                    var name = context.Function.Name;
                    var arguments = JsonSerializer.Serialize(context.Arguments.ToDictionary(a => a.Key, a => a.Value), ChatJson.Options);
                    channel.Writer.TryWrite(new ToolCallEvent(name, arguments));

                    object? result;
                    string text;
                    try
                    {
                        result = await context.Function.InvokeAsync(context.Arguments, token);
                        text = ResultToText(result);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 工具壞了不該讓整段對話壞掉：把錯誤當成工具結果交給模型，由它向使用者說明
                        text = $"錯誤：工具 {name} 執行失敗（{ex.Message}）";
                        result = text;
                    }

                    var preview = text.Length > PreviewLength ? text[..PreviewLength] + "…" : text;
                    lock (traces) traces.Add(new ToolTrace(name, arguments, preview));
                    channel.Writer.TryWrite(new ToolResultEvent(name, preview));
                    return result;
                };
            })
            .Build();

        var producer = Task.Run(async () =>
        {
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(messages, new ChatOptions { Tools = tools }, ct))
                {
                    if (string.IsNullOrEmpty(update.Text)) continue;
                    answer.Append(update.Text);
                    channel.Writer.TryWrite(new TokenEvent(update.Text));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { failure = ex; }
            finally { channel.Writer.TryComplete(); }
        }, CancellationToken.None);

        await foreach (var chatEvent in channel.Reader.ReadAllAsync(CancellationToken.None))
            yield return chatEvent;
        await producer;

        if (ct.IsCancellationRequested) yield break;   // 使用者按了停止：安靜結束，不存半截回答
        if (failure is not null)
        {
            yield return new ErrorEvent(Describe(failure));
            yield break;
        }
        if (answer.Length == 0)
        {
            yield return new ErrorEvent("模型沒有產生任何回答，請再試一次。");
            yield break;
        }

        string? toolCallsJson, sourcesJson;
        lock (traces) toolCallsJson = traces.Count == 0 ? null : JsonSerializer.Serialize(traces, ChatJson.Options);
        lock (sources) sourcesJson = sources.Count == 0 ? null : JsonSerializer.Serialize(sources, ChatJson.Options);

        if (sourcesJson is not null) yield return new SourcesEvent(sources.ToList());
        await store.AddAsync(conversationId, "assistant", answer.ToString(), toolCallsJson, sourcesJson);
        yield return new DoneEvent();
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException => $"連不到 Ollama，請確認它已啟動、並已下載模型。（{ex.Message}）",
        _ => $"回答失敗：{ex.Message}",
    };

    /// <summary>
    /// 把工具結果轉成人看得懂的文字。MCP 工具的結果是 {"content":[{"type":"text","text":"…"}]} 的形狀，要取出裡面的文字。
    /// </summary>
    internal static string ResultToText(object? result)
    {
        switch (result)
        {
            case null: return "";
            case string s: return s;
            case JsonElement { ValueKind: JsonValueKind.String } e: return e.GetString() ?? "";
            case JsonElement { ValueKind: JsonValueKind.Object } e when e.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                var texts = content.EnumerateArray()
                    .Where(item => item.TryGetProperty("text", out _))
                    .Select(item => item.GetProperty("text").GetString());
                return string.Join('\n', texts);
            case JsonElement e: return e.GetRawText();
            default: return result.ToString() ?? "";
        }
    }
}
