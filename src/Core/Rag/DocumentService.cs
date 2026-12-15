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
/// 同檔名同內容不會重算；內容改變會取代舊段落；embedding 失敗會把文件標成 Failed 且不留半套段落。
/// </summary>
public class DocumentService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    public const int MaxBytes = 2 * 1024 * 1024;
    private const int EmbeddingBatchSize = 16;
    private static readonly string[] AllowedExtensions = [".md", ".txt"];

    public async Task<ImportResult> ImportAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var content = Validate(name, bytes);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.FileName == name, ct);

        if (doc is { Status: DocumentStatus.Ready } && doc.ContentHash == hash)
            return new ImportResult(doc.Id, ImportOutcome.Unchanged, doc.ChunkCount);

        // 第一步：先把文件存成「處理中」，並清掉舊段落（讓畫面立刻看得到它）
        var isNew = doc is null;
        if (doc is null)
        {
            doc = new Document { FileName = name };
            db.Documents.Add(doc);
        }
        else
        {
            await db.Chunks.Where(c => c.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
        }
        doc.ContentHash = hash;
        doc.Content = content;
        doc.Status = DocumentStatus.Processing;
        doc.Error = null;
        doc.ChunkCount = 0;
        await db.SaveChangesAsync(ct);

        // 第二步：切段 + embedding；失敗就標成 Failed
        var texts = TextChunker.Split(content);
        List<DocumentChunk> chunks;
        try
        {
            chunks = await EmbedAsync(doc.Id, texts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            doc.Status = DocumentStatus.Failed;
            doc.Error = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            return new ImportResult(doc.Id, ImportOutcome.Failed, 0, ex.Message);
        }

        // 第三步：一次寫入所有段落並標成 Ready
        db.Chunks.AddRange(chunks);
        doc.ChunkCount = chunks.Count;
        doc.Status = DocumentStatus.Ready;
        await db.SaveChangesAsync(ct);
        return new ImportResult(doc.Id, isNew ? ImportOutcome.Created : ImportOutcome.Replaced, chunks.Count);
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

        if (string.IsNullOrWhiteSpace(content))
            throw new ImportException("檔案內容是空的。");
        return content;
    }
}
