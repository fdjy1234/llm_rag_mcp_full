using Pgvector;

namespace LlmRag.Core.Data;

public enum DocumentStatus { Processing, Ready, Failed }

/// <summary>使用者上傳的一份文件（保留原文，方便檢視與重新處理）。</summary>
public class Document
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string FileName { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Content { get; set; } = "";
    public DocumentStatus Status { get; set; } = DocumentStatus.Processing;
    public string? Error { get; set; }
    public int ChunkCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>等待處理的新內容；處理完成才取代 Content。存在資料庫裡，所以重新啟動後可以接著做。null 代表沒有待處理的工作。</summary>
    public string? PendingContent { get; set; }
    public string? PendingHash { get; set; }

    /// <summary>目前這次處理的進度（段數）。</summary>
    public int ProcessedChunks { get; set; }
    public int TotalChunks { get; set; }

    /// <summary>還有內容等待處理。已就緒的文件更新時也會是 true，但舊版仍可搜尋。</summary>
    public bool IsProcessing => PendingHash is not null || Status == DocumentStatus.Processing;

    public List<DocumentChunk> Chunks { get; set; } = [];

    /// <summary>屬於某份條款的一個版本時才有值；一般文件為 null。</summary>
    public Guid? ClauseId { get; set; }
    public Clause? Clause { get; set; }
    public DateOnly? EffectiveFrom { get; set; }
}

/// <summary>文件切出來的一段文字與它的向量。</summary>
public class DocumentChunk
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid DocumentId { get; set; }
    public Document Document { get; set; } = null!;
    public int Index { get; set; }
    public string Text { get; set; } = "";
    /// <summary>在原始檔案的第幾頁（從 1 開始）；沒有頁的格式為 null。</summary>
    public int? Page { get; set; }
    public Vector Embedding { get; set; } = null!;
}

public class Conversation
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Title { get; set; } = "新對話";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<StoredMessage> Messages { get; set; } = [];
}

public class StoredMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ConversationId { get; set; }
    public Conversation Conversation { get; set; } = null!;
    /// <summary>"user" 或 "assistant"。</summary>
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public string? ToolCallsJson { get; set; }
    public string? SourcesJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum ClauseKind { PolicyTerms, UnderwritingGuide }

/// <summary>一份會改版的條款或準則。每個版本是一份 Document（帶 ClauseId 與 EffectiveFrom），舊版一直保留。</summary>
public class Clause
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    /// <summary>險種，必須與核保理賠系統帶入的險種名稱相同。</summary>
    public string Line { get; set; } = "";
    public string Name { get; set; } = "";
    public ClauseKind Kind { get; set; }
    public List<Document> Versions { get; set; } = [];
}

/// <summary>條款版本上傳時的原始檔，供查核時對照。</summary>
public class ClauseFile
{
    public Guid DocumentId { get; set; }
    public Document Document { get; set; } = null!;
    public string FileName { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}

public enum AdviceStatus { Completed, Failed }

/// <summary>一次建議的完整紀錄。只能新增：資料庫觸發器會拒絕修改與刪除。</summary>
public class AdviceRecord
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string Actor { get; set; } = "";
    /// <summary>人員身分是否經過登入驗證。目前沒有登入功能，一律為 false。</summary>
    public bool ActorVerified { get; set; }
    public string CaseNo { get; set; } = "";
    public string CaseKind { get; set; } = "";
    public string Line { get; set; } = "";
    public DateOnly BaseDate { get; set; }
    /// <summary>當時從核保理賠系統帶入的完整案件。</summary>
    public string CaseJson { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>這次適用的條款版本（Document.Id）。</summary>
    public Guid[] DocumentIds { get; set; } = [];
    /// <summary>提供給模型的段落全文與其條款版本。</summary>
    public string SourcesJson { get; set; } = "[]";
    public string ModelProvider { get; set; } = "";
    public string ModelName { get; set; } = "";
    public string PromptVersion { get; set; } = "";
    /// <summary>實際送給模型的完整內容。</summary>
    public string Prompt { get; set; } = "";
    public string RawOutput { get; set; } = "";
    public AdviceStatus Status { get; set; }
    public string? Error { get; set; }
    public string Conclusion { get; set; } = "";
    public string? ResultJson { get; set; }
    public int DurationMs { get; set; }
    public List<AdviceDecision> Decisions { get; set; } = [];
}

public enum AdviceDecisionKind { Accepted, Modified, Rejected }

/// <summary>人員對建議的決定。只能新增；更正時再新增一筆，以最新的為準。</summary>
public class AdviceDecision
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid AdviceId { get; set; }
    public AdviceRecord Advice { get; set; } = null!;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string Actor { get; set; } = "";
    public bool ActorVerified { get; set; }
    public AdviceDecisionKind Kind { get; set; }
    public string Reason { get; set; } = "";
}
