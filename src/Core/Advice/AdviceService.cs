using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using LlmRag.Core.Cases;
using LlmRag.Core.Clauses;
using LlmRag.Core.Data;
using LlmRag.Core.Models;
using LlmRag.Core.Rag;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace LlmRag.Core.Advice;

/// <summary>
/// 案件建議：讀案件 → 依基準日選條款版本 → 找段落 → 模型輸出 → 檢查 → 保存。
/// 一旦開始處理，不論成功、失敗或中斷都會留下查核紀錄；紀錄存不進去就不會回傳建議。
/// </summary>
public class AdviceService(IDbContextFactory<AppDbContext> dbFactory, ICaseSource cases, SearchService search, ModelGateway models)
{
    public const string Insufficient = "資料不足，無法建議";
    /// <summary>不知道保單買了哪些條款時，可能引用到沒有投保的附加條款，所以每筆建議都要提醒。</summary>
    public const string NoCoverage = "來源沒有提供承保內容，系統依險種取用全部保單條款。請確認引用的條款確實在這張保單的承保範圍內。";
    public const string Conditional = "建議附條件承保";
    /// <summary>有的項目可以判斷、有的不行時的整案結論。</summary>
    public const string PartlyPending = "部分項目待確認";
    public const string NoClaimItems = "來源沒有提供申請項目，系統以整件申請判斷，沒有逐項列出。";
    private const int ChunksPerQuery = 3;

    /// <summary>紀錄用的 JSON 格式。中文不轉成 \u 編碼，直接查資料庫時才看得懂。</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>這種案件可以有的結論，建議與人員的最終結論用同一組，才能互相比較。</summary>
    public static IReadOnlyList<string> Conclusions(CaseKind kind) => AdvicePrompt.Conclusions(kind);

    /// <summary>實際會送給模型的案件內容，讓人員在送出前確認沒有漏掉的個資。</summary>
    public static string Preview(CaseFile file, string notes, PersonalDataRule rule) => AdvicePrompt.Case(file, notes.Trim(), rule);

    /// <summary>用紀錄裡的案件遮蔽文字：先遮案件標示的個資，再遮有固定格式的。</summary>
    internal static string Mask(string caseJson, string text) =>
        JsonSerializer.Deserialize<CaseFile>(caseJson, Json) is { Fields: not null } file ? AdvicePrompt.Mask(file, text) : PersonalData.Mask(text);

    /// <summary>無法開始（找不到案件、沒有適用的條款等）時丟出 AdviceException；開始之後的失敗記在回傳的紀錄裡。</summary>
    public async Task<AdviceRecord> GenerateAsync(string caseNo, string notes, Actor actor, CancellationToken ct = default)
    {
        (caseNo, notes) = (caseNo.Trim(), notes.Trim());
        if (string.IsNullOrWhiteSpace(actor.Name)) throw new AdviceException("請填寫承辦人員姓名。");
        var file = await cases.GetAsync(caseNo, actor, ct) ?? throw new AdviceException($"找不到案件 {caseNo}。");
        var versions = await SelectVersionsAsync(file, ct);

        var (chat, rule) = models.Open(DataKind.Case);
        var sent = rule == PersonalDataRule.Unchanged;
        var maskedFile = AdvicePrompt.Masked(file);
        var metadata = chat.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata;
        var record = new AdviceRecord
        {
            Actor = actor.Name, ActorLogin = actor.Login, ActorVerified = actor.Verified, CaseNo = file.CaseNo, CaseKind = file.Kind.ToString(), Line = file.Line, BaseDate = file.BaseDate,
            CaseJson = JsonSerializer.Serialize(maskedFile, Json), Notes = AdvicePrompt.Mask(file, notes), PersonalDataSeparated = true, PersonalDataSent = sent,
            Original = new() { CaseJson = JsonSerializer.Serialize(file, Json), Notes = notes }, DocumentIds = versions.Select(v => v.Id).ToArray(),
            ModelProvider = Provider(metadata), ModelName = metadata?.DefaultModelId ?? "未知",
            PromptVersion = AdvicePrompt.Version,
        };
        var output = new StringBuilder();
        var clock = Stopwatch.StartNew();
        try
        {
            var sources = await FindSourcesAsync(file, notes, versions, ct);
            record.SourcesJson = JsonSerializer.Serialize(sources, Json);
            if (sources.Count == 0) throw new AdviceException("在適用的條款版本裡找不到任何段落。");

            var (system, user) = (AdvicePrompt.System(file.Kind), AdvicePrompt.User(file, notes, sources, rule));
            record.Prompt = system + "\n\n" + (sent ? AdvicePrompt.User(maskedFile, record.Notes, sources, rule) : user);
            if (sent) record.Original.Prompt = system + "\n\n" + user;
            var options = new ChatOptions { Temperature = 0, ResponseFormat = ChatResponseFormat.ForJsonSchema(AdvicePrompt.Schema(file.Kind), "advice") };
            await foreach (var update in chat.GetStreamingResponseAsync([new(ChatRole.System, system), new(ChatRole.User, user)], options, ct))
            {
                output.Append(update.Text);
                if (!string.IsNullOrEmpty(update.ModelId)) record.ModelName = update.ModelId;   // 以實際回應的模型為準
            }

            var result = AdvicePrompt.Parse(output.ToString(), file, sources.Count);
            if (file.Kind == CaseKind.Claim && file.ClaimItems is null) result = result with { Confirm = [NoClaimItems, .. result.Confirm] };
            if (file.Coverage is null) result = result with { Confirm = [NoCoverage, .. result.Confirm] };
            (record.Status, record.Conclusion, record.ResultJson) = (AdviceStatus.Completed, result.Conclusion, JsonSerializer.Serialize(AdvicePrompt.Masked(result, file), Json));
            record.Original.ResultJson = JsonSerializer.Serialize(result, Json);
        }
        catch (Exception ex)
        {
            Fail(record, ex is OperationCanceledException && ct.IsCancellationRequested ? "產生途中被人員中斷。" : AdvicePrompt.Mask(file, ex.Message));   // 服務的錯誤訊息可能重複送出的內容
        }
        record.RawOutput = AdvicePrompt.Mask(file, AdvicePrompt.Unescape(output.ToString()));
        if (record.RawOutput != output.ToString()) record.Original.RawOutput = output.ToString();
        record.DurationMs = (int)clock.ElapsedMilliseconds;
        await SaveAsync(record);
        return WithOriginals(record);
    }

    /// <summary>把遮蔽版換回原文給有權限的人員看；原文已刪除時維持遮蔽版。只改記憶體裡的物件，換過之後不能再存回資料庫。</summary>
    private static AdviceRecord WithOriginals(AdviceRecord record)
    {
        if (record.Original is { } o)
            (record.CaseJson, record.Notes, record.ResultJson, record.Prompt, record.RawOutput) = (o.CaseJson, o.Notes, o.ResultJson, o.Prompt ?? record.Prompt, o.RawOutput ?? record.RawOutput);
        record.Decisions.ForEach(d => WithOriginals(d));
        return record;
    }

    private static AdviceDecision WithOriginals(AdviceDecision decision)
    {
        if (decision.Original is { } o) (decision.Reason, decision.Conditions) = (o.Reason, o.Conditions);
        return decision;
    }

    /// <summary>同一種介面可能接到不同的服務，所以連主機一起記。</summary>
    private static string Provider(ChatClientMetadata? metadata) =>
        metadata?.ProviderUri is { } uri ? $"{metadata.ProviderName}（{uri.Host}）" : metadata?.ProviderName ?? "";

    private static void Fail(AdviceRecord record, string error)
    {
        (record.Status, record.Error, record.Conclusion, record.ResultJson) = (AdviceStatus.Failed, error, "", null);
        record.Original!.ResultJson = null;
    }

    /// <summary>
    /// 每份條款取生效日不晚於基準日的最新一版。最新一版還不能用時直接拒絕，絕不退回舊版。
    /// 理賠只看保單條款，而且一定要有；核保另外一定要有核保準則。來源列出的條款缺一份就拒絕，不略過。
    /// </summary>
    private async Task<IReadOnlyList<Document>> SelectVersionsAsync(CaseFile file, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var candidates = await db.Documents.AsNoTracking()
            .Where(d => d.Clause!.Line == file.Line)
            .Select(d => new Document
            {
                Id = d.Id, FileName = d.FileName, ContentHash = d.ContentHash, Status = d.Status,
                ClauseId = d.ClauseId, Clause = d.Clause, EffectiveFrom = d.EffectiveFrom,
            })
            .ToListAsync(ct);
        var versions = ClauseService.Applicable(candidates, file.Kind, file.BaseDate, file.Coverage).OrderBy(d => d.FileName).ToList();

        var missing = (file.Coverage?.Clauses ?? []).Except(versions.Where(v => v.Clause!.Kind == ClauseKind.PolicyTerms).Select(v => v.Clause!.Name)).ToList();
        if (missing.Count > 0)
            throw new AdviceException($"這張保單適用的條款「{string.Join("」「", missing)}」，在「{file.Line}」沒有 {file.BaseDate:yyyy-MM-dd}（{file.BaseDateLabel}）適用的版本，請先到「條款」頁新增。");
        var required = file.Kind == CaseKind.Claim ? ClauseKind.PolicyTerms : ClauseKind.UnderwritingGuide;
        if (!versions.Any(v => v.Clause!.Kind == required))
            throw new AdviceException($"「{file.Line}」沒有在 {file.BaseDate:yyyy-MM-dd}（{file.BaseDateLabel}）適用的{required.Label()}，請先到「條款」頁新增。");
        if (versions.FirstOrDefault(v => v.Status != DocumentStatus.Ready) is { } notReady)
            throw new AdviceException($"適用的條款「{notReady.FileName}」尚未處理完成，請稍後再試；若處理失敗，請到「條款」頁重新上傳。");
        return versions;
    }

    private async Task<IReadOnlyList<AdviceSource>> FindSourcesAsync(CaseFile file, string notes, IReadOnlyList<Document> versions, CancellationToken ct)
    {
        var byId = versions.ToDictionary(v => v.Id);
        var hits = new Dictionary<(Guid, int), SearchResult>();
        foreach (var query in AdvicePrompt.Queries(file, notes))
            foreach (var hit in await search.SearchAsync(query, ChunksPerQuery, ct, byId.Keys))
                hits.TryAdd((hit.DocumentId, hit.ChunkIndex), hit);

        return hits.Values.OrderBy(h => h.FileName, StringComparer.Ordinal).ThenBy(h => h.ChunkIndex)
            .Select((h, i) => new AdviceSource(i + 1, h.DocumentId, h.FileName, byId[h.DocumentId].EffectiveFrom!.Value,
                byId[h.DocumentId].ContentHash, h.ChunkIndex, h.Page, h.Text))
            .ToList();
    }

    /// <summary>不接受取消：建議已經產生，紀錄就一定要留下。</summary>
    private async Task SaveAsync(AdviceRecord record)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // 鎖住條款版本到保存完成，刪除文件時才看得到這筆紀錄（見 DocumentService.DeleteAsync）
        var ids = record.DocumentIds;
        var remaining = await db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM "Documents" WHERE "Id" = ANY({ids}) FOR SHARE""").ToListAsync();
        if (remaining.Count != ids.Length && record.Status == AdviceStatus.Completed)
            Fail(record, "產生途中，適用的條款版本被刪除，請重新產生。");
        db.AdviceRecords.Add(record);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    /// <summary>
    /// 記錄人員的決定。只會新增；要更正就再記一筆，以最新的為準。
    /// 採納時最終結論就是建議的結論；修改或不採納時一定要指定 finalConclusion。conditions 只有附條件承保才能填，而且必填。
    /// </summary>
    public async Task<AdviceDecision> DecideAsync(Guid adviceId, AdviceDecisionKind kind, string reason, Actor actor,
        string? finalConclusion = null, string? conditions = null, CancellationToken ct = default)
    {
        (reason, conditions) = (reason.Trim(), string.IsNullOrWhiteSpace(conditions) ? null : conditions.Trim());
        if (string.IsNullOrWhiteSpace(actor.Name)) throw new AdviceException("請填寫承辦人員姓名。");
        if (reason.Length == 0) throw new AdviceException("請填寫決定的原因。");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var advice = await db.AdviceRecords.Where(a => a.Id == adviceId && a.Status == AdviceStatus.Completed).Select(a => new { a.CaseKind, a.Conclusion, CaseJson = a.Original == null ? a.CaseJson : a.Original.CaseJson }).FirstOrDefaultAsync(ct)
            ?? throw new AdviceException("這筆建議不存在或沒有成功產生，不能記錄決定。");
        var caseKind = Enum.Parse<CaseKind>(advice.CaseKind);
        if (kind == AdviceDecisionKind.Accepted) finalConclusion = advice.Conclusion;
        else if (finalConclusion is null || !Conclusions(caseKind).Contains(finalConclusion)) throw new AdviceException("請選擇最終結論。");
        if (conditions is null && finalConclusion == Conditional) throw new AdviceException("附條件承保時，請填寫附加條件。");
        if (conditions is not null && finalConclusion != Conditional) throw new AdviceException("只有附條件承保才能填寫附加條件。");
        var (maskedReason, maskedConditions) = (Mask(advice.CaseJson, reason), conditions is null ? null : Mask(advice.CaseJson, conditions));
        var decision = new AdviceDecision
        {
            AdviceId = adviceId, Kind = kind, Reason = maskedReason, Actor = actor.Name, ActorLogin = actor.Login, ActorVerified = actor.Verified,
            FinalConclusion = finalConclusion, Conditions = maskedConditions, SawAdvice = true,
            Original = (maskedReason, maskedConditions) == (reason, conditions) ? null : new() { Reason = reason, Conditions = conditions },
        };
        db.AdviceDecisions.Add(decision);
        await db.SaveChangesAsync(ct);
        return WithOriginals(decision);
    }

    /// <summary>符合條件的紀錄，新到舊；決定也是新到舊。</summary>
    public async Task<IReadOnlyList<AdviceRecord>> ListAsync(AdviceFilter filter, int limit = 200, CancellationToken ct = default)
    {
        var records = await StoredAsync(filter, limit, ct);
        records.ForEach(r => WithOriginals(r));
        return records;
    }

    /// <summary>資料庫裡存的樣子，還沒有換回原文。</summary>
    private async Task<List<AdviceRecord>> StoredAsync(AdviceFilter filter, int limit, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.AdviceRecords.AsNoTracking();
        if (filter.CaseNo?.Trim() is { Length: > 0 } caseNo) query = query.Where(a => a.CaseNo.Contains(caseNo));
        if (filter.Actor?.Trim() is { Length: > 0 } actor)
            query = query.Where(a => a.Actor.Contains(actor) || a.ActorLogin == actor || a.Decisions.Any(d => d.Actor.Contains(actor) || d.ActorLogin == actor));
        if (filter.From is { } from) { var start = TaiwanTime.StartOfDayUtc(from); query = query.Where(a => a.CreatedAt >= start); }
        if (filter.To is { } to) { var end = TaiwanTime.StartOfDayUtc(to.AddDays(1)); query = query.Where(a => a.CreatedAt < end); }
        return await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(limit).Include(a => a.Original)
            .Include(a => a.Decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)).ThenInclude(d => d.Original)
            .ToListAsync(ct);
    }

    /// <summary>匯出微調資料並留下系統事件；事件存不進去就不匯出。</summary>
    public async Task<TrainingFile> ExportTrainingAsync(AdviceFilter filter, Actor actor, CancellationToken ct = default)
    {
        var file = TrainingExport.Write(await StoredAsync(filter, int.MaxValue, ct));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.SystemEvents.Add(actor.Event("匯出微調資料", $"{file.Count} 筆",
            $"略過 {file.Skipped} 筆；案件 {filter.CaseNo ?? "全部"}，人員 {filter.Actor ?? "全部"}，日期 {filter.From:yyyy-MM-dd} 到 {filter.To:yyyy-MM-dd}"));
        await db.SaveChangesAsync(ct);
        return file;
    }

    public async Task<AdviceRecord?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.AdviceRecords.AsNoTracking().Include(a => a.Original)
            .Include(a => a.Decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)).ThenInclude(d => d.Original)
            .FirstOrDefaultAsync(a => a.Id == id, ct) is { } record ? WithOriginals(record) : null;
    }
}
