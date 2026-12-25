using LlmRag.Core.Data;
using LlmRag.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LlmRag.Tests.Core;

/// <summary>用真正的低權限帳號連線，確認它做得到與做不到的事。</summary>
[Collection("postgres")]
public class DatabaseRolesTests(PostgresFixture pg)
{
    private const string Password = "p'a\"s\\s;1";   // 特殊字元不能造成語法錯誤或注入

    private static string As(string cs, string role, string password = Password) =>
        new NpgsqlConnectionStringBuilder(cs) { Username = role, Password = password }.ConnectionString;

    private async Task<(TestDbFactory Owner, string App, string Role)> CreateAsync()
    {
        var (owner, cs) = await TestDb.CreateAsync(pg);
        var role = "app_" + Guid.NewGuid().ToString("N")[..12];   // 帳號是整個伺服器共用的
        await using var db = owner.CreateDbContext();
        await DatabaseRoles.GrantAsync(db, role, Password);
        return (owner, As(cs, role), role);
    }

    private static TestDbFactory Factory(string cs) => new(new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(cs).Options);

    private static async Task AddAdviceAsync(TestDbFactory factory)
    {
        await using var db = factory.CreateDbContext();
        db.AdviceRecords.Add(new AdviceRecord { CaseNo = "C1", CaseKind = "Claim", Decisions = [new AdviceDecision { Reason = "可" }] });
        db.SystemEvents.Add(new SystemEvent { Action = "測試" });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("""UPDATE "AdviceRecords" SET "Conclusion" = 'x'""")]
    [InlineData("""DELETE FROM "AdviceDecisions" """)]
    [InlineData("""TRUNCATE "SystemEvents" """)]
    [InlineData("""UPDATE "AdviceOriginals" SET "Notes" = 'x'""")]
    [InlineData("""UPDATE "DecisionOriginals" SET "Reason" = 'x'""")]
    [InlineData("""ALTER TABLE "AdviceRecords" DISABLE TRIGGER ALL""")]
    [InlineData("""DROP TRIGGER advice_records_append_only ON "AdviceRecords" """)]
    [InlineData("""CREATE OR REPLACE FUNCTION reject_audit_change() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN OLD; END'""")]
    [InlineData("""SET session_replication_role = replica""")]   // 會略過觸發器
    [InlineData("""DROP TABLE "Messages" """)]
    [InlineData("""CREATE TABLE x (id int)""")]
    [InlineData("""DELETE FROM "__EFMigrationsHistory" """)]
    [InlineData("""CREATE ROLE evil SUPERUSER""")]
    public async Task App_CannotChangeAuditRecordsOrStructure(string sql)
    {
        var (_, app, _) = await CreateAsync();
        await AddAdviceAsync(Factory(app));   // 新增是允許的

        await using var db = Factory(app).CreateDbContext();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);   // 靠權限擋下，不是靠觸發器
        Assert.Equal(1, await db.AdviceRecords.CountAsync());
    }

    [Fact]
    public async Task Grant_CanRunAgain_AndUpdatesThePassword()
    {
        var (owner, app, role) = await CreateAsync();
        await using (var db = owner.CreateDbContext()) await DatabaseRoles.GrantAsync(db, role, "new-password");

        await Assert.ThrowsAsync<PostgresException>(() => AddAdviceAsync(Factory(app)));
        await AddAdviceAsync(Factory(As(app, role, "new-password")));
    }

    [Fact]
    public async Task Grant_RefusesTheOwnerAccount()
    {
        var (owner, _) = await TestDb.CreateAsync(pg);
        await using var db = owner.CreateDbContext();
        var self = await db.Database.SqlQuery<string>($"""SELECT current_user::text AS "Value" """).SingleAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoles.GrantAsync(db, self, "x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseRoles.GrantAsync(db, "someone", ""));
    }
}
