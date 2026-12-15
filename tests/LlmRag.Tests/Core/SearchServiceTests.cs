using System.Text;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;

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
}
