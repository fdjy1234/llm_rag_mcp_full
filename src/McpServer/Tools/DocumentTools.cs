using System.ComponentModel;
using System.Text;
using LlmRag.McpServer.Remote;
using ModelContextProtocol.Server;

namespace LlmRag.McpServer.Tools;

public record DocumentSummary(Guid Id, string FileName, string Status, int ChunkCount, string? Error);

public record DocumentDetail(Guid Id, string FileName, string Status, int ChunkCount, string? Error, string Content);

public record SearchHit(Guid DocumentId, string FileName, int ChunkIndex, string Text, double Score, int? Page = null);

/// <summary>
/// 文件庫工具。資料不在這個行程裡：每個工具都是透過「遠端 API 後端」去呼叫 Web 應用的 /api/documents。
/// 工具永遠回傳字串；失敗時以「錯誤：」開頭，讓模型可以把原因告訴使用者。
/// </summary>
[McpServerToolType]
public class DocumentTools(IHttpClientFactory httpClientFactory)
{
    private const int MaxContentChars = 8000;

    private RemoteApiClient Api => new(httpClientFactory.CreateClient("documents"));

    [McpServerTool(Name = "list_documents"), Description("列出知識庫中所有文件（id、檔名、狀態、段數）。")]
    public async Task<string> ListDocumentsAsync(CancellationToken ct = default)
    {
        var result = await Api.GetJsonAsync<List<DocumentSummary>>("/api/documents", ct);
        if (result.Error is not null) return $"錯誤：{result.Error}";
        if (result.Value!.Count == 0) return "知識庫目前沒有任何文件。";

        return string.Join('\n', result.Value.Select(d =>
            $"{d.Id} | {d.FileName} | {d.Status} | {d.ChunkCount} 段" + (d.Error is null ? "" : $" | 錯誤：{d.Error}")));
    }

    [McpServerTool(Name = "read_document"), Description("讀取知識庫中某份文件的內文。內容太長時會截斷。")]
    public async Task<string> ReadDocumentAsync([Description("文件 id（用 list_documents 取得）")] string id, CancellationToken ct = default)
    {
        if (!Guid.TryParse(id, out var guid)) return "錯誤：id 格式不正確";

        var result = await Api.GetJsonAsync<DocumentDetail>($"/api/documents/{guid}", ct);
        if (result.StatusCode == 404) return $"錯誤：找不到文件 {guid}";
        if (result.Error is not null) return $"錯誤：{result.Error}";

        var doc = result.Value!;
        var content = doc.Content;
        var sb = new StringBuilder($"文件：{doc.FileName}\n\n");
        if (content.Length > MaxContentChars)
        {
            var cut = char.IsHighSurrogate(content[MaxContentChars - 1]) ? MaxContentChars - 1 : MaxContentChars;
            sb.Append(content, 0, cut).Append($"\n…（內容過長，已截斷；全文共 {content.Length} 字）");
        }
        else
        {
            sb.Append(content);
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "search_documents"), Description("用語意與關鍵字混合搜尋知識庫，回傳最相關的段落與來源檔名。")]
    public async Task<string> SearchDocumentsAsync([Description("要搜尋的問題或關鍵字")] string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "錯誤：請提供查詢內容";

        var result = await Api.GetJsonAsync<List<SearchHit>>($"/api/search?q={Uri.EscapeDataString(query)}&topK=4", ct);
        if (result.Error is not null) return $"錯誤：{result.Error}";
        if (result.Value!.Count == 0) return "沒有找到相關內容。";

        return string.Join("\n\n", result.Value.Select(h =>
            $"[來源: {h.FileName}｜{(h.Page is { } page ? $"第 {page} 頁" : $"第 {h.ChunkIndex + 1} 段")}｜分數 {h.Score:F3}]\n{h.Text}"));
    }
}
