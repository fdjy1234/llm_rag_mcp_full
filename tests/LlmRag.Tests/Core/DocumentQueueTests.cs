using System.Text;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Core;

/// <summary>先存起來、再於背景處理：QueueAsync → ProcessAsync。</summary>
[Collection("postgres")]
public class DocumentQueueTests(PostgresFixture pg)
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>每次計算 embedding 前先執行 before，用來在處理途中插入事件。</summary>
    private sealed class HookedEmbedder(Func<CancellationToken, Task> before) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly FakeEmbedder _inner = new();
        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            await before(cancellationToken);
            return await _inner.GenerateAsync(values, options, cancellationToken);
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async Task<Document> SingleAsync(TestDbFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.Documents.Include(d => d.Chunks).SingleAsync();
    }

    [Fact]
    public async Task Queue_ReturnsBeforeEmbedding_ThenProcessCompletes()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        var service = new DocumentService(factory, embedder);

        var queued = await service.QueueAsync("a.md", Utf8("咖啡"));

        Assert.Equal(0, embedder.CallCount);
        Assert.False(queued.Unchanged);
        Assert.True((await SingleAsync(factory)).IsProcessing);
        Assert.Equal([queued.DocumentId], await service.GetPendingIdsAsync());

        await service.ProcessAsync(queued.DocumentId);

        var doc = await SingleAsync(factory);
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.False(doc.IsProcessing);
        Assert.Single(doc.Chunks);
        Assert.Empty(await service.GetPendingIdsAsync());
    }

    [Fact]
    public async Task Queue_UpdateOfReadyDocument_KeepsOldVersionUntilProcessed()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder());
        await service.ImportAsync("a.md", Utf8("舊版"));

        var queued = await service.QueueAsync("a.md", Utf8("新版"));

        var waiting = await SingleAsync(factory);
        Assert.Equal((DocumentStatus.Ready, "舊版", true), (waiting.Status, waiting.Content, waiting.IsProcessing));

        await service.ProcessAsync(queued.DocumentId);
        Assert.Equal("新版", (await SingleAsync(factory)).Content);
    }

    [Fact]
    public async Task Process_StoppedByShutdown_CanBeResumed()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        using var cts = new CancellationTokenSource();
        var stopping = new DocumentService(factory, new HookedEmbedder(ct => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }));
        var queued = await stopping.QueueAsync("a.md", Utf8("咖啡"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.ProcessAsync(queued.DocumentId, cts.Token));

        var restarted = new DocumentService(factory, new FakeEmbedder());
        Assert.Equal(0, await restarted.MarkInterruptedAsFailedAsync());   // 內容還在，不算失敗
        await restarted.ProcessAsync(Assert.Single(await restarted.GetPendingIdsAsync()));
        Assert.Equal(DocumentStatus.Ready, (await SingleAsync(factory)).Status);
    }

    [Fact]
    public async Task Process_RecordsProgress()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var seen = new List<(int, int)>();
        var service = new DocumentService(factory, new HookedEmbedder(async _ =>
        {
            var d = await SingleAsync(factory);
            seen.Add((d.ProcessedChunks, d.TotalChunks));
        }));
        var text = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"# 第 {i} 節\n內容"));

        var queued = await service.QueueAsync("a.md", Utf8(text));
        await service.ProcessAsync(queued.DocumentId);

        Assert.Equal([(0, 20), (16, 20)], seen);
    }

    [Fact]
    public async Task Process_DocumentDeletedMeanwhile_StaysDeleted()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        DocumentService? service = null;
        Guid id = default;
        service = new DocumentService(factory, new HookedEmbedder(_ => service!.DeleteAsync(id)));
        id = (await service.QueueAsync("a.md", Utf8("咖啡"))).DocumentId;

        await service.ProcessAsync(id);

        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.Documents.ToListAsync());
        Assert.Empty(await db.Chunks.ToListAsync());
    }

    [Fact]
    public async Task Process_NewerUploadMeanwhile_NewestWins()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        DocumentService? service = null;
        var uploaded = false;
        service = new DocumentService(factory, new HookedEmbedder(async _ =>
        {
            if (uploaded) return;
            uploaded = true;
            await service!.QueueAsync("a.txt", Utf8("第二版"));
        }));
        var queued = await service.QueueAsync("a.txt", Utf8("第一版"));

        await service.ProcessAsync(queued.DocumentId);

        var doc = await SingleAsync(factory);
        Assert.Equal(("第二版", false), (doc.Content, doc.IsProcessing));
        Assert.Equal(["第二版"], doc.Chunks.Select(c => c.Text));
    }

    [Fact]
    public async Task Queue_OriginalContentAgain_CancelsPendingUpdate()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder());
        await service.ImportAsync("a.md", Utf8("原版"));
        await service.QueueAsync("a.md", Utf8("改版"));

        Assert.True((await service.QueueAsync("a.md", Utf8("原版"))).Unchanged);

        Assert.Empty(await service.GetPendingIdsAsync());
    }

    [Fact]
    public async Task Reindex_RecomputesChunksFromStoredContent()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        var service = new DocumentService(factory, embedder);
        var id = (await service.ImportAsync("a.txt", Utf8("咖啡"))).DocumentId;
        await using (var db = factory.CreateDbContext())   // 模擬舊版切段方式留下的結果
            await db.Chunks.ExecuteUpdateAsync(s => s.SetProperty(c => c.Text, "舊的切法"));

        Assert.True(await service.QueueReindexAsync(id));
        await service.ProcessAsync(id);

        Assert.Equal(2, embedder.CallCount);
        Assert.Equal(["咖啡"], (await SingleAsync(factory)).Chunks.Select(c => c.Text));
        Assert.False(await service.QueueReindexAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Reindex_AfterFailedFirstImport_Retries()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder { FailNext = true });
        var failed = await service.ImportAsync("a.md", Utf8("咖啡"));
        Assert.Equal(ImportOutcome.Failed, failed.Outcome);

        Assert.True(await service.QueueReindexAsync(failed.DocumentId));
        await service.ProcessAsync(failed.DocumentId);

        Assert.Equal(DocumentStatus.Ready, (await SingleAsync(factory)).Status);
    }

    [Fact]
    public async Task ImportPdf_SearchResultCarriesPage()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder());
        await service.ImportAsync("保險合約.pdf", Fixtures.Read("保險合約.pdf"));

        var hits = await new SearchService(factory, new FakeEmbedder()).SearchAsync("第一審管轄法院");

        Assert.Equal(3, hits[0].Page);
        Assert.Contains("第四條 爭議處理", hits[0].Text);
        Assert.Equal("第 3 頁", hits[0].Location());
    }
}
