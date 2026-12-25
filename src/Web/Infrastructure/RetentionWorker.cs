using LlmRag.Core.Advice;

namespace LlmRag.Web.Infrastructure;

/// <summary>啟動時與之後每天檢查一次，刪除超過保存期限的個資原文。沒有設定期限時什麼都不做。</summary>
public class RetentionWorker(IConfiguration config, PersonalDataRetention retention, ILogger<RetentionWorker> logger) : BackgroundService
{
    private readonly int? _days = Days(config);

    /// <summary>設定錯誤時丟出例外讓網站停止，不能默默地不刪除或刪錯。</summary>
    public static int? Days(IConfiguration config) => config["PersonalData:RetentionDays"]?.Trim() is not { Length: > 0 } value ? null
        : int.TryParse(value, out var days) && days is >= 1 and <= 36500 ? days
        : throw new InvalidOperationException($"PersonalData:RetentionDays 要是 1 到 36500 的整數，目前是「{value}」。");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_days is not { } days) return;
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                if (await retention.PurgeAsync(days, stoppingToken) is > 0 and var count) logger.LogInformation("已刪除超過 {Days} 天的個資原文 {Count} 筆。", days, count);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogError(ex, "刪除過期的個資原文失敗，明天會再試。"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
