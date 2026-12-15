using System.Runtime.CompilerServices;
using LlmRag.Web.Chat;
using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Web;

/// <summary>腳本化的假聊天模型：每次被呼叫時由 script 決定要回傳哪些更新。</summary>
public sealed class ScriptedChatClient(Func<IList<ChatMessage>, ChatOptions?, int, IEnumerable<ChatResponseUpdate>> script) : IChatClient
{
    public int Calls { get; private set; }
    public List<IList<ChatMessage>> Seen { get; } = [];
    public ChatOptions? LastOptions { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Seen.Add(list);
        LastOptions = options;
        var call = Calls++;
        foreach (var update in script(list, options, call))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
            await Task.Yield();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }

    public static ChatResponseUpdate Text(string text) => new(ChatRole.Assistant, text);

    public static ChatResponseUpdate Call(string name, Dictionary<string, object?>? args = null, string id = "call1") =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, name, args ?? [])]);

    /// <summary>目前這一輪對話裡，是否已經有工具執行結果（代表模型該給最終答案了）。</summary>
    public static bool HasToolResult(IList<ChatMessage> messages) =>
        messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any());
}

public sealed class FakeMcpToolProvider(IReadOnlyList<AITool>? tools = null, string? lastError = null) : IMcpToolProvider
{
    public string? LastError { get; } = lastError;
    public Task<IReadOnlyList<AITool>> GetToolsAsync(CancellationToken ct = default) => Task.FromResult(tools ?? []);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
