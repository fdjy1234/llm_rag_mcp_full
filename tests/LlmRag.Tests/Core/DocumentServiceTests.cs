using System.Text;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class DocumentServiceTests(PostgresFixture pg)
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private async Task<(DocumentService Service, FakeEmbedder Embedder, TestDbFactory Factory)> CreateAsync()
    {
        var (factory, _) = await TestDb.CreateAsync(pg);
        var embedder = new FakeEmbedder();
        return (new DocumentService(factory, embedder), embedder, factory);
    }

    [Fact]
    public async Task Import_NewFile_CreatesReadyDocumentWithChunks()
    {
        var (service, _, factory) = await CreateAsync();

        var result = await service.ImportAsync("shop.md", Utf8("我們賣咖啡"));

        Assert.Equal(ImportOutcome.Created, result.Outcome);
        Assert.Equal(1, result.ChunkCount);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Equal("shop.md", doc.FileName);
        Assert.Equal("我們賣咖啡", doc.Content);
        Assert.Equal(1, doc.ChunkCount);
        Assert.Single(doc.Chunks);
    }

    [Fact]
    public async Task Import_SameContent_ReturnsUnchanged_AndDoesNotEmbed()
    {
        var (service, embedder, _) = await CreateAsync();
        var first = await service.ImportAsync("a.md", Utf8("咖啡"));
        var callsAfterFirst = embedder.CallCount;

        var second = await service.ImportAsync("a.md", Utf8("咖啡"));

        Assert.Equal(ImportOutcome.Unchanged, second.Outcome);
        Assert.Equal(first.DocumentId, second.DocumentId);
        Assert.Equal(callsAfterFirst, embedder.CallCount);
    }

    [Fact]
    public async Task Import_Markdown_ChunksByHeading_WithPathPrefix()
    {
        var (service, _, factory) = await CreateAsync();

        var result = await service.ImportAsync("p.md", Utf8("# 保單\n### 第一條 定義\n名詞定義。\n### 第二條 範圍\n承保範圍。"));

        Assert.Equal(2, result.ChunkCount);
        await using var db = factory.CreateDbContext();
        Assert.Equal(["保單 › 第一條 定義\n名詞定義。", "保單 › 第二條 範圍\n承保範圍。"],
            await db.Chunks.OrderBy(c => c.Index).Select(c => c.Text).ToListAsync());
    }

    [Fact]
    public async Task Import_DocumentChunkedByOlderVersion_IsRechunkedOnReupload()
    {
        var (service, _, factory) = await CreateAsync();
        const string content = "# 保單\n### 第一條\n內容";
        await using (var db = factory.CreateDbContext())
        {
            // 舊版只對內容算 hash（沒有切段版本）
            var oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Utf8(content)));
            db.Documents.Add(new Document { FileName = "p.md", Content = content, ContentHash = oldHash, Status = DocumentStatus.Ready, ChunkCount = 1 });
            await db.SaveChangesAsync();
        }

        var result = await service.ImportAsync("p.md", Utf8(content));

        Assert.Equal(ImportOutcome.Replaced, result.Outcome);
    }

    [Fact]
    public async Task Import_ChangedContent_ReplacesChunks()
    {
        var (service, _, factory) = await CreateAsync();
        await service.ImportAsync("a.txt", Utf8("舊的咖啡內容"));

        var result = await service.ImportAsync("a.txt", Utf8("新的退貨內容"));

        Assert.Equal(ImportOutcome.Replaced, result.Outcome);
        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.Documents.CountAsync());
        var chunk = await db.Chunks.SingleAsync();
        Assert.Equal("新的退貨內容", chunk.Text);
    }

    [Fact]
    public async Task Import_WrongExtension_Throws()
    {
        var (service, _, factory) = await CreateAsync();

        var ex = await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("a.xlsx", Utf8("x")));

        Assert.Contains(".md", ex.Message);
        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.Documents.CountAsync());
    }

    [Fact]
    public async Task Import_UppercaseExtension_Accepted()
    {
        var (service, _, _) = await CreateAsync();

        var result = await service.ImportAsync("README.MD", Utf8("hello"));

        Assert.Equal(ImportOutcome.Created, result.Outcome);
    }

    [Fact]
    public async Task Import_TooLarge_Throws()
    {
        var (service, _, _) = await CreateAsync();
        var bytes = new byte[2_097_153];
        Array.Fill(bytes, (byte)'a');

        var ex = await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("big.txt", bytes));

        Assert.Contains("2 MB", ex.Message);
    }

    [Fact]
    public async Task Import_InvalidUtf8_Throws()
    {
        var (service, _, _) = await CreateAsync();

        var ex = await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("bin.txt", [0xFF, 0xFE, 0xFD]));

        Assert.Contains("UTF-8", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\t ")]
    public async Task Import_Empty_Throws(string content)
    {
        var (service, _, _) = await CreateAsync();

        await Assert.ThrowsAsync<ImportException>(() => service.ImportAsync("e.md", Utf8(content)));
    }

    [Fact]
    public async Task Import_Bom_IsStripped()
    {
        var (service, _, factory) = await CreateAsync();

        await service.ImportAsync("bom.md", [0xEF, 0xBB, 0xBF, .. Utf8("咖啡")]);

        await using var db = factory.CreateDbContext();
        Assert.Equal("咖啡", (await db.Documents.SingleAsync()).Content);
    }

    [Fact]
    public async Task Import_EmbedderFails_MarksFailedWithNoChunks()
    {
        var (service, embedder, factory) = await CreateAsync();
        embedder.FailNext = true;

        var result = await service.ImportAsync("a.md", Utf8("咖啡"));

        Assert.Equal(ImportOutcome.Failed, result.Outcome);
        Assert.Contains("ollama down", result.Error);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.SingleAsync();
        Assert.Equal(DocumentStatus.Failed, doc.Status);
        Assert.Contains("ollama down", doc.Error);
        Assert.Equal(0, await db.Chunks.CountAsync());
    }

    [Fact]
    public async Task Import_RetryAfterFailure_Succeeds()
    {
        var (service, embedder, factory) = await CreateAsync();
        embedder.FailNext = true;
        await service.ImportAsync("a.md", Utf8("咖啡"));

        var retry = await service.ImportAsync("a.md", Utf8("咖啡"));

        Assert.Equal(ImportOutcome.Replaced, retry.Outcome);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Null(doc.Error);
        Assert.Single(doc.Chunks);
    }

    [Fact]
    public async Task Import_ChangedContentThenEmbedderFails_KeepsPreviousVersionSearchable()
    {
        var (service, embedder, factory) = await CreateAsync();
        await service.ImportAsync("a.md", Utf8("舊內容咖啡"));
        embedder.FailNext = true;

        var result = await service.ImportAsync("a.md", Utf8("新內容"));

        Assert.Equal(ImportOutcome.Failed, result.Outcome);
        Assert.Contains("ollama down", result.Error);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Equal(DocumentStatus.Ready, doc.Status);
        Assert.Equal("舊內容咖啡", doc.Content);
        Assert.Equal(1, doc.ChunkCount);
        Assert.Contains("舊內容咖啡", Assert.Single(doc.Chunks).Text);
        Assert.Contains("ollama down", doc.Error);   // 使用者看得到這次更新沒有成功
        var hit = Assert.Single(await new SearchService(factory, new FakeEmbedder()).SearchAsync("咖啡"));
        Assert.Contains("舊內容咖啡", hit.Text);
    }

    [Theory]
    [InlineData("新內容", ImportOutcome.Replaced)]
    [InlineData("舊內容", ImportOutcome.Unchanged)]
    public async Task Import_AfterFailedUpdate_ClearsError(string content, ImportOutcome expected)
    {
        var (service, embedder, factory) = await CreateAsync();
        await service.ImportAsync("a.md", Utf8("舊內容"));
        embedder.FailNext = true;
        await service.ImportAsync("a.md", Utf8("新內容"));

        var retry = await service.ImportAsync("a.md", Utf8(content));

        Assert.Equal(expected, retry.Outcome);
        await using var db = factory.CreateDbContext();
        var doc = await db.Documents.Include(d => d.Chunks).SingleAsync();
        Assert.Null(doc.Error);
        Assert.Equal(content, doc.Content);
        Assert.Single(doc.Chunks);
    }

    [Fact]
    public async Task Import_PathInFileName_UsesBaseName()
    {
        var (service, _, factory) = await CreateAsync();

        await service.ImportAsync("..\\x\\a.md", Utf8("hello"));
        await service.ImportAsync("../y/b.md", Utf8("hello"));

        await using var db = factory.CreateDbContext();
        Assert.Equal(["a.md", "b.md"], await db.Documents.Select(d => d.FileName).OrderBy(n => n).ToListAsync());
    }

    [Fact]
    public async Task Import_LongText_CreatesMultipleChunks()
    {
        var (service, _, _) = await CreateAsync();

        var result = await service.ImportAsync("long.txt", Utf8(new string('字', 1200)));

        Assert.Equal(3, result.ChunkCount);
    }

    [Fact]
    public async Task List_ReturnsNewestFirst_WithoutContent()
    {
        var (service, _, _) = await CreateAsync();
        await service.ImportAsync("first.md", Utf8("one"));
        await Task.Delay(20);
        await service.ImportAsync("second.md", Utf8("two"));

        var list = await service.ListAsync();

        Assert.Equal(["second.md", "first.md"], list.Select(d => d.FileName));
        Assert.All(list, d => Assert.Equal("", d.Content));
    }

    [Fact]
    public async Task Get_ReturnsContent_AndNullForUnknown()
    {
        var (service, _, _) = await CreateAsync();
        var result = await service.ImportAsync("a.md", Utf8("內文"));

        Assert.Equal("內文", (await service.GetAsync(result.DocumentId))!.Content);
        Assert.Null(await service.GetAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Delete_RemovesDocumentAndChunks()
    {
        var (service, _, factory) = await CreateAsync();
        var result = await service.ImportAsync("a.md", Utf8("咖啡"));

        Assert.True(await service.DeleteAsync(result.DocumentId));
        Assert.False(await service.DeleteAsync(result.DocumentId));

        await using var db = factory.CreateDbContext();
        Assert.Equal(0, await db.Documents.CountAsync());
        Assert.Equal(0, await db.Chunks.CountAsync());
    }
}
