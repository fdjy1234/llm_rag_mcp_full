using System.Text;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace LlmRag.Tests.Core;

/// <summary>最終審查找到的匯入邊界：NUL 位元組、同檔名並行匯入、中途取消。</summary>
[Collection("postgres")]
public class DocumentServiceRobustnessTests(PostgresFixture pg)
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>文字含有 gate 指定的標記時會卡住，直到測試放行或呼叫端取消。</summary>
    private sealed class GatedEmbedder(string blockMarker) : IEmbeddingGenerator<string, Embedding<float>>
    {
        private readonly FakeEmbedder _inner = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (values.Any(v => v.Contains(blockMarker)))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await _inner.GenerateAsync(values, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Import_NulBytes_RejectedWithoutResidue()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder());

        await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("bin.txt", Utf8("abc\0def")));

        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.Documents.ToListAsync());
    }

    [Fact]
    public async Task Import_NulBytesOverExistingDoc_KeepsOldChunks()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var service = new DocumentService(factory, new FakeEmbedder());
        await service.ImportAsync("a.md", Utf8("咖啡"));

        await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("a.md", Utf8("咖啡\0壞")));

        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Single(doc.Chunks);
    }

    [Fact]
    public async Task Import_SameFileConcurrently_ReplacesInsteadOfAccumulating()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new GatedEmbedder("舊版");
        var service = new DocumentService(factory, embedder);

        var v1 = service.ImportAsync("a.txt", Utf8("舊版內容"));
        await embedder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var v2 = service.ImportAsync("a.txt", Utf8("新版內容"));
        await Task.Delay(300);                 // 讓 v2 有機會（在沒有保護時）搶先完成
        embedder.Release.SetResult();
        await Task.WhenAll(v1, v2).WaitAsync(TimeSpan.FromSeconds(20));

        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Equal("新版內容", doc.Content);
        Assert.Equal(["新版內容"], doc.Chunks.Select(c => c.Text));
        Assert.Equal(1, doc.ChunkCount);
    }

    [Fact]
    public async Task Import_CancelledMidEmbedding_MarksDocumentFailedNotStuckProcessing()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new GatedEmbedder("卡住");
        var service = new DocumentService(factory, embedder);
        using var cts = new CancellationTokenSource();

        var import = service.ImportAsync("a.md", Utf8("卡住的內容"), cts.Token);
        await embedder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import);

        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.SingleAsync();
        Assert.Equal(DocumentStatus.Failed, doc.Status);
        Assert.NotNull(doc.Error);
    }

    [Fact]
    public async Task Import_UpdateInProgress_OldVersionStaysSearchable_AndSurvivesCancel()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new GatedEmbedder("卡住");
        var service = new DocumentService(factory, embedder);
        await service.ImportAsync("a.md", Utf8("舊版咖啡"));
        using var cts = new CancellationTokenSource();

        var update = service.ImportAsync("a.md", Utf8("卡住的新版"), cts.Token);
        await embedder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var during = await new SearchService(factory, new FakeEmbedder()).SearchAsync("咖啡");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update);

        Assert.Contains("舊版咖啡", Assert.Single(during).Text);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Equal("舊版咖啡", doc.Content);
        Assert.Single(doc.Chunks);
        Assert.NotNull(doc.Error);
    }
}
