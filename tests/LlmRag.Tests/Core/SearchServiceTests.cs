using System.Text;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Pgvector;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class SearchServiceTests(PostgresFixture pg)
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private async Task<(DocumentService Docs, SearchService Search, FakeEmbedder Embedder)> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        return (new DocumentService(factory, embedder), new SearchService(factory, embedder), embedder);
    }

    [Fact]
    public async Task Search_EmptyLibrary_ReturnsEmpty_WithoutEmbedding()
    {
        var (_, search, embedder) = await CreateAsync();

        Assert.Empty(await search.SearchAsync("咖啡"));
        Assert.Equal(0, embedder.CallCount);
    }

    [Fact]
    public async Task Search_FindsByVector_AndReturnsSourceInfo()
    {
        var (docs, search, _) = await CreateAsync();
        await docs.ImportAsync("coffee.md", Utf8("我們賣咖啡"));
        await docs.ImportAsync("refund.md", Utf8("請辦理退貨"));

        var hits = await search.SearchAsync("咖啡", topK: 2);

        Assert.Equal("coffee.md", hits[0].FileName);
        Assert.Equal(0, hits[0].ChunkIndex);
        Assert.Contains("咖啡", hits[0].Text);
        Assert.True(hits[0].Score > 0);
    }

    [Fact]
    public async Task Search_FindsByKeywordWhenVectorIsNeutral()
    {
        // 兩份文件向量完全相同（都落在第 2 維），只有關鍵字能區分
        var (docs, search, _) = await CreateAsync();
        await docs.ImportAsync("a.md", Utf8("其他無關內容"));
        await docs.ImportAsync("b.md", Utf8("星河公司簡介"));

        var hits = await search.SearchAsync("星河", topK: 2);

        Assert.Equal("b.md", hits[0].FileName);
    }

    [Fact]
    public async Task Search_HybridRanksDocInBothListsFirst()
    {
        var (docs, search, _) = await CreateAsync();
        await docs.ImportAsync("only-keyword.md", Utf8("星河"));
        await docs.ImportAsync("only-vector.md", Utf8("咖啡館"));
        await docs.ImportAsync("both.md", Utf8("星河咖啡"));

        var hits = await search.SearchAsync("咖啡 星河", topK: 3);

        Assert.Equal("both.md", hits[0].FileName);
    }

    [Fact]
    public async Task Search_IgnoresFailedDocuments()
    {
        var (docs, search, embedder) = await CreateAsync();
        embedder.FailNext = true;
        await docs.ImportAsync("bad.md", Utf8("咖啡"));

        Assert.Empty(await search.SearchAsync("咖啡"));
    }

    [Fact]
    public async Task Search_RespectsTopK()
    {
        var (docs, search, _) = await CreateAsync();
        for (var i = 0; i < 5; i++) await docs.ImportAsync($"d{i}.md", Utf8($"咖啡 {i}"));

        Assert.Equal(2, (await search.SearchAsync("咖啡", topK: 2)).Count);
    }

    [Fact]
    public async Task Search_BlankQuery_ReturnsEmpty()
    {
        var (docs, search, _) = await CreateAsync();
        await docs.ImportAsync("a.md", Utf8("咖啡"));

        Assert.Empty(await search.SearchAsync("   "));
    }

    [Fact]
    public async Task Search_QueryWithSqlWildcards_IsTreatedAsLiteralText()
    {
        var (docs, search, _) = await CreateAsync();
        await docs.ImportAsync("a.md", Utf8("折扣 100% 全額"));
        await docs.ImportAsync("b.md", Utf8("完全不同的內容"));

        var hits = await search.SearchAsync("100%", topK: 1);

        Assert.Equal("a.md", hits[0].FileName);
    }

    /// <summary>直接看關鍵字那一份排名的段落文字，不受向量排名影響。</summary>
    private async Task<IReadOnlyList<string>> KeywordRankAsync(string query, params string[] texts)
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        await using var db = factory.CreateDbContext();
        var doc = new Document { FileName = "a.txt", Status = DocumentStatus.Ready, ChunkCount = texts.Length };
        doc.Chunks = texts.Select((text, i) => new DocumentChunk { Index = i, Text = text, Embedding = new Vector(FakeEmbedder.Vectorize(text)) }).ToList();
        db.Documents.Add(doc);
        await db.SaveChangesAsync();

        var (_, keyword) = await new SearchService(factory, new FakeEmbedder()).RankAsync(query);
        var byId = doc.Chunks.ToDictionary(c => c.Id, c => c.Text);
        return keyword.Select(id => byId[id]).ToList();
    }

    [Fact]
    public async Task Keyword_RareTermOutranksSeveralCommonTerms()
    {
        var ranked = await KeywordRankAsync("可以 最晚 星河", "最晚可以一", "最晚可以二", "最晚可以三", "星河");

        Assert.Equal("星河", ranked[0]);
    }

    [Fact]
    public async Task Keyword_ChunkSharingOnlyAFewCommonCharacters_IsNotAMatch()
    {
        // 只碰巧都有「可以」：和問題無關，不該擠掉向量搜尋找到的段落
        Assert.Empty(await KeywordRankAsync("禮拜六最晚幾點可以去店裡", "鮮奶可以向合格廠商採購", "營業時間到二十二點"));
    }

    [Fact]
    public async Task Keyword_CodeMatch_CountsEvenInALongQuestion()
    {
        var ranked = await KeywordRankAsync("機器螢幕突然顯示 E-17 請問我現在應該要怎麼處理比較好", "E-71 感測器故障", "E-17 水位過低");

        Assert.Equal(["E-17 水位過低"], ranked);
    }

    [Fact]
    public async Task Keyword_FindsBestMatchAmongManyCandidates()
    {
        var texts = Enumerable.Range(0, 600).Select(i => $"共同 {i}").Append("共同 星河").ToArray();

        Assert.Equal("共同 星河", (await KeywordRankAsync("共同 星河", texts))[0]);
    }
}
