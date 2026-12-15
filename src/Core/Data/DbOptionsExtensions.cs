using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Data;

public static class DbOptionsExtensions
{
    /// <summary>設定 Npgsql 並啟用 pgvector 的型別對應。</summary>
    public static DbContextOptionsBuilder<AppDbContext> UseLlmRagPostgres(this DbContextOptionsBuilder<AppDbContext> builder, string connectionString)
    {
        builder.UseNpgsql(connectionString, o => o.UseVector());
        return builder;
    }

    public static DbContextOptionsBuilder UseLlmRagPostgres(this DbContextOptionsBuilder builder, string connectionString)
    {
        builder.UseNpgsql(connectionString, o => o.UseVector());
        return builder;
    }
}
