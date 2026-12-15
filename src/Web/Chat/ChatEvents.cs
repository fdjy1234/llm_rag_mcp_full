using System.Text.Encodings.Web;
using System.Text.Json;
using LlmRag.Core.Rag;

namespace LlmRag.Web.Chat;

/// <summary>聊天過程中，ChatService 一路送給介面的事件。</summary>
public abstract record ChatEvent;

public sealed record TokenEvent(string Text) : ChatEvent;

public sealed record ToolCallEvent(string Name, string Arguments) : ChatEvent;

public sealed record ToolResultEvent(string Name, string Preview) : ChatEvent;

public sealed record SourcesEvent(IReadOnlyList<SearchResult> Sources) : ChatEvent;

public sealed record ErrorEvent(string Message) : ChatEvent;

public sealed record DoneEvent : ChatEvent;

/// <summary>一次工具呼叫的紀錄，存進資料庫讓歷史對話也能展開看。</summary>
public record ToolTrace(string Name, string Arguments, string Result);

public static class ChatJson
{
    /// <summary>存進資料庫的 JSON 設定：camelCase，中文不轉成 \uXXXX（方便人直接看資料庫）。</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
