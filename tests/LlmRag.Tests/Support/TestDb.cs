using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Tests.Support;

public sealed class TestDbFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() => new(options);
}

public static class TestDb
{
    /// <summary>建立全新資料庫、建表，並回傳 DbContext 工廠與連線字串。</summary>
    public static async Task<(TestDbFactory Factory, string ConnectionString)> CreateAsync(PostgresFixture pg)
    {
        var cs = await pg.NewDatabaseAsync();
        var factory = new TestDbFactory(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(cs).Options);
        await using var db = factory.CreateDbContext();
        await DatabaseMigrator.MigrateAsync(db);
        return (factory, cs);
    }
}
