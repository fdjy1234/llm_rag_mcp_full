using System.Threading.Channels;
using LlmRag.Core.Rag;

namespace LlmRag.Web.Infrastructure;

/// <summary>等待背景處理的文件。只放 id；內容存在資料庫，所以程式重新啟動也不會遺失。</summary>
public class ImportQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();

    public void Enqueue(Guid documentId) => _channel.Writer.TryWrite(documentId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>在背景一次處理一份文件，使用者不必停在頁面上等。啟動時先接著做上次沒做完的。</summary>
public class ImportWorker(ImportQueue queue, IServiceScopeFactory scopes, ILogger<ImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var pending = await scope.ServiceProvider.GetRequiredService<DocumentService>().GetPendingIdsAsync();
            if (pending.Count > 0) logger.LogInformation("接續處理上次未完成的 {Count} 份文件。", pending.Count);
            foreach (var id in pending) queue.Enqueue(id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "讀取未完成的文件失敗；新上傳的文件仍會處理。");
        }

        await foreach (var id in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DocumentService>().ProcessAsync(id, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (Exception ex)   // 一份文件出錯（例如資料庫暫時斷線）不能讓後面的都停擺
            {
                logger.LogError(ex, "處理文件 {Id} 時發生錯誤，重新啟動後會再試一次。", id);
            }
        }
    }
}
