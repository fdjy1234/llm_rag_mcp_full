namespace LlmRag.Web.Components.Chat;

/// <summary>畫面上一次工具呼叫的狀態。Result 還是 null 代表正在執行。</summary>
public class ToolVm
{
    public string Name { get; init; } = "";
    public string Arguments { get; init; } = "";
    public string? Result { get; set; }

    public bool Running => Result is null;
    public bool Failed => Result?.StartsWith("錯誤：") == true;
}

/// <summary>畫面上的一則訊息（使用者或助理）。</summary>
public class ChatMessageVm
{
    public string Role { get; init; } = "user";
    public string Text { get; set; } = "";
    public List<ToolVm> Tools { get; } = [];
    public IReadOnlyList<LlmRag.Core.Rag.SearchResult> Sources { get; set; } = [];
    public bool Streaming { get; set; }
    public bool Stopped { get; set; }
    public string? Error { get; set; }

    public bool IsUser => Role == "user";
}

public static class ToolNames
{
    /// <summary>工具的中文顯示名稱；沒登記過的（例如日後新增的 MCP 工具）直接顯示原名。</summary>
    public static string Display(string name) => name switch
    {
        "search_knowledge" => "搜尋知識庫",
        "search_documents" => "搜尋文件（MCP）",
        "list_documents" => "列出文件（MCP）",
        "read_document" => "讀取文件（MCP）",
        "get_weather" => "查詢天氣（MCP）",
        "get_current_time" => "取得時間（MCP）",
        _ => name,
    };
}
