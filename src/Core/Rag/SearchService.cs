using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace LlmRag.Core.Rag;

public record SearchResult(Guid DocumentId, string FileName, int ChunkIndex, string Text, double Score, int? Page = null)
{
    /// <summary>給人看的位置：有頁碼就用頁碼，否則用段落序號。</summary>
    public string Location() => Page is { } page ? $"第 {page} 頁" : $"第 {ChunkIndex + 1} 段";
}

/// <summary>
/// 混合搜尋：向量（語意相近）+ 關鍵字（字面命中），兩份排名用 RRF 合併。
/// 向量擅長「意思像」，關鍵字擅長專有名詞與數字，合併後兩邊的弱點互補。
/// </summary>
public class SearchService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    private const int CandidatesPerList = 20;

    /// <summary>
    /// 命中的詞至少要佔問題總權重的比例。用 eval/ 比較時 0.2–0.3 的結果相同，取中間值。
    /// </summary>
    private const double MinKeywordCoverage = 0.25;

    /// <summary>
    /// documentIds 為 null 時搜尋一般文件與「今天有效」的條款版本；有給時只搜尋指定的文件（例如依案件基準日選出的版本）。
    /// </summary>
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK = 4, CancellationToken ct = default, IReadOnlyCollection<Guid>? documentIds = null)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0 || topK <= 0) return [];

        var (vectorRanked, keywordRanked) = await RankAsync(query, ct, documentIds);

        // 3) 合併
        var merged = Rrf.Merge(vectorRanked.Select(v => v.Id).ToList(), keywordRanked).Take(topK).ToList();
        var ids = merged.Select(m => m.Id).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Chunks.Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.DocumentId, c.Document.FileName, c.Index, c.Text, c.Page })
            .ToDictionaryAsync(c => c.Id, ct);

        return merged
            .Select(m => (m, rows[m.Id]))
            .Select(x => new SearchResult(x.Item2.DocumentId, x.Item2.FileName, x.Item2.Index, x.Item2.Text, x.m.Score, x.Item2.Page))
            .ToList();
    }

    /// <summary>合併前的兩份排名（向量附餘弦距離）。分開來是為了讓 eval/ 能評估各自的效果。</summary>
    internal async Task<(IReadOnlyList<(Guid Id, double Distance)> Vector, IReadOnlyList<Guid> Keyword)> RankAsync(
        string query, CancellationToken ct = default, IReadOnlyCollection<Guid>? documentIds = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var searchable = await SearchableDocumentsAsync(db, documentIds, ct);
        var ready = db.Chunks.Where(c => searchable.Contains(c.DocumentId));
        if (!await ready.AnyAsync(ct)) return ([], []);

        // 1) 向量排名
        var queryVector = new Vector((await embedder.GenerateVectorAsync(query, cancellationToken: ct)).ToArray());
        // 加 0 讓查詢不走 HNSW 索引，逐段精確比較。HNSW 先取最近的一批再過濾，舊版條款多時適用版本的段落可能整批被濾掉。
        // 精確比較 2 萬段約 75 毫秒；資料多到數十萬段時再考慮改回索引。
        var vectorRanked = await ready
            .OrderBy(c => c.Embedding.CosineDistance(queryVector) + 0)
            .Take(CandidatesPerList)
            .Select(c => new { c.Id, Distance = c.Embedding.CosineDistance(queryVector) })
            .ToListAsync(ct);

        // 2) 關鍵字排名
        var keywordRanked = await KeywordRankAsync(db, query, searchable, ct);

        return (vectorRanked.Select(v => (v.Id, v.Distance)).ToList(), keywordRanked);
    }

    private static Task<Guid[]> SearchableDocumentsAsync(AppDbContext db, IReadOnlyCollection<Guid>? documentIds, CancellationToken ct)
    {
        var ready = db.Documents.Where(d => d.Status == DocumentStatus.Ready);
        if (documentIds is not null) return ready.Where(d => documentIds.Contains(d.Id)).Select(d => d.Id).ToArrayAsync(ct);

        var today = TaiwanTime.Today;
        return ready
            .Where(d => d.ClauseId == null || (d.EffectiveFrom <= today
                && !db.Documents.Any(n => n.ClauseId == d.ClauseId && n.EffectiveFrom <= today && n.EffectiveFrom > d.EffectiveFrom)))
            .Select(d => d.Id).ToArrayAsync(ct);
    }

    /// <summary>
    /// 關鍵字排名：詞越少見分數越高（IDF），所以「可以」「多少」這類到處都有的字組影響很小。
    /// 命中的詞佔整個問題的比重太低時視為巧合，不列入；否則它會在合併時擠掉向量搜尋找到的正確段落。
    /// 完整命中型號或錯誤代碼則一律列入，因為那正是向量搜尋的弱點。
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> KeywordRankAsync(AppDbContext db, string query, Guid[] searchable, CancellationToken ct)
    {
        var terms = QueryTerms.Extract(query).ToArray();
        if (terms.Length == 0) return [];

        var patterns = terms.Select(t => "%" + QueryTerms.EscapeLike(t) + "%").ToArray();
        var codes = terms.Select(QueryTerms.IsCode).ToArray();
        return await db.Database.SqlQuery<Guid>($"""
            WITH ready AS (
                SELECT c."Id", c."Text" FROM "Chunks" c WHERE c."DocumentId" = ANY({searchable})
            ), terms AS (
                SELECT * FROM unnest({terms}, {patterns}, {codes}) AS t(term, pattern, is_code)
            ), hits AS (
                SELECT r."Id", t.term, t.is_code FROM ready r JOIN terms t ON r."Text" ILIKE t.pattern
            ), weights AS (
                SELECT t.term, ln(1 + (n.total - count(h."Id") + 0.5) / (count(h."Id") + 0.5)) AS weight
                FROM terms t CROSS JOIN (SELECT count(*) AS total FROM ready) n LEFT JOIN hits h ON h.term = t.term
                GROUP BY t.term, n.total
            )
            SELECT h."Id" AS "Value" FROM hits h JOIN weights w ON w.term = h.term
            GROUP BY h."Id"
            HAVING sum(w.weight) >= {MinKeywordCoverage} * (SELECT sum(weight) FROM weights) OR bool_or(h.is_code)
            ORDER BY sum(w.weight) DESC, h."Id"
            LIMIT {CandidatesPerList}
            """).ToListAsync(ct);
    }
}
