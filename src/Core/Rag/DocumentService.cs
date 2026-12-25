using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LlmRag.Core.Data;
using LlmRag.Core.Rag.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;

namespace LlmRag.Core.Rag;

public enum ImportOutcome { Created, Replaced, Unchanged, Failed }

public record ImportResult(Guid DocumentId, ImportOutcome Outcome, int ChunkCount, string? Error = null);

/// <summary>條款版本已用於建議，查核時需要它，所以不能刪除。</summary>
public class DocumentInUseException(string message) : Exception(message);

public record QueuedImport(Guid DocumentId, bool IsNew, bool Unchanged, int ChunkCount);

/// <summary>
/// 文件匯入：驗證並轉成文字 → 存成待處理 → 切段 → embedding → 換上新段落。
/// 同檔名同內容不會重算；內容改變時，新段落全部算好才一次換掉舊版，失敗就繼續使用舊版（原因記在 Error）。
/// 沒有舊版可用時，失敗的文件會標成 Failed 且不留半套段落。
/// </summary>
public class DocumentService(IDbContextFactory<AppDbContext> dbFactory, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    private const int EmbeddingBatchSize = 16;

    /// <summary>
    /// 切段方式的版本，會一起算進 ContentHash。改了切段方式就換這個值：
    /// 之前匯入的文件重新上傳時就不會被當成「沒變」，而會用新方式重新切段。
    /// </summary>
    private const string ChunkingVersion = "md-headings-v1";

    // 同一個檔名、同一份文件同時只允許一個動作（單一執行個體的示範用；多執行個體要改成資料庫的 advisory lock）
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> NameLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ProcessLocks = new();

    /// <summary>匯入並等到處理完成（給 API 與 eval 用；網頁用 QueueAsync 加背景處理）。</summary>
    public async Task<ImportResult> ImportAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var queued = await QueueAsync(fileName, bytes, ct);
        if (queued.Unchanged) return new ImportResult(queued.DocumentId, ImportOutcome.Unchanged, queued.ChunkCount);

        var result = await ProcessAsync(queued.DocumentId, keepPendingOnCancel: false, ct);
        return result.Outcome == ImportOutcome.Failed ? result
            : result with { Outcome = queued.IsNew ? ImportOutcome.Created : ImportOutcome.Replaced };
    }

    /// <summary>驗證並轉成文字後存成「待處理」就返回，之後由 ProcessAsync 處理。檔案不合規定時丟出 ImportException，資料庫不變。</summary>
    public async Task<QueuedImport> QueueAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var content = await Task.Run(() => DocumentConverter.ToText(name, bytes), ct);   // 大型 PDF 要算好幾秒，不要卡住畫面
        var hash = Hash(content);

        var gate = NameLocks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var doc = await db.Documents.FirstOrDefaultAsync(d => d.FileName == name, ct);
            if (doc?.ClauseId is not null)
                throw new ImportException("這是條款版本的檔名，不能從作業文件覆蓋；請到「條款」頁新增版本。");
            if (doc is { Status: DocumentStatus.Ready } && doc.ContentHash == hash)
            {
                doc.Error = null;   // 可能留有上次更新失敗的訊息
                (doc.PendingContent, doc.PendingHash) = (null, null);
                await db.SaveChangesAsync(ct);
                return new QueuedImport(doc.Id, IsNew: false, Unchanged: true, doc.ChunkCount);
            }

            var isNew = doc is null;
            if (doc is null)
            {
                doc = new Document { FileName = name };
                db.Documents.Add(doc);
            }
            SetPending(doc, content, hash);
            await db.SaveChangesAsync(ct);
            return new QueuedImport(doc.Id, isNew, Unchanged: false, doc.ChunkCount);
        }
        finally { gate.Release(); }
    }

    /// <summary>用已儲存的內容重新切段與向量化（例如切段方式改版、換了 embedding 模型，或上次處理失敗）。找不到文件時回傳 false。</summary>
    public async Task<bool> QueueReindexAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null) return false;
        if (doc.PendingHash is null)   // 已經在排隊的，處理完自然就是最新的
        {
            SetPending(doc, doc.Content, Hash(doc.Content));
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    internal static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChunkingVersion + "\n" + content)));

    internal static void SetPending(Document doc, string content, string hash)
    {
        (doc.PendingContent, doc.PendingHash) = (content, hash);
        (doc.ProcessedChunks, doc.TotalChunks) = (0, 0);
        doc.Error = null;
        if (doc.Status == DocumentStatus.Ready) return;   // 已有可用的舊版：新版完全準備好之前都不動它，搜尋可以繼續使用

        doc.Status = DocumentStatus.Processing;
        (doc.Content, doc.ContentHash, doc.ChunkCount) = (content, hash, 0);
    }

    public async Task<IReadOnlyList<Guid>> GetPendingIdsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.Where(d => d.PendingHash != null).OrderBy(d => d.CreatedAt).Select(d => d.Id).ToListAsync();
    }

    /// <summary>處理一份待處理的文件。ct 取消時（程式關閉）保留待處理的內容，下次啟動可以接著做。</summary>
    public Task<ImportResult> ProcessAsync(Guid id, CancellationToken ct = default) => ProcessAsync(id, keepPendingOnCancel: true, ct);

    private async Task<ImportResult> ProcessAsync(Guid id, bool keepPendingOnCancel, CancellationToken ct)
    {
        var gate = ProcessLocks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None);   // 等待時不取消：輪到自己後，取消會走下面的流程，才不會留下沒人處理的內容
        try
        {
            while (true)
            {
                await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
                var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, CancellationToken.None);
                if (doc is null) return new ImportResult(id, ImportOutcome.Failed, 0, "文件已被刪除。");
                if (doc.PendingHash is null)
                    return doc.Error is null
                        ? new ImportResult(id, ImportOutcome.Replaced, doc.ChunkCount)
                        : new ImportResult(id, ImportOutcome.Failed, 0, doc.Error);

                // 處理途中可能又上傳了新內容或刪除文件。兩者都會讓「PendingHash 仍是這次的內容」不成立，這次的結果就作廢、重新讀取。
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (await EmbedAsync(doc, ct) is { } chunks) await ReplaceChunksAsync(doc, chunks, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested && keepPendingOnCancel) { throw; }
                catch (Exception ex)
                {
                    // 任何失敗（含呼叫端取消、寫入資料庫失敗）都要記下原因，不能停在「處理中」
                    var cancelled = ex is OperationCanceledException && ct.IsCancellationRequested;
                    await MarkFailedAsync(doc, cancelled ? "處理被中斷，請重新上傳。" : ex.Message);
                    if (cancelled) throw;
                }
            }
        }
        finally { gate.Release(); }
    }

    private static IQueryable<Document> StillPending(AppDbContext db, Document doc) =>
        db.Documents.Where(d => d.Id == doc.Id && d.PendingHash == doc.PendingHash);

    /// <summary>用同一個交易換掉舊段落並標成 Ready。</summary>
    private async Task ReplaceChunksAsync(Document doc, List<DocumentChunk> chunks, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var updated = await StillPending(db, doc).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Content, doc.PendingContent)
            .SetProperty(d => d.ContentHash, doc.PendingHash)
            .SetProperty(d => d.ChunkCount, chunks.Count)
            .SetProperty(d => d.Status, DocumentStatus.Ready)
            .SetProperty(d => d.Error, (string?)null)
            .SetProperty(d => d.PendingContent, (string?)null)
            .SetProperty(d => d.PendingHash, (string?)null), ct);
        if (updated == 0) return;

        await db.Chunks.Where(c => c.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
        db.Chunks.AddRange(chunks);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task MarkFailedAsync(Document doc, string reason)
    {
        var hasUsableVersion = doc.Status == DocumentStatus.Ready;
        var message = hasUsableVersion ? $"更新失敗，仍使用上一版：{reason}" : reason;
        var status = hasUsableVersion ? DocumentStatus.Ready : DocumentStatus.Failed;
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        await StillPending(db, doc).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Status, status)
            .SetProperty(d => d.Error, message)
            .SetProperty(d => d.PendingContent, (string?)null)
            .SetProperty(d => d.PendingHash, (string?)null), CancellationToken.None);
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
                PendingHash = d.PendingHash, ProcessedChunks = d.ProcessedChunks, TotalChunks = d.TotalChunks,
                ClauseId = d.ClauseId, EffectiveFrom = d.EffectiveFrom,
            })
            .ToListAsync();
    }

    public async Task<Document?> GetAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id);
    }

    /// <summary>刪除文件。曾用於建議的條款版本不能刪除，會丟出 DocumentInUseException。</summary>
    public Task<bool> DeleteAsync(Guid id) => DeleteAsync(id, clauseEvent: null);

    /// <summary>刪除條款版本必須留下事件（見 ClauseService.DeleteVersionAsync）；沒有給事件時拒絕刪除條款版本。</summary>
    internal async Task<bool> DeleteAsync(Guid id, SystemEvent? clauseEvent)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // 先鎖住文件再檢查：保存建議時也會鎖它，兩邊同時發生才不會漏掉
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Documents" WHERE "Id" = {id} FOR UPDATE""");
        if (await db.AdviceRecords.AnyAsync(a => a.DocumentIds.Contains(id)))
            throw new DocumentInUseException("這個條款版本已用於案件建議，查核時需要它，不能刪除。");
        if (clauseEvent is null && await db.Documents.AnyAsync(d => d.Id == id && d.ClauseId != null))
            throw new DocumentInUseException("這是條款版本，請由條款管理人員到「條款」頁刪除。");
        var deleted = await db.Documents.Where(d => d.Id == id).ExecuteDeleteAsync() > 0;
        if (deleted && clauseEvent is not null)
        {
            db.SystemEvents.Add(clauseEvent);
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        return deleted;
    }

    /// <summary>停在「處理中」卻沒有待處理內容的文件（舊版程式在處理途中被關掉）無法接著做；啟動時標成失敗，讓使用者重試。</summary>
    public async Task<int> MarkInterruptedAsFailedAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Documents.Where(d => d.Status == DocumentStatus.Processing && d.PendingHash == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatus.Failed)
                .SetProperty(d => d.Error, "處理被中斷，請重新上傳。"));
    }

    /// <summary>有結構的格式依標題（條文）切段並加上位置前綴；.txt 沒有結構，照固定長度切。</summary>
    private static IReadOnlyList<TextChunk> Chunk(string fileName, string content) =>
        fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? TextChunker.Split(content).Select(t => new TextChunk(t)).ToList()
            : MarkdownChunker.SplitPages(content, fileName);

    /// <summary>切段並計算 embedding，每批更新一次進度。途中內容被換掉或文件被刪除時回傳 null。</summary>
    private async Task<List<DocumentChunk>?> EmbedAsync(Document doc, CancellationToken ct)
    {
        var texts = Chunk(doc.FileName, doc.PendingContent!);
        var chunks = new List<DocumentChunk>(texts.Count);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        for (var offset = 0; offset < texts.Count; offset += EmbeddingBatchSize)
        {
            var processed = offset;
            var updated = await StillPending(db, doc).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.ProcessedChunks, processed).SetProperty(d => d.TotalChunks, texts.Count), ct);
            if (updated == 0) return null;

            var batch = texts.Skip(offset).Take(EmbeddingBatchSize).ToList();
            var embeddings = await embedder.GenerateAsync(batch.Select(c => c.Text), cancellationToken: ct);
            if (embeddings.Count != batch.Count)
                throw new InvalidOperationException("embedding 模型回傳的數量與段落數不符。");
            for (var i = 0; i < batch.Count; i++)
            {
                chunks.Add(new DocumentChunk
                {
                    DocumentId = doc.Id,
                    Index = offset + i,
                    Text = batch[i].Text,
                    Page = batch[i].Page,
                    Embedding = new Vector(embeddings[i].Vector.ToArray()),
                });
            }
        }
        return chunks;
    }
}
