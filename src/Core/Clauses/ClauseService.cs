using LlmRag.Core.Cases;
using LlmRag.Core.Cases.Simulated;
using LlmRag.Core.Data;
using LlmRag.Core.Rag;
using LlmRag.Core.Rag.Import;
using Microsoft.EntityFrameworkCore;

namespace LlmRag.Core.Clauses;

/// <summary>兩個版本的差異。Older、Newer 是生效日。</summary>
public record ClauseComparison(string Clause, DateOnly Older, DateOnly Newer, ClauseDiffResult Diff);

/// <summary>條款與它的各個版本。新版不會取代舊版，舊案件仍依當時的版本處理。</summary>
public class ClauseService(IDbContextFactory<AppDbContext> dbFactory, DocumentService documents)
{
    private const int MaxNameLength = 80;

    /// <summary>
    /// 從同一險種的版本中，選出案件適用的：每份條款取生效日不晚於基準日的最新一版。理賠只看保單條款，核保也看核保準則。
    /// 來源有列出保單適用的條款時，保單條款只取列出的；核保準則不是保單內容，一律依險種取用。
    /// 產生建議與檢查建議是否過時都用這裡，兩邊才不會不一致。
    /// </summary>
    internal static IEnumerable<Document> Applicable(IEnumerable<Document> versions, CaseKind kind, DateOnly baseDate, Coverage? coverage) => versions
        .Where(d => d.EffectiveFrom <= baseDate && (d.Clause!.Kind == ClauseKind.PolicyTerms
            ? coverage is null || coverage.Clauses.Contains(d.Clause.Name)
            : kind == CaseKind.Underwriting))
        .GroupBy(d => d.ClauseId).Select(g => g.MaxBy(d => d.EffectiveFrom)!);

    /// <summary>
    /// 新增一個版本並存成待處理，之後由 DocumentService.ProcessAsync 處理。
    /// 同一生效日已有版本時拒絕；只有上次處理失敗的版本可以重新上傳。
    /// </summary>
    public async Task<QueuedImport> QueueVersionAsync(
        string line, string name, ClauseKind kind, DateOnly effectiveFrom, string fileName, byte[] bytes, Actor actor, CancellationToken ct = default)
    {
        (line, name) = (line.Trim(), name.Trim());
        if (line.Length == 0 || name.Length == 0) throw new ImportException("請填寫險種與條款名稱。");
        if (line.Length > MaxNameLength || name.Length > MaxNameLength) throw new ImportException($"險種與條款名稱最多 {MaxNameLength} 個字。");

        var uploaded = Path.GetFileName(fileName.Replace('\\', '/'));
        var content = await Task.Run(() => DocumentConverter.ToText(uploaded, bytes), ct);
        var documentName = $"{line}－{name}（{effectiveFrom:yyyy-MM-dd} 生效）{Path.GetExtension(uploaded).ToLowerInvariant()}";

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var clause = await db.Clauses.FirstOrDefaultAsync(c => c.Line == line && c.Name == name, ct);
        if (clause is null) db.Clauses.Add(clause = new Clause { Line = line, Name = name, Kind = kind });
        else if (clause.Kind != kind)
        {
            if (await db.Documents.AnyAsync(d => d.ClauseId == clause.Id, ct))
                throw new ImportException($"「{line}－{name}」已登記為{(clause.Kind == ClauseKind.PolicyTerms ? "保單條款" : "核保準則")}，類別不能改變。");
            clause.Kind = kind;
        }

        var version = await db.Documents.FirstOrDefaultAsync(d => d.ClauseId == clause.Id && d.EffectiveFrom == effectiveFrom, ct);
        if (version is not null && version.Status != DocumentStatus.Failed)
            throw new ImportException($"「{line}－{name}」已有 {effectiveFrom:yyyy-MM-dd} 生效的版本，不能覆蓋。內容有變更時，請以新的生效日新增版本。");
        if (await db.Documents.AnyAsync(d => d.FileName == documentName && d.ClauseId != clause.Id, ct))
            throw new ImportException($"作業文件已有同名的「{documentName}」，請先刪除它。");

        var isNew = version is null;
        if (version is null) db.Documents.Add(version = new Document { ClauseId = clause.Id, EffectiveFrom = effectiveFrom });
        version.FileName = documentName;
        DocumentService.SetPending(version, content, DocumentService.Hash(content));

        var file = await db.ClauseFiles.FindAsync([version.Id], ct);
        if (file is null) db.ClauseFiles.Add(file = new ClauseFile { DocumentId = version.Id });
        (file.FileName, file.Bytes) = (uploaded, bytes);

        db.SystemEvents.Add(actor.Event("新增條款版本", documentName, $"原始檔 {uploaded}，內容雜湊 {version.PendingHash}"));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw new ImportException("同一份條款剛剛有人新增了版本，請重新整理後確認。");
        }
        return new QueuedImport(version.Id, isNew, Unchanged: false, 0);
    }

    /// <summary>載入搭配模擬案件的虛構條款；已經有的版本會略過。</summary>
    public async Task<IReadOnlyList<Guid>> QueueSamplesAsync(Actor actor)
    {
        var existing = (await ListAsync()).SelectMany(c => c.Versions, (c, v) => (c.Line, c.Name, v.EffectiveFrom)).ToHashSet();
        var queued = new List<Guid>();
        foreach (var s in SampleClause.All.Where(s => !existing.Contains((s.Line, s.Name, s.EffectiveFrom))))
            queued.Add((await QueueVersionAsync(s.Line, s.Name, s.Kind, s.EffectiveFrom, s.File, s.ReadBytes(), actor)).DocumentId);
        return queued;
    }

    /// <summary>刪除一個版本。曾用於建議的不能刪除，會丟出 DocumentInUseException。</summary>
    public async Task<bool> DeleteVersionAsync(Guid documentId, Actor actor) =>
        await documents.GetAsync(documentId) is { ClauseId: not null } version
        && await documents.DeleteAsync(documentId, actor.Event("刪除條款版本", version.FileName, $"內容雜湊 {version.ContentHash}"));

    /// <summary>所有條款與版本（新到舊），不含內文。</summary>
    public async Task<IReadOnlyList<Clause>> ListAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var clauses = await db.Clauses.AsNoTracking().Where(c => c.Versions.Count > 0)
            .OrderBy(c => c.Line).ThenBy(c => c.Kind).ThenBy(c => c.Name).ToListAsync();
        var versions = (await documents.ListAsync()).ToLookup(d => d.ClauseId);
        foreach (var clause in clauses)
            clause.Versions = versions[clause.Id].OrderByDescending(v => v.EffectiveFrom).ToList();
        return clauses;
    }

    /// <summary>某個版本與它前一版的差異；沒有前一版時為 null。</summary>
    public async Task<ClauseComparison?> CompareWithPreviousAsync(Guid documentId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var version = await db.Documents.AsNoTracking().Include(d => d.Clause).FirstOrDefaultAsync(d => d.Id == documentId && d.ClauseId != null, ct);
        return version is null ? null : await CompareAsync(db, version.Clause!, version.EffectiveFrom!.Value, version.Content, ct);
    }

    /// <summary>新增之前，先看上傳的檔案與前一版差在哪裡。沒有前一版，或這個生效日已有版本（新增時會被拒絕）時為 null。</summary>
    public async Task<ClauseComparison?> CompareUploadAsync(string line, string name, DateOnly effectiveFrom, string fileName, byte[] bytes, CancellationToken ct = default)
    {
        (line, name) = (line.Trim(), name.Trim());
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var clause = await db.Clauses.AsNoTracking().FirstOrDefaultAsync(c => c.Line == line && c.Name == name, ct);
        if (clause is null || await db.Documents.AnyAsync(d => d.ClauseId == clause.Id && d.EffectiveFrom == effectiveFrom && d.Status != DocumentStatus.Failed, ct))
            return null;
        var content = await Task.Run(() => DocumentConverter.ToText(Path.GetFileName(fileName.Replace('\\', '/')), bytes), ct);
        return await CompareAsync(db, clause, effectiveFrom, content, ct);
    }

    /// <summary>處理失敗的版本從來沒有生效過，不拿來比。</summary>
    private static async Task<ClauseComparison?> CompareAsync(AppDbContext db, Clause clause, DateOnly effectiveFrom, string content, CancellationToken ct)
    {
        var previous = await db.Documents.AsNoTracking()
            .Where(d => d.ClauseId == clause.Id && d.EffectiveFrom < effectiveFrom && d.Status != DocumentStatus.Failed)
            .OrderByDescending(d => d.EffectiveFrom).Select(d => new { d.EffectiveFrom, d.Content }).FirstOrDefaultAsync(ct);
        if (previous is null) return null;
        var diff = await Task.Run(() => ClauseDiff.Compare(previous.Content, content), ct);
        return new ClauseComparison($"{clause.Line}－{clause.Name}", previous.EffectiveFrom!.Value, effectiveFrom, diff);
    }

    public async Task<ClauseFile?> GetFileAsync(Guid documentId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.ClauseFiles.AsNoTracking().FirstOrDefaultAsync(f => f.DocumentId == documentId);
    }
}
