using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LlmRag.Web.Infrastructure;

public static class DatabaseInitializer
{
    /// <summary>
    /// 需要時建立或升級資料表，並收拾上次中斷的處理。網站用權限較低的帳號時不能升級，要先執行 migrate（見 MigrateAsync）。
    /// </summary>
    public static async Task InitializeAsync(IServiceProvider services, ILogger logger, bool isDevelopment)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await RetryAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            if ((await db.Database.GetPendingMigrationsAsync()).Any()) await DatabaseMigrator.MigrateAsync(db);
            if (!isDevelopment && await db.Database.SqlQuery<bool>($"""SELECT rolsuper AS "Value" FROM pg_roles WHERE rolname = current_user""").SingleAsync())
                logger.LogWarning("網站正使用資料庫的管理帳號，能停用查核紀錄的保護；正式環境請改用權限較低的帳號（見 README「資料庫帳號」）。");
        }, logger);

        var interrupted = await services.GetRequiredService<DocumentService>().MarkInterruptedAsFailedAsync();
        if (interrupted > 0) logger.LogWarning("有 {Count} 份文件上次處理被中斷，已標記為失敗。", interrupted);
    }

    /// <summary>
    /// 「migrate」指令：用 ConnectionStrings:Owner 升級資料庫，再設定 ConnectionStrings:Default 那個帳號的權限，然後結束。
    /// 分開執行，網站的行程裡就不會有管理帳號的密碼。
    /// </summary>
    public static async Task<int> MigrateAsync()
    {
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        using var logging = LoggerFactory.Create(b => b.AddConsole());
        var logger = logging.CreateLogger("migrate");
        if (config.GetConnectionString("Owner") is not { Length: > 0 } owner || config.GetConnectionString("Default") is not { Length: > 0 } app)
        {
            logger.LogError("執行 migrate 需要 ConnectionStrings__Owner（管理帳號）與 ConnectionStrings__Default（網站的帳號）。");
            return 1;
        }
        try
        {
            var role = new NpgsqlConnectionStringBuilder(app);
            var options = new DbContextOptionsBuilder<AppDbContext>().UseLlmRagPostgres(owner).Options;
            await RetryAsync(async () =>
            {
                await using var db = new AppDbContext(options);
                await DatabaseMigrator.MigrateAsync(db);
                await DatabaseRoles.GrantAsync(db, role.Username ?? "", role.Password ?? "");
            }, logger);
            logger.LogInformation("資料庫已是最新版本，帳號 {Role} 的權限已設定。", role.Username);
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogError("沒有完成：{Message}", ex.Message);
            return 1;
        }
    }

    /// <summary>資料庫剛啟動時可能還連不上，所以會重試；權限或設定不對時重試也沒有用，直接停止。</summary>
    private static async Task RetryAsync(Func<Task> action, ILogger logger)
    {
        const int maxAttempts = 15;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new InvalidOperationException($"資料庫帳號的權限不足（{ex.MessageText}）。升級或還原之後，請先用管理帳號執行 migrate。", ex);
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is not InvalidOperationException { InnerException: null })
            {
                logger.LogWarning("資料庫尚未就緒（第 {Attempt}/{Max} 次）：{Message}", attempt, maxAttempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }
}
