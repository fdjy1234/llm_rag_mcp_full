using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace LlmRag.Web.Api;

public record DocumentDto(Guid Id, string FileName, string Status, int ChunkCount, DateTime CreatedAt, string? Error);

public record DocumentDetailDto(Guid Id, string FileName, string Status, int ChunkCount, DateTime CreatedAt, string? Error, string Content);

public record ImportResultDto(Guid DocumentId, ImportOutcome Outcome, int ChunkCount, string? Error);

public record ErrorDto(string Error);

/// <summary>
/// 文件與搜尋的 REST API。除了給 curl 使用，MCP Server 也是透過這組 API 讀取文件庫（示範「MCP 呼叫遠端 Web API」）。
/// 跨站請求與 X-Api-Key 檢查在 <see cref="Infrastructure.RequestProtection"/>。持有金鑰等於可以讀寫整個知識庫，不受角色限制；條款版本仍不能由此修改或刪除。
/// </summary>
public static class DocumentsApi
{
    private const int RequestLimitBytes = DocumentConverter.MaxBytes + 1024 * 1024;   // 比 20 MB 檔案上限多一點給 multipart 外框

    public static IEndpointRouteBuilder MapDocumentsApi(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api");

        api.MapGet("/documents", async (DocumentService docs) =>
            (await docs.ListAsync()).Select(d => new DocumentDto(d.Id, d.FileName, d.Status.ToString(), d.ChunkCount, d.CreatedAt, d.Error)));

        api.MapGet("/documents/{id:guid}", async Task<Results<Ok<DocumentDetailDto>, NotFound>> (Guid id, DocumentService docs) =>
            await docs.GetAsync(id) is { } d
                ? TypedResults.Ok(new DocumentDetailDto(d.Id, d.FileName, d.Status.ToString(), d.ChunkCount, d.CreatedAt, d.Error, d.Content))
                : TypedResults.NotFound());

        api.MapPost("/documents", UploadAsync)
            .DisableAntiforgery()   // 給 curl / 程式呼叫，沒有表單 token；跨站請求由 RequestProtection 依 Origin 擋下
            .WithMetadata(new RequestSizeLimitAttribute(RequestLimitBytes));

        api.MapDelete("/documents/{id:guid}", async Task<Results<NoContent, NotFound, Conflict<ErrorDto>>> (Guid id, DocumentService docs) =>
        {
            try { return await docs.DeleteAsync(id) ? TypedResults.NoContent() : TypedResults.NotFound(); }
            catch (DocumentInUseException ex) { return TypedResults.Conflict(new ErrorDto(ex.Message)); }
        });

        api.MapGet("/search", SearchAsync);

        return routes;
    }

    private static async Task<IResult> UploadAsync(HttpRequest request, DocumentService docs, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return TypedResults.BadRequest(new ErrorDto("請以 multipart/form-data 上傳，欄位名稱為 file。"));

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (InvalidDataException)
        {
            return TypedResults.BadRequest(new ErrorDto("上傳內容格式不正確，請以 multipart/form-data 上傳。"));
        }
        var file = form.Files.GetFile("file");
        if (file is null)
            return TypedResults.BadRequest(new ErrorDto("沒有收到檔案（欄位名稱必須是 file）。"));

        try
        {
            await using var stream = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            var result = await docs.ImportAsync(file.FileName, buffer.ToArray(), ct);

            var dto = new ImportResultDto(result.DocumentId, result.Outcome, result.ChunkCount, result.Error);
            return result.Outcome switch
            {
                ImportOutcome.Created => TypedResults.Created($"/api/documents/{result.DocumentId}", dto),
                ImportOutcome.Failed => TypedResults.Json(dto, statusCode: StatusCodes.Status503ServiceUnavailable),
                _ => TypedResults.Ok(dto),
            };
        }
        catch (ImportException ex)
        {
            return TypedResults.BadRequest(new ErrorDto(ex.Message));
        }
    }

    private static async Task<IResult> SearchAsync(SearchService search, [FromQuery] string? q, [FromQuery] int? topK, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q))
            return TypedResults.BadRequest(new ErrorDto("請提供查詢字串 q。"));

        try
        {
            return TypedResults.Ok(await search.SearchAsync(q, Math.Clamp(topK ?? 4, 1, 20), ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TypedResults.Json(new ErrorDto($"搜尋失敗：{ex.Message}"), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
