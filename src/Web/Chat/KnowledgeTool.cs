using System.ComponentModel;
using System.Text;
using LlmRag.Core.Rag;
using Microsoft.Extensions.AI;

namespace LlmRag.Web.Chat;

/// <summary>
/// 把 RAG 搜尋包成 LLM 可以呼叫的工具。模型自己決定何時需要查資料，查到的段落再由模型整理成回答。
/// onHits 讓呼叫端收集「這次回答用到了哪些來源」，好顯示在介面上。
/// </summary>
public static class KnowledgeTool
{
    public const string Name = "search_knowledge";

    public static AIFunction Create(SearchService search, Action<IReadOnlyList<SearchResult>> onHits) =>
        AIFunctionFactory.Create(
            async ([Description("要查詢的問題或關鍵字")] string query, CancellationToken ct) =>
            {
                IReadOnlyList<SearchResult> hits;
                try
                {
                    hits = await search.SearchAsync(query, ct: ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return $"錯誤：知識庫搜尋失敗（{ex.Message}）";
                }

                if (hits.Count == 0) return "知識庫中沒有相關資料。";
                onHits(hits);

                var sb = new StringBuilder();
                foreach (var hit in hits)
                    sb.AppendLine($"[來源: {hit.FileName}｜第 {hit.ChunkIndex + 1} 段]\n{hit.Text}\n");
                return sb.ToString();
            },
            name: Name,
            description: "在使用者上傳的知識庫文件中做語意＋關鍵字搜尋，回傳最相關的段落與來源檔名。");
}
