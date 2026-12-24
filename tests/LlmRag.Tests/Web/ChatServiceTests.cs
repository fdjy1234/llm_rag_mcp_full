using System.Text;
using System.Text.Json;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using LlmRag.Web.Chat;
using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Web;

[Collection("postgres")]
public class ChatServiceTests(PostgresFixture pg)
{
    private static readonly Guid Owner = Guid.NewGuid();

    private sealed record Rig(ChatService Chat, ConversationStore Store, DocumentService Docs, ScriptedChatClient Model, Guid ConversationId);

    private async Task<Rig> CreateAsync(
        Func<IList<ChatMessage>, ChatOptions?, int, IEnumerable<ChatResponseUpdate>> script, IMcpToolProvider? mcp = null)
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        var model = new ScriptedChatClient(script);
        var store = new ConversationStore(factory);
        var chat = new ChatService(model, store, new SearchService(factory, embedder), mcp ?? new FakeMcpToolProvider());
        return new Rig(chat, store, new DocumentService(factory, embedder), model, await store.CreateAsync(Owner));
    }

    private static async Task<List<ChatEvent>> CollectAsync(IAsyncEnumerable<ChatEvent> events)
    {
        var list = new List<ChatEvent>();
        await foreach (var e in events) list.Add(e);
        return list;
    }

    private static IEnumerable<ChatResponseUpdate> JustText(IList<ChatMessage> _, ChatOptions? __, int ___)
    {
        yield return ScriptedChatClient.Text("你好");
        yield return ScriptedChatClient.Text("世界");
    }

    [Fact]
    public async Task Ask_StreamsTokensThenDone()
    {
        var rig = await CreateAsync(JustText);

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "嗨"));

        Assert.Equal("你好世界", string.Concat(events.OfType<TokenEvent>().Select(e => e.Text)));
        Assert.IsType<DoneEvent>(events[^1]);
        Assert.DoesNotContain(events, e => e is SourcesEvent or ErrorEvent or ToolCallEvent);
    }

    [Fact]
    public async Task Ask_PersistsUserAndAssistantMessages()
    {
        var rig = await CreateAsync(JustText);

        await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "嗨"));

        var messages = await rig.Store.LoadAsync(rig.ConversationId);
        Assert.Equal([("user", "嗨"), ("assistant", "你好世界")], messages.Select(m => (m.Role, m.Content)));
        Assert.Null(messages[1].ToolCallsJson);
        Assert.Null(messages[1].SourcesJson);
    }

    [Fact]
    public async Task Ask_SendsSystemPromptHistoryAndKnowledgeTool()
    {
        var rig = await CreateAsync(JustText);
        await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "第一題"));

        await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "第二題"));

        var seen = rig.Model.Seen[1];
        Assert.Equal(ChatRole.System, seen[0].Role);
        Assert.Contains("search_knowledge", seen[0].Text);
        Assert.Equal(["第一題", "你好世界", "第二題"], seen.Skip(1).Select(m => m.Text));
        Assert.Contains(rig.Model.LastOptions!.Tools!, t => t.Name == "search_knowledge");
    }

    [Fact]
    public async Task Ask_ToolCall_EmitsCallResultAndSources_AndPersistsThem()
    {
        var rig = await CreateAsync((messages, _, _) => ScriptedChatClient.HasToolResult(messages)
            ? [ScriptedChatClient.Text("答案是咖啡")]
            : [ScriptedChatClient.Call("search_knowledge", new() { ["query"] = "咖啡" })]);
        await rig.Docs.ImportAsync("coffee.md", Encoding.UTF8.GetBytes("我們賣咖啡"));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "賣什麼？"));

        var call = events.OfType<ToolCallEvent>().Single();
        Assert.Equal("search_knowledge", call.Name);
        Assert.Contains("咖啡", call.Arguments);
        var result = events.OfType<ToolResultEvent>().Single();
        Assert.Contains("coffee.md", result.Preview);
        var sources = events.OfType<SourcesEvent>().Single().Sources;
        Assert.Equal("coffee.md", sources.Single().FileName);
        Assert.IsType<DoneEvent>(events[^1]);
        // 順序：呼叫 → 結果 → 文字 → 來源 → 完成
        Assert.True(events.IndexOf(call) < events.IndexOf(result));
        Assert.True(events.IndexOf(result) < events.FindIndex(e => e is TokenEvent));
        Assert.True(events.FindIndex(e => e is SourcesEvent) < events.Count - 1);

        var assistant = (await rig.Store.LoadAsync(rig.ConversationId)).Last();
        Assert.Contains("search_knowledge", assistant.ToolCallsJson);
        Assert.Contains("coffee.md", assistant.SourcesJson);
        var traces = JsonSerializer.Deserialize<List<ToolTrace>>(assistant.ToolCallsJson!, ChatJson.Options)!;
        Assert.Equal("search_knowledge", traces.Single().Name);
        Assert.Contains("coffee.md", traces.Single().Result);
    }

    [Fact]
    public async Task Ask_SameChunkFoundTwice_IsListedOnce()
    {
        var rig = await CreateAsync((messages, _, call) => call < 2
            ? [ScriptedChatClient.Call("search_knowledge", new() { ["query"] = "咖啡" }, id: $"c{call}")]
            : [ScriptedChatClient.Text("好")]);
        await rig.Docs.ImportAsync("coffee.md", Encoding.UTF8.GetBytes("我們賣咖啡"));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "賣什麼？"));

        Assert.Equal(2, events.OfType<ToolCallEvent>().Count());
        Assert.Single(events.OfType<SourcesEvent>().Single().Sources);
    }

    [Fact]
    public async Task Ask_EmptyLibrary_StillAnswers()
    {
        var rig = await CreateAsync((messages, _, _) => ScriptedChatClient.HasToolResult(messages)
            ? [ScriptedChatClient.Text("我不知道")]
            : [ScriptedChatClient.Call("search_knowledge", new() { ["query"] = "咖啡" })]);

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "賣什麼？"));

        Assert.Contains("知識庫中沒有相關資料", events.OfType<ToolResultEvent>().Single().Preview);
        Assert.DoesNotContain(events, e => e is SourcesEvent);
        Assert.IsType<DoneEvent>(events[^1]);
    }

    [Fact]
    public async Task Ask_KnowledgeSearchFails_ToolReturnsErrorTextAndChatContinues()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        var docs = new DocumentService(factory, embedder);
        await docs.ImportAsync("a.md", Encoding.UTF8.GetBytes("咖啡"));
        var model = new ScriptedChatClient((messages, _, _) => ScriptedChatClient.HasToolResult(messages)
            ? [ScriptedChatClient.Text("抱歉，查不到")]
            : [ScriptedChatClient.Call("search_knowledge", new() { ["query"] = "咖啡" })]);
        var store = new ConversationStore(factory);
        var chat = new ChatService(model, store, new SearchService(factory, embedder), new FakeMcpToolProvider());
        var id = await store.CreateAsync(Owner);
        embedder.FailNext = true;

        var events = await CollectAsync(chat.AskAsync(id, "賣什麼？"));

        Assert.StartsWith("錯誤：", events.OfType<ToolResultEvent>().Single().Preview);
        Assert.IsType<DoneEvent>(events[^1]);
    }

    [Fact]
    public async Task Ask_McpTool_IsOfferedCalledAndUnwrapped()
    {
        // MCP 工具的結果是 {"content":[{"type":"text","text":"..."}]} 的形狀，預覽應取出文字
        var mcpTool = AIFunctionFactory.Create(
            () => JsonDocument.Parse("""{"content":[{"type":"text","text":"2026-12-15 20:00 星期二"}],"isError":false}""").RootElement,
            "get_current_time", "取得時間");
        var rig = await CreateAsync(
            (messages, _, _) => ScriptedChatClient.HasToolResult(messages)
                ? [ScriptedChatClient.Text("現在是晚上八點")]
                : [ScriptedChatClient.Call("get_current_time")],
            new FakeMcpToolProvider([mcpTool]));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "幾點？"));

        Assert.Equal("get_current_time", events.OfType<ToolCallEvent>().Single().Name);
        Assert.Equal("2026-12-15 20:00 星期二", events.OfType<ToolResultEvent>().Single().Preview);
        Assert.Contains(rig.Model.Seen[0].Count.ToString(), "2");   // system + user
    }

    [Fact]
    public async Task Ask_ToolThrows_ReturnsErrorTextToModel_AndContinues()
    {
        Func<string> broken = () => throw new InvalidOperationException("boom");
        var rig = await CreateAsync(
            (messages, _, _) => ScriptedChatClient.HasToolResult(messages)
                ? [ScriptedChatClient.Text("工具壞了")]
                : [ScriptedChatClient.Call("broken_tool")],
            new FakeMcpToolProvider([AIFunctionFactory.Create(broken, "broken_tool", "會壞掉")]));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "試試"));

        var preview = events.OfType<ToolResultEvent>().Single().Preview;
        Assert.StartsWith("錯誤：", preview);
        Assert.Contains("boom", preview);
        Assert.IsType<DoneEvent>(events[^1]);
    }

    [Fact]
    public async Task Ask_McpUnavailable_StillAnswers_WithKnowledgeToolOnly()
    {
        var rig = await CreateAsync(JustText, new FakeMcpToolProvider([], lastError: "找不到 MCP Server"));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "嗨"));

        Assert.IsType<DoneEvent>(events[^1]);
        Assert.Equal(["search_knowledge"], rig.Model.LastOptions!.Tools!.Select(t => t.Name));
    }

    [Fact]
    public async Task Ask_ChatClientThrows_EmitsErrorAndKeepsUserMessage()
    {
        var rig = await CreateAsync((_, _, _) => throw new HttpRequestException("ollama down"));

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "嗨"));

        var error = Assert.IsType<ErrorEvent>(events[^1]);
        Assert.Contains("ollama down", error.Message);
        Assert.Contains("連不到聊天模型", error.Message);
        Assert.DoesNotContain(events, e => e is DoneEvent);
        var messages = await rig.Store.LoadAsync(rig.ConversationId);
        Assert.Equal(["user"], messages.Select(m => m.Role));
    }

    [Fact]
    public async Task Ask_ModelReturnsNothing_EmitsErrorAndDoesNotSaveEmptyAnswer()
    {
        var rig = await CreateAsync((_, _, _) => []);

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, "嗨"));

        Assert.IsType<ErrorEvent>(events[^1]);
        Assert.Equal(["user"], (await rig.Store.LoadAsync(rig.ConversationId)).Select(m => m.Role));
    }

    [Fact]
    public async Task Ask_UnknownConversation_EmitsError()
    {
        var rig = await CreateAsync(JustText);

        var events = await CollectAsync(rig.Chat.AskAsync(Guid.NewGuid(), "嗨"));

        Assert.IsType<ErrorEvent>(Assert.Single(events));
        Assert.Equal(0, rig.Model.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Ask_BlankText_EmitsError_WithoutSavingOrCallingModel(string text)
    {
        var rig = await CreateAsync(JustText);

        var events = await CollectAsync(rig.Chat.AskAsync(rig.ConversationId, text));

        Assert.IsType<ErrorEvent>(Assert.Single(events));
        Assert.Empty(await rig.Store.LoadAsync(rig.ConversationId));
        Assert.Equal(0, rig.Model.Calls);
    }

    [Fact]
    public async Task Ask_Cancelled_EndsQuietly_AndDoesNotSaveAssistantMessage()
    {
        var rig = await CreateAsync((_, _, _) => Enumerable.Range(0, 1000).Select(i => ScriptedChatClient.Text($"字{i}")));
        using var cts = new CancellationTokenSource();
        var events = new List<ChatEvent>();

        await foreach (var e in rig.Chat.AskAsync(rig.ConversationId, "寫長文", cts.Token))
        {
            events.Add(e);
            if (events.Count == 3) cts.Cancel();
        }

        Assert.DoesNotContain(events, e => e is DoneEvent or ErrorEvent);
        Assert.Equal(["user"], (await rig.Store.LoadAsync(rig.ConversationId)).Select(m => m.Role));
    }
}
