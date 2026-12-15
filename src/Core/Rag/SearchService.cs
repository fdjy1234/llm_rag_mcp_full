using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace LlmRag.Core.Rag;

public record SearchResult(Guid DocumentId, string FileName, int ChunkIndex, string Text, double Score);

/// <summary>
/// 混合搜尋：向量（語意相近）+ 關鍵字（字面命中），兩份排名用 RRF 合併。
/// 向量擅長「意思像」，關鍵字擅長專有名詞與數字，合併後兩邊的弱點互補。
/// </summary>
public class SearchService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    private const int CandidatesPerList = 20;

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK = 4, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0 || topK <= 0) return [];

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ready = db.Chunks.Where(c => c.Document.Status == DocumentStatus.Ready);
        if (!await ready.AnyAsync(ct)) return [];

        // 1) 向量排名
        var queryVector = new Vector((await embedder.GenerateVectorAsync(query, cancellationToken: ct)).ToArray());
        var vectorRanked = await ready
            .OrderBy(c => c.Embedding.CosineDistance(queryVector))
            .Take(CandidatesPerList)
            .Select(c => c.Id)
            .ToListAsync(ct);

        // 2) 關鍵字排名：資料庫先用 ILIKE 篩出候選，再依「命中幾個詞」排序
        var keywordRanked = await KeywordRankAsync(ready, query, ct);

        // 3) 合併
        var merged = Rrf.Merge(vectorRanked, keywordRanked).Take(topK).ToList();
        var ids = merged.Select(m => m.Id).ToList();
        var rows = await db.Chunks.Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.DocumentId, c.Document.FileName, c.Index, c.Text })
            .ToDictionaryAsync(c => c.Id, ct);

        return merged
            .Select(m => (m, rows[m.Id]))
            .Select(x => new SearchResult(x.Item2.DocumentId, x.Item2.FileName, x.Item2.Index, x.Item2.Text, x.m.Score))
            .ToList();
    }

    private static async Task<IReadOnlyList<Guid>> KeywordRankAsync(IQueryable<DocumentChunk> ready, string query, CancellationToken ct)
    {
        var terms = QueryTerms.Extract(query);
        if (terms.Count == 0) return [];

        var patterns = terms.Select(t => "%" + QueryTerms.EscapeLike(t) + "%").ToArray();
        var candidates = await ready
            .Where(c => patterns.Any(p => EF.Functions.ILike(c.Text, p)))
            .Select(c => new { c.Id, c.Text })
            .Take(500)
            .ToListAsync(ct);

        return candidates
            .Select(c => (c.Id, Hits: terms.Count(t => c.Text.Contains(t, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Hits > 0)
            .OrderByDescending(x => x.Hits).ThenBy(x => x.Id)
            .Take(CandidatesPerList)
            .Select(x => x.Id)
            .ToList();
    }
}
