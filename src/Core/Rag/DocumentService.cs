using System.Security.Cryptography;
using System.Text;
using LlmRag.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;

namespace LlmRag.Core.Rag;

public enum ImportOutcome { Created, Replaced, Unchanged, Failed }

public record ImportResult(Guid DocumentId, ImportOutcome Outcome, int ChunkCount, string? Error = null);

/// <summary>檔案本身不合規定（副檔名、大小、編碼、空白）。此時資料庫不會有任何變動。</summary>
public class ImportException(string message) : Exception(message);

/// <summary>
/// 文件匯入：驗證 → 切段 → embedding → 存入資料庫。
/// 同檔名同內容不會重算；內容改變時，新段落全部算好才一次換掉舊版，失敗就繼續使用舊版（原因記在 Error）。
/// 沒有舊版可用時，失敗的文件會標成 Failed 且不留半套段落。
/// </summary>
public class DocumentService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    public const int MaxBytes = 2 * 1024 * 1024;
    private const int EmbeddingBatchSize = 16;
    private static readonly string[] AllowedExtensions = [".md", ".txt"];

    /// <summary>
    /// 切段方式的版本，會一起算進 ContentHash。改了切段方式就換這個值：
    /// 之前匯入的文件重新上傳時就不會被當成「沒變」，而會用新方式重新切段。
    /// </summary>
    private const string ChunkingVersion = "md-headings-v1";

    // 同一個檔名同時只允許一個匯入（單一執行個體的示範用；多執行個體要改成資料庫的 advisory lock）
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> NameLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ImportResult> ImportAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var content = Validate(name, bytes);

        var gate = NameLocks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await ImportCoreAsync(name, content, ct); }
        finally { gate.Release(); }
    }

    private async Task<ImportResult> ImportCoreAsync(string name, string content, CancellationToken ct)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChunkingVersion + "\n" + content)));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.FileName == name, ct);

        // 已有可用的舊版：在新版完全準備好之前都不動它，搜尋可以繼續使用
        var hasUsableVersion = doc is { Status: DocumentStatus.Ready };
        if (hasUsableVersion && doc!.ContentHash == hash)
        {
            doc.Error = null;   // 可能留有上次更新失敗的訊息
            await db.SaveChangesAsync(ct);
            return new ImportResult(doc.Id, ImportOutcome.Unchanged, doc.ChunkCount);
        }

        // 第一步：沒有舊版可用時，先把文件存成「處理中」（讓畫面立刻看得到它）
        var isNew = doc is null;
        if (doc is null)
        {
            doc = new Document { FileName = name };
            db.Documents.Add(doc);
        }
        if (!hasUsableVersion)
        {
            doc.ContentHash = hash;
            doc.Content = content;
            doc.Status = DocumentStatus.Processing;
            doc.Error = null;
            doc.ChunkCount = 0;
            await db.SaveChangesAsync(ct);
        }

        // 第二、三步：切段 + embedding，再用同一個交易刪掉舊段落、寫入新段落並標成 Ready。
        // 任何失敗（含呼叫端取消、寫入資料庫失敗）都要記下原因，不能停在「處理中」。
        try
        {
            var chunks = await EmbedAsync(doc.Id, Chunk(name, content), ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.Chunks.Where(c => c.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            db.Chunks.AddRange(chunks);
            doc.ContentHash = hash;
            doc.Content = content;
            doc.ChunkCount = chunks.Count;
            doc.Status = DocumentStatus.Ready;
            doc.Error = null;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new ImportResult(doc.Id, isNew ? ImportOutcome.Created : ImportOutcome.Replaced, chunks.Count);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? "處理被中斷，請重新上傳。" : ex.Message;
            db.ChangeTracker.Clear();
            var failed = db.Documents.Where(d => d.Id == doc.Id);
            if (hasUsableVersion)
            {
                message = $"更新失敗，仍使用上一版：{message}";
                await failed.ExecuteUpdateAsync(s => s.SetProperty(d => d.Error, message), CancellationToken.None);
            }
            else
            {
                await failed.ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, DocumentStatus.Failed)
                    .SetProperty(d => d.Error, message)
                    .SetProperty(d => d.ChunkCount, 0), CancellationToken.None);
            }
            if (ex is OperationCanceledException) throw;
            return new ImportResult(doc.Id, ImportOutcome.Failed, 0, message);
        }
    }

    public async Task<IReadOnlyList<Document>> ListAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.AsNoTracking()
            .OrderByDescending(d => d.CreatedAt)
            .Select(d => new Document
            {
                Id = d.Id, FileName = d.FileName, ContentHash = d.ContentHash, Status = d.Status,
                Error = d.Error, ChunkCount = d.ChunkCount, CreatedAt = d.CreatedAt,
            })
            .ToListAsync();
    }

    public async Task<Document?> GetAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id);
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync() > 0;
    }

    /// <summary>程式在處理途中被關掉時，文件會停在「處理中」；啟動時把它們標成失敗，使用者可重新上傳。</summary>
    public async Task<int> MarkInterruptedAsFailedAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.Where(d => d.Status == DocumentStatus.Processing)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatus.Failed)
                .SetProperty(d => d.Error, "處理被中斷，請重新上傳。"));
    }

    /// <summary>.md 依標題（條文）切段並加上位置前綴；.txt 沒有結構，照固定長度切。</summary>
    private static IReadOnlyList<string> Chunk(string fileName, string content) =>
        fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? MarkdownChunker.Split(content, fileName)
            : TextChunker.Split(content);

    private async Task<List<DocumentChunk>> EmbedAsync(Guid documentId, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var chunks = new List<DocumentChunk>(texts.Count);
        for (var offset = 0; offset < texts.Count; offset += EmbeddingBatchSize)
        {
            var batch = texts.Skip(offset).Take(EmbeddingBatchSize).ToList();
            var embeddings = await embedder.GenerateAsync(batch, cancellationToken: ct);
            if (embeddings.Count != batch.Count)
                throw new InvalidOperationException("embedding 模型回傳的數量與段落數不符。");
            for (var i = 0; i < batch.Count; i++)
            {
                chunks.Add(new DocumentChunk
                {
                    DocumentId = documentId,
                    Index = offset + i,
                    Text = batch[i],
                    Embedding = new Vector(embeddings[i].Vector.ToArray()),
                });
            }
        }
        return chunks;
    }

    /// <summary>檢查檔名、大小、編碼與內容，回傳去除 BOM 後的文字。</summary>
    private static string Validate(string fileName, byte[] bytes)
    {
        if (!AllowedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase))
            throw new ImportException("只支援 .md 與 .txt 檔案。");
        if (bytes.Length > MaxBytes)
            throw new ImportException("檔案超過 2 MB 上限。");

        string content;
        try
        {
            var span = bytes.AsSpan();
            if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) span = span[3..];
            content = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span);
        }
        catch (DecoderFallbackException)
        {
            throw new ImportException("檔案不是有效的 UTF-8 文字。");
        }

        if (content.Contains('\0'))   // PostgreSQL 的 text 欄位不接受 NUL，這代表檔案其實是二進位
            throw new ImportException("檔案不是有效的文字檔（含有二進位內容）。");
        if (string.IsNullOrWhiteSpace(content))
            throw new ImportException("檔案內容是空的。");
        return content;
    }
}
