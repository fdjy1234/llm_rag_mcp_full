using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Web.Infrastructure;

public static class DatabaseInitializer
{
    /// <summary>
    /// 建立資料表（若不存在）並收拾上次中斷的處理。資料庫剛啟動時可能還連不上，所以會重試。
    /// 這裡用 EnsureCreated 而不是 migration：示範專案夠用，但之後若改資料表結構，需要自己處理舊資料。
    /// </summary>
    public static async Task InitializeAsync(IServiceProvider services, ILogger logger)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        const int maxAttempts = 15;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync();
                await db.Database.EnsureCreatedAsync();
                break;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                logger.LogWarning("資料庫尚未就緒（第 {Attempt}/{Max} 次）：{Message}", attempt, maxAttempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }

        var interrupted = await services.GetRequiredService<DocumentService>().MarkInterruptedAsFailedAsync();
        if (interrupted > 0) logger.LogWarning("有 {Count} 份文件上次處理被中斷，已標記為失敗。", interrupted);
    }
}
