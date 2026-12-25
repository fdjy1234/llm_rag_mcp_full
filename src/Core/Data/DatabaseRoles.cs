using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LlmRag.Core.Data;

/// <summary>
/// 網站使用的資料庫帳號。它只能讀寫資料，不能改資料表結構；查核紀錄只能讀取與新增，也不能停用保護用的觸發器。
/// </summary>
public static class DatabaseRoles
{
    /// <summary>建立或更新帳號並重新設定權限。可以重複執行；升級或還原之後都要再執行一次。db 要用資料庫的管理帳號連線。</summary>
    public static async Task GrantAsync(AppDbContext db, string role, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrEmpty(password)) throw new InvalidOperationException("網站的資料庫連線字串要有帳號與密碼。");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // 填錯成管理帳號或別的系統的帳號時，不能動到它
        var existing = await db.Database.SqlQuery<bool>($"""
            SELECT (rolsuper OR rolcreaterole OR rolcreatedb OR rolname = current_user) AS "Value" FROM pg_roles WHERE rolname = {role}
            """).ToListAsync(ct);
        if (existing.Contains(true)) throw new InvalidOperationException($"「{role}」是資料庫的管理帳號，網站要用另一個帳號連線。");

        var name = new NpgsqlCommandBuilder().QuoteIdentifier(role);
        // 建立帳號的指令不接受參數，改由資料庫自己加上引號
        var secret = await db.Database.SqlQuery<string>($"""SELECT quote_literal({password}) AS "Value" """).SingleAsync(ct);
        await ExecuteAsync($"{(existing.Count == 0 ? "CREATE" : "ALTER")} ROLE {name} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD {secret}");

        await ExecuteAsync($"""
            REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {name};
            REVOKE ALL ON SCHEMA public FROM {name};
            GRANT USAGE ON SCHEMA public TO {name};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {name};
            GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO {name};
            REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM {name};
            """);
        // 有「不可修改或刪除」觸發器的就是只能新增的資料表，日後新增的也會包含
        foreach (var table in await db.Database.SqlQuery<string>($"""
            SELECT DISTINCT t.tgrelid::regclass::text AS "Value" FROM pg_trigger t JOIN pg_proc p ON p.oid = t.tgfoid WHERE p.proname = 'reject_audit_change'
            """).ToListAsync(ct))
            await ExecuteAsync($"REVOKE UPDATE, DELETE ON {table} FROM {name}");
        // 個資原文到期可以刪除，但不能修改
        await ExecuteAsync($"""REVOKE UPDATE ON "AdviceOriginals", "DecisionOriginals" FROM {name}""");
        await transaction.CommitAsync(ct);

        async Task ExecuteAsync(string sql)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();   // 不經過 EF：它失敗時會把含密碼的指令寫進 log
            (command.CommandText, command.Transaction) = (sql, Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(transaction));
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
