using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LlmRag.Tests.Core;

/// <summary>早期版本用 EnsureCreated 建表，沒有 migration 紀錄；升級時不能弄丟使用者的文件與對話。</summary>
[Collection("postgres")]
public class DatabaseMigratorTests(PostgresFixture pg)
{
    private async Task<TestDbFactory> NewEmptyDatabaseAsync() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(await pg.NewDatabaseAsync()).Options);

    private static async Task<bool> IsUpToDateAsync(AppDbContext db) =>
        (await db.Database.GetAppliedMigrationsAsync()).Any() && !(await db.Database.GetPendingMigrationsAsync()).Any();

    [Fact]
    public async Task EmptyDatabase_GetsLatestSchema()
    {
        await using var db = (await NewEmptyDatabaseAsync()).CreateDbContext();

        await DatabaseMigrator.MigrateAsync(db);

        Assert.True(await IsUpToDateAsync(db));
    }

    [Fact]
    public async Task DatabaseFromBeforeMigrations_IsUpgradedAndKeepsData()
    {
        var factory = await NewEmptyDatabaseAsync();
        await using (var old = factory.CreateDbContext())
        {
            // 重現舊版資料庫：最初的資料表，沒有 migration 紀錄
            var initial = old.Database.GetMigrations().First();
            await old.GetService<IMigrator>().MigrateAsync(initial);
            await old.Database.ExecuteSqlRawAsync("""
                DROP TABLE "__EFMigrationsHistory";
                INSERT INTO "Documents" ("Id","FileName","ContentHash","Content","Status","ChunkCount","CreatedAt")
                VALUES (gen_random_uuid(),'old.md','h','舊內容','Ready',1,now());
                """);
        }

        await using var db = factory.CreateDbContext();
        await DatabaseMigrator.MigrateAsync(db);

        Assert.True(await IsUpToDateAsync(db));
        Assert.Equal("舊內容", (await db.Documents.SingleAsync()).Content);
    }

    [Fact]
    public async Task OldDecisions_SurviveTheUpgradeUnchanged_AndStayProtected()
    {
        await using var db = (await NewEmptyDatabaseAsync()).CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync("20261224182747_AddAccounts");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO "AdviceRecords" ("Id","CreatedAt","Actor","ActorLogin","ActorVerified","CaseNo","CaseKind","Line","BaseDate","CaseJson","Notes","DocumentIds","SourcesJson",
                "ModelProvider","ModelName","PromptVersion","Prompt","RawOutput","Status","Conclusion","DurationMs")
            VALUES ('11111111-1111-1111-1111-111111111111',now(),'王','wang',true,'C1','Claim','車險','2026-01-01','{{}}','','{{}}','[]','','m','v2','','','Completed','建議賠付',1);
            INSERT INTO "AdviceDecisions" ("Id","AdviceId","CreatedAt","Actor","ActorLogin","ActorVerified","Kind","Reason")
            VALUES (gen_random_uuid(),'11111111-1111-1111-1111-111111111111',now(),'王','wang',true,'Accepted','同意');
            """);

        await DatabaseMigrator.MigrateAsync(db);

        var decision = await db.AdviceDecisions.SingleAsync();
        Assert.Equal(("同意", null, null, null), (decision.Reason, decision.FinalConclusion, decision.Conditions, decision.SawAdvice));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync("""UPDATE "AdviceDecisions" SET "FinalConclusion" = 'x'"""));
    }

    [Fact]
    public async Task RunningTwice_ChangesNothing()
    {
        await using var db = (await NewEmptyDatabaseAsync()).CreateDbContext();
        await DatabaseMigrator.MigrateAsync(db);

        await DatabaseMigrator.MigrateAsync(db);

        Assert.True(await IsUpToDateAsync(db));
    }

    [Fact]
    public void Model_HasNoChangesWithoutMigration()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres("Host=x").Options);

        Assert.False(db.Database.HasPendingModelChanges());   // 改了資料模型就要新增 migration
    }
}
