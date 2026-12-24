using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace LlmRag.Core.Data;

/// <summary>
/// 把資料庫升級到最新結構，保留既有資料。
/// 改資料模型後要新增 migration：dotnet ef migrations add 名稱 --project src/Core --startup-project src/Web -o Data/Migrations
/// </summary>
public static class DatabaseMigrator
{
    public static async Task MigrateAsync(AppDbContext db, CancellationToken ct = default)
    {
        await AdoptLegacyDatabaseAsync(db, ct);
        await db.Database.MigrateAsync(ct);
    }

    /// <summary>
    /// 早期版本用 EnsureCreated 建表，有資料表但沒有 migration 紀錄。它的結構和第一個 migration 完全相同，
    /// 所以把第一個記成「已套用」，後續的升級就能接著跑，而不會因為資料表已存在而失敗。
    /// </summary>
    private static async Task AdoptLegacyDatabaseAsync(AppDbContext db, CancellationToken ct)
    {
        if (!await db.Database.CanConnectAsync(ct)) return;   // 資料庫還不存在，交給 MigrateAsync 建立

        // 不用 IHistoryRepository.ExistsAsync：Npgsql 的實作在資料表不存在時也會回傳 true
        var isLegacy = await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass('"Documents"') IS NOT NULL AND to_regclass('"__EFMigrationsHistory"') IS NULL AS "Value"
            """).SingleAsync(ct);
        if (!isLegacy) return;

        var history = db.GetService<IHistoryRepository>();
        var version = typeof(DbContext).Assembly.GetName().Version!.ToString(3);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript(), ct);
        await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(db.Database.GetMigrations().First(), version)), ct);
        await transaction.CommitAsync(ct);
    }
}
