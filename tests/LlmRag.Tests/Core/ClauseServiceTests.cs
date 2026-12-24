using System.Text;
using LlmRag.Core;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class ClauseServiceTests(PostgresFixture pg)
{
    private sealed record Rig(ClauseService Clauses, DocumentService Docs, SearchService Search, TestDbFactory Factory)
    {
        public async Task<Guid> AddAsync(string text, DateOnly from, string name = "條款", bool process = true)
        {
            var queued = await Clauses.QueueVersionAsync("車險", name, ClauseKind.PolicyTerms, from, "上傳檔.md", Encoding.UTF8.GetBytes(text), new Actor("條管"));
            if (process) await Docs.ProcessAsync(queued.DocumentId);
            return queued.DocumentId;
        }
    }

    private async Task<Rig> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var docs = new DocumentService(factory, new FakeEmbedder());
        return new Rig(new ClauseService(factory, docs), docs, new SearchService(factory, new FakeEmbedder()), factory);
    }

    private static readonly DateOnly Past = new(2025, 1, 1), Newer = new(2026, 1, 1), Future = new(2999, 1, 1);

    [Fact]
    public async Task NewVersion_KeepsOldVersionAndOriginalFile()
    {
        var rig = await CreateAsync();
        var first = await rig.AddAsync("自負額三千", Past);
        await rig.AddAsync("自負額五千", Newer);

        var clause = Assert.Single(await rig.Clauses.ListAsync());

        Assert.Equal([Newer, Past], clause.Versions.Select(v => v.EffectiveFrom!.Value));
        Assert.Contains("2025-01-01 生效", clause.Versions[1].FileName);   // 引用來源看得出是哪一版
        Assert.Equal("自負額三千", (await rig.Docs.GetAsync(first))!.Content);
        var file = await rig.Clauses.GetFileAsync(first);
        Assert.Equal(("上傳檔.md", "自負額三千"), (file!.FileName, Encoding.UTF8.GetString(file.Bytes)));
    }

    [Fact]
    public async Task SameEffectiveDate_CannotOverwrite()
    {
        var rig = await CreateAsync();
        var id = await rig.AddAsync("原文", Past);

        await Assert.ThrowsAsync<ImportException>(() => rig.AddAsync("改過的內容", Past));

        Assert.Equal("原文", (await rig.Docs.GetAsync(id))!.Content);
    }

    [Fact]
    public async Task SameEffectiveDate_AfterFailedImport_CanRetry()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var docs = new DocumentService(factory, new FakeEmbedder { FailNext = true });
        var rig = new Rig(new ClauseService(factory, docs), docs, new SearchService(factory, new FakeEmbedder()), factory);
        await rig.AddAsync("第一次", Past);

        var id = await rig.AddAsync("第二次", Past);

        Assert.Equal("第二次", (await docs.GetAsync(id))!.Content);
        Assert.Equal("第二次", Encoding.UTF8.GetString((await rig.Clauses.GetFileAsync(id))!.Bytes));
    }

    [Fact]
    public async Task GeneralSearch_UsesOnlyVersionInForceToday()
    {
        var rig = await CreateAsync();
        await rig.AddAsync("咖啡舊版", Past);
        await rig.AddAsync("咖啡現行版", Newer);
        await rig.AddAsync("咖啡未來版", Future);
        await rig.Docs.ImportAsync("一般.md", Encoding.UTF8.GetBytes("咖啡一般文件"));

        var texts = string.Join('\n', (await rig.Search.SearchAsync("咖啡", topK: 10)).Select(h => h.Text));

        Assert.Contains("現行版", texts);
        Assert.Contains("一般文件", texts);
        Assert.DoesNotContain("舊版", texts);
        Assert.DoesNotContain("未來版", texts);
    }

    [Fact]
    public async Task Search_CanBeLimitedToGivenVersions()
    {
        var rig = await CreateAsync();
        var old = await rig.AddAsync("咖啡舊版", Past);
        await rig.AddAsync("咖啡現行版", Newer);

        var hit = Assert.Single(await rig.Search.SearchAsync("咖啡", topK: 10, documentIds: [old]));

        Assert.Contains("舊版", hit.Text);
        Assert.Empty(await rig.Search.SearchAsync("咖啡", topK: 10, documentIds: []));
    }

    /// <summary>HNSW 索引先取最近的一批再過濾；舊版段落很多時，適用版本不能因此找不到。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_IsNotCrowdedOutByCloserChunksOfOtherVersions(bool limited)
    {
        var rig = await CreateAsync();
        var old = await rig.AddAsync("x", Past);
        var current = await rig.AddAsync("其他內容", Newer);
        await using (var db = rig.Factory.CreateDbContext())
        {
            db.Chunks.AddRange(Enumerable.Range(1, 2000).Select(i => new DocumentChunk
            {
                DocumentId = old, Index = i, Text = "x", Embedding = new Pgvector.Vector(FakeEmbedder.Vectorize("咖啡")),
            }));
            await db.SaveChangesAsync();
            // 資料少時資料庫不會用 HNSW 索引；關掉排序，讓它能用就一定用
            await db.Database.ExecuteSqlRawAsync("""DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET enable_sort = off', current_database()); END $$""");
        }

        var hit = Assert.Single(await rig.Search.SearchAsync("咖啡", documentIds: limited ? [current] : null));

        Assert.Equal(current, hit.DocumentId);
    }

    [Fact]
    public async Task Samples_AreLoadedOnce()
    {
        var rig = await CreateAsync();

        Assert.Equal(5, (await rig.Clauses.QueueSamplesAsync(new Actor("條管"))).Count);
        Assert.Empty(await rig.Clauses.QueueSamplesAsync(new Actor("條管")));
    }

    [Fact]
    public async Task OrdinaryUpload_CannotOverwriteClauseVersion()
    {
        var rig = await CreateAsync();
        var id = await rig.AddAsync("原文", Past);
        var name = (await rig.Docs.GetAsync(id))!.FileName;

        await Assert.ThrowsAsync<ImportException>(() => rig.Docs.ImportAsync(name, Encoding.UTF8.GetBytes("竄改")));

        Assert.Equal("原文", (await rig.Docs.GetAsync(id))!.Content);
    }

    [Theory]
    [InlineData("", "條款")]
    [InlineData("車險", " ")]
    public async Task MissingLineOrName_IsRejected(string line, string name)
    {
        var rig = await CreateAsync();

        await Assert.ThrowsAsync<ImportException>(() =>
            rig.Clauses.QueueVersionAsync(line, name, ClauseKind.PolicyTerms, Past, "a.md", "x"u8.ToArray(), new Actor("條管")));
    }

    [Fact]
    public async Task RejectedFile_LeavesNoEmptyClause()
    {
        var rig = await CreateAsync();

        await Assert.ThrowsAsync<ImportException>(() =>
            rig.Clauses.QueueVersionAsync("車險", "條款", ClauseKind.PolicyTerms, Past, "a.xlsx", "x"u8.ToArray(), new Actor("條管")));

        Assert.Empty(await rig.Clauses.ListAsync());
    }
}
