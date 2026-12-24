using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Eval;

/// <summary>一題的檢索結果：三種排名方式各自的清單，以及最相近段落的餘弦相似度。</summary>
public record RetrievalResult(EvalQuestion Question, IReadOnlyDictionary<string, IReadOnlyList<RankedChunk>> Rankings, double TopSimilarity);

public static class RetrievalEval
{
    /// <summary>產品實際使用的方式；其他兩種用來看各自的貢獻。</summary>
    public const string Hybrid = "混合（目前使用）";
    public const string Vector = "只用向量";
    public const string Keyword = "只用關鍵字";
    public static readonly string[] Methods = [Hybrid, Vector, Keyword];

    /// <summary>SearchAsync 的預設段數，也就是模型實際看得到的段數。</summary>
    public const int TopK = 4;

    public static async Task<IReadOnlyList<RetrievalResult>> RunAsync(
        IReadOnlyList<EvalQuestion> questions, SearchService search, IDbContextFactory<AppDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var chunks = await db.Chunks.Select(c => new { c.Id, c.Document.FileName, c.Text })
            .ToDictionaryAsync(c => c.Id, c => new RankedChunk(c.FileName, c.Text));

        var results = new List<RetrievalResult>();
        foreach (var question in questions)
        {
            var (vector, keyword) = await search.RankAsync(question.Question);
            IReadOnlyList<RankedChunk> Resolve(IEnumerable<Guid> ids) => ids.Select(id => chunks[id]).ToList();
            var vectorIds = vector.Select(v => v.Id).ToList();
            results.Add(new RetrievalResult(question, new Dictionary<string, IReadOnlyList<RankedChunk>>
            {
                [Hybrid] = Resolve(Rrf.Merge(vectorIds, keyword).Select(m => m.Id)),
                [Vector] = Resolve(vectorIds),
                [Keyword] = Resolve(keyword),
            }, 1 - vector[0].Distance));
        }
        return results;
    }
}
