using System.Text;
using LlmRag.Core;
using LlmRag.Core.Advice;
using LlmRag.Core.Clauses;
using LlmRag.Web.Accounts;
using Microsoft.AspNetCore.Mvc;

namespace LlmRag.Web.Api;

/// <summary>給網頁使用的檔案下載：查核紀錄 CSV、微調資料與條款原始檔。</summary>
public static class InsuranceApi
{
    public static IEndpointRouteBuilder MapInsuranceDownloads(this IEndpointRouteBuilder routes)
    {
        // 匯出不設筆數上限：查核資料少了卻沒說明，比檔案太大更糟
        routes.MapGet("/audit/export.csv", async (AdviceService advice, CancellationToken ct,
            [FromQuery] string? caseNo, [FromQuery] string? actor, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to) =>
        {
            var records = await advice.ListAsync(new AdviceFilter(caseNo, actor, from, to), int.MaxValue, ct);
            return Results.File(Encoding.UTF8.GetBytes(AdviceCsv.Write(records)), "text/csv; charset=utf-8", $"查核紀錄_{TaiwanTime.Now:yyyyMMdd_HHmm}.csv");
        }).RequireAuthorization(p => p.RequireRole(RoleSets.Audit.Split(',')));

        routes.MapGet("/audit/training.jsonl", async (HttpContext http, UserService users, AdviceService advice, CancellationToken ct,
            [FromQuery] string? caseNo, [FromQuery] string? actor, [FromQuery] DateOnly? from, [FromQuery] DateOnly? to) =>
        {
            if (await SignIn.FindAsync(http.User, users) is not { } user) return Results.Forbid();
            var file = await advice.ExportTrainingAsync(new AdviceFilter(caseNo, actor, from, to), new Actor(user.DisplayName, user.Login), ct);
            return Results.File(Encoding.UTF8.GetBytes(file.Jsonl), "application/jsonl; charset=utf-8", $"微調資料_{TaiwanTime.Now:yyyyMMdd_HHmm}.jsonl");
        }).RequireAuthorization(p => p.RequireRole(RoleSets.Audit.Split(',')));

        routes.MapGet("/clauses/{id:guid}/file", async (Guid id, ClauseService clauses) =>
            await clauses.GetFileAsync(id) is { } file
                ? Results.File(file.Bytes, "application/octet-stream", file.FileName)
                : Results.NotFound());

        return routes;
    }
}
