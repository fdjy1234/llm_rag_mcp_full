namespace LlmRag.Core;

/// <summary>條款生效日以台灣日期為準。容器的時區通常是 UTC，不能用本機時間；台灣沒有日光節約時間，固定 +8 即可。</summary>
public static class TaiwanTime
{
    public static DateTime Now => FromUtc(DateTime.UtcNow);
    public static DateOnly Today => DateOnly.FromDateTime(Now);
    public static DateTime FromUtc(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Unspecified).AddHours(8);
    public static DateTime StartOfDayUtc(DateOnly date) => DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue).AddHours(-8), DateTimeKind.Utc);
}
