using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace LlmRag.Tests.Core;

[Collection("postgres")]
public class DbContextTests(PostgresFixture pg)
{
    private async Task<AppDbContext> NewDbAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(await pg.NewDatabaseAsync()).Options;
        var db = new AppDbContext(options);
        await DatabaseMigrator.MigrateAsync(db);
        return db;
    }

    private static Document NewDoc(string name = "a.md") => new()
    {
        FileName = name, ContentHash = "h", Content = "內容", Status = DocumentStatus.Ready,
    };

    [Fact]
    public async Task DbContext_RoundTripsChunkWithVector()
    {
        await using var db = await NewDbAsync();
        var doc = NewDoc();
        doc.Chunks.Add(new DocumentChunk { Index = 0, Text = "段落", Embedding = new Vector(FakeEmbedder.Vectorize("咖啡")) });
        db.Documents.Add(doc);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var chunk = await db.Chunks.SingleAsync();

        Assert.Equal(FakeEmbedder.Vectorize("咖啡"), chunk.Embedding.ToArray());
    }

    [Fact]
    public async Task DbContext_DeletingDocument_CascadesChunks()
    {
        await using var db = await NewDbAsync();
        var doc = NewDoc();
        doc.Chunks.Add(new DocumentChunk { Index = 0, Text = "x", Embedding = new Vector(FakeEmbedder.Vectorize("x")) });
        db.Documents.Add(doc);
        await db.SaveChangesAsync();

        db.Documents.Remove(doc);
        await db.SaveChangesAsync();

        Assert.Equal(0, await db.Chunks.CountAsync());
    }

    [Fact]
    public async Task DbContext_DeletingConversation_CascadesMessages()
    {
        await using var db = await NewDbAsync();
        var conv = new Conversation { Title = "t" };
        conv.Messages.Add(new StoredMessage { Role = "user", Content = "hi" });
        db.Conversations.Add(conv);
        await db.SaveChangesAsync();

        db.Conversations.Remove(conv);
        await db.SaveChangesAsync();

        Assert.Equal(0, await db.Messages.CountAsync());
    }

    [Fact]
    public async Task DbContext_DuplicateFileName_Throws()
    {
        await using var db = await NewDbAsync();
        db.Documents.Add(NewDoc("same.md"));
        await db.SaveChangesAsync();
        db.Documents.Add(NewDoc("same.md"));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
